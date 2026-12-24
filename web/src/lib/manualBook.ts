/**
 * The manual book is a run with no script behind it: it holds the orders
 * placed by hand and the legs carried overnight, and stays open for good.
 */

/** "running" for a script; the manual book runs nothing. */
export function activeWord(isManualBook: boolean | undefined): string {
  return isManualBook ? 'open book' : 'running'
}

/** A script is started; the manual book is opened, by the first order placed by hand. */
export function startedWord(isManualBook: boolean | undefined): string {
  return isManualBook ? 'opened' : 'started'
}

/**
 * Whether an active run's card offers Stop. Never on the manual book: with no
 * script there is nothing to stop, and with positions in it the button would
 * sell the whole book at once, beside each position's own Square off.
 */
export function stopOffered(run: { canControl: boolean; isManualBook: boolean | undefined }): boolean {
  return run.canControl && !run.isManualBook
}
