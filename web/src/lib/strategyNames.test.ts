import { describe, expect, it } from 'vitest'
import { familyName, hasOwnName, nameMatches, rehypeOwnNames, strategyName, strategyNameWithId, withOwnNames } from './strategyNames'

describe('familyName', () => {
  it('names the TrendRider variants the trend family', () => {
    expect(familyName('TrendRider')).toBe('Trend family')
    expect(familyName('Ghost')).toBe('Ghost variants')
  })
})

describe('strategyName', () => {
  it('gives the trend family the owner’s names', () => {
    expect(strategyName('TrendRider')).toBe('Opener')
    expect(strategyName('TrendRiderV2')).toBe('Breaker')
    expect(strategyName('TrendRiderV2BE')).toBe('Guard')
    expect(strategyName('TrendRiderV2OB')).toBe('Sniper')
  })

  it('writes Spark ITM as two words, in a sentence too', () => {
    expect(strategyName('SparkITM')).toBe('Spark ITM')
    expect(withOwnNames('SparkITM: NIFTY 25129 broke above; Spark and SparkHold')).toBe('Spark ITM: NIFTY 25129 broke above; Spark and SparkHold')
  })

  it('leaves every other strategy as its id', () => {
    expect(strategyName('GhostTangentCrossingsV2')).toBe('GhostTangentCrossingsV2')
    expect(strategyName('CrudeMomentum')).toBe('CrudeMomentum')
  })

  it('matches the id exactly, not by case or prefix', () => {
    expect(strategyName('trendrider')).toBe('trendrider')
    expect(strategyName('TrendRiderV2OBX')).toBe('TrendRiderV2OBX')
  })

  it('handles a missing id', () => {
    expect(strategyName(undefined)).toBe('')
    expect(strategyName(null)).toBe('')
    expect(strategyName('')).toBe('')
  })

  it('keeps the id beside a renamed strategy', () => {
    expect(hasOwnName('TrendRiderV2OB')).toBe(true)
    expect(hasOwnName('Ghost')).toBe(false)
    expect(strategyNameWithId('TrendRiderV2OB')).toBe('Sniper (TrendRiderV2OB)')
    expect(strategyNameWithId('Ghost')).toBe('Ghost')
  })
})

describe('withOwnNames', () => {
  it('names the renamed ids inside a sentence, each as itself', () => {
    expect(withOwnNames('TrendRiderV2BE with the stop of TrendRider, unlike TrendRiderV2.')).toBe('Guard with the stop of Opener, unlike Breaker.')
  })

  it('reads the id spelled out in a script’s message', () => {
    expect(withOwnNames('Trend Rider V2 BE: NIFTY 25129 closed below')).toBe('Guard: NIFTY 25129 closed below')
    expect(withOwnNames('Trend Rider: NIFTY; Trend Rider V2: NIFTY; TrendRiderV2OBStrategy')).toBe('Opener: NIFTY; Breaker: NIFTY; TrendRiderV2OBStrategy')
  })

  it('leaves every other word alone', () => {
    expect(withOwnNames('SparkHold beside Spark; TrendRiders and the constructor')).toBe('SparkHold beside Spark; TrendRiders and the constructor')
  })
})

describe('nameMatches', () => {
  it('finds a strategy by the name shown and by its id', () => {
    expect(nameMatches('TrendRiderV2OB', 'snip')).toBe(true)
    expect(nameMatches('TrendRiderV2OB', 'trendrider')).toBe(true)
    expect(nameMatches('TrendRiderV2OB', 'opener')).toBe(false)
  })
})

describe('rehypeOwnNames', () => {
  it('renames prose, and keeps the id in code and in link targets', () => {
    const text = (value: string) => ({ type: 'text', value })
    const link = { type: 'element', tagName: 'a', properties: { href: 'TrendRiderV2.md' }, children: [text('TrendRiderV2')] }
    const code = { type: 'element', tagName: 'code', children: [text('TrendRiderV2')] }
    const tree = { type: 'root', children: [text('As TrendRiderV2BE.'), link, code] }
    rehypeOwnNames()(tree)
    expect(tree.children[0]).toEqual(text('As Guard.'))
    expect(link.children[0].value).toBe('Breaker')
    expect(link.properties.href).toBe('TrendRiderV2.md')
    expect(code.children[0].value).toBe('TrendRiderV2')
  })
})
