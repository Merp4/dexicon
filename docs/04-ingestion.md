# Ingestion

## Sources

Three kinds, same pipeline after discovery: `workspace`, `upload` and `git-history`.

### `workspace`: recursive folder index

A path under `/workspaces`, bind-mounted read-only from the host. This is the code-search
case: point Dexicon at a repository and it indexes the tree.

Discovery walks the tree and applies, **in order**:

1. **Always-exclude**: binaries, media, archives, build output, VCS internals, lock files.
   Built in, with no setting to change them, because nothing good comes of embedding a
   `.dll` (`WorkspaceWalker.AlwaysExclude`). They are the first patterns applied, so a later
   negation wins: a root `.gitignore` containing `!.vscode/launch.json` brings that one file
   back from the excluded `.vscode` directory (`DirectoryPruningTests`):
   - Directories: `.git`, `.hg`, `.svn`, `node_modules`, `bin`, `obj`, `.vs`, `.idea`,
     `.vscode`, `target`, `dist`, `build`, `__pycache__`, `.venv`, `venv`.
   - Extensions: `exe dll pdb so dylib o obj a lib zip tar gz 7z rar jar nupkg woff woff2
     ttf eot otf ico png jpg jpeg gif bmp webp svg mp3 mp4 avi mov wav flac db sqlite
     sqlite3 safetensors gguf bin pt pth pkl npy npz lock`.
   - File names: `package-lock.json`, `yarn.lock`, `pnpm-lock.yaml`.

   `.git` carries no trailing slash because in a linked worktree and in a submodule it is
   a file holding `gitdir: <absolute host path>`, and an absolute host path in a payload
   is a leak ([03](03-data-model.md#identifier-conventions)). A directory-only pattern
   indexed it as content.

   It is also the one entry in this list that is enforced rather than offered. Everything
   else here is a pattern, and later patterns win, so a `!.git` in a `.gitignore`, a
   `.dexiconignore` or an `exclude_globs` would otherwise take the pointer file back. A
   path with a `.git` segment is dropped before any rule set is consulted, and such a
   directory is pruned before the re-inclusion test that would otherwise walk the whole
   object store. Git makes the same call: `.git` cannot be un-ignored at all, whatever the
   ignore files say. A repository's history has its own source type below.
2. **`.git/info/exclude`**: git's per-clone ignore file, read when `use_gitignore` is on.
   It holds what a checkout excludes without the repository saying so, which is where
   anything that adds directories to someone's working copy puts them: `git worktree`, and
   the editors and agents that make worktrees inside the repository.

   Three things it does not reach, each covered by `.dexiconignore`: a **linked
   worktree**, where `.git` is the pointer file above, aimed at a gitdir outside the tree
   being walked; a **link**, since `.git`, `info` and `exclude` are not read when any of
   them is one (links are not followed, below); and a **source rooted below the
   repository**, which has no `.git` of its own and so does not get the repository's
   rules, just as it does not get its `.gitignore`. `core.excludesFile`, git's third
   layer, is per-user and outside the workspace entirely; it is not read at all.
3. **`.gitignore`**: honoured by default, in every directory the walk reaches, not only
   at the source root. Disable per source with `use_gitignore: false`, which turns off `2`
   with it: one setting, and it says whether git decides what is indexed.
4. **`.dexiconignore`**: same syntax and the same reach, for things that are checked in
   but not worth indexing (generated clients, vendored trees). Separate from
   `.gitignore` so you never have to change VCS behaviour to change index behaviour, and
   read whatever `use_gitignore` says, because that setting is a statement about git.
5. **`exclude_globs`**, then **`include_globs`**. A non-empty include list keeps only the
   files it matches, after every rule above has run, so it narrows the set and cannot bring
   back a file an earlier rule dropped. An empty list means everything not excluded.
6. **Size cap**: `max_file_bytes`, default 256 KB, for code and text. A PDF, DOCX, PPTX,
   EPUB or HTML file, and a `.jsonl` file that is a Claude Code transcript
   ([below](#claude-code-session-transcripts)), has its own cap,
   `DEXICON__INDEXING__DOCUMENTMAXBYTES` (default 512 MB). A file over its cap is recorded as
   `skipped` with the reason, never dropped without record.
7. **Binary sniff**: a NUL byte in the first 8 KB of a code or text file means binary,
   whatever the extension. Document formats are not sniffed.

Within `2`, `3` and `4` the later file wins, which is git's precedence: a `!generated/` in
`.gitignore` re-includes what `info/exclude` dropped, and a deeper file outranks a
shallower one. `exclude_globs` go on the end of whatever set is in force, so a source's
own filters keep winning over anything a repository says about itself, including a file
two directories down that the operator has never seen.

**A nested file says what it means relative to itself**, so its patterns are anchored to
its directory: `secret.txt` in `sub/.gitignore` is `sub/**/secret.txt`. It reaches every
depth beneath `sub` and no sibling of `sub`. A leading `/` still anchors, now to that
directory: `/secret.txt` there is `sub/secret.txt` alone.

**A `.gitignore` inside an ignored directory is not read.** The decision to skip a directory is
made from the rules in force when the walk reaches it, and nothing inside it has been
looked at, so a `!keep.txt` in `vendor/.gitignore` does not bring `vendor/keep.txt` back
when `vendor/` was excluded above it. Git decides the same way and for the same reason: it
does not read ignore files in a directory it has excluded. A negation that applies at every depth
(`!.gitkeep`) or names a path below the directory (`!vendor/keep.txt`) makes the walk enter an
ignored directory to look for what it re-includes. The `.gitignore` files there are not read, so a
vendored `node_modules` does not use up the rule budget. A `.dexiconignore` there is read, because
the files the negation brings back are indexed and the file is the operator's statement of what to
leave out; an unusable line in it fails the walk, as it does anywhere. A directory that a negation
re-includes is not ignored and is read like any other, so the rules it holds apply to the files it
was brought back for.

**Links are not followed.** A symbolic link or junction, to a file or a directory, is
recorded as `skipped` ("a link; links are not followed") and is neither read nor entered;
one the rules already exclude is simply absent, like any ignored entry. The directory a
link points at is indexed under its own path wherever a source covers it. An ignore file
that is a link is not read either, which is what git does: git 2.54 reports `unable to
access '.gitignore': Symbolic link loop` and applies nothing from it. The check for a link and
the open of the file are two calls, so a file replaced by a link between them is read as the
link's target. A source path that passes through a link is refused. Why, and what it costs, is
[D-35](decisions.md#d-35-links-are-not-followed).

**The glob syntax is gitignore's; the resolution is not git's in one place.** A negation
reaches into an excluded directory: `data/` with `!data/sessions/` indexes
`data/sessions/a.json`, where git would not, because git does not re-include a file whose
ancestor is excluded. Deliberate, and the case it came from is real: a repository that
excludes `data/` and keeps `data/sessions/` while the bulk of the tree is a sibling. It is
also what makes `!.vscode/launch.json` work against the always-exclude list.

**Bracket classes.** Measured against `git check-ignore` on git 2.31.1 (Windows) and 2.54.0 (Linux), which agreed on
every class here. A `]` straight after `[`, `[!` or `[^` is a member (`[]a]` matches `]` or `a`), `[` is a member
(`[a-z-[b]]` is `a-z`, `-`, `[` and `b`, then a literal `]`), a `-` after a finished range or at the end is a member
(`[a-c-e]` is `a-c`, `-` and `e`), a backslash takes the next character literally (`[\]]` is `]`, `[\d]` is `d`), and no class
matches `/`, whether it is positive or negated.

**Where the matching differs from git.** Git's own rules are the reference, and these are the places this walk reads a
pattern differently, each with the line that shows it:

- A reversed range such as `[z-a]` or `a[b-/]c` is unusable. Git matches only the start character.
- An empty class such as `[]` or `[^]x` is unusable. Git matches nothing. `[!]` and `[!]x`, where nothing closes the class
  after the `]`, are the one-member class of `!` and match `!`; git matches nothing.
- A POSIX class such as `[[:alpha:]]`, `[[:digit:]]` or `[a[:digit:]]` is unusable, and so is any other name between `[:`
  and `:]` (`[[:foo:]]`, `[[:a1:]]`, `[[::]]`). Git matches the characters a known name stands for and nothing for an
  unknown one, and reading the shape as the members `[:alph` and a literal `]` would match nothing git ignores.
  `[[:]` and `[[:ab:cd]`, where the first `]` after the `[:` does not follow a colon, are ordinary members, as in git.
- `[abc` with no closing bracket makes the `[` an ordinary character. Git matches nothing, not even a file named `[abc`.
- A backslash outside a class is an ordinary character, and `a\b` matches the name `a\b`. In git it escapes, and
  `a\b` matches `ab`.
- A line has all its leading and trailing whitespace removed with `string.Trim`, which removes tabs and every Unicode
  space. Git removes trailing spaces, honours one that follows a backslash, and keeps leading whitespace, so `foo` followed
  by a tab matches `foo` here and a file of that name in git.
- A `**` that is not a whole path segment crosses `/`: `a**b`, `a/**b` and `x**/y` match `a/x/b`, `a/x/b` and `xa/b/y`.
  In git 2.54 it acts as `*`, and none of these match. Three or more stars that are a whole segment (`***/foo`,
  `a/****`) are one `**`, as in git.
- Case is always ignored, by comparing characters' invariant lower cases (the Kelvin sign is `k`, capital sharp s is
  sharp s, the long s is not `s`, final sigma is not sigma). The runtime's table decides: with ICU on .NET 11.0.1 (not the
  invariant globalization the projects and the image set) U+A7CE, U+A7D2 and U+A7D4 also fold with U+A7CF, U+A7D3 and U+A7D5. Git ignores case only with `core.ignorecase`, and never
  folds the non-ASCII letters.
- Patterns and paths are UTF-16 text and a character is one unit. Git compares bytes, so `?` and a class match a
  multibyte character as a whole here (`?` matches a Japanese character, `[é]` matches `é`) and a part of it in git. `?`
  matches one unit and not a whole emoji.
- A negation reaches into an excluded directory, as described above: `build/` then `!build/keep.txt` indexes
  `keep.txt`, where git ignores it.
- A line feed in a file name is an ordinary character, as it is in git. Lines are split at line feeds. A carriage return
  before the line feed is removed with the other whitespace; one inside a line stays in it, as in git, and in a
  `.dexiconignore` fails the walk.
- An ignore file is found by its name without regard to case on every platform (`.GitIgnore` is read). Where one directory
  holds more than one such name, the exact name is read, else the first in ordinal order, and a `.gitignore` warning or a
  `.dexiconignore` failure says the others were not.

**How a pattern is matched.** A pattern is read into tokens (a character, `?`, a class, `*`, `**`, `**/`) and a match
moves the set of positions of the path that the tokens so far can have reached through them. The set is a bit set with
one 64-bit word for each 64 characters of the path, and the bit sets of the path's characters (which positions hold an
`a`, a `/`, anything but a `/`) are built once for a file and shared by every rule tested against it. A character, `?`,
`*`, `**` or `**/` takes at most one operation for each word (a `*` is one addition with carry), and a class takes one
test for each position reached: a table lookup for an ASCII character, and for any other a lookup of the character's case
variants (at most three) and a binary search of the class's members for each. The longest run of literal characters of the pattern is searched for first, reading each
character of the path once (Knuth-Morris-Pratt, folded for case), and a path without it is not matched any further.
A match therefore takes at most

    (tokens + 1) x words + classes x (length + 1) + length    steps, with words = length / 64 + 1

whatever the pattern (`*a*a*a*a*a*a*a*a*a*a*a*a*b`, ten `**/` in a row, a directory rule against a path thousands of
directories deep), and there is no match timeout. `IgnoreRuleCostTests` asserts the bound for the shapes below and prints
the table below (`ThePrintedTableIsTheOneInTheDocumentation`); `GlobMatcher` holds the derivation. A rule holds its tokens, 16 bytes each, and a class holds its
members sorted and merged into ranges, and a table of the ASCII characters it matches.

The meaning of a pattern is checked against a translation to a regular expression that the tests keep (`GlobOracle`; its
classes are read by a separate port of git's loop). `GlobDifferentialTests` compares the two over 1.3 million random
(pattern, path) pairs a run, drawn from an alphabet of wildcards, class forms, escapes, case-folding oddities and an emoji,
and again over about 66,000 pairs each with paths of 520 and 700 characters, which need a larger buffer.

**Limits on what a walk reads.** Every file the walk meets is tested against every rule in force, so the limits bound
the work for one file. The unit is the weight of a rule: one for each token (the any-depth prefix is a token, so `*.md`
weighs 5 and `docs/readme.md` weighs 14), and for a class 16 and one more for each member it holds (a single character or
a range; a range that includes `/` counts as two, since no class matches `/`). A message calls it "pattern parts".

- A line of an ignore file or an entry of a glob list over 500 characters is not read: in a `.dexiconignore` or a list it
  fails the walk, and in a `.gitignore` or `.git/info/exclude` the line is skipped with a warning. A line is counted after
  its whitespace is trimmed; the API counts a list entry as sent.
- The ignore files of a walk (`.git/info/exclude` and every `.gitignore` and `.dexiconignore` that is read) share a
  budget of 5,000 rules and 60,000 weight. The largest of 93 git repositories on the machine that measured them held 1,373
  rules and weight 19,543 (every ignore file below each root, counted without pruning), so the limits leave 3.6 and 3.1
  times that.
- Each stored glob list (a source's include list, its exclude list, a corpus's default for each) has a budget of 20,000
  weight and 1,000 rules of its own, so a long ignore file does not use up what the operator's list may hold. A list is
  capped at 200 entries when it is stored (`SourceFilters.MaxGlobsPerList`), so the 1,000 rules are reached only by a list
  stored before that cap, and the 20,000 weight by about 41 entries of 500 characters.
- An ignore file over 1 MiB fails the walk, and so do 16 MiB of ignore files read, counting a file that is then refused.
- A `.gitignore` or `.git/info/exclude` stops being read after 1,000 skipped lines. After that line nothing later in the
  file applies, and the last warning says so.
- The walk holds the first 20 warnings it raises and counts the rest, and the index pass logs those 20 and the count once.
  The warning that a file stopped being read is held whatever else was dropped, for the first 20 such files, and the
  rest are counted with the others.

Testing one file at the limits costs most for rules that nearly match a long literal or that put a class after a star.
Measured in a release build on the development machine (the better of two runs, each the best of seven calls; the
`ThePrintedTableIsTheOneInTheDocumentation` test prints the table with `dotnet test tests/Dexicon.Tests -c Release --filter
"Category=Benchmark" --logger "console;verbosity=detailed"`, and `TheWorkOfOneFileAgainstTheRulesAtTheLimitsStaysWithinTheCostModel`
the steps for each shape):

| Rules at the limit | Rules | 255-character path | Longest path | 36-character path |
| --- | ---: | ---: | ---: | ---: |
| `aac` (a literal that almost matches `aaaa...`) | 5,000 | 5.3 ms | 69 ms | 0.07 ms |
| `a` x30 then `c` | 1,875 | 1.6 ms | 29 ms | 0.03 ms |
| `*[a-c]` x10 | 331 | 3.9 ms | 26 ms | 0.04 ms |
| `*[a-c]` x62 | 53 | 1.4 ms | 25 ms | 0.01 ms |
| `**/a` x100 | 300 | 0.7 ms | 5.4 ms | 0.00 ms |
| `*a` x248 then `*b` | 120 | 1.0 ms | 6.3 ms | 0.00 ms |
| `*` | 5,000 | 0.2 ms | 1.2 ms | 0.24 ms |
| `?` x20 | 2,857 | 1.0 ms | 0.9 ms | 0.51 ms |
| `*.log` | 5,000 | 0.1 ms | 0.3 ms | 0.08 ms |
| `*[` and 495 members that do not merge `]`, against Greek letters | 116 | 3.3 ms | 4.7 ms | 0.01 ms |

The 255-character figures are for a path of one long name and for one of 127 directories, the larger of the two. The longest
path is 4,093 characters of `a` (4,093 is the longest path Linux accepts, in bytes), and for the last row 2,046 Greek
letters, which are two bytes each. A path of 36 characters takes under 0.6 ms against any of these. A million files of 255
characters, every one the worst case, would take about 90 minutes of matching, and a million against 5,000 rules like
`*.log` about two minutes. Building the rules at the limits allocates at most 4 MiB
(`TheMemoryTheRulesAtTheLimitsAreBuiltFromIsAFewMegabytes`).

Passing a budget, a size or the 16 MiB fails the source's walk for every kind of file, because the rules past the limit
are the ones written last and a walk that dropped them would index what they excluded. The message names the file, the
line and the limit, and the three files that used most of the budget so far, since the file that passed the limit is
seldom the one that filled it: `... line 5001 ('g5000') is past the limit of 5,000 rules or 60,000 pattern parts for one
source; the files using most so far are .gitignore (5,000 rules, 28,890 parts); reduce them, or turn off use_gitignore for
the source`. A single file over 1 MiB reads `... cannot be used as patterns because it is larger than 1 MiB; reduce the
file` (for a `.gitignore`, `reduce the file, or turn off use_gitignore for the source`). Turning `use_gitignore` off
stops the `.gitignore` files and `.git/info/exclude` from being read, and a `.dexiconignore` is read whatever it says, so
the budget message offers it only when a `.gitignore` or `.git/info/exclude` has used part of the budget.

A glob list sent through the API or the configure tools is refused when it holds more than 200
elements, an element of more than 500 characters, a null element, a pattern that does not
compile, such as the bracket class `[z-a]` or `[[:alpha:]]`, or an element at which the list goes past its
budget (1,000 rules or 20,000 weight, counted as the walk counts them; the 200-element cap is judged first, so
the 1,000 rules are reached only by a list stored before that cap, and the weight by about 41 long entries). The API answers `400`, naming the list and the
position (`includeGlobs[1]`; for a list over the count cap, the list alone) and not repeating the
pattern; the configure tools return an error with the same text. Nothing is saved. That holds for
a source's lists and for a corpus's defaults. The caps (`SourceFilters.MaxGlobsPerList` and
`MaxGlobLength`) apply to every include and exclude list whichever reader it has. The count is
judged first, so a list over it is refused without an element examined; past it each element's
length is judged before the element is compiled or parsed, and the first problem ends the check,
so the work is bounded by 200 elements of 500 characters. The request body has been read by then.
A list stored before the caps is read as stored by the walk, which fails the source's pass on an entry over 500
characters, a POSIX class or a list past its budget (below); the API refuses the same list when a request sends it back.

A history source's include list is read by git as pathspecs, so the walk's parser does not judge
it. An element is refused when it is empty, holds a null character, or is a pathspec git rejects:

- pathspec magic git rejects whatever the path. The long form is `:(`, comma-separated words and
  `)`. Git accepts the words `top`, `literal`, `icase`, `glob`, `exclude`, `attr`, `attr:` followed
  by a specification and `prefix:` followed by a number, matched exactly (`:(GLOB)x` and
  `:( glob)x` are rejected), and empty words. It is refused when there is no closing `)`, a word
  is anything else, `glob` and `literal` are both named, there is more than one `attr:`, the
  `attr:` is empty or has a name or value git cannot use, or a `prefix:` is not a number or the
  last one is larger than the path. The short form is `:` followed by characters from git's magic
  set (`!"#%&',-/;<=>@_`, the backtick, `~` and `^`) and an optional `:` that ends it. Git
  implements `!`, `^` and `/` and fails on the others, so `:-x` is refused; any other character
  starts the path, so `:docs`, `:.x` and `:*x` are paths.
- an `attr:` git cannot use. Its items are separated by spaces, and an empty specification is
  refused but spaces alone are not. An item is a name, `-name`, `!name` or `name=value`. A name is
  not empty, does not start with `-` and holds only ASCII letters, digits, `-`, `.` and `_`, so
  `-`, `--a`, `!!a`, `a/b`, `a:b`, `-a=b` and a tab in the name fail. A value holds only ASCII
  letters, digits, `-`, `_` and a comma written `\,`, where a backslash escapes the next character
  and a lone one at the end of an item fails, so `a=b.c`, `a=b=c`, `a=\)` and a non-ASCII
  character fail.
- a `prefix:` git cannot use. The number is read as C's `strtol` (spaces, a sign, digits; empty is
  zero) and stored in 32 bits, and it may not be larger than the path in bytes: git aborts on
  `:(prefix:2)x`. It is not checked for being a path git can reach, see below.
- a path that climbs out of the repository with `..`. Segments are split on `/` only and judged
  lexically, as git resolves them: empty and `.` segments are skipped, so a doubled slash is one
  separator, and each `..` removes one level. `a/../b`, `docs/..` and `a//..` are accepted;
  `..`, `../x`, `a/../..` and `a//../..` are refused. A backslash is an ordinary character in a
  name on Linux.
- a rooted path: one starting with `//`, or one whose path starts with `/` after pathspec magic,
  such as `:(glob)/docs`. Git accepts a rooted path that names a place inside the repository
  (`//tmp/repo/docs` when the repository is `/tmp/repo`), and the check cannot know where the
  repository is when a list is saved, so every rooted path is refused.
- an element starting with `/:`. Removing its slash would turn the name into pathspec magic
  (`/:(exclude)docs` would exclude `docs`), so it is refused and is passed to git as written if
  one was stored earlier.

The path is the part after the magic. Git does not look at where the path goes for `top` magic
(`:(top)`, or a `/` in the short form such as `:/` and `:!/`), which reads it from the repository
root, or for `prefix:N` with N of zero or more. The rule about a path that climbs out and the
rule about a rooted path do not apply to those: `:(top)../x`, `:/..` and `:(prefix:0)../x` select
nothing and are accepted. The `/:` rule applies to them as to every element. A corpus's default
include list, which sources of both kinds inherit, is held to the walk's rule and to all of these.
The refusal says why in the same words for both, because a caller adding a default may have no
history source yet.

One leading `/` is accepted in both: a file source reads it as a pattern anchored at the root,
and the history reader removes the slash before passing the pathspec, because git rejects
`/build` as a path outside the repository. The path is the same, matched by git's rules (see the
history section for how they differ from the walk's). An element of only `/` compiles to no rule
in the walk, so the history reader drops it as well, and a list of only such elements selects
every path. A file source's include list may hold a path that climbs out with `..`: its patterns
are matched against paths below the root, so such an element matches nothing.

These rules are those of git on Linux, measured on git 2.54.0, the version in the image. The
check agreed with that git on 20,000 generated elements. Git for Windows 2.31.1 differs in three
ways: it also treats a backslash as a separator, so it refuses `..\x`, which is accepted here; it
refuses a colon in a path as outside the repository (`a:b`, `x:`), which is accepted here; and its
`long` is 32 bits, so a `prefix:` number past 2,147,483,647 reads differently. A list of 200
elements of 500 characters is accepted, and on Windows its command line is longer than the system
allows: starting git fails with "The filename or extension is too long", which the history reader
reports as "git could not be started. A git-history source needs the git binary on PATH."

Saving also sends lists back. The web UI's Save defaults form sends both default lists, its
source edit forms send the lists they show (a field that follows the corpus default is not
sent), and `configure_corpus` sends a corpus's defaults whole. A stored list that fails any rule
above therefore blocks that save, whichever field was edited, until the list is edited. That
includes lists over the caps, and a corpus default stored earlier with an empty element, `//x`,
`/:x`, a path that climbs out, a rooted path or malformed magic: a file source read these without
error, and a history source that inherits one could not run. The upgrade does not change a stored
row.

What else git rejects is not checked, and fails each pass of the history source with git's message as
the reason.

The lines of a `.gitignore`, `.git/info/exclude` or `.dexiconignore` in the tree are not checked when a list is stored; the
walk reads them. Their lines are numbered from 1, as an editor numbers them, and list entries from 0, as the API does. A
file is read as UTF-8 text unless it begins with a byte order mark for UTF-16 or UTF-32, as `File.ReadAllLines` reads it. On
Linux and macOS the file is opened with `O_NONBLOCK` and refused if the handle cannot seek, so a named pipe is not waited
on; a link or a file that cannot be opened is not read. What the walk cannot use is handled by whose file it is:

- `.gitignore` and `.git/info/exclude` belong to git, and the walk does not hold them to a stricter reading than it
  needs. A line it cannot read is skipped, and the rest of the file applies to that directory and everything beneath
  it. The index pass logs a warning such as
  `Source docs: sub/.gitignore line 3 ('[z-a]') cannot be compiled (reversed character range); the line was skipped`.
  A line holding bytes that are not valid in the file's encoding (or a U+FFFD, which the decoder writes for them and
  which is not told apart) is skipped and the lines are counted in one warning. A
  file that cannot be opened, is not a regular file, or holds a NUL is skipped whole with a warning, and a link is not
  read, as git does not read it. The job still succeeds. Files above the source's root are never read, so no ancestor's
  bad line can reach the walk, and directories another source owns are not read either, so a bad line there is reported
  by the source that owns it. These skips are the cases where a rule a `.gitignore` held is not in force; D-36 lists
  them for the secrets it guards. A size or budget breach is not among them: it fails the walk.
- `.dexiconignore` is written to keep content out of the index, so skipping any of it would index what it meant to
  exclude. A line it cannot read, a line over 500 characters, a carriage return inside a line (old Mac line endings),
  a link, a pipe, a file that cannot be opened, a NUL, bytes that are not valid in the file's encoding (UTF-8, or the
  UTF-16 or UTF-32 its byte order mark names), and two files whose names differ only in case each fail the walk of that
  source. The pass treats the source like one that could not be reached: nothing already indexed is removed, the corpus's
  other sources are still indexed, the job finishes `degraded`, the corpus reads `unavailable`, and the job's error (shown
  by `index_status` as `error:`) reads, for example,
  `Source 'docs' was not indexed because sub/.dexiconignore line 3 ('[z-a]') cannot be compiled (reversed character range).`
  or `... because .dexiconignore is a link, and links are not followed.` A source at the workspace root, whose path is empty,
  reads `Source '(workspace root)' ...`, as it does in `Workspace path '(workspace root)' is not available under ...` and
  `Source '(workspace root)' is not a git repository ...`. A sweep leaves that source's inventory as it is.
  Fixing or removing the cause clears it on the next pass. A hard link to a file elsewhere is read as the file it is,
  and its text can appear in the message.
