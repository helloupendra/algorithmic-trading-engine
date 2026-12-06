/**
 * Strategy Lab — which expression box the reference panel writes into: the
 * last one the owner clicked. Each box hands the editor its element (for the
 * caret), a way to set its value, and its name for the panel to confirm with.
 */

import { createContext, useContext } from 'react'

export interface InsertTarget {
  el: HTMLInputElement
  apply: (value: string) => void
  /** "Long setup, row 2". */
  label: string
}

export const InsertTargetContext = createContext<(target: InsertTarget) => void>(() => {})

export function useInsertTarget(): (target: InsertTarget) => void {
  return useContext(InsertTargetContext)
}
