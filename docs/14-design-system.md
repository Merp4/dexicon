# Design system inventory

This page lists the design tokens, components, patterns and checks that the web UI uses, with the file each one is
defined in. [08 UI](08-ui.md) describes the screens and the reasons for individual decisions; this page collects the
parts that every screen shares. The counts in [Measured consistency](#measured-consistency-dexicon) were taken on 2026-12-31 at
commit `be08e6b3`. Paths below are under `clients/web-ui/src` unless they say otherwise.

Each section's heading says whether it is **portable** or **Dexicon**; under Foundations, each subsection's heading says it. A portable section states a choice that another
application could adopt unchanged, such as the rule that status colours are never accents. A Dexicon section depends on
this application's stack (React, Tailwind v4, shadcn) or its domain (corpora, jobs, chunk sets).

## Layers (Dexicon)

| Layer | Where it is defined | Status |
|---|---|---|
| Colour, radius and font tokens | `design-system/tokens.css` | They are CSS custom properties, in a copy of the shared design system (see [Shared design system](#shared-design-system-portable)). |
| Theme, mode, accent and density | `design-system/tokens.css`, `lib/appearance.ts`, `Appearance.tsx` | The choices are stored in the browser and applied as attributes. |
| Spacing and type scale | Tailwind v4 defaults | The project has not chosen or written down its own. |
| Library components | `components/ui/*` | They are shadcn's code, kept as its CLI writes it. |
| Application components | `ui.tsx` | Most have a doc comment giving the reason for their design; `Spinner`, `Input`, `Empty` and `CopyButton` have none. |
| Patterns | [08 UI](08-ui.md), comments in `ui.tsx` | They are written per screen and collected below. |
| Content rules | [08 UI](08-ui.md#accessibility-and-polish) | Two rules are written down: empty states say what to do next, and errors quote the server's message. |
| Checks | Tests listed under [Checks](#checks-dexicon) | Some patterns are tested. |

## Foundations

### Colour tokens (portable roles, Dexicon values)

All colours are `oklch` values defined on `:root` and redefined for dark mode. Application components refer to the
roles below and not to colour values: a search of the 34 `.tsx` files in `src` outside `components/ui`, `test/` and the
test files found no hex, `rgb()`, `hsl()` or `oklch()` literal and no Tailwind palette class such as `bg-red-500`. The
shadcn files in `components/ui` are not covered by that search; they use `bg-black/50` for the dialog overlay and
`text-white` on danger fills.

| Token | Role |
|---|---|
| `--bg` | It colours the page background. |
| `--surface` | It colours panels, cards, dialogs and popovers. |
| `--surface-2` | It colours raised or muted areas inside a surface, and hover backgrounds. |
| `--border` | It colours borders and input outlines. |
| `--text` | It colours body text. |
| `--text-dim` | It colours secondary text, hints and captions. |
| `--accent` | It colours primary buttons, the current choice and focus rings. |
| `--accent-soft` | It fills the background behind a current choice. |
| `--on-accent` | It colours text on an accent fill. shadcn's danger button uses `text-white` instead. |
| `--ok`, `--warn`, `--danger` | They colour fills and borders for success, warning and error. |
| `--ok-text`, `--warn-text`, `--danger-text`, `--accent-text` | They colour text in those meanings, at a lightness that text can use. |
| `--mark-bg`, `--mark-text` | They colour highlighted search matches. |

Each status colour has two tokens. The fill tokens are tuned for a 12% tint and a 40% border; as text they measured
between 2.95:1 and 4.24:1 against the 4.5:1 that 12px text needs, so text uses the `-text` tokens. The measurement is
recorded in a comment in `design-system/tokens.css`. Two components still use `--accent` as text: the current `Chip` and the selected
`Segmented` option (`ui.tsx`).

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
  light and a dark form. No theme changes the accent fill or the status colours. Every theme other than the default
  lowers the lightness of accent text in light mode (`--accent-text-l` from 48% to 41%), so it stays readable on the
  darker panels.
- **Accents.** Each accent is a hue (`--accent-h`), a chroma factor for light and dark (`--accent-k`, `--accent-k-dark`)
  and a lightness for light and dark (`--accent-l`, `--accent-l-dark`). No accent is red, amber or green, because those
  hues mean error, warning and success.
- **Density.** Compact sets `--spacing` from Tailwind's 0.25rem to 0.22rem, which scales padding, gaps and control
  heights. Text size does not change.

### shadcn token mapping (Dexicon)

shadcn components use names such as `bg-card`, `text-muted-foreground` and `border-input`. An `@theme inline` block in
`design-system/tokens.css` maps those names onto the tokens above, so a component added with `npx shadcn add` uses Dexicon's colours in
both modes. shadcn's `accent` is its hover surface and maps to `--surface-2`; Dexicon's `--accent` maps to shadcn's
`primary`.

| shadcn name | Dexicon token |
|---|---|
| `background`, `foreground` | `--bg`, `--text` |
| `card`, `popover` | `--surface` |
| `primary`, `primary-foreground` | `--accent`, `--on-accent` |
| `secondary`, `muted`, `accent` | `--surface-2` |
| `muted-foreground` | `--text-dim` |
| `destructive`, `destructive-foreground` | `--danger`, `--on-accent` |
| `success`, `warning` | `--ok`, `--warn` |
| `border`, `input` | `--border` |
| `ring` | `--accent` |

### Radius (Dexicon values)

`--radius-sm` is 5px, `--radius-md` 7px, `--radius-lg` 10px and `--radius-xl` 14px. The `.card` class uses 10px.

### Typography (portable rules, Dexicon values)

- **Fonts.** `--font-sans` is the system UI stack. `--font-mono` is `ui-monospace`, then Cascadia Code, JetBrains Mono and
  Consolas. The `.mono` class applies it; `.dim` applies `--text-dim`.
- **Sizes.** The type scale is Tailwind's. The application components used `text-xs` 152 times, `text-sm` 78,
  `text-lg` 10, `text-base` 6 and `text-xl` once. Badges use 0.72rem, which is the one size outside the scale.
- **Headings.** Every screen has one `h1` of class `m-0 text-lg`, and sections are `h2` of class `text-base`. Search's
  `h1` is `sr-only`, and the sign-in screen's is `text-xl`. Three panels use `h3` at `text-sm`.

### Spacing and sizing (Dexicon)

Spacing uses Tailwind's scale, built on `--spacing`. Text inputs, selects, the `MultiSelect` trigger and `Segmented` are
`h-9`, 36px at comfortable density. `Button` defaults to size `sm`, which is `h-8` (32px). Compact density scales both:
`h-9` becomes about 31.7px.

The application components contain 35 arbitrary padding, margin, gap, width, height and size values, of 25 different
values, such as `max-w-[680px]` and `min-w-[220px]` ([Measured consistency](#measured-consistency-dexicon)). Arbitrary radii,
grid columns and text sizes are not in that count.

### Icons (Dexicon)

Icons come from `lucide-react`. Icons given a size in the views are 12px, 14px or 16px (`size-3`, `size-3.5`,
`size-4`), and an icon next to text is `aria-hidden`.

### Motion (portable)

- Dialogs fade and scale in and out, and the select popover does the same. Banners and notices fade and slide in by a
  few pixels. Progress bars ease their width, and hover colours and chevrons transition. The spinner and the loading
  pulse loop. Nothing animates on a route change.
- Animations that run once take 150ms to 300ms. `ui.tsx` uses 200ms for `ErrorBanner` and `Notice`. The spinner and the
  pulse loop on Tailwind's own timings.
- With `prefers-reduced-motion: reduce`, every animation and transition takes 0.01ms. Animations are shortened rather
  than removed because a dialog's exit animation that never runs would leave the dialog on screen.

### Focus and pointer (portable)

- Components from `components/ui` carry `data-slot`, so the outline below does not apply to them. The button, input,
  checkbox and select trigger draw a 3px ring and the dialog's close button a 2px ring. A select item shows focus with
  a background, and the dialog itself draws no focus indicator.
- Other elements get a 2px accent outline with a 2px offset from `:focus-visible:not([data-slot])` in `design-system/base.css`.
  The rule is in the base layer, so an element's `outline-none` or `outline-hidden` and its `rounded-*` class override
  it. Elements without `data-slot` that draw their own ring show only the ring: the `Segmented` options, `Tabs`,
  `CardButton`, the `MultiSelect` trigger and options in `ui.tsx`, and controls in `ChunkSets.tsx`, `CorpusDetail.tsx`
  and `SearchFilters.tsx`. Links in text keep the outline.
- In forced colours (Windows contrast themes) the browser removes `box-shadow`, so rings are not drawn. An unlayered
  `@media (forced-colors: active)` rule in `design-system/base.css` draws a 2px `Highlight` outline on every focused element,
  including `data-slot` ones. Focus stays in the text box of a `SuggestInput`, so its active suggestion, which is marked
  by background, also gets a 2px `Highlight` outline in forced colours (`forced-colors:` classes in `SuggestInput.tsx`).
- Forced colours also remove the background and shadow that mark the chosen option of `Segmented`, and draw every tab's
  border, so both controls in `ui.tsx` have `forced-colors:` classes. In forced colours every option has a 2px border,
  `Highlight` on the chosen one and `Canvas` on the others, inside the focus outline. Only the selected tab's border is
  drawn, in `Highlight`, and tabs drop `-mb-px` so that they do not cover the tab list's own border. Every line in
  `FileViewer.tsx` has a 4px left border in forced colours, `Highlight` on hit lines and `Canvas` on the others, so hits
  form a continuous bar without moving the line numbers. The fill of `ProgressBar.tsx` is `Highlight`, and its track has
  a `CanvasText` outline so the bar's length shows.
- Buttons, labels for a control, checkbox labels and file inputs use the pointer cursor, set once in `design-system/base.css`. Native selects, `summary`, and checkbox, radio and date inputs
  use it too. The
  disabled checkbox and select trigger from `components/ui` show `cursor-not-allowed`. The `Button` and `Input` from
  `components/ui` ignore the pointer when disabled (`pointer-events-none`), so the input's `cursor-not-allowed` class
  never shows. Plain disabled buttons, such as those in `WorkspacePicker.tsx`, show `not-allowed`
  from `design-system/base.css`; a plain disabled input, such as the file input in `ConfigUpload.tsx`, shows the
  default arrow.

## Components (Dexicon)

Screens build their controls from `ui.tsx`. No application file other than `ui.tsx` imports from `components/ui`. There are
exceptions to building every control from `ui.tsx`: the views contain 13 plain `<button>` and `<input>` elements, such
as the file input in `ConfigUpload.tsx` and four in `WorkspacePicker.tsx`; `SuggestInput` is a control defined
outside `ui.tsx`; and `HealthDots.tsx` imports a Radix popover directly. Each component in `ui.tsx` can only be built
with its styling, so a field or button made from it cannot be left unstyled by a missing class.

Class names are joined with `cn` from the npm package `cn`, which shadcn publishes as a replacement for `clsx` plus
`tailwind-merge`. Since shadcn's September 2026 release, `shadcn add` writes `import { cn } from "cn"` into each component
and installs the package, so the files in `components/ui` keep that import unedited. `lib/utils.ts` re-exports the same
function for the path that `components.json` names. A project that still uses `clsx` and `tailwind-merge` can switch
with `npx shadcn migrate cn`.

| Component | What it is for |
|---|---|
| `Button` | It performs an action. `variant` is `default` (a secondary action), `primary` (the one confirming action on a screen), `danger`, `ghost` or `secondary`. The size defaults to `sm`. |
| `Chip` | It shows one of a row of choices, with the current one in the accent. It sets `aria-pressed` only when the caller has not given it a radio role or `aria-current`. |
| `Segmented` | It offers one of a few options as a single control. It is a radio group: one tab stop, and the arrow keys move between options. |
| `Tabs` | It switches between the screens of one section. Each tab has its own address; Left and Right move and wrap, and Home and End go to the ends. |
| `CardButton` | It makes a whole card one click target. |
| `Field` | It shows a label, a control and an optional hint. The hint is linked with `aria-describedby`, so it is read as a description and not as part of the name. |
| `Input`, `Select`, `MultiSelect` | They take text, one choice in a themed popover, or any number of choices, where the first item means none. |
| `CheckField` | It shows a checkbox with its label and a hint. |
| `Section` | It groups related fields of a form in a `fieldset` with a legend. |
| `Badge` | It shows a short status label in one of five tones. |
| `Notice` | It shows a message that is not an error, in one of the five tones, with an icon chosen by the tone. |
| `ErrorBanner` | It shows a failure in the server's words, with `role="alert"`. |
| `Empty` | It shows an empty state with a title, an optional hint and an optional action. Some screens also use it while loading. |
| `Modal` | It draws every dialog. It returns focus to the element that opened it, or to the opener of the dialog it was opened from. |
| `Spinner`, `CopyButton` | The spinner shows that something is loading. The copy button copies text and shows "Copied" for 1.5 seconds. |

### Tones (portable)

The application has five meanings for colour: `neutral`, `ok`, `warn`, `danger` and `accent`. `Badge` and `Notice` use
the same five. Each coloured tone has a fill token, mixed with `color-mix` into the border and the fill (40% border
and 12% fill on a badge, 45% border and 8% fill on a notice), and a `-text` token for a badge's text and a notice's
icon. A theme change updates all of them together. `neutral` uses
the border, muted and dim-text tokens directly. On a coloured notice only the icon is coloured and the body text stays
at the page colour; a neutral notice has dim body text.

`stateTone` maps the API's states onto tones:

| Tone | States |
|---|---|
| `ok` | ready, succeeded, indexed |
| `accent` | indexing, running, queued, pending |
| `warn` | degraded, skipped, empty |
| `danger` | failed, unavailable, cancelled |
| `neutral` | any other state |

Degraded is shown in the warning tone and not in the running tone, so that a job that is running without making
progress does not look like one that is working.

## Patterns (portable)

- **Confirmation.** Every confirmation is a `Modal`. `window.confirm` is not used; a search found no call to it.
- **Errors in a dialog.** A dialog shows its own failures at its top and stays open, because the page's banner is
  hidden under the dialog's overlay. `ErrorBanner` scrolls itself into view when a message arrives.
- **Errors on a page.** A failed search stays above the results until another search starts. A failed read of the
  corpus list shows on every screen until a read succeeds. Several panels show their own failures in place, among them
  the chunk set panels, Settings, the configuration export and import, set comparison, the search filters and the
  workspace picker. Other failures go to the page banner, which clears on navigation. Most messages about a failed request quote the server; the list of files in `JobCounts.tsx` shows fixed text instead.
- **Messages that are not errors.** Use `Notice`. It is a polite live region (`role="status"`) by default, and
  `alert` only when the caller asks for it.
- **Empty states.** Use `Empty`, with a hint that says what to do next. Two empty states have no hint (the Approvals history
  and a filtered document list on a corpus page), and neither has the failed corpus list on Corpora.
- **Choices.** Use `Segmented` for one of a few options, `Select` for one of many, `MultiSelect` for any number, and
  `Chip` for a row where the current item is highlighted.
- **Times.** The server stores and returns UTC. `ui.tsx` converts to local time (`relativeTime`, `localTime`) and reads a
  timestamp with no zone as UTC. Four places handle dates outside it: the configuration download names its file by the
  browser's date, the Access page compares a key's expiry with `new Date(...)` directly, and the Approvals list and
  `corporaList.ts` sort by `Date.parse` of the server's timestamps.
- **Headings.** One `h1` per screen, sections as `h2`, as listed under [Typography](#typography-portable-rules-dexicon-values).
- **Keyboard.** `/` focuses search and `Esc` closes a dialog or popover.

## Checks (Dexicon)

| Check | What it asserts |
|---|---|
| `ui.test.tsx` | Inputs and selects render as real controls; `primary`, default and `danger` buttons get distinct variants; `Chip` sets the right ARIA for toggles, radios and navigation, and has a dark-mode class for every background it overrides; `Field` names a control by its label and describes it by its hint; an unknown state is not coloured as an error; `Notice` is polite by default, takes its colour from its tone and keeps body text at the page colour; `Tabs` handles the keyboard. |
| `DialogErrors.test.ts` | It reads the source of every `.tsx` file. Each component that renders a `Modal` must render an `ErrorBanner` and must not mention the page's `onError` handler. The Access page is excluded as a page, and dialogs that make no request of their own, such as the chunk set `ConfirmModal`, are exempt with a stated reason. It does not check that the banner receives the error. |
| `Modal.test.tsx` | A dialog is named by its title, hides the rest of the page, closes on Escape and from its close button, moves focus into itself and returns focus to its opener. |
| `Segmented.test.tsx` | The control works as a radio group. |
| `SearchShortcut.test.tsx` | `/` focuses the query box, except in text fields, selects, editable content and while a dialog or list is open. |
| `Appearance.test.tsx` | The four settings are restored, applied and remembered, an unknown stored value is ignored, and a default sets no attribute. |
| `ChunkSets.test.tsx` | Deleting a chunk set asks in a dialog, and `window.confirm` is not called. |
| Contrast | No test exists. The default theme with the blue accent was measured in both modes by walking every view; the result is a comment in `design-system/tokens.css`. Other themes and accents were calculated from their values. |

The following have no check: raw colours or palette classes in components, imports that bypass `ui.tsx`, heading
classes, arbitrary sizes, and what screens look like (there are no screenshot tests).

## Measured consistency (Dexicon)

Taken on 2026-12-31 at `be08e6b3` over the 34 application component files: the `.tsx` files in `clients/web-ui/src`
outside `components/ui` and `test/`, excluding test files. There are 42 non-test `.tsx` files in all.

| Measure | Result |
|---|---|
| Hex, `rgb()`, `hsl()` or `oklch()` literals | 0 |
| Tailwind palette colour classes | 0 |
| Files other than `ui.tsx` that import from `components/ui` | 0 |
| `window.confirm`, `alert` or `prompt` calls | 0 |
| Token references with `var(--…)`, comments excluded | 74, across 14 tokens; most are `--accent` (14), `--danger-text` (13) and `--danger` (11) |
| `h1` classes | 10 of 12 are `m-0 text-lg`; one is `sr-only` (Search), one `text-xl` (sign-in) |
| Arbitrary padding, margin, gap, width, height and size values | 35 uses of 25 values; the most common is `min-h-[24px]` (6) |

## Gaps (Dexicon)

- The spacing and type scales are Tailwind's defaults and have not been chosen or documented as the project's own.
- Contrast is not measured by any script, and no other theme or accent has been checked across the views.
- No check stops a raw colour, a palette class or an import from `components/ui` being added to a screen.
- No check fails on a class name for which Tailwind generates no CSS, such as a misspelt utility.
- There are no screenshot or visual regression tests.
- Flows that cross screens, such as creating a corpus and then searching it, are not described anywhere.
- Only two rules for on-screen text are written down.

## Shared design system (portable)

The tokens, themes, accents, density, dark mode, the shadcn colour mapping and the base rules (color-scheme, reduced
motion, pointer cursors, focus outlines and print colours) are shared with other applications. `design-system/tokens.css`
and `design-system/base.css` are copies, each with a first line naming the commit it was copied from; they are changed
at their source and copied in again, not edited here. To ask for a change, open an issue in this repository. `index.css` imports them and keeps Dexicon's own `.card`, `.dim`
and `.mono`. The components, `lib/appearance.ts`, the state-to-tone table, the patterns and the rules for on-screen text
stay in this repository.
