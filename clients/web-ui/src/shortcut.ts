/** Elements that take typed characters, so a "/" aimed at them is text. */
const TYPING = 'input, textarea, select, [contenteditable]:not([contenteditable="false"])';

/**
 * A choice list, or a dialog, that was opened over the page. Radix draws both outside the screen that opened them. A
 * panel marked `data-non-modal` leaves the page in use, so it does not count.
 */
const OVERLAY = '[role="dialog"]:not([data-non-modal]), [role="alertdialog"], [role="listbox"], [role="menu"]';

/**
 * Whether a "/" should move focus to the query box.
 *
 * It should not while the focus is in a field (a "/" is then a character of a path or a query), while a dialog or a choice
 * list is open (focus is meant to stay in it), or when the key carries a modifier, which belongs to the browser.
 * `isContentEditable` is not used because jsdom does not implement it.
 */
export function slashFocusesSearch(e: KeyboardEvent, doc: Document = document): boolean {
  if (e.key !== '/' || e.ctrlKey || e.metaKey || e.altKey || e.defaultPrevented) return false;
  const focused = doc.activeElement;
  if (focused?.closest(TYPING)) return false;
  if (doc.querySelector(OVERLAY)) return false;
  return true;
}
