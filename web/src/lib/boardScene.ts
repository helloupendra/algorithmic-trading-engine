/**
 * A whiteboard's scene read as content: whether it can be opened, whether it
 * changed, and what it says as Markdown or plain text. The scene is
 * Excalidraw's JSON; only the few fields used here are named.
 */

import { codeLanguage, codeOf, looksLikeCode, tidyCode } from './codeBlocks'

export interface SceneElement {
  id?: string
  type?: string
  x?: number
  y?: number
  isDeleted?: boolean
  groupIds?: readonly string[]
  link?: string | null
  /** A text element as typed; `text` is the same with line breaks added where it wraps. */
  originalText?: string
  text?: string
  customData?: unknown
}

export interface SceneLike {
  elements?: readonly SceneElement[] | null
  appState?: object | null
  files?: object | null
}

/**
 * Why a stored scene must not be opened; null when it can be. A scene that
 * could not be read used to open as an empty board, and the next autosave
 * wrote the empty board over it.
 */
export function sceneProblem(sceneJson: string): string | null {
  let raw: unknown
  try {
    raw = JSON.parse(sceneJson)
  } catch {
    return 'What is saved for this board is not readable.'
  }
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return 'What is saved for this board is not a drawing.'
  const { elements } = raw as SceneLike
  if (elements === undefined && Object.keys(raw).length === 0) return null
  return Array.isArray(elements) ? null : 'What is saved for this board has no list of what is drawn on it.'
}

/** The canvas's own look. Tool defaults (the next stroke's colour) and the viewport are not content. */
const CONTENT_STATE = ['viewBackgroundColor', 'gridModeEnabled', 'gridSize', 'gridStep'] as const

/** Bookkeeping the editor rewrites by itself: when an element was touched, not what it is. */
const BOOKKEEPING: ReadonlySet<string> = new Set(['version', 'versionNonce', 'updated', 'seed', 'index'])

/**
 * The scene as content, for telling a real change from the editor settling:
 * it re-measures text when its fonts arrive and renumbers elements as it
 * loads. Two scenes with the same key say the same thing, and saving the
 * second would only raise the version.
 */
export function contentKey(scene: SceneLike): string {
  const elements = (scene.elements ?? [])
    .filter((el) => !el.isDeleted)
    .map((el) =>
      Object.fromEntries(
        Object.entries(el).filter(([k]) => !BOOKKEEPING.has(k) && !(el.type === 'text' && (k === 'width' || k === 'height'))),
      ),
    )
  const state = (scene.appState ?? {}) as Record<string, unknown>
  return JSON.stringify([elements, CONTENT_STATE.map((k) => state[k] ?? null), Object.keys(scene.files ?? {}).sort()])
}

/* --- export --------------------------------------------------------------- */

type Item = { x: number; y: number } & (
  | { kind: 'code'; language: string; fence: string; code: string }
  | { kind: 'note'; text: string }
  | { kind: 'card'; title: string; detail: string; link: string }
)

/** Things whose tops are this close are one row, read left to right. */
const ROW_PX = 24

function readingOrder(items: Item[]): Item[] {
  const byTop = [...items].sort((a, b) => a.y - b.y)
  const rows: Item[][] = []
  for (const item of byTop) {
    const row = rows[rows.length - 1]
    if (row && item.y - row[0].y <= ROW_PX) row.push(item)
    else rows.push([item])
  }
  return rows.flatMap((row) => row.sort((a, b) => a.x - b.x))
}

