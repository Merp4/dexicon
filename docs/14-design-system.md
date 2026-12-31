# Design system inventory

This page lists the design tokens, components, patterns and checks that the web UI uses, with the file each one is
defined in. [08 UI](08-ui.md) describes the screens and the reasons for individual decisions; this page collects the
parts that every screen shares. The counts in [Measured consistency](#measured-consistency) were taken on 2026-12-31 at
commit `be08e6b3`.

Each section is marked **portable** or **Dexicon**. Portable parts state a choice that another application could adopt
unchanged, such as the rule that status colours are never accents. Dexicon parts depend on this application's stack
(React, Tailwind v4, shadcn) or its domain (corpora, jobs, chunk sets).

## Layers

| Layer | Where it is defined | Status |
|---|---|---|
| Colour, radius and font tokens | `clients/web-ui/src/index.css` | Defined as CSS custom properties. |
| Theme, mode, accent and density | `index.css`, `src/lib/appearance.ts`, `src/Appearance.tsx` | Defined and stored in the browser. |
| Spacing and type scale | Tailwind v4 defaults | Not chosen or written down by the project. |
| Library components | `src/components/ui/*` | shadcn code, kept as its CLI writes it. |
| Application components | `src/ui.tsx` | Defined, with the reason for each in its doc comment. |
| Patterns | [08 UI](08-ui.md), comments in `ui.tsx` | Written per screen, collected below. |
| Content rules | None | No rules for on-screen text are written down in this repository. |
| Checks | `src/ui.test.tsx`, `src/DialogErrors.test.ts` | Some patterns are tested; see [Checks](#checks). |

## Foundations

### Colour tokens (portable roles, Dexicon values)

All colours are `oklch` values defined on `:root` and redefined for dark mode. Components refer to the roles below and
never to a colour value. A search of the 34 non-test `.tsx` files in `src` found no hex, `rgb()`, `hsl()` or `oklch()`
literal and no Tailwind palette class such as `bg-red-500`.

| Token | Role |
|---|---|
| `--bg` | Page background. |
| `--surface` | Panels, cards, dialogs and popovers. |
| `--surface-2` | Raised or muted areas inside a surface, and hover backgrounds. |
| `--border` | Borders and input outlines. |
| `--text` | Body text. |
| `--text-dim` | Secondary text, hints and captions. |
| `--accent` | The accent colour: primary buttons, the current choice, focus rings. |
| `--accent-soft` | The fill behind a current choice. |
| `--on-accent` | Text on an accent or danger fill. |
| `--ok`, `--warn`, `--danger` | Fills and borders for success, warning and error. |
| `--ok-text`, `--warn-text`, `--danger-text`, `--accent-text` | The same meanings at a lightness that text can use. |
| `--mark-bg`, `--mark-text` | Highlighted search matches. |

Each status colour has two tokens. The fill tokens are tuned for a 12% tint and a 40% border; as text they measured
between 2.95:1 and 4.24:1 against the 4.5:1 that 12px text needs, so text uses the `-text` tokens. The measurement is
recorded in a comment in `index.css`.

Search matches use amber (`--mark-*`) because the accent already marks defaults and the item in use.

### Mode, theme, accent and density (portable choices, Dexicon values)

The four appearance settings are stored in `localStorage` and applied as attributes on the root element.

| Setting | Attribute | Values (the first is the default) | Storage key |
|---|---|---|---|
| Mode | `data-theme` | auto, light, dark | `dexicon.theme` |
| Theme | `data-palette` | default, slate, midnight, blue, teal, green, red, plum, sepia, contrast | `dexicon.palette` |
| Accent | `data-accent` | blue, indigo, violet, pink, teal, brown, slate, ink | `dexicon.accent` |
| Density | `data-density` | comfortable, compact | `dexicon.density` |

- **Mode.** Auto follows `prefers-color-scheme`. `color-scheme` is set to match the chosen mode, so the browser draws
  scrollbars, the caret and autofill in the same mode as the app.
- **Themes.** Blue, teal, green, red and plum mix a hue into the page, surface and border colours through `--tint-h`
  and `--tint-on`. Slate, midnight, sepia and contrast replace the surface and text colours outright. Every theme has a
  light and a dark form. No theme changes the accent or the status colours.
- **Accents.** Each accent is a hue (`--accent-h`), a chroma factor for light and dark (`--accent-k`, `--accent-k-dark`)
  and a lightness for light and dark (`--accent-l`, `--accent-l-dark`). No accent is red, amber or green, because those
  hues mean error, warning and success.
- **Density.** Compact sets `--spacing` from Tailwind's 0.25rem to 0.22rem, which scales padding, gaps and control
  heights. Text size does not change.

### shadcn token mapping (Dexicon)

shadcn components use names such as `bg-card`, `text-muted-foreground` and `border-input`. An `@theme inline` block in
`index.css` maps those names onto the tokens above, so a component added with `npx shadcn add` uses Dexicon's colours in
both modes. shadcn's `accent` is its hover surface and maps to `--surface-2`; Dexicon's `--accent` maps to shadcn's
`primary`.

| shadcn name | Dexicon token |
|---|---|
| `background`, `foreground` | `--bg`, `--text` |
| `card`, `popover` | `--surface` |
| `primary`, `primary-foreground` | `--accent`, `--on-accent` |
| `secondary`, `muted`, `accent` | `--surface-2` |
| `muted-foreground` | `--text-dim` |
| `destructive` | `--danger` |
| `success`, `warning` | `--ok`, `--warn` |
| `border`, `input` | `--border` |
| `ring` | `--accent` |

### Radius (Dexicon values)

`--radius-sm` 5px, `--radius-md` 7px, `--radius-lg` 10px, `--radius-xl` 14px. The `.card` class uses 10px.

### Typography (portable rules, Dexicon values)

- **Fonts.** `--font-sans` is the system UI stack. `--font-mono` is `ui-monospace`, then Cascadia Code, JetBrains Mono and
  Consolas. The `.mono` class applies it; `.dim` applies `--text-dim`.
- **Sizes.** The type scale is Tailwind's. The views used `text-xs` 152 times, `text-sm` 78, `text-lg` 10, `text-base` 6
  and `text-xl` once. Badges use 0.72rem, which is the one size outside the scale.
- **Headings.** Every screen has one `h1` of class `m-0 text-lg`, and sections are `h2` of class `text-base`. Search's
  `h1` is `sr-only`, and the sign-in screen's is `text-xl`. Three panels use `h3` at `text-sm`.

### Spacing and sizing (Dexicon)

Spacing uses Tailwind's scale, built on `--spacing`. Controls are 36px high (`h-9`): `Input`, `Select`, `MultiSelect`
and `Segmented` all use it. The views contain 35 arbitrary sizes, of 25 different values, such as `max-w-[680px]` and
`min-w-[220px]` ([Measured consistency](#measured-consistency)).

### Icons (Dexicon)

Icons come from `lucide-react`. Icons given a size in the views are 12px, 14px or 16px (`size-3`, `size-3.5`,
`size-4`), and an icon next to text is `aria-hidden`.

### Motion (portable)

- Things animate only when they appear: dialogs fade and scale in, banners and notices fade and slide in by a few
  pixels, and progress bars ease their width. Nothing animates on a route change.
- Durations are 150ms to 300ms. `ui.tsx` uses 200ms for `ErrorBanner` and `Notice`.
- With `prefers-reduced-motion: reduce`, every animation and transition takes 0.01ms. Animations are shortened rather
  than removed because a dialog's exit animation that never runs would leave the dialog on screen.

### Focus and pointer (portable)

- Components from `src/components/ui` draw their own 3px focus ring. Everything else gets a 2px accent outline with a
  2px offset from `:focus-visible:not([data-slot])`, so no control draws both.
- Buttons, labels for a control, checkbox labels and file inputs use the pointer cursor, set once in `index.css`.
  Disabled controls keep `cursor-not-allowed`.

## Components (Dexicon)

Screens import controls from `src/ui.tsx`, never from `src/components/ui` directly; a search found no other file that
imports from `components/ui`. Each component in `ui.tsx` can only be built with its styling, so a field or button cannot
be left unstyled by a missing class.

Class names are joined with `cn` from the npm package `cn`, which shadcn publishes as a replacement for `clsx` plus
`tailwind-merge`. Since shadcn's September 2026 release, `shadcn add` writes `import { cn } from "cn"` into each component
and installs the package, so the files in `src/components/ui` keep that import unedited. `src/lib/utils.ts` re-exports the
same function for the path that `components.json` names. A project that still uses `clsx` and `tailwind-merge` can switch
with `npx shadcn migrate cn`.

| Component | What it is for |
|---|---|
| `Button` | Actions. `variant` is `default` (a secondary action), `primary` (the one confirming action on a screen), `danger`, `ghost` or `secondary`. Size defaults to `sm`. |
| `Chip` | One of a row of choices, with the current one in the accent. It sets `aria-pressed` only when the caller has not given it a radio role or `aria-current`. |
| `Segmented` | A choice of one of a few options, drawn as one control. It is a radio group: one tab stop, and the arrow keys move between options. |
| `Tabs` | The screens of one section. Each tab has its own address; Left and Right move and wrap, Home and End go to the ends. |
| `CardButton` | A whole card that is one click target. |
| `Field` | A label, a control and an optional hint. The hint is linked with `aria-describedby`, so it is read as a description and not as part of the name. |
| `Input`, `Select`, `MultiSelect` | Text input, a single choice in a themed popover, and a multiple choice whose first item means "none". |
| `CheckField` | A checkbox with its label and a hint. |
| `Section` | A `fieldset` with a legend, for related fields in a form. |
| `Badge` | A short status label in one of five tones. |
| `Notice` | A message that is not an error, in one of the five tones, with an icon chosen by the tone. |
| `ErrorBanner` | A failure, in the server's words, with `role="alert"`. |
| `Empty` | An empty state with a title, a hint saying what to do next, and an optional action. |
| `Modal` | Every dialog. It returns focus to the element that opened it, or to the opener of the dialog it was opened from. |
| `Spinner`, `CopyButton` | Loading indicator, and a button that copies text and shows "Copied" for 1.5 seconds. |

### Tones (portable)

The application has five meanings for colour: `neutral`, `ok`, `warn`, `danger` and `accent`. `Badge` and `Notice` use
the same five. Each tone is drawn from one token through `color-mix` (40% border and 12% fill on a badge, 45% border and
8% fill on a notice), so a theme change updates the text, border and fill together. On a notice only the icon is
coloured, and the body text stays at the page colour.

`stateTone` maps the API's states onto tones:

| Tone | States |
|---|---|
| `ok` | ready, succeeded, indexed |
| `accent` | indexing, running, queued, pending |
| `warn` | degraded, skipped, empty |
| `danger` | failed, unavailable, cancelled |
| `neutral` | any other state |

Degraded has its own tone so that a job that is running without making progress does not look like one that is
working.

## Patterns (portable)

- **Confirmation.** Every confirmation is a `Modal`. `window.confirm` is not used; a search found no call to it.
- **Errors in a dialog.** A dialog shows its own failures at its top and stays open, because the page's banner is
  hidden under the dialog's overlay. `ErrorBanner` scrolls itself into view when a message arrives.
- **Errors on a page.** A failed search stays above the results until another search starts. A failed read of the
  corpus list shows on every screen until a read succeeds. Other failures go to the page banner, which clears on
  navigation. Messages quote the server; none says "Something went wrong".
- **Messages that are not errors.** Use `Notice`. It is a polite live region (`role="status"`) by default, and
  `alert` only when the caller asks for it.
- **Empty states.** Use `Empty`, with a hint that says what to do next.
- **Choices.** Use `Segmented` for one of a few options, `Select` for one of many, `MultiSelect` for any number, and
  `Chip` for a row where the current item is highlighted.
- **Times.** The server stores and returns UTC. The browser converts to local time in `ui.tsx` only
  (`relativeTime`, `localTime`), and reads a timestamp with no zone as UTC.
- **Headings.** One `h1` per view, sections as `h2`, as listed under [Typography](#typography-portable-rules-dexicon-values).
- **Keyboard.** `/` focuses search and `Esc` closes a dialog or popover.

## Checks

| Check | What it covers |
|---|---|
| `src/ui.test.tsx` | Controls render as real elements; `primary`, default and `danger` buttons get distinct variants; `Chip` sets the right ARIA for toggles, radios and navigation; `Chip` has a dark-mode class for every background it overrides; `Field` names a control by its label and describes it by its hint; an unknown state is not coloured as an error; `Notice` is polite by default, takes its colour from its tone and keeps body text at the page colour; `Tabs` keyboard handling. |
| `src/DialogErrors.test.ts` | Every component that renders a `Modal` shows its own failures. It reads the source of every `.tsx` file, so a new dialog is checked without a new test. Exemptions are listed in the test with a reason. |
| Contrast | The default theme with the blue accent was measured in both modes by walking every view; the result is a comment in `index.css`. Other themes and accents were calculated from their values. No script or test in the repository repeats either measurement. |

The following have no check: raw colours or palette classes in components, imports that bypass `ui.tsx`, heading
classes, arbitrary sizes, and what screens look like (there are no screenshot tests).

## Measured consistency

Taken on 2026-12-31 at `be08e6b3` over the 34 non-test `.tsx` files in `clients/web-ui/src`.

| Measure | Result |
|---|---|
| Hex, `rgb()`, `hsl()` or `oklch()` literals | 0 |
| Tailwind palette colour classes | 0 |
| Files that import `components/ui` other than `ui.tsx` | 0 |
| `window.confirm`, `alert` or `prompt` calls | 0 |
| Token references with `var(--…)` in `.tsx` files | 75, across 14 tokens; most are `--accent` (14), `--danger-text` (13) and `--danger` (11) |
| `h1` classes | 10 of 12 are `m-0 text-lg`; one is `sr-only` (Search), one `text-xl` (sign-in) |
| Arbitrary sizes and spacings such as `w-[220px]` | 35 uses of 25 values; the most common is `h-[24px]` (6) |

## Gaps

- The spacing and type scales are Tailwind's defaults and have not been chosen or documented as the project's own.
- Contrast is not measured by any script, and no other theme or accent has been checked across the views.
- No check stops a raw colour, a palette class or an import from `components/ui` being added to a screen.
- No check fails on a class name that generates no CSS, such as `bg-` of a token the theme defines only for text.
- There are no screenshot or visual regression tests.
- Flows that cross screens, such as creating a corpus and then searching it, are not described anywhere.
- The rules for on-screen text are not in the repository.

## What could move to a shared design system

Other applications are planned to adopt these choices. The portable parts could then move to a repository of their own: the token
roles and the split between fill and text tokens, the five tones and the rule that no accent uses a status hue, the
appearance settings, the motion, focus and pointer rules, the patterns above, and the content rules. Token values could
then be kept in one source file and generated as CSS for this UI and as a theme for other toolkits. The components, the
shadcn mapping and the state-to-tone table stay with Dexicon.
