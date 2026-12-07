import { describe, expect, it } from 'vitest'

import { START_TEXT, monthYear, monthsBetween, shortMonthYear, type TypeFacts } from './startHereText'

const FACTS: TypeFacts = {
  fall: '−21.8%',
  g10: '11.2%',
  liquidG10: '6.1%',
  niftyG10: '13.2%',
  niftyFall: '−37.9%',
  costLow: '0.10%',
  costHigh: '0.20%',
  backMonths: 8,
}
const NO_FACTS: TypeFacts = {
  fall: null,
  g10: null,
  liquidG10: null,
  niftyG10: null,
  niftyFall: null,
  costLow: null,
  costHigh: null,
  backMonths: null,
}

/** Every path to a value: "q1", "stopSteps", "types.liquid.why". */
function shape(value: unknown, path = ''): Record<string, string> {
  if (Array.isArray(value)) return { [path]: `array of ${value.length}` }
  if (typeof value === 'function') return { [path]: `function of ${value.length}` }
  if (value !== null && typeof value === 'object')
    return Object.assign({}, ...Object.entries(value).map(([k, v]) => shape(v, path ? `${path}.${k}` : k)))
  return { [path]: typeof value }
}

/** Every piece of text, with any function called on sample values: words, and numbers for the ones that count (months, years, days). */
function texts(value: unknown): string[] {
  if (typeof value === 'string') return [value]
  if (Array.isArray(value)) return value.flatMap(texts)
  if (typeof value === 'function') {
    const fn = value as (...a: unknown[]) => unknown
    const words = String(fn('₹1,000', '₹2,000', '₹3,000', '₹4,000', '₹5,000'))
    return /NaN/.test(words) ? [String(fn(48, 60, 72))] : [words]
  }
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
        // With every figure known: three reasons; with none, the reasons that need no figure, never a gap.
        expect(type.why(FACTS).filter((w) => w != null)).toHaveLength(3)
        const bare = type.why(NO_FACTS).filter((w) => w != null)
        expect(bare.length).toBeGreaterThanOrEqual(2)
        for (const text of [...type.why(FACTS), ...bare, type.wrong(FACTS), type.wrong(NO_FACTS)]) {
          if (text == null) continue
          expect(text.trim()).not.toBe('')
          expect(text).not.toMatch(/null|undefined|NaN/)
        }
      }
    }
  })

  it('takes every figure about a type from its past figures, none written in', () => {
    for (const lang of ['en', 'hi'] as const) {
      const types = START_TEXT[lang].types
      expect(types.liquid.why(FACTS).join(' ')).toContain('−21.8%')
      expect(types.liquid.wrong(FACTS)).toContain('11.2%')
      expect(types.liquid.wrong(FACTS)).toContain('13.2%')
      expect(types['short-duration'].why(FACTS).join(' ')).toContain('6.1%')
      expect(types['conservative-hybrid'].why(FACTS).join(' ')).toContain('−37.9%')
      expect(types['balanced-advantage'].why(FACTS).join(' ')).toContain('−21.8%')
      expect(types['index-nifty-50'].why(FACTS).join(' ')).toContain('0.10%')
      expect(types['index-nifty-50'].why(FACTS).join(' ')).toContain('0.20%')
      expect(types['index-nifty-50'].why(FACTS).join(' ')).toContain('8')
      // No percent appears in a sentence unless a figure put it there.
      for (const type of Object.values(types)) {
        for (const text of [...type.why(NO_FACTS), type.wrong(NO_FACTS)]) if (text) expect(text).not.toMatch(/\d+\.\d+%/)
      }
    }
  })

  it('tells the typical fall as a story in rupees', () => {
    const en = START_TEXT.en
    expect(`${en.fallStory('Jan 2020', 'Mar 2020', '₹62,052')} ${en.fallBack('Nov 2020')}`).toBe(
      'From Jan 2020 to Mar 2020, a typical fund of this type fell from ₹1,00,000 to ₹62,052. It was back by Nov 2020.',
    )
    expect(en.fallStory('Jun 2019', 'Jun 2019', '₹99,840')).toBe('In Jun 2019, a typical fund of this type fell from ₹1,00,000 to ₹99,840.')
    expect(en.middleHalf('9.1%', '12.4%', 5)).toBe('The middle half of the funds grew between 9.1% and 12.4% a year over the last 5 years.')
    expect(en.loanFirst).toBe('Pay this off first. It costs 18–40% a year, more than any fund has grown.')
    expect(en.lineMinimum).toBe('Start with ₹500, the smallest SIP most funds take.')
    expect(en.fallBackDays(1)).toBe('It was back the next day.')
    expect(en.fallBackDays(15)).toBe('It was back 15 days later.')
    expect(en.duration(35)).toBe('35 months')
    expect(en.duration(420)).toBe('35 years')
    expect(START_TEXT.hi.duration(420)).toBe('35 saal')
    expect(en.replayLine('₹1,44,000', '₹1,08,000', '31 December 2015')).toBe('Put in ₹1,44,000; worth ₹1,08,000 on 31 December 2015.')
  })

  it('writes Hinglish in the Roman alphabet', () => {
    // Devanagari is U+0900 to U+097F.
    expect(texts(START_TEXT.hi).filter((t) => /[ऀ-ॿ]/.test(t))).toEqual([])
  })

  it('says the plain things the page promises', () => {
    expect(START_TEXT.en.education).toBe('Education from AMFI/SEBI investor guidance and past data. Not personal advice.')
    expect(START_TEXT.en.fundsRule).toContain('Direct plan, Growth, at least 5 years old, no lock-in, lowest yearly cost first')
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
    expect(shortMonthYear('soon')).toBe('soon')
  })

  it('writes the short month for the fall story', () => {
    expect(shortMonthYear('2020-03-23')).toBe('Mar 2020')
    expect(shortMonthYear('2020-11-05')).toBe('Nov 2020')
  })
})

describe('monthsBetween', () => {
  it('counts a part month as one', () => {
    expect(monthsBetween('2020-03-23', '2020-11-05')).toBe(8)
    expect(monthsBetween('2020-03-23', '2020-11-23')).toBe(8)
    expect(monthsBetween('2020-03-23', '2020-11-24')).toBe(9)
    expect(monthsBetween('2020-03-23', '2020-03-23')).toBe(0)
    expect(monthsBetween('2020-03-23', '2020-01-01')).toBe(0)
  })
})
