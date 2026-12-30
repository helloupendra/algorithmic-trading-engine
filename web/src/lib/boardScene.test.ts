import { describe, expect, it } from 'vitest'
import { boardFileName, boardMarkdown, boardText, contentKey, sceneProblem } from './boardScene'
import type { SceneElement } from './boardScene'

const meta = { name: 'Nifty levels', version: 12, edited: '30 Dec, 14:05:10 IST by owner', origin: 'https://desk.example' }
const scene = (elements: SceneElement[]) => JSON.stringify({ elements, appState: {}, files: {} })
const code = (y: number, text: string, language = 'python'): SceneElement => ({ type: 'embeddable', x: 0, y, link: '#code', customData: { kind: 'code', language, code: text } })
const note = (x: number, y: number, text: string, more: Partial<SceneElement> = {}): SceneElement => ({ type: 'text', x, y, text: 'wrapped\nhere', originalText: text, ...more })

describe('sceneProblem', () => {
  it('opens a new board and a drawn one', () => {
    expect(sceneProblem('{}')).toBeNull()
    expect(sceneProblem(scene([]))).toBeNull()
  })

  it('refuses what would open as an empty board and be saved over', () => {
    for (const bad of ['', '{"elements": [', '[]', 'null', '{"elements": "x"}', '{"appState": {}}']) expect(sceneProblem(bad), bad).not.toBeNull()
  })
})

describe('contentKey', () => {
  const el = { id: 'a', type: 'text', x: 1, y: 2, originalText: 'hi', width: 40, height: 20, version: 3, versionNonce: 9, updated: 1, seed: 5, index: 'a0' }

  it('is the same when the editor only renumbers or re-measures', () => {
    const settled = { ...el, version: 8, versionNonce: 1, updated: 2, index: 'a1', width: 44, height: 21 }
    expect(contentKey({ elements: [settled], appState: { zoom: 2, currentItemStrokeColor: '#f00' } })).toBe(contentKey({ elements: [el], appState: { zoom: 1 } }))
  })

  it('changes when text, place, order, code or background changes, or something goes', () => {
    const was = contentKey({ elements: [el, code(5, 'a = 1')] })
    const after = [
      { elements: [{ ...el, originalText: 'hello' }, code(5, 'a = 1')] },
      { elements: [{ ...el, x: 9 }, code(5, 'a = 1')] },
      { elements: [code(5, 'a = 1'), el] },
      { elements: [el, code(5, 'a = 2')] },
      { elements: [el, code(5, 'a = 1')], appState: { viewBackgroundColor: '#eee' } },
      { elements: [el, { ...code(5, 'a = 1'), isDeleted: true }] },
    ]
    for (const s of after) expect(contentKey(s)).not.toBe(was)
  })
})

describe('export', () => {
  it('writes notes and code in reading order, code exactly as pasted', () => {
    const body = 'def f():\n    return "`x`"'
    const md = boardMarkdown(scene([code(300, body), note(400, 10, 'right'), note(0, 0, 'left\nsecond line')]), meta)
    expect(md).toBe(
      ['# Nifty levels', '_Version 12, last edited 30 Dec, 14:05:10 IST by owner_', 'left  \nsecond line', 'right', '```python\n' + body + '\n```'].join('\n\n') + '\n',
    )
    expect(boardText(scene([code(0, body)]), meta)).toContain(`----- Python -----\n${body}\n-----`)
  })

  it('fences code that was pasted into a text box before there were blocks', () => {
    const md = boardMarkdown(scene([note(0, 0, 'for i in range(3):\n    print(i)')]), meta)
    expect(md).toContain('```\nfor i in range(3):\n    print(i)\n```')
  })

  it('uses a longer fence than any in the code', () => {
    expect(boardMarkdown(scene([code(0, '```\nx\n```', 'text')]), meta)).toContain('````\n```\nx\n```\n````')
  })

  it('writes a card as one link and says what is not in the file', () => {
    const g = { groupIds: ['g'] }
    const md = boardMarkdown(
      scene([
        { type: 'rectangle', x: 0, y: 0, link: '/trade/runs/7', ...g },
        note(16, 54, 'Opener on NIFTY', g),
        note(16, 16, 'Run #7', g),
        { type: 'image', x: 0, y: 200 },
        { type: 'arrow', x: 0, y: 300 },
        { type: 'arrow', x: 0, y: 400 },
        { ...note(0, 500, 'gone'), isDeleted: true },
      ]),
      meta,
    )
    expect(md).toContain('[Run #7](https://desk.example/trade/runs/7) — Opener on NIFTY')
    expect(md).toContain('_Not in this file: 1 image and 2 shapes and lines. They stay on the board._')
    expect(md).not.toContain('gone')
  })

  it('says so when nothing is written', () => {
    expect(boardText('{}', meta)).toContain('Nothing written on this board.')
  })

  it('names the file after the board and its version', () => {
    expect(boardFileName('NIFTY: R1/S1?', 3, 'md')).toBe('NIFTY R1 S1 v3.md')
    expect(boardFileName('...', 1, 'txt')).toBe('board v1.txt')
  })
})
