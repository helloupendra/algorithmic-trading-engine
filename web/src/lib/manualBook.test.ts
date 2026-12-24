import { describe, expect, it } from 'vitest'
import { activeWord, startedWord, stopOffered } from './manualBook'

describe('the manual book on a run card', () => {
  it('offers Stop on a script, to whoever may control it', () => {
    expect(stopOffered({ canControl: true, isManualBook: false })).toBe(true)
    expect(stopOffered({ canControl: true, isManualBook: undefined })).toBe(true)
    expect(stopOffered({ canControl: false, isManualBook: false })).toBe(false)
  })

  it('never offers it on the manual book: nothing runs there', () => {
    expect(stopOffered({ canControl: true, isManualBook: true })).toBe(false)
  })

  it('does not call the manual book running', () => {
    expect(activeWord(true)).toBe('open book')
    expect(activeWord(false)).toBe('running')
    expect(activeWord(undefined)).toBe('running')
    expect(startedWord(true)).toBe('opened')
    expect(startedWord(false)).toBe('started')
  })
})
