/**
 * One block of code on the board: its language, a copy button, line numbers
 * and coloured code. Drawn by Excalidraw as an embedded element, so it scales
 * and moves with the canvas.
 *
 * The canvas under it keeps the pointer (that is how the block is dragged),
 * so only the two buttons take a click straight away. A click in the middle
 * hands the whole block the pointer, to select a few lines or scroll.
 */

import { memo, useMemo } from 'react'
import type { SyntheticEvent } from 'react'
import hljs from 'highlight.js/lib/core'
import bash from 'highlight.js/lib/languages/bash'
import csharp from 'highlight.js/lib/languages/csharp'
import json from 'highlight.js/lib/languages/json'
import python from 'highlight.js/lib/languages/python'
import sql from 'highlight.js/lib/languages/sql'
import typescript from 'highlight.js/lib/languages/typescript'
import { codeLanguage } from '../../lib/codeBlocks'
import type { CodeLanguage } from '../../lib/codeBlocks'
import { CopyButton } from '../../components/CopyButton'

for (const [name, grammar] of Object.entries({ bash, csharp, json, python, sql, typescript })) hljs.registerLanguage(name, grammar)

/** Keys and copies made inside the block are its own: Excalidraw would copy the element, not the text. */
const keep = (e: SyntheticEvent) => e.stopPropagation()

export const CodeBlock = memo(function CodeBlock({ code, language, onEdit }: { code: string; language: CodeLanguage; onEdit: () => void }) {
  // highlight.js escapes the code and adds only its own <span>s.
  const html = useMemo(() => (language === 'text' ? null : hljs.highlight(code, { language, ignoreIllegals: true }).value), [code, language])
  const lines = code.split('\n').length

  return (
    <div className="cb" onCopy={keep} onKeyDown={keep}>
      <div className="cb__head">
        <span className="cb__lang">{codeLanguage(language).label}</span>
        <span className="cb__count">{lines === 1 ? '1 line' : `${lines} lines`}</span>
        <button type="button" className="cb__btn" onClick={onEdit}>
          Edit
        </button>
        <CopyButton text={code} className="cb__btn" />
      </div>
      <div className="cb__body">
        <pre className="cb__nums" aria-hidden="true">
          {Array.from({ length: lines }, (_, i) => i + 1).join('\n')}
        </pre>
        <pre className="cb__code">{html === null ? <code>{code}</code> : <code dangerouslySetInnerHTML={{ __html: html }} />}</pre>
      </div>
    </div>
  )
})
