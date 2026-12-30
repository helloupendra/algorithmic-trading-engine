import { describe, expect, it } from 'vitest'
import { codeBlockSize, codeOf, guessLanguage, looksLikeCode, tidyCode } from './codeBlocks'

const python = `import pandas as pd

def ema(values, n):
    k = 2 / (n + 1)
    out = [values[0]]
    for v in values[1:]:
        out.append(v * k + out[-1] * (1 - k))
    return out
`
const csharp = `using System;

public static decimal Median(List<decimal> values)
{
    values.Sort();
    return values[values.Count / 2];
}`
const sql = `SELECT "Symbol", sum("VolumeDelta")
FROM live_bars
WHERE "Resolution" = '1m'
GROUP BY 1`
const pine = `//@version=5
indicator("VRVP", overlay = true)
rows = input.int(110)
if barstate.islast
    label.new(bar_index, high, "R1")
plot(ta.ema(close, 20))`

describe('looksLikeCode', () => {
  it('knows code in the languages people paste here', () => {
    for (const code of [python, csharp, sql, pine, '{\n  "lots": 1,\n  "mode": "Shadow"\n}']) expect(looksLikeCode(code)).toBe(true)
  })

  it('leaves notes, lists and prices as text', () => {
    const notes = [
      'Aaj ka plan\n9:20 par dekhna hai\nPOC ke upar rahe toh CE',
      '- check funds\n- sign in to Upstox\n- press Test API',
      'Entry: 184.50\nExit: 212.00\nReason: broke the opening range',
      '25350 PE 11:25 84.00\n25400 CE 11:40 92.10',
      'Dear team,\n\nThe test runs tomorrow (one lot).\nPlease watch the log.\n\nThanks',
      'x = 5',
    ]
    for (const note of notes) expect(looksLikeCode(note), note).toBe(false)
  })
})

describe('guessLanguage', () => {
  it('names the language', () => {
    expect(guessLanguage(python)).toBe('python')
    expect(guessLanguage(csharp)).toBe('csharp')
    expect(guessLanguage(sql)).toBe('sql')
    expect(guessLanguage('{"a": [1, 2]}')).toBe('json')
    expect(guessLanguage('const a = 1\nexport const b = (x) => x + a')).toBe('typescript')
    expect(guessLanguage('docker compose up -d\ngit status')).toBe('bash')
    expect(guessLanguage('hello there')).toBe('text')
  })
})

describe('tidyCode', () => {
  it('drops blank lines around code and keeps the first line indented', () => {
    expect(tidyCode('\r\n  \r\n    if a:\r\n        b()\r\n\r\n')).toBe('    if a:\n        b()')
  })
})

describe('codeOf', () => {
  it('reads only a block of ours, and an unknown language as plain text', () => {
    expect(codeOf({ customData: { kind: 'code', language: 'python', code: 'x' } })).toEqual({ kind: 'code', language: 'python', code: 'x' })
    expect(codeOf({ customData: { kind: 'code', language: 'cobol', code: 'x' } })?.language).toBe('text')
    expect(codeOf({ customData: { kind: 'chart' } })).toBeNull()
    expect(codeOf({})).toBeNull()
  })
})

describe('codeBlockSize', () => {
  it('shows short code whole and stops growing for a long script', () => {
    expect(codeBlockSize('a\nb').height).toBeLessThan(codeBlockSize('a\nb\nc\nd').height)
    expect(codeBlockSize('x\n'.repeat(500)).height).toBe(640)
    expect(codeBlockSize('x'.repeat(5000)).width).toBe(900)
  })
})
