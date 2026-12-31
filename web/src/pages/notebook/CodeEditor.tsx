/**
 * A cell's code: line numbers, colours and typing in one place. The coloured text gives the box its size and a
 * see-through textarea lies exactly over it, so selection, undo and the phone's keyboard are the browser's own.
 */

import { useMemo } from 'react'
import type { KeyboardEvent } from 'react'
import hljs from 'highlight.js/lib/core'
import python from 'highlight.js/lib/languages/python'

hljs.registerLanguage('python', python)

const INDENT = '    '

/** Types text at the cursor the way a key would, so that undo knows of it. */
function type(area: HTMLTextAreaElement, text: string) {
  if (!document.execCommand('insertText', false, text)) {
    area.setRangeText(text, area.selectionStart, area.selectionEnd, 'end')
    area.dispatchEvent(new Event('input', { bubbles: true }))
  }
}

export function CodeEditor({ code, label, onChange, onRun }: { code: string; label: string; onChange: (code: string) => void; onRun: () => void }) {
  // highlight.js escapes the code and adds only its own <span>s.
  const html = useMemo(() => hljs.highlight(code, { language: 'python', ignoreIllegals: true }).value, [code])
  const lines = code.split('\n').length

  function onKeyDown(e: KeyboardEvent<HTMLTextAreaElement>) {
    const area = e.currentTarget
    if (e.key === 'Enter' && (e.shiftKey || e.ctrlKey || e.metaKey)) {
      e.preventDefault()
      onRun()
    } else if (e.key === 'Enter') {
      // The next line starts where this one did, one step in after a colon.
      const line = code.slice(code.lastIndexOf('\n', area.selectionStart - 1) + 1, area.selectionStart)
      const indent = /^\s*/.exec(line)?.[0] ?? ''
      const step = /:\s*(#.*)?$/.test(line) ? INDENT : ''
      if (indent || step) {
        e.preventDefault()
        type(area, `\n${indent}${step}`)
      }
    } else if (e.key === 'Tab' && !e.shiftKey && area.selectionStart === area.selectionEnd) {
      e.preventDefault()
      type(area, INDENT)
    } else if (e.key === 'Escape') {
      area.blur() // the way out for a keyboard, where Tab writes spaces
    }
  }

  return (
    <div className="rn-code">
      <pre className="rn-code__nums" aria-hidden="true">
        {Array.from({ length: lines }, (_, i) => i + 1).join('\n')}
      </pre>
      <div className="rn-code__text">
        <pre aria-hidden="true">
          {/* The line end shows an empty last line, which a <pre> leaves out and a textarea does not. */}
          <code dangerouslySetInnerHTML={{ __html: `${html}\n` }} />
        </pre>
        <textarea
          value={code}
          aria-label={label}
          spellCheck={false}
          autoCapitalize="off"
          autoCorrect="off"
          autoComplete="off"
          wrap="off"
          onChange={(e) => onChange(e.target.value)}
          onKeyDown={onKeyDown}
        />
      </div>
    </div>
  )
}
