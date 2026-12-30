/**
 * Code on a whiteboard. Pasted code used to land in one large text box, with
 * no line numbers and no way to take it out again. A code block is one element
 * of the scene that carries the code itself (`customData`), so it is saved,
 * moved and copied with the board and the API stores it as it stores a shape.
 *
 * This file knows what a block is and what looks like code; drawing one is
 * the board's work (pages/notebook/CodeBlock.tsx).
 */

export const CODE_LANGUAGES = [
  { id: 'python', label: 'Python', fence: 'python' },
  { id: 'sql', label: 'SQL', fence: 'sql' },
  { id: 'csharp', label: 'C#', fence: 'csharp' },
  { id: 'typescript', label: 'JavaScript / TypeScript', fence: 'typescript' },
  { id: 'json', label: 'JSON', fence: 'json' },
  { id: 'bash', label: 'Shell', fence: 'bash' },
  { id: 'text', label: 'Plain text', fence: '' },
] as const

export type CodeLanguage = (typeof CODE_LANGUAGES)[number]['id']

export interface Code {
  language: CodeLanguage
  code: string
}

/** What a code block's element carries in `customData`. */
export interface CodeData extends Code {
  kind: 'code'
}

/** The link that marks the element for the canvas, which draws only linked blocks. It opens nothing. */
export const CODE_LINK = '#code'

export function codeLanguage(id: unknown): (typeof CODE_LANGUAGES)[number] {
  return CODE_LANGUAGES.find((l) => l.id === id) ?? CODE_LANGUAGES[CODE_LANGUAGES.length - 1]
}

/** The code an element of a scene carries; null for every other element. */
export function codeOf(element: { customData?: unknown }): CodeData | null {
  const data = element.customData as Partial<CodeData> | null | undefined
  if (!data || data.kind !== 'code' || typeof data.code !== 'string') return null
  return { kind: 'code', code: data.code, language: codeLanguage(data.language).id }
}

/** One kind of line end and no blank lines around it. Indentation is left as it was pasted. */
export function tidyCode(text: string): string {
  return text.replace(/\r\n?/g, '\n').replace(/^(?:[ \t]*\n)+/, '').replace(/\s+$/, '')
}

const CODE_LINE: readonly RegExp[] = [
  /[;{}]\s*$/,
  /^\s*(?:from\s+[\w.]+\s+import\s|import\s+[\w.{*]|using\s+[\w.]+;|namespace\s+\w|#include\b|@\w+)/,
  /^\s*(?:async\s+)?(?:def|class|for|while|if|elif|else|try|except|finally|with|lambda)\b.*:\s*(?:#.*)?$/,
  /^\s*(?:return|raise|yield|await|pass|break|continue|print)\b(?:\s*$|\s*\(|\s+[\w"'([{-])/,
  /^\s*(?:const|let|var|function|public|private|protected|static|export)\s+\w/,
  /^\s*(?:SELECT|FROM|WHERE|INSERT\s+INTO|UPDATE|DELETE\s+FROM|CREATE|ALTER|GROUP\s+BY|ORDER\s+BY|(?:LEFT|INNER)\s+JOIN|JOIN)\s+\S/,
  /^\s*[A-Za-z_][\w.]*(?:\[[^\]]*\])?\s*(?:[-+*/%|&]?=)\s*\S/,
  /^\s*[A-Za-z_][\w.]*\([^)]*\)?\s*[,;]?\s*$/,
  /^\s*(?:#|\/\/|--)\s?\S/,
  /^\s*"[^"]+"\s*:\s*\S/,
  /^\s*[)\]}]+[,;)]*\s*$/,
]

/**
 * Whether pasted text is code. Said yes to wrongly, a note gets a frame and
 * keeps every character; said no to wrongly, code is one press from a block
 * ("Add code"). So half the lines must look like code, and one line never does.
 */
export function looksLikeCode(text: string): boolean {
  const lines = tidyCode(text).split('\n').filter((l) => l.trim() !== '')
  if (lines.length < 2) return false
  const hits = lines.filter((l) => CODE_LINE.some((r) => r.test(l))).length
  return hits >= 2 && hits / lines.length >= 0.5
}

export function guessLanguage(text: string): CodeLanguage {
  const code = tidyCode(text)
  if (/^[[{]/.test(code)) {
    try {
      JSON.parse(code)
      return 'json'
    } catch {
      /* braces, but not JSON */
    }
  }
  if (/^#!.*\b(?:ba|z)?sh\b/.test(code)) return 'bash'
  if (/^\s*(?:using\s+[\w.]+;|namespace\s+\w|(?:public|private|protected|internal)\s+(?:static\s+|sealed\s+|async\s+|override\s+)*[\w<>[\]?]+\s)/m.test(code)) return 'csharp'
  if (/^\s*(?:from\s+[\w.]+\s+import\s|import\s+[\w.]+(?:\s+as\s+\w+)?\s*$|(?:async\s+)?def\s+\w+\s*\(|class\s+\w+.*:\s*$|(?:for|while|if|elif|with)\b.*:\s*$|print\s*\()/m.test(code)) return 'python'
  if (/^\s*(?:const|let|var|function|export|import\s+[{*]|interface\s+\w)\b/m.test(code) || /=>/.test(code)) return 'typescript'
  if (/^\s*(?:SELECT|INSERT\s+INTO|UPDATE|DELETE\s+FROM|CREATE|ALTER|WITH)\s+\S/im.test(code)) return 'sql'
  if (/^\s*(?:sudo|cd|docker|git|npm|pip|curl|export)\s+\S/m.test(code)) return 'bash'
  return looksLikeCode(code) ? 'python' : 'text'
}

const LINE_PX = 20
const HEAD_PX = 34
const PAD_PX = 22
/** Beyond this a block scrolls inside itself; pull a corner to see more. */
const MAX_HEIGHT_PX = 640

/** The size a block opens at: every line of short code, and no wider than a screen. */
export function codeBlockSize(code: string): { width: number; height: number } {
  const lines = code.split('\n')
  const longest = lines.reduce((n, l) => Math.max(n, l.replace(/\t/g, '    ').length), 0)
  const gutter = 28 + String(lines.length).length * 8
  return {
    width: Math.min(900, Math.max(360, Math.ceil(longest * 7.9) + gutter + 32)),
    height: Math.min(MAX_HEIGHT_PX, HEAD_PX + PAD_PX + lines.length * LINE_PX),
  }
}
