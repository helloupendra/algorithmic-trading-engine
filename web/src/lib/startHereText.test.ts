import { describe, expect, it } from 'vitest'

import { START_TEXT, monthYear } from './startHereText'

/** Every path to a value: "q1", "stopSteps", "types.liquid.why". */
function shape(value: unknown, path = ''): Record<string, string> {
  if (Array.isArray(value)) return { [path]: `array of ${value.length}` }
  if (typeof value === 'function') return { [path]: `function of ${value.length}` }
  if (value !== null && typeof value === 'object')
    return Object.assign({}, ...Object.entries(value).map(([k, v]) => shape(v, path ? `${path}.${k}` : k)))
  return { [path]: typeof value }
}

/** Every piece of text, with any function called on sample values. */
function texts(value: unknown): string[] {
  if (typeof value === 'string') return [value]
  if (Array.isArray(value)) return value.flatMap(texts)
  if (typeof value === 'function') return [String((value as (...a: unknown[]) => unknown)('₹1,000', '₹2,000', '₹3,000', '₹4,000', '₹5,000'))]
  if (value !== null && typeof value === 'object') return Object.values(value).flatMap(texts)
  return []
}

describe('Start here in both languages', () => {
  it('has the same keys, lists of the same length and functions of the same arity', () => {
    expect(shape(START_TEXT.hi)).toEqual(shape(START_TEXT.en))
  })

  it('has every word in both', () => {
    for (const lang of ['en', 'hi'] as const) {
      for (const t of texts(START_TEXT[lang])) {
        expect(t.trim()).not.toBe('')
        expect(t).not.toMatch(/undefined|NaN|\[object/)
      }
    }
  })

  it('explains the five fund types Start here can name', () => {
    expect(Object.keys(START_TEXT.en.types).sort()).toEqual([
      'balanced-advantage',
      'conservative-hybrid',
      'index-nifty-50',
      'liquid',
      'short-duration',
    ])
    for (const lang of ['en', 'hi'] as const) {
      for (const type of Object.values(START_TEXT[lang].types)) {
        expect(type.why.length).toBeGreaterThanOrEqual(2)
        expect(type.why.length).toBeLessThanOrEqual(3)
        expect(type.wrong).not.toBe('')
      }
    }
  })

  it('writes Hinglish in the Roman alphabet', () => {
    // Devanagari is U+0900 to U+097F.
    expect(texts(START_TEXT.hi).filter((t) => /[ऀ-ॿ]/.test(t))).toEqual([])
  })

  it('says the plain things the page promises', () => {
    expect(START_TEXT.en.education).toBe('Education from AMFI/SEBI investor guidance and past data. Not personal advice.')
    expect(START_TEXT.en.fundsRule).toContain('Direct plan, Growth, at least 5 years old, lowest yearly cost first')
    expect(START_TEXT.en.lineAfter('₹12,000', 'Nifty 50 index fund')).toBe('After that, put the full ₹12,000 in the Nifty 50 index fund.')
    expect(START_TEXT.en.savesAbout('₹15,000')).toBe('So you save about ₹15,000 a month.')
    expect(START_TEXT.en.q4Ready).toBe('Your emergency money is ready, so everything you can invest goes to your goal.')
    expect(START_TEXT.hi.q4Ready).toBe('Aapka emergency paisa ready hai, isliye poora paisa aapke goal mein jayega.')
    expect(START_TEXT.en.q4NotReady).toContain('half of what you can invest first builds your emergency money in a liquid fund')
    expect(START_TEXT.en.whyAsk).toBe('Why we ask:')
    expect(START_TEXT.hi.whyAsk).toBe('Kyun pooch rahe hain:')
    expect(START_TEXT.en.months(1)).toBe('1 month')
    expect(START_TEXT.hi.months(35)).toBe('35 mahine')
  })

  it('never ranks or tells the reader what to buy', () => {
    const banned = /\b(best|recommend\w*|top pick|you should|should buy|buy)\b/i
    for (const lang of ['en', 'hi'] as const) expect(texts(START_TEXT[lang]).filter((t) => banned.test(t))).toEqual([])
  })
})

describe('monthYear', () => {
  it('writes a date as its month and year', () => {
    expect(monthYear('2019-07-01')).toBe('July 2019')
    expect(monthYear('2016-01-01')).toBe('January 2016')
  })

  it('leaves anything else as it came', () => {
    expect(monthYear('soon')).toBe('soon')
  })
})