- An entry of a stored include or exclude list that cannot be used fails the walk the same way and is named by its
  list and zero-based position, as `excludeGlobs[1]`, or `corpus default excludeGlobs[1]` when the source takes its
  list from the corpus. Lists stored before the limits and the check of classes existed are read as they are stored,
  so a list with an entry over 500 characters, a POSIX class, or more than its budget makes the source unavailable on
  the first pass after an upgrade, until the list is edited. The API refuses the same lists on store.

A message names the file by its path from the source's root, shows the first 100 characters of a line (after its
whitespace, a leading `!` and a trailing `/` are removed), and has every
control, separator, bidirectional, format (including the Unicode tag characters) and unpaired-surrogate character
replaced with `?`, because the text comes from the indexed tree and reaches logs and `index_status`.

Worktrees are the case that prompted `2`. Reported against a checkout with four of them:
22,004 files walked to 5,463 tracked ones, and search returning the same document at two
older commits. That is worse than noise: a hit from a stale copy carries a real path and
a real line and says something that stopped being true. This repository has the same
shape: 239 tracked files, six worktrees under `.claude/worktrees/`, excluded by
`.git/info/exclude` and by nothing in `.gitignore`.

### One file, one source

A source covers its whole tree, so a corpus can hold two sources where one sits above the
other: `books/manuals` above `books/manuals/AI`, or the workspace root above `docs`. Every file
under the deeper one is then reachable from both.

File identity is (source, relative path), so without care each copy is a separate row, a
separate chunking and a separate set of vectors. The corpus silently doubles, every search
returns the same passage twice, and the second copy is paid for in embedding time.

The inventory is therefore made distinct **across sources** before anything is indexed. A
file belongs to the **most specific** source that covers it, the one whose root is deepest:
that source was created for that content, and its filters and size cap are the more
deliberate statement about it. A source higher up keeps everything the deeper ones do not
claim, which is what makes "index the loose files in this folder" work without anybody
maintaining a list of exclusions that goes stale the moment a source is added.

Two sources on the *same* root are a mistake the UI warns about and the API allows; one of
them yields, chosen by id so the answer does not depend on the order rows came back.

Overlap is decidable from the root paths alone, since each source covers exactly its own
subtree, so this costs no extra walk and holds no inventory in memory.

### Where steps 2, 4 and 5 get their values

`use_gitignore`, the two glob lists and `max_file_bytes` resolve through three layers,
narrowest first:

```
  the source's own value        set on one folder
  the corpus default            inherited by every source that sets none
  the configured value          DEXICON__INDEXING__MAXFILEBYTES for the cap
                                (.gitignore on and both glob lists empty are constants)
```

Each field resolves on its own, so a source that only wants a larger cap still follows the
corpus on globs. Inheritance is **live**: changing a corpus default moves every source that
has not overridden that field, which is the point, because ten folders under one parent
used to carry ten copies of the same two globs.

A source sets only what it is given. One added with no filters, or named when its corpus
is created, sets none and follows the corpus for all four. The corpus summary returns the
bottom layer as `configured`, with the separate cap for PDF, DOCX, PPTX, EPUB, HTML and Claude Code transcript
files, so a form can show what following a default gives before anything is saved.

**Null and empty are different.** An unset field
inherits; an empty glob list is a decision, meaning "none, whatever the corpus says". A
source under a corpus that excludes `**/*.pdf` needs the second to say it wants those PDFs
after all. Over the API, an omitted field leaves a value alone and `clear` returns it to
the default:

```jsonc
// Stop excluding PDFs here, and go back to the corpus's size cap.
PATCH /api/corpora/books/sources/{id}
{ "excludeGlobs": [], "clear": ["maxFileBytes"] }
```

Clearing is named rather than inferred from a null, because JSON gives no way to tell an
absent property from an explicit null; inferring it would make every partial update reset
whatever it did not mention. `clear` takes field names: `useGitignore`, `maxFileBytes`,
`includeGlobs` and `excludeGlobs`, in any case. A name that is not one of them, and a null entry
(`"clear": [null]`), are refused with `400` `Unknown filter` and nothing is changed. The message
shows an unknown name on one line cut to 40 characters, and shows no text for a null entry.

Changing a filter queues a refresh, and only when something actually moved. Narrowing one
removes the files it now excludes through the ordinary reconcile: the walk stops seeing
them, which is the path a file deleted from disk already takes. Nothing on disk is touched.

Plain text and code on a workspace source are read as bytes and decoded as BOM, then
UTF-8, then Latin-1. Document formats (PDF, DOCX, …) found inside a workspace tree **are**
extracted with their loaders: a repository with reference PDFs in `docs/` gets them
indexed. A document is bounded by `DEXICON__INDEXING__DOCUMENTMAXBYTES` (512 MB), and
extraction of one file is abandoned after `DEXICON__INDEXING__EXTRACTIONTIMEOUTSECONDS`
(300 s). The clock is read between reads of the file, so it bounds a file that keeps
reading and not a single read that never returns ([09](09-deployment.md)).

A PDF is checked for its trailer before it is parsed: its last 4,096 bytes must hold both
`startxref` and `%%EOF`. A PDF without them, usually a download cut short, has no usable
cross-reference table, and PdfPig rebuilds one by scanning the file backwards a byte at a
time, which can take hours on a large file. Such a file is refused unparsed with a message that
says it is incomplete or damaged. A file that passes the check and is still slow to read, such as
one whose cross-reference table is broken or whose HTML is nested very deeply, is stopped by the
extraction timeout.

### `upload`: files pushed through the UI or API

Bytes are content-addressed into `/data/blobs/<sha256[0:2]>/<sha256>` and recorded in
`blobs` once their text is extracted. Two uploads of the same file store one blob. An upload whose
extraction times out or fails for a reason on the server leaves its bytes in `/data/blobs` with no
`blobs` row, which the sweep at the next start deletes (see the paragraph on extraction below).

