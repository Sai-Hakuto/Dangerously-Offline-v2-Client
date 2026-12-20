// Keyboard focus inside the launcher's modals (Modal in App.tsx): Tab and Shift+Tab wrap inside the open sheet.
// Kept in its own module so the rule is unit-tested without a browser (focus.test.ts, `node --test`).

/** What counts as a Tab stop inside a modal (disabled controls and tabindex="-1" sheets are skipped). */
export const FOCUSABLE = 'button:not(:disabled), input:not(:disabled):not([type="hidden"]):not([hidden]), select:not(:disabled), textarea:not(:disabled), a[href], [tabindex]:not([tabindex="-1"])';

/** Tab / Shift+Tab inside an open modal: the element to focus instead of the browser's choice, or null to let the browser move on.
 *  `items` are the modal's Tab stops in DOM order; `current` is the focused one, or null when focus is outside them (the sheet itself,
 *  the page behind). Wraps from the last to the first stop (and back); from outside it enters at the first (or, going back, the last). */
export function trapFocusTarget<T>(items: readonly T[], current: T | null, back: boolean): T | null {
  if (items.length === 0) return null;
  const i = current === null ? -1 : items.indexOf(current);
  if (i < 0) return back ? items[items.length - 1] : items[0];
  if (back && i === 0) return items[items.length - 1];
  if (!back && i === items.length - 1) return items[0];
  return null;
}
