import { describe, expect, it } from 'vitest'
import { ApiError } from './api'
import { changedSince, columnDigits, firstCells, follow, moveCell, savedElsewhere, seconds, shortDay, showNumber, startRun } from './notebook'
import type { NotebookCell, NotebookOutputs } from './notebook'

const cells: NotebookCell[] = [
  { id: 'n', kind: 'note', source: 'why' },
  { id: 'a', kind: 'data', source: 'x = 1' },
  { id: 'b', kind: 'python', source: 'x + 1' },
  { id: 'c', kind: 'python', source: 'x + 2' },
]
const outputs: NotebookOutputs = {
  runs: { r1: { atUtc: '2026-12-31T05:00:00Z', sources: ['x = 1', 'x + 1', 'x + 2'] } },
  cells: {
    a: { run: 'r1', at: 0, ok: true, ms: 1, outs: [] },
    b: { run: 'r1', at: 1, ok: true, ms: 1, outs: [] },
    c: { run: 'r1', at: 2, ok: true, ms: 1, outs: [] },
  },
}
const edit = (id: string, source: string) => cells.map((c) => (c.id === id ? { ...c, source } : c))
const old = (now: NotebookCell[]) => ['a', 'b', 'c'].filter((id) => changedSince(now, outputs, id))

describe('whether a result is still true', () => {
  it('is, while no code changed', () => {
    expect(old(cells)).toEqual([])
    expect(old(edit('n', 'another reason'))).toEqual([])
  })
  it('is not below a cell that changed, and still is above it', () => {
    expect(old(edit('b', 'x + 10'))).toEqual(['b', 'c'])
    expect(old(edit('a', 'x = 2'))).toEqual(['a', 'b', 'c'])
  })
  it('says whether the change is in the cell or above it', () => {
    expect(changedSince(edit('b', 'x + 10'), outputs, 'b')).toBe('cell')
    expect(changedSince(edit('b', 'x + 10'), outputs, 'c')).toBe('above')
  })
  it('is not after a cell was moved, added or taken out above it', () => {
    expect(old(moveCell(cells, 'c', -1))).toEqual(['b', 'c'])
    expect(old([...cells.slice(0, 2), { id: 'new', kind: 'python', source: 'x = 5' }, ...cells.slice(2)])).toEqual(['b', 'c'])
    expect(old(cells.filter((c) => c.id !== 'b'))).toEqual(['c'])
  })
  it('is never asked of a cell that has not run', () => {
    expect(changedSince(cells, { runs: {}, cells: {} }, 'a')).toBeNull()
  })
})

describe('following a run', () => {
  it('builds each cell up from the events, over several reads', () => {
    let live = startRun(['a', 'b'])
    live = follow(live, { next: 2, events: [{ t: 'start', cell: 'a' }, { t: 'out', cell: 'a', out: { k: 'text', text: '1' } }] })
    expect(live.cells.a).toMatchObject({ state: 'running', outs: [{ text: '1' }] })
    live = follow(live, { next: 4, events: [{ t: 'end', cell: 'a', ok: true, ms: 40 }, { t: 'start', cell: 'b' }] })
    expect(live.cells.a).toMatchObject({ state: 'done', ok: true, ms: 40, outs: [{ text: '1' }] })
    expect(live.cells.b.state).toBe('running')
    expect(live.next).toBe(4)
  })
})

describe('cells', () => {
  it('move one place and stop at the ends', () => {
    expect(moveCell(cells, 'a', 1).map((c) => c.id)).toEqual(['n', 'b', 'a', 'c'])
    expect(moveCell(cells, 'n', -1)).toBe(cells)
    expect(moveCell(cells, 'c', 1)).toBe(cells)
  })
  it('start with a line that reads the last two weeks, in IST days', () => {
    // 19:00 UTC on 30 Dec is already the 31st in India.
    const [note, data] = firstCells(Date.parse('2026-12-30T19:00:00Z'))
    expect(note.kind).toBe('note')
    expect(data.source).toContain('"2026-12-17", "2026-12-30"')
    expect(note.id).toMatch(/^[0-9a-f]{12}$/)
  })
})

describe('numbers and words', () => {
  it('gives a column the digits its values have', () => {
    expect(columnDigits([26099, 26120.5, null, 'x'])).toBe(1)
    expect(columnDigits([129285, 73190])).toBe(0)
    expect(columnDigits([26099.123456])).toBe(2)
    expect(columnDigits([0.12345, 1])).toBe(4)
  })
  it('groups as rupees are grouped, with a true minus', () => {
    expect(showNumber(253110, 0)).toBe('2,53,110')
    expect(showNumber(-59.1, 1)).toBe('−59.1')
    expect(showNumber(-0.0001, 1)).toBe('0.0')
  })
  it('names days and times', () => {
    expect(shortDay('2026-12-01')).toBe('1 Dec')
    expect(shortDay('Monday')).toBe('Monday')
    expect(seconds(3120)).toBe('3.1 s')
    expect(seconds(4)).toBe('under 0.1 s')
  })
  it('knows a save that lost from any other refusal', () => {
    expect(savedElsewhere(new ApiError(409, 'x', { version: 7 }))).toBe(7)
    expect(savedElsewhere(new ApiError(409, 'busy', { message: 'busy' }))).toBeNull()
    expect(savedElsewhere(new Error('x'))).toBeNull()
  })
})