A file with no document extractor (anything but PDF, DOCX, PPTX, EPUB and HTML, so an uploaded `.jsonl` too, see
[transcripts](#claude-code-session-transcripts)) is read as text: UTF-16 with a byte order mark, otherwise UTF-8, otherwise
Latin-1. One with a NUL byte in its first 8 KB and no UTF-16 byte order mark is binary by the walk's test
([step 7](#workspace-recursive-folder-index) above): it is stored with no text and that reason, and its file in each
corpus is `empty` (shown as **no text** in the web UI) with no chunks. The test applies when an upload is first extracted, not when stored text is read again.
Identical bytes uploaded to one corpus under two names are one document, named by the later upload, unless the later name
is already another document's in that corpus: then that file is refused and nothing is renamed.

**Extraction is cached against the blob hash, and chunking is not.** That split is the
whole design, and it is what makes the same document cheap to hold several ways:

```
  bytes         content-addressed          uploaded twice -> one blob
  extraction    cached per blob hash       deterministic, expensive, redone only when the extractor changes
  chunking      a property of the CORPUS   cheap, and the thing people vary
```

Two uploads of the same new bytes at the same moment each extract. The one saved second keeps the
other's blob and text and drops its own.

So:

- Uploading the same PDF twice stores one copy and reuses the extraction. Measured on a
  1.5 MB, ~400-page PDF: **1.823 s** the first time, **0.119 s** the second.
- **Attaching one document to two corpora with different chunk settings produces two
  independent chunk sets**, without re-uploading or re-opening the file. A 12,238-character
  document at `768/100` gives 5 chunks; the same document at `256/40` gives 19.
- Changing a corpus's chunk settings re-chunks and re-embeds from cached text. Only
  embedding is repeated, and embedding is the slow part.

A corpus gets at most one upload source, created on first attachment. Detaching removes that
corpus's chunks and its file row. When no other corpus holds the document the detach also deletes
the document: its blob row, its extracted text and its bytes under the blob root. Uploading the
same bytes again stores and extracts them again. A document another corpus holds is left as it is.
Removing the upload source itself (`DELETE /api/corpora/{name}/sources/{id}`, or the Remove
button beside it in the corpus's source list) deletes the vectors of every document attached to
the corpus, in every chunk set, and the source takes its file rows with it. Each of those
documents is then released by the same rule as a detach, and the next upload creates the source
again. Removing a corpus releases its documents the same way. Replacing a document by uploading
different bytes under its name releases the bytes it replaced, and needs `destroy` ([D-40](decisions.md#d-40-detaching-a-document-has-a-scope-of-its-own)).

A delete of vectors from a collection that does not exist deletes nothing and is not a failure. It
happens when a Qdrant volume was lost or replaced, or a catalogue was restored beside an empty
Qdrant ([09](09-deployment.md)). Removing a corpus, a source, a chunk set or a document then goes on to
the catalogue, and the log says that the collection was not there (at Information for a corpus or a
chunk set, at Debug for the files of a source). Any other failure of the vector store still stops
the removal.

A document is released by deleting its blob row only where no file row references it, in one
statement, so a document that another corpus attached in the meantime is kept. The bytes are
deleted after the row; a failure to delete them is logged and leaves a file under the blob root
that no row names. An upload stores the blob row before it attaches the file, so an upload whose
attachment then fails (a name another document holds) leaves a blob row that no file references.
At startup the server releases every blob row that no file row references. That removes the
documents an earlier version left stored after a detach, any whose detach stopped before its
release, and the blobs of uploads that failed to attach.

It then sweeps the blob root for files that no document names: the temporary file of an upload that
a crash cut short (`.incoming-` and 32 lowercase hex digits, directly under the root), and bytes
whose blob row is gone (a file named by 64 lowercase hex digits in the folder named by its first
two, with no blob row of that hash). Nothing else under the root is touched, a link is neither
followed nor deleted, and the log says how many files and bytes went and how many could not be
deleted. A folder that cannot be listed is logged and skipped, and the others are still swept.

The sweep takes every file with no row for a leak, so it assumes that one process owns the data
folder ([D-01](decisions.md#d-01-single-container)) and that the catalogue and the blob root are restored together. A
catalogue restored alone, older than the files beside it, makes the newer files look stray. The
one check against that is a catalogue with no blob row at all: the hash-named files are then left
in place and a warning is logged, since an empty catalogue next to a populated blob root points to
a restored or replaced catalogue. A catalogue emptied by detaching every document keeps any leaked
bytes the same way, until a document is stored.

One lock in the process orders the writes to a corpus's attachment rows. An attachment holds it
from its entry to its save, and a detach for the lookup, the delete of the row and the release of
the document. Removing a source, a chunk set or a corpus holds it for the delete of the row, after
its vector calls, and reads its target again under it. The removal of a source or a corpus also
reads its documents and releases them under it. Promoting a chunk set holds it while it reads the sets and writes
the default flag. None of them holds it across a vector-store call. An indexing pass does not take
it. Adding a source or a chunk set does not take it either: their rows name a corpus, and the
removal of that corpus at the same moment fails their save with a foreign-key error. Dexicon is
one process owning its catalogue file (D-01); a second process writing the file is not covered.

The second of two simultaneous removals of one source, chunk set or corpus answers 404 ("removed
while this request waited"). A later `DELETE` of a source or a chunk set answers 404, and a later
`DELETE` of a corpus answers 400 from the scope resolver. A chunk set that became the default or
the only set while its vectors were being deleted is kept: the removal answers the 409 it would
have answered at the start, and a refresh of the set is queued, because its vectors are gone. A
proposal to remove it stays waiting, and the refresh is queued after the proposal is put back. An
attachment that waited for the lock behind the removal of its corpus is answered as an unknown
corpus (400).

A detach deletes the document's vectors, then its row, then the vectors again for the file the
row held, because an attachment can have renamed or replaced the file, and a pass can have
written vectors for it, since the first delete. The second delete does not use the caller's
token, so it runs when the caller has gone. It has a limit of 30 s of its own, and a failure is
logged and does not undo the detach. A source removal deletes the vectors of the files it read
before the row is deleted; points that a running pass writes for the source after that stay in
the vector store, and no pass runs for a source that no longer exists.

A document detached while a pass is indexing the corpus is left out of the pass's saves, so the
pass does not fail on its row. The saves that insert chunk states, claim a document, flush after
a document and end the source also delete the vectors the pass wrote for the document and count
it as skipped. The count reconcile at the start and the save that records how the job ended only
leave the document out, and a later pass of the same chunk set deletes any points it has,
provided the vector store answers its per-file count. If the vector delete fails the pass still
succeeds and the later pass removes the points. The flush while one file embeds holds no changes
for another document and is saved without this handling.

What a pass records when rows it holds are deleted depends on which rows:

| Deleted under the pass | Job outcome |
|---|---|
| A document of an upload source | Succeeded; the document is skipped. |
| An upload source | Succeeded; its documents go with it and are skipped. |
| A folder source | Failed, with the error below. |
| A chunk set, or a chunk state on its own | Failed, with the error below; the document and its vectors are left as they are. |
| The corpus | Nothing is recorded, because its jobs went with it, and nothing is thrown; the log carries the "rows changed or went missing" warnings. |
| The job's own row, deleted on its own | Nothing is recorded, the failure goes to the worker, and the save is not retried. |

The error is "A chunk set, source or document was removed while the pass ran."; the exception, with
the details of the save, is in the log. The save that records the outcome stops tracking the rows
the pass held for what is gone, so the job is recorded.

Limits: 200 MB per file (`DEXICON__UPLOAD__MAXFILEBYTES`), applied while the file is read
off the wire. The endpoint reads the multipart body with a `MultipartReader` and hands each
file straight to the blob store, which copies it under a cap and stops one byte over, so
nothing is spooled to `/tmp` (a tmpfs in the compose file) first. A file over the cap is
listed in the response's `failed` array and the files beside it are stored; its remaining
bytes are still read off the connection and discarded. So is a file whose bytes are already
attached to the corpus under another name, sent under the name of a third document there; the
attach endpoint answers `409` "Name already used" for the same case. Bytes that are not attached
to the corpus yet, sent under a name it holds, replace that document, for an administrator or a key
with `destroy`. A key without it is refused and the document stays: the attach endpoint answers `403`,
and an upload that stores other files lists it under `failed`. An upload that stores nothing answers `403` when this refusal is all that went wrong.
Every such replacement is refused, including one whose old bytes another corpus holds. The same bytes
sent again under the same name replace nothing and need only `ingest`.

The attach endpoint takes a stored document by its hash. It attaches the document only when a
corpus the caller reaches holds it, for an administrator and a key alike, and answers `404`
otherwise, as for a hash no document has. The last detach of a document deletes it, so a hash that
no corpus holds is, from the caller's side, a hash no document has ([07](07-auth.md)). An
attachment that finds the document deleted after that check, because its last holder detached it
meanwhile, is answered `404` the same way, and an upload lists the file under `failed` with "The
document was deleted while it waited to be attached ... Upload it again."

The request as a whole is bounded at ten files at the cap plus 1 MiB of multipart framing,
which is 2,098,200,576 bytes at the default and follows `DEXICON__UPLOAD__MAXFILEBYTES`.
The web UI sends an upload of more than ten files as several requests of at most ten, one after
another, so the bound allows a full request. A larger body is refused with `413` and a message
that names the bound, before any of it is read when the client declares its `Content-Length`,
and otherwise when the body reaches the bound. Files stored before the bound was reached stay
stored, and the answer is then `202` with the overrun listed under `failed`. A failure of the
request as a whole has a `null` `file`; a failure of one file carries its name, whatever that
name is.

A request is read for ten file parts and one hundred multipart sections, form fields and files
together. The application reads nothing past the eleventh file part or the hundred and first
section: `failed` lists a failure of the request (`file` is `null`) that says more than ten files
(or one hundred parts) were sent and to send the rest in another request, and the files beyond the
limit are in neither `stored` nor `failed`. The files before it stay stored and are indexed. When
none of them was stored the answer is `400`: "No files could be stored" when a file part was
reached, with the failures as its detail (`503` instead when one of the failures is an extraction
that timed out or failed on the server, because the caller did nothing wrong and sending the file
again can succeed; the web UI ends a multi-request upload at a 5xx, a 401, a 403, a network failure or an answer that is not an upload result, continues
after any other 4xx, and lists the files not yet sent as `Not sent: an earlier request failed.`), and "No files in the request" when only form fields were read, with the
request-level text as its detail when the section limit was hit and no detail otherwise.

A probe against Kestrel with the body-size limit unset, as the endpoint sets it, found that the
server reads and discards the unread rest of the body after the handler returns (2,500 MB
accepted, above the request bound), and so did a `413` answered from the declared
`Content-Length` before any body byte was read (2,500 MB accepted). The early answer therefore
saves the temp file, hash, save, extraction and lock work for the files left out and not the
bandwidth of receiving them. The web UI sends one `files` part per file. A part whose
`Content-Disposition` has an empty `filename` is a form field: it counts as a section, is not
stored, and is not a failure.

A file name is stored as the document's path, which a listing, a search hit and a log line show.
An upload or an attach is refused for a name that holds a control character (a line break
among them, including U+2028 and U+2029) or a bidirectional override or isolate (U+202A to
U+202E, U+2066 to U+2069), or that is longer than 260 UTF-16 characters. Other format characters,
such as U+200C and U+200D, are allowed. The upload lists that file under `failed` with the
reason, which does not repeat the name, and stores the files beside it; the attach endpoint
answers `400` "Invalid file name". The same check applies to the name the document was uploaded
under when an attach leaves `fileName` out. A document stored before this rule under a name that
breaks it cannot be attached without a `fileName` (`400`), and the web UI's Attach button sends the
stored name, so such a document is attached through the API with a `fileName`, or detached and
uploaded again.

Extraction of an uploaded file is abandoned after `DEXICON__INDEXING__EXTRACTIONTIMEOUTSECONDS`
(300 s), under the clock described above for workspace files. A timeout, or an extraction failure
that is an I/O error, a refused permission, a shortage of memory, a `TimeoutException`, or an
extraction failure that wraps one of those, says how the host was and not what the document holds,
so no document record is created. So is a cancellation that the caller did not ask for, which is how
a library reports a timeout of its own. The file is listed under `failed` (the timeout names the
setting), the files beside it in the request are stored, the bytes stay in the blob store until the
next start deletes them, and sending the file again extracts it again. When another upload of the same bytes saved its blob
meanwhile, the file is reported as stored. An extraction failure that is a verdict on the bytes, an
encrypted or corrupt file, is stored with its message as the document's empty reason.

Because no row records a timeout, a file that times out every time does so for the full budget on
every upload of it, and the response carries no `Retry-After`. A request that stored nothing, where at least
one file failed for such a reason, answers `503`. In the web UI an upload of more than ten files is sent as several
requests, and a request that answers `503` ends the upload: the files not yet sent are listed as
`Not sent`. That is intended. A server that cannot extract is not helped by more uploads, and
uploading the rest again is the retry.

A `blob_texts` row that an earlier version wrote for an I/O error, a refused permission, a shortage
of memory, a `TimeoutException`, or an extraction failure that wraps one of those keeps that message
as its empty reason: it is at the current extractor version, so no pass extracts it again, and
uploading the same bytes returns it as already stored. Such rows are not repaired. On the
0.6.7-era backup of the maintainer's catalogue taken on 2026-10-09 there were no uploads at all
(`blobs` and `blob_texts` empty; the 1,997 `file_texts` rows are workspace files, a different
table). Other installs, and the maintainer's catalogue since, have not been measured.

A workspace file that times out is recorded as failed with the timeout text and retried on a later
refresh. One whose extractor caught the timeout and returned the text read so far is handled the
same way, and that text is not cached. A stored document that is extracted again after an extractor
change keeps its previous text, is tried again on a later pass, and is tried once per job and not
once per chunk set, when the extraction fails for any of the reasons above or when the exception
points at a fault in the extractor (such as a null reference, an invalid operation or an argument). A new
upload with the same fault records the verdict. A set that chunked the older text is stamped with a
fingerprint that names that text's extractor version, so it chunks the new text on the next pass.

Nesting and size are bounded before a library loads a file, because the libraries recurse (a stack
overflow ends the process) and a large file costs time and memory. Each format has its own bound.

- **DOCX, PPTX and EPUB.** Every entry of the package is tried as XML by a streaming reader, whatever
  it is called, because a relationship or manifest can name a part anything. An entry that is not XML
  fails at the first read. A package with a part nested more than 512 deep is an unreadable document
  ("nests XML elements more than 512 levels deep"). The XML of one package may inflate to at most 256 MiB,
  summed over the entries, and the reading is held to the extraction clock; past either it is an
  unreadable document or a timeout. A part that is not well formed, and bytes that are not a zip, are
  left to the reader that follows.
- **HTML**, a file or an EPUB chapter, is bounded in time by the extraction clock. The parser runs
  under a cancellation token that the clock cancels, and the parse stopped within 10 ms of the
  cancellation on markup opening 1,000,000 divs and on a 21 MB flat document. AngleSharp 1.11.1
  nests elements at most 512 deep. Parsed directly on a loaded machine, markup opening 1,000,000
  divs took 1.4 to 1.5 s and 1,000,000 flat paragraphs 1.8 to 2.2 s. A deep document that parses
  within the budget is extracted. The text walk keeps an explicit stack. A document with more than
  1,000,000 tags (counted as the less-than signs) is an unreadable document ("has more than
  1,000,000 tags"). The limit does not bound memory for all markup. Parsing 1,000,000 tags of flat
  paragraphs, spans, list items and anchors with four attributes peaked at 0.65 to 0.72 GB of
  working set, markup included, and on an earlier AngleSharp the clock alone let 100 MB of
  paragraphs reach 10 GB.
- **PDF** is not bounded ([10](10-security-secrets.md#input-handling) says what that means).

A body that ends before its closing boundary, or whose headers are over the reader's limits, is
handled like an overrun of the byte bound: files completed before it stay stored and are indexed,
the response lists the cause under `failed` with a `null` `file`, and when nothing was stored the answer is
`400` "Malformed multipart upload". A client that disconnects after some files were stored is handled
the same way: those files are attached and indexed, and the file being attached at that moment is
discarded rather than saved without being reported. The Documents screen lists each file in
`failed` under "N files not stored".

The blob store writes each file to a temp file under `/data/blobs` before the hash is
known, because the hash is only known once the whole stream is read and a 200 MB upload
should not be a 200 MB allocation. See [10](10-security-secrets.md#input-handling).

**Staleness is a chunking fingerprint**, not a content hash: a SHA-256 over the blob hash
and every chunking and embedding setting, listed under
[Incremental refresh](#incremental-refresh). With a bare content hash, changing a corpus's chunk
size left every file looking unchanged, so a refresh re-chunked nothing and the new setting
had no effect. The fingerprint marks precisely the affected files as stale and no
others.

### `git-history`: a repository's commits

A source whose units are commits rather than files, and with `includeStashes` the repository's stashes and
the untracked files they hold. The root is a folder in the workspace
that holds a `.git`, and a repository whose files *and* history are both wanted takes two
sources over the same root: a commit and a file are different units, and folding them into
one source would mix 27,000 files with 5,000 commits under one set of counts.

One commit is one document, at `commits/<yyyy-MM-dd>-<sha[..12]>`. Dated first because the
file list sorts by path and a thousand commits ordered by hash is a list nobody can scan;
the author date, because it is what people mean by when. Not one file at a revision, which
multiplies a repository by its history and re-indexes text that did not change, and not
one hunk, which has no author and no subject while the question asked of history is why
something changed.

What a document holds is per source:

| Setting | Default | |
|---|---|---|
| `ref` | `HEAD` | The ref to walk |
| `includeMessage` | true | Subject and body |
| `includeStat` | true | Files touched, with ± counts |
| `includeDiff` | false | The patch |
| `maxDiffBytes` | 65536 | UTF-8 bytes of the patch, per commit. Over it the patch is dropped, the stat is kept, and the document names the patch size and the limit (`[diff of 70,000 bytes not included: over the 65,536 byte limit for this source]`) |
| `includeMerges` | false | A merge's default patch is empty and its message is usually generated |
| `maxCommits` | — | Bound the walk to this many commits from the tip |
| `keepIndexed` | false | With `maxCommits`: keep a commit once indexed, rather than letting each new commit push the oldest out (below) |
| `since` | — | Bound the walk by date: commits committed at or after 00:00 UTC on this date |
| `includeStashes` | false | Also index the repository's stashes, and the untracked files they hold (below) |

The diff is off because of what it costs. Measured over 201 commits of this repository:
with patches the history is 5.99 MB and the median commit 11,393 characters; with the
message and the stat it is 449 KB and the median 1,939, which fits in one chunk. A
repository where the diff is the point turns it on knowing that.

**A document is cut in sections.** The header lines (`commit <sha>`, `Author:`, `Date:`, and for a stash
`Base:`) and the message are the `message` section, the stat is `stat`, and the patch, or the line saying it was
left out, is `diff`. A section exists when the source includes it, which are the settings `includeMessage`,
`includeStat` and `includeDiff`, and the commit has text for it (an empty commit has no stat or diff). The header
belongs to the first section the document has: with messages off it is part of the `stat`, and a document with no
section has none. The chunker starts a new chunk at each
section's first line and carries no overlap across it, so a chunk is wholly one section, a short message is a chunk
of its own, and a long patch is several chunks that all say `diff`. Each chunk stores its section name, a search result
shows it after the location, and the `section` filter of a search matches it exactly
([05](05-search.md#shape-of-a-query)). Before sections, a chunk was cut at the size and at blank lines alone: on the
three history corpora of one installation (6,313 chunks at 256 tokens), 7%, 12% and 26% of the chunks held lines of two
sections ([D-49](decisions.md#d-49-a-history-document-is-cut-in-sections-and-search-can-filter-on-them)).

An oversized patch is **reported, not cut**: a diff truncated mid-hunk reads as a complete
change that did something other than what it did. The cap is measured over the patch
alone, in UTF-8 bytes, and the stat is kept when the patch is dropped, because it is the cheap
half and it still answers "which files" without it.

The source's include globs become git pathspecs, so they mean whose history and narrow the
diff at the same time. A leading `/` is removed first, as described under the glob rules above.
Git, not the file walk, matches them, and its default pathspec matching differs from the walk's
in three ways, which are not translated into each other:

- An unglobbed name is anchored at the repository root. `docs` selects commits touching
  `docs/a.md` and not `a/docs/x.txt`, where the walk matches `docs` at any depth.
- `*` crosses `/`. `docs/*.md` and `/docs/*.md` select a commit touching `docs/sub/b.md`, which
  the walk's `*` does not match.
- `**/*.md` without `:(glob)` is an ordinary fnmatch pattern and needs a `/` in the path, so it
  does not select a commit touching a root-level `README.md`, where the walk's `**/*.md` matches
  that file. `:(glob)**/*.md` selects it.

No variable whose name starts with `GIT_` reaches git: they are all removed from the environment of
every git call, bar the two the code sets (`GIT_TERMINAL_PROMPT` and `GIT_OPTIONAL_LOCKS`). Each
can change what a call returns or whether it works: the four that set how a pathspec is read
(`GIT_LITERAL_PATHSPECS`, `GIT_GLOB_PATHSPECS`, `GIT_NOGLOB_PATHSPECS`, `GIT_ICASE_PATHSPECS`)
change what every include means, `GIT_DIFF_OPTS` adds patch context that the pinned configuration
does not, `GIT_DIR` and `GIT_WORK_TREE` name another repository, and `GIT_CONFIG_COUNT` sets any
key the pins do not name. Excludes are not passed: git's exclude pathspec syntax is its own,
and mapping one glob language onto another can change what a filter means without notice.

**A refresh over a tip that has not moved reads nothing.** `git log --format` gives shas
and dates and is the inventory; everything else is asked for in a second call, for the
commits the catalogue does not already have. A commit cannot change, so its fingerprint is
its sha, the version of its document's sections and what these settings say a document contains, and that is knowable without
asking git for the body. That is why the staleness check for this source runs *before*
the read rather than after it, as a file's must. Measured on this repository: 77ms to
enumerate 201 commits, 1,069ms to read all of them with their patches.

Changing any setting that alters what a document says re-indexes the history, because
every document really is different. So does a change to the sections, which a document version in the commit's key
(`GitCommit.DocumentVersion`) carries: the next pass after an upgrade that changes them reads and chunks each commit
again. Changing `ref`, `maxCommits`, `keepIndexed`, `since`,
`includeMerges` or `includeStashes` does not: those decide which documents are indexed, not
what any one commit holds, and turning merges or stashes on adds documents without altering a
single existing one.
The include globs DO, because they are passed to git and decide which files the stat
lists and which hunks the patch holds. The fingerprint holds the list as git is given it, sorted,
so reordering the paths, or writing `docs` as `/docs`, is not a change and re-reads nothing.

**A commit limit is a window unless the source keeps what it indexed.** With `maxCommits`
alone, the source holds the newest that many commits, and each new commit pushes the
oldest out of the corpus on the next pass. With `keepIndexed` as well, the limit sets how
far back the first pass reaches, and a commit once indexed stays for as long as the ref
reaches it and `since`, merges and the include paths select it. A rewritten history or a
ref moved to another line still removes what it no longer reaches. To tell those apart,
the inventory lists the whole reachable history instead of stopping at the limit, which
is a sha and a date per commit. `keepIndexed` without `maxCommits` is refused, because
every commit is indexed already, and turning it off removes every held commit past the
limit on the next refresh.

**Stashes are indexed when the source sets `includeStashes`.** A source follows one ref, and a
stash is on none: stashed work is not in the history the source reads, and the untracked files
of `git stash -u` are in no commit of any branch. With the setting on, the source also reads the
reflog of `refs/stash` ([D-48](decisions.md#d-48-a-history-source-can-also-index-the-repositorys-stashes)):

- **One document per stash**, at `stashes/<yyyy-MM-dd>-<sha[..12]>`, laid out as a commit's:
  `stash <sha>`, author, date, `Base:` (the commit the stash was made on) and the message, then
  the stat and, with `includeDiff`, the patch of the tracked changes against that base, then, with
  `includeStat`, the untracked files the include paths select as names, sizes and the first seven
  characters of each blob (the first 500 paths, below). The message, stat and diff settings and the
  paths apply as they do to a commit. The list of untracked files is the stat's answer to "which files" and is
  labelled `stat`, which makes a stash's sections `message`, `stat`, `diff` and `stat` again after the patch.
- **One document per distinct version of an untracked file**, at
  `stashes/untracked/<blob[..12]>/<path>`: a header naming the stash, its date and the blob, then
  the text of the file. A file held unchanged by thirty stashes is one document, named for the
  oldest of them, and a changed version is another. With `includeStat` on, each stash's own
  document lists the files it holds, so the stashes that hold a file are found from the stash
  documents. The document of a file has no sections: it is the file's text.

Three things about git decide this shape. `git show stash@{n}` prints the tracked changes and not
the untracked files, which are in the stash's third parent. A stash is a merge, and `git log -p`
prints no diff for a merge, so the reader asks for the diff against the first parent
(`--diff-merges=first-parent`). And `git log refs/stash` reaches the newest stash and what it was
made from, not an older one, so the stashes are listed from the reflog (`git log -g refs/stash`).
All three measured on git 2.31.1 and 2.54.0.

Which untracked files become documents:

- A path the walk's own exclusions cover is not indexed, and leaves no row: the always-excluded
  patterns (build output, dependency folders, binaries, lock files, see the walk's rules above) and
  the source's resolved exclude list, in the walk's pattern language, with the same precedence. A
  `.gitignore` and a `.dexiconignore` are files in a tree and are not read for these.
- A path git's ignore rules cover is not indexed, and leaves no row, whatever else is true of the
  file. `git stash --all` records ignored files, `.env` among them, and the rules are asked with
  `git check-ignore --no-index`, which reads the repository's `.gitignore` files,
  `.git/info/exclude` and any global excludes file the service's git is configured with. **These are
  the rules on disk when the pass runs, not the rules in force when the stash was made.** A file that
  `git stash --all` recorded as ignored by an ignore file that is no longer on disk (in a directory
  the tree no longer has, or since edited) is indexed. Use `git stash -u`, which does not record
  ignored files, where that matters. The stash's own document lists the names of the files it
  holds, ignored or not, with no content, so that its text depends on the stash and the settings
  and not on the ignore rules.
- An empty file, a file over the size cap (`max_file_bytes`: the corpus default, else
  `DEXICON__INDEXING__MAXFILEBYTES`; a history source has no value of its own), a file git treats
  as binary (a NUL byte in the first 8,000 bytes), a path with a control character in it (the key
  shows it as a replacement character), a path git will not judge for ignore rules (one that lies
  beyond a symbolic link in the working tree now, which git refuses the check for, or whose name
  starts with a colon, which the check reads as pathspec magic and refuses; the file is not
  indexed, which is the safe answer for one that may be a secret) and an object git cannot find
  are recorded as skipped rows with the reason, as a file walk records them. A NUL byte past what
  git looked at leaves a document that says the content is binary and holds none of it, because
  the catalogue's text column ends a value at the first NUL.
- Only regular files. A symbolic link or a submodule entry is not a file with content.
- The first 500 paths of each stash, in git's path order, among those the include paths select. The
  limit is applied before the exclusions and the ignore rules, so in a stash made with `--all` the
  ignored and excluded files can use the slots. The stash's document says how many it left out. A
  survey of the stashes in 16 of 86 repositories on one machine (31 stashes, 2026-11-12) found at
  most 71 untracked files in one stash and no binary file, so the limit leaves room for ordinary
  stashes and bounds one made with `--all`. A stash whose listing alone is over 64 MiB of git
  output is kept and its document says its files are too many to list or index.
- At most 10,000 untracked file documents for a source. The versions held by the oldest stashes
  are left out first, each as a skipped row.
The contents of untracked files are indexed whatever `includeDiff` says: the setting is for the
tracked changes, and the files are what the option is for.

`since` applies to a stash by its date. `ref`, `maxCommits`, `keepIndexed` and `includeMerges` do
not: a stash is on no ref, and the others count and keep commits. The include globs are given to
git as pathspecs for the tracked diff and for the list of untracked files. A stash leaves the index
on the pass after it leaves the reflog (`git stash drop` or `pop`), and a file document moves to
the next oldest stash that holds it, which re-reads that one document. Turning the setting off
removes every stash document on the next pass.

A commit's key does not hold the setting, so turning it on reads no commit again. A stash's key is its
sha, the version of its sections and the message, stat, diff and path settings. A file's is its blob, path, holding stash and
whether messages are indexed, since the header quotes the stash's message, and so changing the diff
or stat settings does not read the files again.

**Each pass that lists the history records the newest commit**, its sha and author date,
on the source, and the corpus page shows it with its age. `ref` names what to follow and
says nothing about whether it moves. `HEAD` in a checkout follows whatever branch that
checkout is on, and a local branch moves only when someone pulls: one deployment's
history source indexed the same 174 commits for three days while `origin/main` gained 52,
with every count on screen correct. Pointing the source at `origin/main` follows each
`git fetch` on the host instead; see [Following a remote](#following-a-remote-without-dexicon-fetching)
for keeping one current.

The record is where the ref points, not how far indexing got, which the counts and the
source's state already report. It is written when the inventory answers, whether or not
every commit is then read: a commit too large to read, for instance, still moves it, and
the source reports the read failure. Holding it back would make a read failure look like
a ref that had stopped. An inventory that fails writes nothing, so the last record stays;
one whose settings select no commits clears it. Each chunk set lists the history in its
own pass, and one set failing does not undo another's listing: both describe the same
ref. Only the index pass writes it. The discovery sweep lists the history as well but
only ever adds rows, and the index pass that follows it records the ref.

**The same pass records how current the ref is**, as `tracking` on the source. For a ref
that resolves to a local branch with an upstream: the upstream, and how far ahead and
behind the branch is as of the last fetch, which the corpus page shows as "52 behind
origin/main". For a remote-tracking ref: when a `git fetch` last ran, which is FETCH_HEAD's
time. Every fetch rewrites that file, including one that brings nothing, and a fetch from
a linked worktree writes the worktree's own, so the newest counts; a FETCH_HEAD outside
the workspace is not read. Dexicon never fetches, so "behind" is as of the host's last
fetch. The record is read once per pass, only after an inventory that answered, and a
read that fails keeps the last record and changes nothing else about the pass, because it
is a display. It is returned only for the ref it was observed for, so a changed ref shows
nothing until the next pass. The distance is git's `%(upstream:track)` in the C locale,
and a wording that is not git's own becomes no count rather than a guessed one.

`GET /api/workspaces/git?path=&ref=` lists a folder's refs for choosing one: the branch
HEAD is on, local branches with their upstreams, remote-tracking branches, and refs under
`refs/prefetch/`, each with its tip and commit date, newest first and 200 of each kind. A
name the `ref` rule refuses is listed with the reason and cannot be followed. `ref`, the
ref a source follows, comes back as `followed`, resolved the way git resolves a short
name, so a tag named `main` is reported as the tag git walks rather than the branch, and
the branch it hides is named in `shadowed`. The checked-out branch, the followed ref and
any ref it shadows are listed even past the 200. It reads the refs
and FETCH_HEAD's time and nothing else: no remote URL, which can carry a credential, and
no configuration.

#### Following a remote without Dexicon fetching

Dexicon does not fetch. A fetch needs the network and a credential for a private
repository, and the host already has both: whatever login git uses there (Git Credential
Manager on Windows, a credential store or an SSH agent elsewhere). So the host fetches, on
a schedule, and a source follows what it leaves. Two ways, both run by the host's own git
as the user who owns the checkout:

- **`git maintenance start`**, run once in the repository on the host. It registers a
  scheduled task (Task Scheduler on Windows, launchd on macOS, systemd or cron on Linux)
  whose prefetch runs
  hourly and writes every remote branch under `refs/prefetch/`. It never moves
  `origin/main` or your local branches, by design, so follow the prefetched ref: the picker
  lists it as `origin/main (prefetched)`. Where it writes depends on the git version that
  ran it, `refs/prefetch/origin/main` on 2.31 and `refs/prefetch/remotes/origin/main` on
  newer ones, and the picker lists either. A prefetch leaves no record of when it ran, so
  such a ref is dated only by its newest commit.
- **A scheduled `git fetch`** (Task Scheduler, cron). It moves `origin/main` and writes
  FETCH_HEAD, so the page can say when it last ran. Follow `origin/main`.

Whether a scheduled task can reach your credentials when you are logged off depends on the
host and how the credential is stored; check that it ran before relying on it. The row's
"fetched 3d ago", or a prefetched ref whose newest commit stops moving, is how to tell.

A branch deleted upstream stays where the last fetch left it until its ref is pruned. Once
the ref is gone, the source reports unavailable and removes nothing, as for any ref that
names nothing. A branch force-pushed upstream is followed: commits it no longer reaches
leave the index on the next refresh, as for any rewritten history.

**The container runs as uid 10001 and `/workspaces` is a host bind mount**, so the
repository belongs to somebody else and git refuses it outright with "detected dubious
ownership". Every call therefore passes `-c safe.directory=<the repository>`: one
invocation's configuration, naming one repository, rather than a global setting that
outlives the call. Measured: `docker run -u 10001:10001 -v
<repo>:/w alpine/git` fails exactly that way and succeeds with the flag. Without it
every history source reports unavailable on a normal deployment while every test
passes, because a test runs as the user who owns the repository.

The git binary is in the image (`apk add git`) rather than a native library. Alpine is not
the reason (`LibGit2Sharp.NativeBinaries` ships musl builds), and neither is the process
count. The reason is that the document is `git show`'s layout, and a library returns
structured objects, so using one means writing the hunk headers and the stat columns by
hand and re-indexing every commit the day they differ. What that costs is weighed against
what a library would remove, in
[D-34](decisions.md#d-34-a-commit-is-a-document). The inventory is one call; reading is one call per 100
commits for the messages and another for the stat and patch when either is wanted, so a
first pass over 201 commits with diffs is seven, and a refresh with nothing new is one. With `includeStashes`, each pass
adds a `git for-each-ref` call, and the calls that list and read stashes when the repository has any.
Refs and pathspecs are caller-supplied, so arguments are passed as a list and never a
command line, with `--end-of-options` before the ref and `--` before the pathspecs, and
the ref is checked against a small accepted set before any of that.

Two more, because a working directory is also a caller-supplied value and a repository
carries executable configuration:

- **The patch read passes `--no-textconv`.** A `diff=<driver>` attribute plus a
  `diff.<driver>.textconv` setting, both of which live inside the repository being read,
  make git run that command on every blob it diffs and index its output instead of the
  file. Measured: with `*.bin diff=evil` and `diff.evil.textconv = echo PWNED`, `git log
  -1 --patch` prints `-PWNED /tmp/…`, and the same call with the flag prints the file.
  `diff.external` needs no flag, because `git log` ignores it unless `--ext-diff` is
  passed. Pinned by `ATextconvDriverInTheRepositoryIsNotRun`.
- **The working directory is the filesystem's string, not the request's.** The workspace
  boundary decides whether a path is allowed; the directory is then re-derived by
  matching each segment against the entries `Directory.EnumerateDirectories` reports, so
  no part of what reaches `ProcessStartInfo` came from a caller. A path that does not
  exist is absent rather than refused, which keeps "the mount is away" distinct from
  "this resolves outside the workspace". A segment that is a link is refused, wherever it
  points: `Path.GetFullPath` resolves no links, so the string test passes and the
  directory is elsewhere. Links are not followed anywhere (above).
- **How a diff is presented is pinned.** A document is settled by its sha and the
  source's settings, so a repository that changes its own config must not change the text
  of a commit already indexed: the pre-read skip would hold a document git no longer
  produces, and that is the path that avoids looking. Measured with `core.quotePath`,
  which turns `漢.txt` into `"\346\274\242.txt"` in the stat. Nine keys are pinned to
  git's own defaults, so a repository that has not set them sees no change;
  `core.quotePath=false` is the exception and is an improvement. The stat's width is
  pinned by passing `--stat=80`, an option, which beats config and is byte-identical to
  `--stat` because 80 is what git uses when the output is not a terminal.

  Three gaps, stated rather than left to be found. `diff.orderFile` reorders the files
  within a diff and `-c diff.orderFile=` is an error, so pinning it needs a temporary
  file per call. `diff.statNameWidth` and `diff.statGraphWidth` size the columns either
  side of the name and have no option that does not also change the output. On git
  2.31.1 neither took effect at all, while `--stat=80,12` truncated as expected, so the
  config path is simply not honoured there and a newer git may differ.
  `diff.renameLimit` silently stops rename detection on a large commit, which changes
  the stat, and pinning it means choosing a number whose default varies by git version.
- **Every call passes `-c log.showSignature=false`.** Verifying a signature means running
  a program the repository names, and `log.showSignature` and `gpg.program` are both
  settable in the repository being read. Measured: with the two set, a fake gpg left its
  marker file behind on a commit carrying a gpgsig header, and with the flag it did not.
  An unsigned commit does not trigger it. Pinned by `ASignatureVerifierInTheRepositoryIsNotRun`.
- **Every call passes `--no-replace-objects`.** A `git replace` mapping is honoured by
  every read by default, so the same sha yields different text and the pre-read skip
  keeps a document nobody would recognise. Measured: `git log -1 --format=%s <sha>` gives
  the replacement and the same call with the flag gives the original. Disabled rather
  than folded into the fingerprint, because indexing the object the sha names is what
  makes the sha an identity at all.
- **The inventory carries a sha and a date and nothing else.** The subject was in it and
  nothing read it, and it was the one field there whose size a caller controls, on the
  one call with no ceiling, because there is no commit count to size a ceiling from before the
  call that discovers the count. Truncating in the format pads as well as cuts, so
  bounding it would have made every ordinary repository's inventory larger to cap a
  pathological one.

**The root has to be the repository, not a folder inside one.** `rev-parse
--is-inside-work-tree` answers yes from `/repo/src`, and a source accepted there would
walk the whole of `/repo`: every commit of the parent indexed under a source scoped to
one folder, including commits that never touched it. The top level has to equal the root.

**A commit message is arbitrary text, so it is never parsed out of the same stream as
git's own output.** The message is read under `--no-patch`; the stat and patch are read
under a format carrying only a marker and a sha, so everything between two markers is
git's. A body line beginning `diff --git ` used to read as the start of a patch, and a
body holding the record separator split a record in two and lost a commit, which the
shared reconcile would then have seen as vanished and deleted the vectors of.

A history source is swept like a workspace one: the inventory pass records a row per
document (a commit, and with `includeStashes` a stash or an untracked file version) before
anything is read, so a corpus says what it holds as soon as the source is added rather than
when an index job reaches it.

The settings come back on the source summary, and change with
`PATCH /api/corpora/{name}/sources/{id}` carrying a `git` object, which replaces them
whole. Settings that can be written and never read back are settings nobody can check or
reproduce, and these decide what every document in the source holds. The UI shows the ref
and whether the diff is on, and counts commits (documents, when the source includes stashes)
rather than files; the size cap and the
`.gitignore` toggle are not shown at all, because a commit is not read from the working
tree. The source's row opens an editor for them.

Settings git cannot be asked with are refused with a 400 when a source is added or
edited: a malformed ref, a commit limit below one, `keepIndexed` without a limit, a diff
cap past the read ceiling. They
were stored as sent and found on the next pass, as the source being unavailable, so an
editor saving a typo was told it had worked. The checks are the ones the inventory makes
and none runs git, so the request is still judged before any process starts. A ref that
is well formed but names nothing can only be found by asking git, and shows on the
corpus after the refresh.

See [D-34](decisions.md#d-34-a-commit-is-a-document).

### `selection`: documents from other corpora

A curated corpus takes its documents from other corpora, called its inputs, and has no folders or uploads of its own. For example,
it can hold the database books out of several libraries. To make one, choose **Choose from other corpora** under **Documents** when you create
a corpus, or send `PUT /api/corpora/{name}/selection` for a corpus that has no sources. Both need an administrator. In a later
`PUT`, `criteria` or `rules` that you leave out stay as they are, and `"rules": []` removes every rule.

The documents on offer are the files that the inputs' folder sources have catalogued, so an input's own filters apply. A curated
corpus can be an input to another. Uploaded documents and commits are not offered.

**Rules** are an ordered list, and the first that matches a document decides. A document that no rule matches is left out. Each rule
has a verdict (include, exclude or review) and any of these conditions, all of which must be met:

| Condition | Met when |
|---|---|
| `inputs` | The document is in one of the named corpora. |
| `paths` | The workspace path matches one of the patterns, written as in a source's include list. `*.pdf` selects a format. |
| `titleContains` | The title contains one of the words or phrases. The title is the file name without its extension for a PDF, Word, PowerPoint, EPUB or HTML file, and the path for any other file. |
| `titleDoesNotContain` | The title contains none of the words or phrases. |
| `textContains` | The document contains one of the words or phrases. |
| `textMinPerThousand` | The words and phrases of `textContains`, counted together, appear at least this many times per 1,000 words, on average over the whole document. It needs `textContains`. |
| `textDoesNotContain` | The document contains none of the words or phrases. |
| `textPattern` | The document contains a match for a regular expression. Lookahead, lookbehind and backreferences are not supported. |

Case is ignored in every condition, and so is a space at either end of a path pattern, word or phrase. A document with no
text, such as a scanned PDF, does not meet any condition on the text, including `textDoesNotContain`. A rule with a condition on the text
makes the refresh read each new or changed document that meets the rule's other conditions and that no earlier rule decided.

**Words and phrases** match whole words, so `raft` does not match `draft`. These also match:

- The plural with `s` or `es`: `index` matches `indexes`. Other forms of a word do not match: `restore` does not find `restored`.
- Any ending of the last word, when the entry ends with `*`: `restore*` matches `restored` and `restores`.
- A word inside a name written with capitals: `sql` matches `MySQLNotes` and `PostgreSQL`.
- Any white space for a space in a phrase: `lock free` matches the two words on separate lines.

An entry in Chinese, Japanese, Thai or another script that is written without spaces matches anywhere, and so does one in Korean.

**Choosing by the text.** Most long documents mention most common words, so one mention says little about the subject. On a
library of 2,398 technical documents, `database` or `sql` appeared in 37% of them, and in 5.5% at least 3 times per 1,000 words.
For the main words of a topic, start with a `textMinPerThousand` of 3. The number of words is estimated as the number of
characters divided by 6. `textDoesNotContain` rejects a document for a single mention. To leave out documents that are mainly about
a subject, add an exclude rule with a `textMinPerThousand` and place it before the include rule.

**Preview** (`POST /api/corpora/{name}/selection/preview`) runs unsaved rules over every document and returns, for each rule and for
the documents that no rule matches, the number of documents and the first 100. For a rule on the text it uses the text already
extracted from PDFs and other document formats and reads plain text from the files, which can take some seconds on a large library.
`unread` is the number of documents whose text it could not read.

The same preview tries the topic. It embeds the topic, without saving it, and compares it with the documents that a refresh has
already compared. `topic` in the answer has the 100 closest documents, each with the rule or person that decides it, and the
documents it would suggest. `notCompared` counts the documents that no refresh has compared as they are now, and `available` is
false when the model does not answer within 30 seconds.

**The topic** (`criteria`, shown as **Topic** in the UI) says what the documents should be about. The rules do not use it. A refresh embeds the title and the start of each
document with the curated corpus's embedding model, whether or not there is a topic, so that a topic can be previewed before it
is saved. When there is a topic, it stores how close each document is to it. Within each decision, such as
marked for review, the document list then starts with the closest, and the panel suggests documents that are among the closest, that no rule matches and that nobody has decided
on. A person decides what to do with a suggestion: closeness never includes or leaves out a document. The number of closest documents
considered is 5% of those compared, with a minimum of 5 and a maximum of 100. Later refreshes compare only new and changed documents.
A new topic needs one call to the model, and a change of embedding model or template compares every document again. After you
change the topic, each decision's documents are in path order until a refresh has compared the documents with it. If the model cannot be reached, the refresh carries on without the comparison and the next one tries again.

**An excerpt** (`POST /api/corpora/{name}/selection/excerpts`) shows a reviewer the part of a document with the most of the
words that the include and review rules look for, and how often the five most frequent of them appear.

A document marked for review is not indexed until a person includes it, or the rules do after an edit or a change to the file. The API also accepts `needsPerson`, which waits in the same way.

**A person's verdict** replaces the rules' verdict for a document until they withdraw it. Editing the rules does not change it. If the
file changes afterwards, the verdict stands and the document is marked as changed.

**A refresh** lists the documents, runs the rules on those that are new or changed (or on all of them after the rules or inputs were
edited), and indexes the included ones. A verdict given by hand therefore reaches search at the next refresh. An included file
that changed after its input last read it is judged on the text it has now. When the folder of an included document is not available, the
refresh reports the corpus as unavailable and neither adds nor removes anything, so a document that you have just left out also stays in
search until the folder is back. A folder that was deleted counts as unavailable until its input's next refresh. The curated corpus reads an input's
catalogue, so a new file appears in it after a refresh of the input and then one of the curated corpus.

Every decision is kept, with its time, the person or rule that made it, and the reason if a person gave one ([D-61](decisions.md#d-61-a-curated-corpus-chooses-its-documents-from-other-corpora)).

A key that can search the curated corpus can read its documents, even if it cannot search the inputs.

Search results from a curated corpus name no source folder, because `filePath` is the whole path in the workspace. To search one
folder of it, use `pathPrefix`; the `source` filter does not match its folders.

#### Example

This example collects what a team knows about backups and recovery from three corpora: a handbook, runbooks and incident notes. The
20 documents are made up.

1. Create a corpus called `recovery` that chooses from the three corpora.

   <img src="images/curated-create.png" width="420" alt="The New corpus dialog with Choose from other corpora selected, and three corpora chosen.">

2. Choose **Edit corpora and rules** and add the rules. The first leaves out drafts, the second includes documents by title, and the
   third marks for review any other document whose text has `snapshot` or a word that starts with `restor`. **Preview** lists the documents that each
   rule matches. Type a topic below the rules, here `Backing up, restoring and recovering the service.`, and **Preview** also lists
   the documents closest to it. Within each decision, the review list then puts the closest first.

   <img src="images/curated-rules.png" width="520" alt="Three rules: leave out paths under drafts, include titles with backup, restor* or recovery, and mark for review text with restor* or snapshot. The topic is below the rules. The preview gives the number of documents for each rule, then lists the documents closest to the topic with what would decide each.">

3. The refresh that follows includes 5 documents and marks 5 for review. Each has an excerpt with the rules' words marked, and
   **Read** opens the whole document. Include the ones that belong, with a reason.

   <img src="images/curated-review.png" width="800" alt="The Chosen documents panel showing the five documents marked for review, one of them selected, with a reason entered.">

4. **History** shows who or what decided on a document, and why.

   <img src="images/curated-history.png" width="620" alt="The history of one document: left out because no rule matched, marked for review by rule 3, then included by an administrator with a reason.">

5. After the next refresh, a search in `recovery` returns only the 6 included documents.

   <img src="images/curated-search.png" width="800" alt="A search in the recovery corpus. The first of 6 results is the incident that was included by hand.">

## Extraction

| Format | Extensions | Library | Licence | Provenance unit | Notes |
|---|---|---|---|---|---|
| Plain text | `.txt`, `.log`, code | — | — | line | Encoding-detected |
| Markdown | `.md`, `.markdown` | — | — | line + heading | Plain text, no extractor. ATX headings outside code fences become the heading trail and `section`, which is the heading in effect on the chunk's first line |
| HTML | `.html`, `.htm` | AngleSharp | MIT | line | One line per block element; `script`/`style` skipped; `<title>` kept |
| PDF | `.pdf` | PdfPig | Apache-2.0 | **page** | Text layer only; no OCR |
| DOCX | `.docx` | DocumentFormat.OpenXml | MIT | none | One line per non-empty paragraph; headings are not detected |
| PPTX | `.pptx` | DocumentFormat.OpenXml | MIT | **slide** | Slide notes included |
| EPUB | `.epub` | VersOne.Epub | MIT | **chapter** | Reading order from `content.opf`; chapter HTML walked block by block |
| JSON/YAML/TOML | `.json`, `.yaml`, `.yml`, `.toml` | — | — | line | Treated as text; structure-aware chunking is not attempted |
| Claude Code transcript | `.jsonl`, when the first records have the transcript shape | `System.Text.Json` | MIT | none | The conversation: each user and assistant message under a time and speaker line, and one line per tool call. Tool results, thinking and bookkeeping records are left out. Any other `.jsonl` file is text |

Every extractor returns an `ExtractedText`: the text, its unit markers (a page, slide or chapter number with the character
offset it starts at), and optionally a title and named sections. Failures are per-file and recorded:

- **PDF with no text layer** → `status: empty`, `status_detail: "no text layer (probably
  a scanned PDF), and OCR is not supported"`, and the file is visible in the UI as
  ingested-but-empty. It is
  not reported as a success, and not absent without explanation.
- **Encrypted / DRM** → `status: failed` with the reason.
- **Malformed archive (EPUB/OOXML)** → `status: failed` with the reason.

### Block structure is content

HTML-derived formats (HTML, EPUB) are walked block by block, emitting one line per `<p>`,
heading, list item or table cell. The obvious implementation, AngleSharp's `TextContent`,
concatenates every descendant text node with no separators, and was what Dexicon shipped
first.

It failed in a way nothing could detect. The chunker splits on line boundaries, so a
chapter on one line cannot be split: a 578,000-character EPUB became 18 chunks averaging
32,000 characters each, all far beyond the embedding model's context window. Ollama
truncates without error, so roughly 95% of that book was present in no index, while the
file, the job and the corpus all reported success.

Newlines here are not cosmetic. They are what makes text chunkable, and what makes a line
number in a search result mean anything.

### How the two extractions compare, measured

A library holding 36 titles as both a PDF and an EPUB makes the two paths comparable
directly: same book, same chunker, same model, so extraction is the only variable.

| | PDF | EPUB |
|---|---|---|
| a passage from this format finds the other | 15/16 (94%) | 15/16 (94%) |
| its code lines found in the other's text | 73% | 72% |
| its table rows found in the other's text | 56% | 62% |
| mean chunk size, code-shaped | 8,040 chars | — |
| mean chunk size, prose | 8,043 chars | — |

Neither format carries content the other loses, and code chunks are not larger than prose
chunks. Tables and code listings were the suspected weakness of reading a PDF by layout;
they are not.

One thing both paths do share: a code listing arrives as a single line. The HTML walker
collapses whitespace inside `<pre>` along with everything else, and PdfPig's blocks have
their internal line breaks collapsed the same way. Listings stay searchable and chunkable
at the sizes above, so this is recorded rather than fixed.

Take care comparing formats on a library that holds more of one than the other. An earlier
version of the fidelity measurement drew probes without requiring the other format to
exist; 19 of 55 PDF titles have no EPUB, and it reported 64% against a ceiling of 65% and
read it as a defect in PDF extraction.

### Claude Code session transcripts

A `.jsonl` file that is a Claude Code transcript is read as the conversation it records
([D-51](decisions.md#d-51-a-claude-code-transcript-is-indexed-as-its-conversation)). Claude Code writes one file
for each session at `~/.claude/projects/<project>/<session>.jsonl` and one for each subagent at
`<session>/subagents/agent-<id>.jsonl`; a workspace source whose root holds that folder indexes them. Only a workspace
source reads a transcript this way: an uploaded `.jsonl` is stored as text, because an upload is matched to an extractor by
extension alone (`ExtractorRegistry.For(string)`). What the mount exposes, and who can read it afterwards, is covered in [09](09-deployment.md#indexing-claude-code-transcripts)
and [10](10-security-secrets.md#what-a-transcript-corpus-holds).

**Why it is an extractor.** Measured on one installation on 2026-11-12: 1,066 transcripts, 4.95 GB, of which 99 are
session files and 967 are subagent files, written by 27 Claude Code versions (2.1.177 to 2.1.321). The median file is
1.8 MB and the largest 879 MB. Of the bytes, user and assistant text is 1.4%. The rest is attachments (36.3% of the
parsed content), tool results (22.6%), tool inputs (10.1%), copies of API requests, file-history snapshots and
queue records. Line length has a median of 1,586 bytes, a 99th percentile of 25,222 and a maximum of 1,355,175.

- Mounted as they are, 1,054 of the files are over the 256 KB text cap and are recorded as skipped.
- With the cap raised, a file has no blank lines, and the chunker splits `text` on blank lines, so the chunks
  are runs of JSON records, most of them tool output.

**Which files.** The extension is shared with datasets and with the logs of other tools, so the walk and the reader
look at the file. A file is a transcript when one of its first 20 non-blank lines, within the first 64 KB, is a JSON
object with a string `sessionId` and either a `message` object (a `user` or `assistant` record) or a type that only
Claude Code writes: `queue-operation`, `ai-title`, `custom-title`, `last-prompt`, `agent-name`, `bridge-session`,
`file-history-snapshot`, `file-history-delta`, `atis-latch`, `frame-link`, `tools-used`, `cost-state`, `permission-mode`,
`api-request`, `api-request-blob` and `api-request-shape`. The types that other tools use as well (`system`, `summary`,
`mode`, `attachment`) do not decide on their own. All 1,066 transcripts matched, and none of 2,204 other `.jsonl` files on
the same machine did: conversation datasets, training logs, generation samples, the logs of other assistants and the prompt
history Claude Code keeps beside its transcripts, which has a `sessionId` and no `type`. Four rules were compared (the
first line only; a user or assistant record in the first 20 lines; two records of one session; the first known record)
and all four took every transcript and none of the other files, over a head of 256 KB. A rule that needs a message takes
two transcripts fewer once the head is 64 KB, because each opens with a pasted prompt of 112 to 144 KB. The rule used takes
them by their queue records, and it keeps out a log of another tool that carries a generic type and a session id, which
would otherwise be indexed as the empty document of a file with no messages and not as the text it is. The implemented
rule, run on 2026-11-14 over 1,121 transcripts and 2,626 other files, took all of the first and none of the second. A
record that does not end within the first 64 KB is not judged, and a file with no match, such as a session whose first
record is a message over 64 KB, is plain text under the text cap, as before.

**What a document holds.** The header names the session and is followed by sections, each opening with a line of
its time (UTC) and speaker:

```
Claude Code session transcript
Title: <the last title the user set, else the last generated one>
Session: <session id>
Agent: <agent id>                  (subagent files)
Branch: <git branch of the first record>
Started: 2026-11-12 14:03Z

[2026-11-12 14:03Z user]
<the message>

[2026-11-12 14:04Z assistant]
<the reply>
tool: Read src/Dexicon.Core/Foo.cs
tool: Bash dotnet test --filter Foo
```

A new section starts when the speaker changes or ten minutes have passed since the section's header. The speakers
are `user`, `assistant`, `task for this agent` (the message the parent agent wrote, in a subagent file),
`message from another session`, `coordinator` and `background task` (the summary line of a task notification). A
tool call is one line, `tool:` and the tool's name, then the first of `file_path`, `path`, `notebook_path`, `command`,
`pattern`, `query`, `url`, `skill`, `description`, `prompt` and `name` that is a string, on one line and cut at 160
characters. A shell command loses a leading `cd <directory> &&`. Because the text has blank lines between sections
and between a message's paragraphs, the chunker splits it on them (a document is always chunked on blank lines).

**What is left out.**

- Tool results. Questions whose answer is only in a tool result cannot be answered from the index.
- Thinking blocks: 337 of 14,699 sampled held any text (2.3%).
- The summary Claude Code writes when it compacts a conversation. The messages it summarises stay in the file.
- Context the harness adds to a user message: `system-reminder`, IDE state and local command output, removed
  wherever they occur in the text. A slash command is kept as typed (`/review src`) and not as the prompt it expands to.
- Attachments other than a prompt queued for the assistant, file snapshots, API request copies, and every other record
  type.
- A line that is not JSON, which is what a record cut short by a write in progress looks like, and a line over
  16 MiB. Neither fails the file.
- A string that is not valid Unicode: a lone surrogate escape, which a JavaScript writer produces for a message cut
  inside an emoji, or bytes that are not UTF-8. The block that holds it is dropped and the rest of the file is read.

A transcript with no message the reader keeps, such as a session that has only just begun, has no text and is recorded as
empty (`no extractable text content`).

A message typed while the assistant is working is recorded when it is typed (`queue-operation`) and again when it is
delivered, as a user record or as an attachment, and in some versions only when it is typed: 147 of 1,556 such
messages in 40 session files (9.4%) occur once in the file. The document holds the delivered copy, with the speaker
the delivery names, and the typed copy only if it is never delivered. Two identical messages are both kept.

**Size.** Over the 1,067 files present when this was measured, the documents total 82.5 MB from 4,976 MB of files
(1.7%), and 67.3 MB from the 1,066 files under the default cap. A session file's document has a median of 68 KB, a 90th percentile of 802 KB and a maximum of 15.2 MB. A
subagent file's has a median of 31 KB, a 90th percentile of 69 KB and a maximum of 0.25 MB. The extractor reads a
file as a stream and holds the document, not the file: 879 MB were read in 4.4 s with a peak working set of 159 MB,
and all 1,072 files (4,988 MB) in 14.7 s with a peak of 207 MB. The document cap
(`DEXICON__INDEXING__DOCUMENTMAXBYTES`, 512 MB) applies to the file, so the 879 MB file is recorded as skipped with
that reason. Raising the cap indexes it, and its document of 15.2 million characters would be about 17,000 chunks at the 885-character
median chunk of the retrieval measurement.

**A transcript grows while it is open.** Of 11 files being written, 10 grew over 50 minutes, each with the bytes
before the growth unchanged. The next pass reads the whole file again and compares the new document with the one
indexed. When what was appended added no conversation (tool output and bookkeeping records only), the documents are
equal and nothing is embedded. Otherwise the whole document is chunked and embedded again, since chunks are not reused
between versions of a file. In the 50 minutes the document of each of the 10 grew, by 4 to 21 KB for 0.2 to 1.7 MB
appended. A session of 49 MB has a document of 480,000 characters, which is about 500 chunks at the default size and
about 45 s of embedding at the 11 chunks per second measured for `embeddinggemma` on the maintainer's machine, for each
pass in which that session changed; reading and extracting the file takes 0.65 s. A subagent file stops changing when
the subagent ends. A file that has not changed costs the walk's stat and a read of its first 64 KB.

**Retrieval.** On 14 transcripts (heads of up to 1 MB, 11.4 MB) and 39 questions with a known answer, the document
ranked the answer higher than the raw file with the cap raised, from 175 chunks against 13,519
([benchmarks](benchmarks.md#claude-code-transcripts-the-conversation-against-the-raw-file-2026-11-13)).

### Extraction is cached, and the cache is versioned

Extraction is cached against the bytes it came from: a 437-page PDF costs ~1.8 s to
extract and its bytes never change, so re-extracting on every reindex would be waste.
Uploads cache in `blob_texts`, keyed by the blob's hash. Files on a mount cache in
`file_texts`, keyed by a hash of the file's own bytes.

The key is the bytes rather than the extracted text because it has to be computable
without doing the work it exists to avoid. The staleness check one stage later cannot
serve as the cache: the fingerprint it compares is a hash of the *extracted* text, so
deciding a file was unchanged means extracting it first. Before `file_texts`, a refresh
over a mount nothing had touched still re-opened and re-parsed every PDF in it, and threw
the text away again after chunking.

The extractor is part of the key with the bytes, because which extractor runs is decided
by extension: DOCX, PPTX and EPUB are all zip containers, and a rename moves a file
between them. Both come from one open, so the bytes hashed are the bytes parsed; two
opens leave a window where a file changes in between and the text of one revision is
stored under the hash of another, which the cache would then serve to every later pass.

`file_chunk_states.source_sha256` is what makes the text reachable by path, and it is per
set rather than per file: a job can target one set while the others keep serving, so a
file-wide hash written by that job would point a reader for a still-old set at a document
its own chunks were not cut from.

But the *code* changes. `ExtractorVersions.Current` is stamped on every cached extraction
and bumped whenever extraction output changes; text from an older version is re-extracted
the next time it is indexed. The version is also part of the chunking fingerprint, so the
re-extracted text is re-chunked rather than skipped as unchanged.

Without this the cache is permanent: a library ingested before a fix keeps the broken text
forever, and no reindex repairs it, because reindexing re-chunks the *cached text* rather
than re-reading the file.

A row is also checked against itself. It records the length of the text it was written
from, and a row that reads back at a different length is extracted again instead of served.
The text of some PDFs holds U+0000, maths-heavy ones in particular, and SQLite ends a text
value at the first one: the cached copy of such a document was cut there, and the next pass
indexed its head under the fingerprint of the whole. On one catalogue that was 161 of 1,956
cached PDFs, keeping 29% of their text on average and, for eight, none of it, which were
then recorded as having no extractable text. Whatever an extractor returns now loses its
U+0000 before it is stored, whichever the format and whether it is a workspace file or an
upload, and the units' offsets move to match. A plain-text upload is stored too, so it gets
the same treatment; left to the PDF extractor alone, one with a U+0000 was repaired with the
same cut text on every read. A workspace file read as plain text or code is never cached, so
the cut cannot happen to it and its text is indexed as read. The same check covers an
upload's text in `blob_texts`, and repairing that text also clears the chunk state of every
attachment of the blob, in every chunk set, because an upload's fingerprint comes from the
blob hash and the settings and not from the text. `ExtractorVersions.Current` was not bumped
for this: the only cached text the change alters belongs to rows the length check already
rejects. A file that a pass has settled is not read (the section on settling, below), so a
short row is met the next time the file is read: on the first pass after an upgrade, when
its size or time changes, or on a full pass.

| Extractor version | Change |
|---|---|
| 1 | Initial extractors |
| 2 | HTML and EPUB keep block structure: one block per line |
| 3 | An EPUB whose manifest will not parse is salvaged from the archive |
| 4 | PDFs are read by layout rather than content-stream order |
| 5 | A page number alone in a PDF margin is furniture, and is dropped |
| 6 | Whitespace inside an HTML or EPUB `<pre>` is kept |

**PDF extraction is deterministic.** PdfPig 0.1.16 groups a page's letters into words per text orientation
(horizontal and the three rotations) on a parallel loop and appends each orientation's words to one list as the
iterations finish. A page with both horizontal and rotated text (a margin label, an axis title) came back with its
blocks in a different order from one extraction to the next, with the same characters. On a generated 13-page PDF,
200 concurrent extractions gave 39 to 90 distinct texts of one length. In release testing the effect on a corpus was a
drift of a few chunks between fresh indexes (2,888 to 2,892 on 40 real files).
`PdfTextExtractor` sets `MaxDegreeOfParallelism = 1` on the word extractor, so the same bytes give the same text
on every run. `ExtractorVersions.Current` stays 6: the serial text differs from the most common parallel text, and a
bump would re-extract and re-embed every PDF in every corpus. Cached text is kept, so a PDF first extracted before
this change keeps the text it was cached with, and a corpus indexed before it is not made consistent until its PDFs
are re-extracted, which a later `ExtractorVersions.Current` bump does.
Serial grouping costs about 15% more time on a generated 300-page PDF (steady state 1.0 to 1.1 s before, 1.1 to
1.3 s after).

The chunker carries its own version for the same reason, one stage later: without it the
fingerprint says "same bytes, same settings, nothing to do" and a corpus keeps chunks from
an algorithm that no longer exists, indefinitely, because skipping unchanged files is what
an incremental refresh does.

| Chunker version | Change |
|---|---|
| 1 | Initial chunker |
| 2 | Size decides *when* to split; a line over the whole budget is split |
| 3 | Heading context, unit-aware boundaries, sentence-aware splitting |
| 4 | A boundary is a split point only when it leaves a chunk worth having |
| 5 | Tokens convert by the model's measured ratio, clamped to its context |
| 6 | The ratio is measured per file as well as per model |
| 7 | A chunk aims at 90% of the model's context rather than all of it |
| 8 | Per-file density is gone; the model's refusal corrects the cut |

A Markdown file also carries `CodeChunker.MarkdownVersion` in its key, so its chunker part reads `8.md1` where every
other file's reads `8`. A change that alters only the chunks of Markdown files bumps that number, which re-chunks
Markdown files and leaves every other file settled ([D-44](decisions.md#d-44-the-chunker-version-has-a-part-for-markdown)).

| Markdown version | Change |
|---|---|
| 1 | `section` is the heading in effect on the chunk's first line |

### A note on OCR

Out of scope ([01](01-overview.md)). The seam is an `ITextExtractor` per media type, so an
OCR extractor can be registered later without touching the pipeline. Nothing about the
schema assumes text came from a text layer.

## Chunking

Two strategies, selected by content kind, both producing chunks with provenance.

### Code and plain text: line-accumulating, language-aware

Accumulates whole lines up to `chunk_size` tokens with `chunk_overlap` carried into the
next chunk, so every chunk has an exact `start_line`/`end_line`. A line is split only when it is longer than the whole
budget ([below](#no-chunk-exceeds-the-budget)).

With `boundary_mode: language-aware`, the chunker fills to the size budget and then backs up
to the last member boundary in the buffer ([below](#size-decides-when-to-split-a-boundary-decides-where)),
so a chunk holds whole members where they fit and a method stays with its signature. The patterns are in `LanguageMap.Boundaries`. For the languages with a member pattern a
boundary is the member's signature line, so the comment and attribute lines above it belong to the segment before it. On the C# of
this repository, one chunk holds a documented member's `///` block and its signature for 46.8% of such members at 256 tokens, 74.4% at
512 and 91.7% at 1,024; attaching those lines to the member did not
change retrieval consistently and is not done
([benchmarks](benchmarks.md#function-level-retrieval-and-where-the-chunker-breaks-a-member-2026-11-11)).
These languages have a member pattern: C#, F#, VB, Java, Kotlin, Scala, Swift, TypeScript,
JavaScript, Python, Ruby, Go, Rust, PHP, Lua, C, C++, SQL, CSS, SCSS, LESS, shell and
PowerShell. Examples:

- **C#**: a line that starts, after optional indentation, with `public`, `private`,
  `protected`, `internal`, `static`, `abstract`, `sealed`, `override`, `virtual`, `async`,
  `record`, `class`, `struct`, `interface` or `enum`.
- **TypeScript**: optional `export`, `default` and `async`, then `function`, `class`,
  `const`, `let`, `var`, `interface`, `type`, `enum` or `abstract class`, at the start of a
  line. JavaScript is the same without `interface`, `type`, `enum` and `abstract class`.
- **Python**: `async def`, `def` or `class` at the start of a line.
- **Go**: `func`, `type`, `var` or `const` at the start of a line.
- **Rust**: after optional indentation, an optional `pub` and `async`, then `fn`, `struct`,
  `impl`, `trait`, `enum`, `mod` or `type`.
- **SQL**: `CREATE`, `ALTER`, `DROP`, `SELECT`, `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE`,
  `MERGE` or `WITH` at the start of a line, in any case.
- **CSS, SCSS, LESS**: a rule opener, `^[.#\[\w@:][^{]*\{`.
- **Markdown**: ATX headings.
- **Razor, Vue, Svelte**: blank line. These are template *source*, not documents, and
  splitting them on `<h1>` produces nonsense.
- **Every other language**, `.html` and `.htm` included: blank line. An HTML file is
  extracted as a document (see Extraction) and the extracted text is then chunked.

Boundary modes: `none` | `blank-line` | `language-aware` | `custom` (operator regex, compiled
with a 500 ms timeout; an invalid or timing-out regex fails the job with a clear error and
never falls back without reporting it).

A chunk set's size is from 64 to 8,192 tokens and its overlap is not negative and below the size.
The same rules judge the settings a corpus is created with, for its default set, and a set added
or changed afterwards; the custom pattern is compiled when it is set, so a bad one is refused on
that request. Creating a corpus carries no pattern, so mode `custom` is set afterwards on the
default set. The size recommended for a model is held to between 64 and 8,192 tokens, so a model
with a longer or a much shorter context is offered a size that can be used. A set stored before
the rules, with a size over 8,192, can still have its description or its boundary settings edited.
A setting sent with the value the set already has is not a change. Each setting that is changed is
judged on its own: a size against the range, an overlap for being negative, a mode and a custom
pattern as such. The size and the overlap are judged together (an overlap not below the size) when
either changes, with the other as stored, so a size change on a set whose stored overlap is not
below the new size is refused for an overlap the request did not send. A new set that inherits from
another is judged for what the request sent only, so an unusable size or overlap stored in the
template is inherited by the new set; that is intended, and editing the new set mends it. The
chunk-set edit dialog sends only the settings that were edited.

### No chunk exceeds the budget

The chunker avoids splitting within a line, so every chunk carries exact
`start_line`/`end_line` and a hit is openable in an editor. One case overrides that: a
single line longer than the whole budget is split at word boundaries, each piece keeping
that line's number.

The bound is a hard guarantee because breaking it is not observable: an embedding model
does not reject an over-budget chunk, it truncates, and the missing text is still reported
as indexed. A property test asserts the bound across chunk sizes, including on input with no
spaces at all (a minified bundle, a base64 blob).

### Task framing: what the model is told the text is for

Most embedding models are trained with a task instruction wrapped around the input, and it
is not decoration. `nomic-embed-text` wants `search_document:` on indexed text and
`search_query:` on queries and calls them required rather than optional; EmbeddingGemma
wants `title: … | text: …` and `task: search result | query: …`. Send raw text instead
and nothing fails; retrieval is worse. One project measured EmbeddingGemma at
recall@1 16/25 without its prefixes and 23/25 with them.

Dexicon stores this per model as a **template** rather than a prefix, because Gemma's
document form wraps the text rather than preceding it:

Every embedding model in Ollama's embedding category has a built-in, read off its model card
(checked 2026-11-10, all thirteen). The category also lists `laya`, a decision model that
answers questions about a text and is not meant to produce retrieval vectors, so it has none.
`ModelProfileCoverageTests` pins the list so one cannot be dropped unnoticed.

| model | indexed text | queries |
|---|---|---|
| `nomic-embed-text`, `nomic-embed-text-v2-moe` | `search_document: {text}` | `search_query: {text}` |
| `embeddinggemma`, `embeddinggemma-2` | `title: {title} \| text: {text}` | `task: search result \| query: {text}` |
| `qwen3-embedding` | `{text}` | `Instruct: …\nQuery: {text}` |
| `mxbai-embed-large`, `bge-large`, `snowflake-arctic-embed` | `{text}` | `Represent this sentence for searching relevant passages: {text}` |
| `snowflake-arctic-embed2` | `{text}` | `query: {text}` |
| `bge-m3`, `all-minilm`, `paraphrase-multilingual`, `granite-embedding` | `{text}` | `{text}` |

`{title}` is the title of the file in a chunk set with title context on. It is the word `none` in other sets and for commit history
([Title context](#meaning-not-just-budget)). It belongs to the document template only: saving a query template that
holds it is refused with a 400.

The last row is intentional: symmetric sentence-transformers models were
trained on sentence pairs with no task prefix, so a prefix is noise in the embedding rather
than framing. The two Arctic generations want **different** prefixes and differ by one
character in their names, so the model a set uses should be confirmed.

`embeddinggemma-2` is the Ollama name of the second generation. It is hyphenated, so it is a
separate key from `embeddinggemma`, and its card gives the same two strings. The lookup removes a
`:tag` and nothing else, so `embeddinggemma-2:270m` and `embeddinggemma-2:740m` are recognised, while a
Hugging Face path such as `hf.co/ggml-org/embeddinggemma-2-GGUF:Q8_0` or an alias made with `ollama cp`
is an unrecognised name and is embedded raw until a row is saved for it on the Embedding models screen. It is not the
default: on this repository's own queries it scored no better than the first generation, and the
tags Ollama serves can be repointed
([D-45](decisions.md#d-45-embeddinggemma-2-has-a-built-in-framing-and-is-not-the-default)).

`bge-large` is the one judgement call. BGE v1.5 made instructions optional "for
convenience", but the same card recommends them "for a retrieval task that uses short
queries to find long related documents", which describes Dexicon's use. Save a row to
override if a corpus has the opposite shape.

Resolution, in order:

1. **a saved row** for this `(provider, model)`, which always wins
2. **a built-in suggestion** for a recognised name, correct out of the box
3. **nothing**: the text goes through unchanged

Models are added at **runtime**, through the Embedding models screen, so built-ins are a fallback
rather than the mechanism: any can be overridden by saving a row, and the UI states which of
the three applies, so "no framing for this model; text is embedded unchanged" is visible on screen. An unrecognised model
is embedded raw and reports that. Inferring a prefix would be worse than using none: the
model would embed the literal string `search_query:` as content.

Framing is applied in one place, `IEmbeddingService.EmbedAsync`, with the caller passing
`EmbedPurpose.Document` or `EmbedPurpose.Query`. Both sides of a retrieval have to agree:
a document embedded with a prefix and a query embedded without land in a less aligned
space, and the result is not an error but a lower-quality ranking. Passing the purpose as
an argument makes it impossible to omit at either of the two places that embed text.
`ModelProbe` passes `Raw` by design: it measures what the model does with a given
number of characters, and a template would shift every measurement by the length of a
prefix.

The effective templates, indexed text and query, are part of the chunking fingerprint, so editing a profile
re-indexes every chunk set on that model rather than leaving the two sides to disagree. Saving a profile queues a
rebuild of each set on the model when the row is new or either template differs from the stored row. A query-only
edit queues one too: the vectors come out the same, but every file's fingerprint changed, so the next refresh would
delete and re-embed each file anyway. Saving the same two templates again, or changing only the notes, queues
nothing. In a set without title context, and for commit history, the fingerprint holds the document template with `{title}` written as `none`.

### "Tokens" is a character budget, and the ratio is measured

A chunk size is set in tokens and enforced in **characters**. There is no tokenizer in the
chunking path. `CodeChunker` converts once, `maxChars = chunkSizeTokens * charsPerToken`,
and counts characters thereafter. The ratio is 4 for a model that has not been probed
(`CodeChunker.CharsPerToken`) and the ratio the probe measured with the model's own
tokenizer otherwise: 2.82 for `nomic-embed-text`, 3.80 for `embeddinggemma`. The size is
also capped at 90% of the model's measured context (`ChunkSetOptions.Options`,
`CodeChunker.ContextShare`). The default of 256 tokens is 1,024 characters at ratio 4 and
about 722 at 2.82.

The trade is cost. An exact tokenizer means a versioned vocabulary per model, for models
pulled at runtime that may not exist yet; the only tokenizer guaranteed right for an
arbitrary model is the one inside it, and asking costs a round trip per chunk. Counting
characters is free, and happens tens of thousands of times per index.

A ratio is still an estimate. English prose is around four characters a token, dense code
nearer three, CJK one or less, and the probe measures one ratio per model from three samples,
so a chunk of minified JavaScript can hold more tokens than its budget. The embedding request asks the
provider to refuse input past its context instead of truncating it, and a chunk the model
refuses is divided and written as two (`DivideAndWriteAsync`). A wrong ratio therefore
costs a split and not a truncation.

The probe measures the ratio once per model, which turns the character budget into a real
token figure without putting a tokenizer in the hot path.

`mxbai-embed-large` accepts 2,816 characters, which is about 1,000 tokens at its measured
ratio of 2.82 (704 at the flat 4), and the default of 256 tokens is well inside that. The probe exists because a default of 768 tokens (3,072
characters) truncated every full-size chunk on that model.

### Chunk sets: a corpus can be cut several ways at once

Chunk size, overlap, boundary mode and the embedding model belong to a **chunk set**, not
to the corpus. A corpus owns content, sources and visibility; a set owns a vector space and
a strategy, and a corpus can carry several over exactly the same documents.

```
corpus "library"          content, sources, who can read it
  ├── set "default"       embeddinggemma, 256/32, language-aware     ← search lands here
  └── set "fine"          embeddinggemma, 128/16, heading context
```

Sets are addressed as `corpus:set`. An unqualified name means the default set, which is
what an agent that has never heard of sets will send.

This is what makes changing the embedding model safe. A collection's name encodes the model
and its dimensionality, so a different model is a different vector space. Re-embedding
a three-book corpus was measured at roughly twenty minutes on CPU Ollama. Editing in place
would mean twenty minutes of half-populated results, so instead:

1. add a set on the new model, which backfills in the background
2. the live set keeps serving search throughout
3. promote when it is complete; promotion is one `UPDATE` and the only moment search changes
4. drop the old set

Promoting a half-built set is precisely the outage that building it separately prevents, so
`promote` answers `409` for a set that:

- is unavailable, because its last pass could not reach or walk a source;
- has files still to index, with their number;
- has not finished a pass over every source of the corpus. A pass lists files one source at a
  time, so before the first list and between two sources nothing is pending. A pass that is
  cancelled, fails or cannot reach a source does not count, and one with files that failed does;
- has not started and finished one since the corpus's newest source was added. For a set last
  indexed by 0.11.0 or earlier the end of its last pass without embedding failures counts, because no start was recorded;
- has failed files and a chunk count of zero.

`sources_covered_utc` on the set records the pass, and the set's `promoteBlocker` in the API gives
the reason. A set with some failed files can be promoted, and so can a set that has finished a pass
while a refresh is queued or running, unless the refresh has a file pending in it. Adding a set with
`makeDefault: true` makes it the default at once, without these checks. They also do not see a source
whose filters changed since the set's last pass: let the refresh finish before promoting.

It is also the natural home for "the same document, chunked two ways". That worked before
only by duplicating the corpus, which duplicated its grants and its sources along with it.

### Embedding providers

A chunk set names a **provider** and a **model**. Ollama is configured by default and
needs nothing; OpenAI and Azure OpenAI are opt-in. Compose forwards only the variables
`docker-compose.yml` lists, so a provider is configured in `docker-compose.override.yml`,
under `services.dexicon.environment`, and its key is kept in `.env`:

```yaml
services:
  dexicon:
    environment:
      DEXICON__EMBEDDING__PROVIDERS__openai__KIND: OpenAI
      DEXICON__EMBEDDING__PROVIDERS__openai__APIKEYENVVAR: OPENAI_API_KEY
      DEXICON__EMBEDDING__PROVIDERS__openai__MODELS__0: text-embedding-3-small
      OPENAI_API_KEY: ${OPENAI_API_KEY}
```

```
# .env
OPENAI_API_KEY=…
```

An Azure OpenAI provider takes `KIND: AzureOpenAI` and an `ENDPOINT` in the same way.

The configuration names **the environment variable** holding the key (`APIKEYENVVAR`).
Configuration files get committed; environment variables do not. `ApiKey` can be set
directly for a deployment that injects configuration from a secret store, and is never
logged. The catalogue records only which provider a set uses. A database row holding an API
key cannot be backed up casually, and Dexicon's backup instructions direct the operator to
copy the catalogue.

A provider that is configured but missing its credential is reported as such in the
Embedding models screen and in `/api/embedding-providers`.

The model travels as a **per-call argument**, never bound into a client at startup. Chunk
sets choose models at runtime, so anything resolved from configuration at boot, including
keyed DI, cannot see a set created after startup. See
[D-22](decisions.md#d-22-the-embedding-model-is-a-per-call-argument).

The collection name also carries the provider, as in
`dexicon__ollama__nomic-embed-text__768`, because two providers can serve a model of the
same name and those are not the same vectors.

A chunk set's only framing setting is title context: the template comes from the model's profile each time a file is embedded
and each time a query is sent. Each set does record the document template it was embedded with, with `{title}` written as `none`, at its first
check and when a full pass or a rebuild replaces every vector (under the condition that records the model, below),
and a set whose record differs from the template the profile gives now is listed in the health report and the
health panel ([D-47](decisions.md#d-47-a-chunk-set-records-the-document-template-it-was-embedded-with)). Saving a new or changed profile queues a rebuild, which records the new template
when it finishes. A built-in entry added by an upgrade queues nothing, and the report is for that case. The query
template is not recorded: it changes what a search sends, not what is stored.

A name does not identify weights either. `ollama pull` on a tag that has moved replaces the
model under the name, and a hosted model can change under a stable id. Each chunk set
therefore stores the model's answer to one fixed sentence and compares it with a fresh
answer before a pass embeds into the set and every six hours
([D-46](decisions.md#d-46-a-chunk-set-records-what-its-model-answers-to-a-fixed-sentence)). A set whose model now answers differently is listed in the
health report and the health panel. The pass is not stopped; a full pass or a rebuild
re-embeds every file and, when none is left on the vectors of an earlier pass, records the current model.

Listing, pulling and deleting models is separate from embedding, and only local providers
support it. You cannot pull a model into OpenAI; its catalogue is a fixed list, configured
rather than discovered.

### Knowing a model's limits, without indexing anything

`POST /api/embedding-models/probe` measures what a model accepts (abridged: the response also carries `provider`, `model`,
`tookMs` and a `summary`):

```json
{ "dimensions": 768, "maxInputChars": 11776, "truncatesSilently": true,
  "recommendedChunkChars": 7850, "recommendedChunkTokens": 1843, "contextTokens": 2048,
  "charsPerToken": 2.82, "embedCalls": 27 }
```

The probe needs the `admin` scope: it makes two dozen calls to the provider, which for a hosted one
use the server's own credentials, and it saves the result as the model's measurement, which sets
the chunk budget of every chunk set on that model.

`charsPerToken` is measured with **the model's own tokenizer**, not estimated. Ollama
returns `prompt_eval_count` on an embed call, so the probe embeds three samples (prose,
dense code, and punctuation-heavy structured text) and divides. A provider that reports
no token counts gets `null`, and callers keep the estimate rather than inventing a
measurement.

Measured on the three models here:

| model | chars/token | accepts |
|---|---|---|
| `nomic-embed-text` | 2.82 | 11,776 chars |
| `embeddinggemma` | 3.80 | 11,776 chars |
| `mxbai-embed-large` | 2.82 | **2,816 chars** |

Each is below the 4 the chunker uses for a model that has not been probed. With a
measurement, the chunker converts with the measured figure (above).

This exists because of the EPUB failure above: a truncating model returns a perfectly good
vector for the part it read, so nothing downstream could tell that most of the book was
missing.

Truncation is silent but **empirically visible**: embed a text, then embed the same text
with distinctive content appended. If the tail was read, the vector moves. If it did not,
the vector is unchanged. Bisecting on that finds the real limit in about two dozen short
calls, with no documentation to trust and nothing indexed.

Measured on this stack, both `nomic-embed-text` and `embeddinggemma` accept about 11,776
characters of English prose, or 2,048 tokens, and **truncate without error** beyond it. Where the provider reports tokens, the recommended chunk size is 90% of the
measured context (`CodeChunker.UsableContext`), held to between 64 and 8,192 tokens, the range a chunk set accepts; where it does not, it is two thirds of the
measured characters divided by the characters-per-token estimate. The measurement is in
characters of prose and the model counts tokens: code, minified output and CJK reach the same
token limit in far fewer characters, which the margin absorbs.

### Meaning, not just budget

Chunk size exists because of the embedding model's context window. Everything else here
exists because a chunk that ends mid-thought retrieves badly regardless of how well it
fits. Each is per-set. In a new corpus title context is on and the others are off, and a new set
takes each from the corpus's default set.

**Title context.** Each chunk is embedded with the title of its file, in the place the model's document template has for
one (`{title}`). Of the built-in templates only those of `embeddinggemma` and `embeddinggemma-2` have it, and with a
template that has no `{title}` the option changes nothing. The title is the file name without its extension for a PDF, Word, PowerPoint, EPUB or HTML
file, and the path for any other file (`DocumentTitle`). A title over 200 characters loses its start. Commit history has no
titles, whatever the set says. Stored text stays verbatim, as with heading context.

A new corpus has it on. A new set takes it from the corpus's default set, and has it on when that set was made before the option
existed. Sets made before then keep embedding without titles until the option is turned on for them, which queues a refresh. Where the
model's template has `{title}`, it embeds every file of the set again, except commits ([D-60](decisions.md#d-60-new-chunk-sets-embed-each-file-under-its-title)).

**Heading context.** The heading trail, such as `Data model > Point payload > Storage
budget`, is prepended to the text that is *embedded*, so a chunk's vector carries the section it came
from. Stored text stays verbatim: it is what search returns, what `get_context` stitches,
and what a `dexicon://` resource read reconstructs a file from, and prepending would insert
lines the file never had. Heading context applies to Markdown files, the only format whose
headings are detected.

The trail and the `section` label are resolved per line, up front, and read at the line a
chunk starts on. Reading a running cursor when a chunk is emitted looks equivalent but is
not: the accumulator fills *past* a boundary before backing up to it, so the cursor is ahead
of the chunk being flushed, and the overlap rewind moves the next chunk's start back without
winding back the heading the scan had reached. This labelled chunks with a heading from
further down the file, which is worse than no label, because retrieval then places them under
a section they are not in. Only the trail was resolved per line when heading context was
added. `section` was read from the cursor until it was changed to match. Measured on the 16
files of `docs/` before that change (267 chunks at 768 tokens, 100 overlap and 3.8 characters
per token), 24.0% carried the heading in effect at their first line, 42.3% the next section's
heading, 26.2% a heading from inside the chunk and 7.5% a heading above the first line that
was no longer in effect. The last group comes from the rewind reading a fence delimiter a
second time, which inverts the fence state: 3 of its 20 chunks took a comment inside a fenced
block for a heading.

`section` is therefore the heading above `start_line`, not the section most of the chunk
belongs to. On the same files 65% of chunks hold a heading after their first line, and in 61%
the heading at the first line covers under half of the chunk.

**Unit-aware boundaries.** Page for PDF, chapter for EPUB, slide for PPTX. These *force* a
split rather than offering a place for one: under the usual rule a chapter shorter than the
budget would be absorbed into the next. The cost falls to the caller: a document of very
short pages yields short chunks.

**Sections.** A git-history document names its message, stat and diff, and the chunker treats each section's first
line as it does a unit's: a chunk ends there however little it holds, and no overlap is carried across. The set does
not choose this, because a chunk that holds two sections cannot be searched as either
([git-history sources](#git-history-a-repositorys-commits)). The cost is the same as for units: a short section is a
short chunk, and a commit with a one-line message and a three-line stat is two small chunks.

**Sentence-aware splitting.** When a split lands inside a line, cut at a sentence rather
than a word. A terminator counts only when followed by a space, so `e.g.` and `3.14` do not
end a sentence. The backup window is half the budget, not the eighth a word search uses:
with the narrow window it never fired.

**Custom boundaries.** The `custom` mode with your own regex, compiled at the request that
sets it rather than part-way through a job an hour later.

> **Not implemented: LLM-driven chunking.** Asking a model where the meaningful seams are is
> the obvious next step. It needs a decision about which model curates and what it costs per
> document, since a 400-page book is hundreds of calls. That is a product question rather
> than a missing function. The seam is `ChunkOptions`: a strategy that needs a model is a new flag
> and a new branch, not a rewrite.

### Size decides *when* to split; a boundary decides *where*

The chunker fills to the size budget, then **backs up to the most recent boundary inside
the buffer**. A chunk holds as many whole members or paragraphs as fit and does not end
mid-thought. With no boundary in the buffer, it splits where it is.

The first implementation split at *every* boundary, which made `chunk_size` dead
configuration in every mode but `none`: blank-line mode on prose emitted one chunk per
paragraph, a **252-character mean against a 3,072-character budget**, and corpora
configured 768 and 256 tokens produced byte-identical output. Chunks that small retrieve
badly.

Five regression tests pin the corrected behaviour, the load-bearing one being that a
smaller `chunk_size` produces more chunks.

**A boundary is only used when it leaves a chunk of usable size**, at least twice the
overlap. Backing up assumes a boundary near the fill point, and prose interleaved with code
listings breaks that: a blank line early, then eleven thousand characters of listing with
none. Backing up to the early boundary emits a fraction of a chunk, and the overlap rewind
will not go back past the previous start, so the next chunk begins **one line later** and
repeats most of it.

A PDF of prose around code listings came out as **1,051 chunks averaging 388 characters**
where about 73 were intended. The EPUB of the same book, whose extractor emits no blank
lines, produced 61: the formats agreed on content to within 4% and disagreed on chunking by
seventeen times, producing fifteen times the vectors, embedding cost and storage for
near-duplicate fragments too small to carry their own context.

The threshold is the **overlap**, not a fraction of the budget. Twice the overlap is what
guarantees the start advances after the rewind. Tying it to the budget would override an
explicit boundary, since a custom pattern or a markdown heading is a request to split at
that point. A set with no overlap has no stall to prevent, so the rule then rejects only a
zero-length chunk.

### Documents: unit-aware overlapping

A chunk set with unit-aware boundaries on (off by default) splits at each page of a PDF,
slide of a PPTX or chapter of an EPUB first, then size-chunks within the unit. A Markdown
heading is not a unit: under `boundary_mode: language-aware` (above) it is a preferred place
to cut, which the chunker backs up to when the budget fills, and it never forces a split.
`page` / `section` are carried into the payload so a citation can say *"p. 34"* rather than
*"chunk 87"*.

### Defaults

| Setting | Default | Reasoning |
|---|---|---|
| `chunk_size` | 256 tokens | Measured. Scored on whether the returned text contains the answer rather than on which file ranked first, 256 answered 0.527 of 55 questions against 0.291 for 768 at a 1,500-character budget, converging at 6,000. A smaller chunk points at a narrower part of a document and more of them fit a caller's budget. See [D-31](decisions.md#d-31-a-chunk-is-an-index-entry-and-the-model-decides-how-big-it-can-be) and its amendment. |
| `chunk_overlap` | 32 tokens | ~13%, the same share of the chunk the previous default was, so the size moved and this did not. The same measurement found nothing to gain from more: 0.527 with no overlap against 0.473 with 100, which is 29 answers against 26 and therefore noise. |
| `boundary_mode` | `language-aware` | The reason to run this over grep is chunks that mean something. |

A chunk size is set in tokens and enforced in characters, converted at the model's measured
characters-per-token ratio, or 4 where the model has not been probed (see the section on
the ratio, above). Exact tokenization would mean shipping the model's tokenizer per model;
the conversion removes a whole dependency. Chunk size is a target, not a contract.

### Symbol extraction

A lightweight per-language regex pass pulls declared names (types, functions, methods) in
the chunk into `symbols[]`, indexed as a keyword. This makes `symbol:TokenService` filtering
cheap. Patterns exist for C#, TypeScript, JavaScript, Python, Go, Rust and Java (`LanguageMap.Symbols`); a chunk of any other
language has no symbols. It is **not** a parser: it will miss declarations, and these documents state that
rather than implying call-graph fidelity.

## Embedding

- Provider: Ollama by default, OpenAI and Azure OpenAI where configured, over
  `Microsoft.Extensions.AI` abstractions (`IEmbeddingGenerator`, built per provider by
  `EmbeddingGeneratorFactory`), so another provider is a registration, not a rewrite.
- Batched: `DEXICON__EMBEDDING__BATCHSIZE` chunks per request (default 32; `docker-compose.yml` does not forward it, so
  it is set in `docker-compose.override.yml` as for a provider), with at most
  `DEXICON__EMBEDDING__MAXCONCURRENCY` requests in flight per provider across all jobs
  (default 4).
- An Ollama request times out after 2 minutes (`DEXICON__OLLAMA__TIMEOUT`). A request that fails, whichever the
  provider, is retried twice (`DEXICON__OLLAMA__MAXRETRIES`), waiting about 500 ms and then 1 s, each with up to 250 ms of
  jitter.
- A chunk that still fails after the retries fails its **file**, not the scan: the file is
  recorded `failed` with the reason, the pass continues with the next file, and the job
  ends `degraded`. Nothing pauses the job and no retry time is reported. The file's hash is
  not written, so the next scan retries it. One oversized chunk must never be
  able to starve the rest of a repository.

### Model choice

Pinned per chunk set at creation. Candidates, all available through Ollama:

| Model | Dims | Size | Use for |
|---|---|---|---|
| `embeddinggemma` | 768 | ~620 MB | **Default.** Won both sweeps, with the best mean MRR on documents and on code. |
| `mxbai-embed-large` | 1024 | ~670 MB | Close behind, and took the single best code configuration. Accepts only 2,816 characters, about 1,000 tokens at its measured 2.82 characters per token. A chunk set's size is capped at 90% of a model's measured context, and a chunk the provider refuses is split; the default of 256 tokens is well inside it. |
| `nomic-embed-text` | 768 | ~300 MB | About half the download. Mid on documents, last on code by a clear margin. |
| `qwen3-embedding:0.6b` | 1024 | ~1.5 GB | Strongest general quality per VRAM; 32k context; multilingual. Not yet swept. |
| `bge-m3` | 1024 | ~2.2 GB | Long documents (8k context). Not yet swept. |

The default is `embeddinggemma` because it is the only model that led on *both* corpora
([benchmarks](benchmarks.md)), by 0.025 mean MRR on documents and 0.075 on code. Its first
download is twice the size of `nomic-embed-text`, which is the argument against it and was
judged the weaker one.

This is the default for *new* corpora only. An existing chunk set records its own model and
keeps it, so changing this reindexes nothing.

## Sparse encoding

Computed in-process, no model: lowercase, split on non-alphanumerics, additionally split
`camelCase` / `PascalCase` / `snake_case` / `kebab-case` into their parts **while keeping
the original token**, drop stopwords, then emit `{ term_hash: weight }`. A query's weight for
a term is its count in the query. A chunk's weight is its count `tf` saturated as
`tf * (k1 + 1) / (tf + k1)` with `k1 = 1.2` (`SparseEncoder.EncodeDocument`): 1 stays 1, 2
becomes 1.375, 12 becomes 2, and no count reaches 2.2.

The identifier splitting matters for code: a query for "token refresh" should reach
`TokenService.RefreshAsync`. Qdrant applies the IDF component itself because the sparse
vector index is declared `modifier: idf`, so Dexicon never has to maintain corpus
statistics. A chunk's keyword score is the sum, over the terms it shares with the query, of
the query's count of the term, the term's IDF and the chunk's saturated weight of the term.
Qdrant's `idf` modifier multiplies each query weight by
ln((N − df + 0.5) / (df + 0.5) + 1), for N points of which df hold the term: the IDF BM25 uses.
The saturated weight is the BM25 term-frequency curve, so a term repeated in a chunk adds less
with each repetition. A chunk's length does not change its weights, which is BM25 with `b` = 0.

Every chunk point carries the payload field `sparse_weighting` with the value `saturated`
([03](03-data-model.md#point-payload)). Chunks stored before it existed hold raw counts and
lack the field. `SparseWeightingBackfillService` converts them at start: it scrolls the chunks
without the field, reading only the `sparse` vector, and writes the saturated values and the
field back in place, with no embedding and no file read. Until it has finished, an unmarked
chunk keeps raw counts, so it can score higher on the keyword side than a marked one (a term
that occurs once scores the same either way). A sparse vector that already holds a value that
is not a whole number counts as saturated and only gets the field. In single precision the
saturation of a count gives a whole number only for 1, which stays 1, so a vector whose counts
were all 1 is the same saturated or raw: if a start ends after the vector write of a page and
before its field write, the next start saturates such a vector again and changes nothing. Both
writes of a page go in one Qdrant batch, and both apply only to points still without the field.
If a point of the page was deleted since the scroll (the indexer replaced its file's chunks),
Qdrant answers NotFound for the whole batch, having rewritten the other points of the page
(measured on Qdrant 1.21) and not set the field. The backfill then reads back which ids of the page still exist and
sends the page again for those, with the same saturated values, up to three sends in all.
On a copy of one instance's Qdrant data (686,212 chunks in two collections, Qdrant 1.21, no indexer
running) the backfill took 50.2 minutes, about 13,700 chunks a minute. Its log total, 688,523 points selected, is 2,311
higher than the points in the copy; the cause is not known
([benchmarks](benchmarks.md#keyword-weighting-title-framing-and-a-reranker-2026-12-24)).

Term hashing is a stable 32-bit hash of the term; collisions are rare enough to
be noise and the alternative is a vocabulary to version.

## Incremental refresh

```
for each discovered file:
    hash = sha256(content)
    if catalog.hash == hash      -> skip          (unchanged)
    if catalog.hash != hash      -> delete chunks by (chunk set, source, file_path), re-chunk, re-embed
    if not in catalog            -> chunk, embed
after the walk:
    for each catalog file not seen -> delete its chunks and its row
    write hashes only for files that fully succeeded
```

Two properties this buys:

- A refresh over an unchanged tree makes **zero** embedding calls.
- A failed file is retried next time, because its hash was never recorded, unless the failure
  was in the file's own content ([below](#a-file-the-last-pass-finished-with-is-not-read-again)).

The hash above is the **chunking fingerprint**, not the content hash alone:

```
sha256(blob | chunk_size | chunk_overlap | chars_per_token | boundary_mode | custom_pattern
       | unit_aware | sentence_aware | heading_context
       | embedding_provider | embedding_model | task_templates
       | extractor_version | chunker_version)
```

`chunk_size` and `chunk_overlap` are the effective values, after the cap at 90% of the
model's measured context (`CorpusIndexer.ChunkingFingerprint`).

Everything that determines what ends up in Qdrant is in it, apart from the file's path, which gives the title: a renamed
file is embedded again. It is computed **per chunk set**. Two sets over the same blob get different fingerprints and independent vectors, which
is what allows several chunkings of one document, including two sets on different models,
mid-migration, in two different collections.

### A file the last pass finished with is not read again

Comparing a fingerprint needs the file's content, so an unchanged tree still cost a read of
every byte, a hash, a cached-text load and a comparison per file on every refresh. Over the
workspace library that was about 3.6 minutes of reading per ten-minute tick, measured from
the job history.

`file_chunk_states.settled_for` is a hash of the file's size, its modified time as the walk
saw them, and the chunking settings (the fingerprint of an empty content hash, which carries
the extractor and chunker versions, and for a Markdown file its own chunker version; for a `.jsonl` file taken as a
transcript, the name of that extractor, since the size and time cannot show that a file which was text has become one). A pass that finds the same key on a file's row skips
it: the file is not read, hashed or compared. A document (PDF, DOCX, PPTX, EPUB or HTML) is
not opened at all, except that the walk reads the first 64 KB of a `.jsonl` file to tell a transcript from other data. Any other file is still opened by the walk, which reads its first 8 KB for
a NUL byte before the key is compared, so for those files, code among them, a pass saves the
full read and the hash and keeps one short read. The key is written when the pass reaches an
outcome that reading the same bytes again would repeat:

| Outcome | Key written |
|---|---|
| Indexed | yes |
| Empty (no extractable text) | yes |
| Failed because the file's own content cannot be read (a PDF with no trailer or that the parser rejects, an encrypted or malformed EPUB, a DOCX or PPTX that will not parse) | yes |
| Failed because of something that may not recur (embedding service down, I/O error, out of memory, extractor deadline) | no, so the next pass retries |

A file that was indexed and has become unreadable loses its earlier chunks before the failure
is settled, as a file that has become empty does. If they cannot be removed the row stays
unsettled and the next pass tries again.

The skip does not distinguish these: a row with a matching key is left alone, and `status`
says which it is. A failure is final only when the extractor says so, by throwing
`UnreadableDocumentException`; a plain `ExtractionFailedException` is retried. A parser's
error wrapped by the extractor is classified by walking its cause chain, and an I/O error,
refused permission, out-of-memory or timeout anywhere in it makes the failure retryable.

Every pass that touches a row clears the key, and the passes that settle it set it again, so
a code path that forgets to settle costs a read and nothing else. A change of size or
modified time, of a chunking setting, of the extractor version or of the chunker version
(for a Markdown file, of the Markdown chunker version) changes the key. A `Full` or `Rebuild` job ignores the key and reads everything. Uploads
and git commits have no file to stat and are keyed by what settles their text.

A key written for a file whose bytes change without changing size or modified time is not
detected. Files copied with their timestamps preserved to the same size are the case; a full
pass finds them.

Scheduling: on demand (UI button, `index_refresh` MCP tool), plus one optional interval for
every corpus, `DEXICON__INDEXING__REFRESHMINUTES` (`DEXICON_INDEXING_REFRESHMINUTES` in
`.env`), default 0 (off). The first tick is one interval after the service starts. At each tick `ScheduledRefreshService`
queues a refresh for every corpus that has no job in flight. There is no filesystem watcher: polling is more reliable
over bind mounts, particularly on Windows hosts and WSL2.

## Job semantics

A corpus has at most one running job: the corpus lease excludes a second, and
`WorkScheduler` does not start an item whose corpus already has one running. Across corpora
the scheduler runs up to `MaxConcurrentCorpora` incremental passes at once (default 4),
`MaxConcurrentRebuilds` full or rebuild passes (default 1) and `MaxConcurrentSweeps`
discovery sweeps (default 2), each type against its own slots. Queuing a refresh for a
corpus and chunk set that already has one queued returns the existing job id instead of
creating a second job, and a queued full or rebuild pass covers a refresh requested behind
it. A running job is never joined, because it has already taken its list of sources.

Job kinds: `full` (every file, ignoring fingerprints and settle keys), `refresh`
(incremental, the default) and `rebuild` (a full pass for one chunk set, used to backfill a
new set while the live set keeps serving). Deletes are synchronous and are not jobs. A job is `queued`, then `running`, and
ends `succeeded`, `degraded` (a file failed to embed, or a source could not be read), `failed` or `cancelled`. Extraction
is also bounded across all jobs, by `MaxConcurrentExtractions` (default 4).

Progress is reported after each embedding batch and, between files, once a second (a
workspace pass also reports every 25 files). It is streamed on `GET /api/events` (SSE),
with a ping every 20 seconds. Each subscriber has a buffer of 64 reports and the oldest is
dropped when it fills. The UI shows phase, processed and total counts, chunks written and
the current file.

### When the catalogue cannot be written

A job records how it ended with one catalogue write, and that write can fail. A full data
disk once refused every write for about four minutes. The jobs in flight logged their
failure and could not save it, so their rows stayed `running`, and the lease on each corpus
stayed named for its job. Their corpora read `indexing`, which the scheduled refresh skips,
so it passed over them until the container was restarted.

Whether a corpus or a chunk set is indexing is no longer stored
([D-37](decisions.md#d-37-indexing-is-read-not-stored)), so a job that stops cannot leave it
set.

- **Indexing is read from the jobs and the lease.** A corpus reads `indexing` while a job is
  queued for it, or is running with the lease on the corpus still renewed. A job that is
  working renews its lease every 30 seconds, and a lease lapses two minutes after its last
  renewal, so a job that stopped stops counting without anything noticing. A job that names a
  chunk set covers that set, and one that names none covers every set of the corpus. The row
  holds only the outcome of the last pass (`ready`, `degraded` or `unavailable`), which a job
  that stops leaves as it was. The API, the scheduled refresh and the health endpoint's active
  job all use the same reading. The search note starts from it, and also asks whether a pass has
  covered every source of the set and whether this one has started on a file
  ([06](06-mcp-surface.md)).
- **The job retries its own save.** Five attempts, waiting 1, 2, 4 and 8 seconds between
  them. A fault shorter than that is recorded as usual, and the log says which attempt
  landed.
- **After the last attempt** the worker logs `Gave up recording the outcome of job …` with
  what the catalogue still holds, read back from it, and the exception reaches the worker
  as before. The row then reads `running`. It stops counting once the lease lapses, so the
  corpus is refreshed by the next scheduled tick, or by a refresh requested by hand, which
  waits for the lease to lapse. The row stays until the next start, which marks every
  job that reads `queued` or `running` failed, since the queue is in memory and nothing will
  run them. A `queued` row counts as work, so that is what clears it.

A job that fails before it starts, because taking the lease raised an error, is recorded
`failed` with that error, and its corpus is left as it was. If the catalogue refuses that
write too, the row stays `queued` until the next start.

A job that loses its lease while it runs, because a renewal was refused or another pass took
the corpus, records how it ended and does not write the corpus or its sets: whoever holds the
corpus now writes them, and if nobody does, the row keeps the last pass's outcome.