function readScene(sceneJson: string): { items: Item[]; images: number; shapes: number } {
  const scene = JSON.parse(sceneJson) as SceneLike
  const live = (scene.elements ?? []).filter((el) => !el.isDeleted)
  const at = (el: SceneElement) => ({ x: el.x ?? 0, y: el.y ?? 0 })
  const textOf = (el: SceneElement) => tidyCode(el.originalText ?? el.text ?? '')
  const items: Item[] = []
  const used = new Set<SceneElement>()

  // A card is a linked tile and the lines grouped with it.
  for (const tile of live) {
    const group = tile.groupIds?.[tile.groupIds.length - 1]
    if (tile.type === 'text' || !tile.link || !group || codeOf(tile)) continue
    const lines = live.filter((el) => el.type === 'text' && el.groupIds?.includes(group)).sort((a, b) => (a.y ?? 0) - (b.y ?? 0))
    if (lines.length === 0) continue
    const [title, ...rest] = lines.map(textOf)
    items.push({ kind: 'card', ...at(tile), title, detail: rest.join(' '), link: tile.link })
    for (const el of [tile, ...lines]) used.add(el)
  }

  let images = 0
  let shapes = 0
  for (const el of live) {
    if (used.has(el)) continue
    const code = codeOf(el)
    if (code) {
      const { label, fence } = codeLanguage(code.language)
      items.push({ kind: 'code', ...at(el), language: label, fence, code: code.code })
    } else if (el.type === 'text') {
      const text = textOf(el)
      if (!text) continue
      // Code pasted before there were blocks sits in a text box; its indentation needs the fence too.
      items.push(looksLikeCode(text) ? { kind: 'code', ...at(el), language: 'Code', fence: '', code: text } : { kind: 'note', ...at(el), text })
    } else if (el.type === 'image') images += 1
    else shapes += 1
  }
  return { items: readingOrder(items), images, shapes }
}

export interface BoardMeta {
  name: string
  version: number
  /** "30 Dec 2026, 14:05:10 IST by admin". */
  edited: string
  /** This site's address, so that a card's link works outside it. */
  origin: string
}

const count = (n: number, one: string, many: string) => (n === 1 ? `1 ${one}` : `${n} ${many}`)

/** The last line: what is on the board and not in the file. Null when the file has everything. */
function leftOut(images: number, shapes: number): string | null {
  const parts = [images > 0 && count(images, 'image', 'images'), shapes > 0 && count(shapes, 'shape or line', 'shapes and lines')].filter(Boolean)
  return parts.length ? `Not in this file: ${parts.join(' and ')}. They stay on the board.` : null
}

/** Longer than any run of backticks in the code, so that none of them ends the block. */
function fenceFor(code: string): string {
  const longest = Math.max(0, ...(code.match(/`+/g) ?? []).map((run) => run.length))
  return '`'.repeat(Math.max(3, longest + 1))
}

const absolute = (link: string, origin: string) => (link.startsWith('/') ? origin + link : link)

export function boardMarkdown(sceneJson: string, meta: BoardMeta): string {
  const { items, images, shapes } = readScene(sceneJson)
  const body = items.map((item) => {
    if (item.kind === 'code') {
      const fence = fenceFor(item.code)
      return `${fence}${item.fence}\n${item.code}\n${fence}`
    }
    if (item.kind === 'card') return `[${item.title}](${absolute(item.link, meta.origin)})${item.detail ? ` — ${item.detail}` : ''}`
    // Two spaces keep a line break that Markdown would otherwise join.
    return item.text.replace(/(\S)\n(?=\S)/g, '$1  \n')
  })
  const rest = leftOut(images, shapes)
  return [`# ${meta.name}`, `_Version ${meta.version}, last edited ${meta.edited}_`, ...(body.length ? body : ['Nothing written on this board.']), ...(rest ? [`_${rest}_`] : [])].join('\n\n') + '\n'
}

export function boardText(sceneJson: string, meta: BoardMeta): string {
  const { items, images, shapes } = readScene(sceneJson)
  const body = items.map((item) => {
    if (item.kind === 'code') return `----- ${item.language} -----\n${item.code}\n-----`
    if (item.kind === 'card') return `${item.title}${item.detail ? ` — ${item.detail}` : ''}\n${absolute(item.link, meta.origin)}`
    return item.text
  })
  const rest = leftOut(images, shapes)
  return [`${meta.name}\nVersion ${meta.version}, last edited ${meta.edited}`, ...(body.length ? body : ['Nothing written on this board.']), ...(rest ? [rest] : [])].join('\n\n') + '\n'
}

/** "Nifty levels v12.md": the board's name without what a file name may not hold. */
export function boardFileName(name: string, version: number, extension: 'md' | 'txt'): string {
  const safe = [...name].map((c) => (c < ' ' || '<>:"/\\|?*'.includes(c) ? ' ' : c)).join('').replace(/\s+/g, ' ').replace(/^[ .]+|[ .]+$/g, '').slice(0, 80)
  return `${safe || 'board'} v${version}.${extension}`
}
