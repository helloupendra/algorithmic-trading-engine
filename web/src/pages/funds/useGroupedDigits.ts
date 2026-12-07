/**
 * An amount box that groups its digits the Indian way as they are typed
 * ("150000" → "1,50,000", lib/startHere.ts groupDigits), with the caret put
 * back after the same digit once the text is regrouped, so typing in the
 * middle of a number does not throw it to the end. Start here's amount boxes
 * and the calculators' rupee boxes use it.
 */

import { useLayoutEffect, useRef, type ChangeEvent } from 'react'
import { digitsBefore, groupDigits } from '../../lib/startHere'

export function useGroupedDigits(text: string) {
  const ref = useRef<HTMLInputElement>(null)
  const caret = useRef<number | null>(null)
  useLayoutEffect(() => {
    const el = ref.current
    if (caret.current == null || !el) return
    let pos = 0
    for (let seen = 0; pos < el.value.length && seen < caret.current; pos++) if (/\d/.test(el.value[pos])) seen++
    caret.current = null
    el.setSelectionRange(pos, pos)
  }, [text])

  /** The box's new text, grouped; call it from onChange. */
  const regroup = (e: ChangeEvent<HTMLInputElement>): string => {
    caret.current = digitsBefore(e.target.value, e.target.selectionStart)
    return groupDigits(e.target.value)
  }

  return { ref, regroup }
}
