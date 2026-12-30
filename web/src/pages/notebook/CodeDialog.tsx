/** Writing or changing one block of code: the code, its language, and Save. */

import { useState } from 'react'
import type { FormEvent } from 'react'
import { createPortal } from 'react-dom'
import { CODE_LANGUAGES, guessLanguage, tidyCode } from '../../lib/codeBlocks'
import type { Code, CodeLanguage } from '../../lib/codeBlocks'
import { useDialogChrome } from '../strategies/shared'

export function CodeDialog({
  title,
  initial,
  onSave,
  onClose,
}: {
  title: string
  initial: Code | null
  onSave: (code: Code) => void
  onClose: () => void
}) {
  const [code, setCode] = useState(initial?.code ?? '')
  // Guessed from the code until someone picks one.
  const [picked, setPicked] = useState<CodeLanguage | null>(initial?.language ?? null)
  const language = picked ?? guessLanguage(code)
  const cardRef = useDialogChrome(onClose)

  function save(e: FormEvent) {
    e.preventDefault()
    const tidy = tidyCode(code)
    if (tidy) onSave({ code: tidy, language })
  }

  // A click outside does not close it: half a script would go with it.
  return createPortal(
    <div className="modal">
      <div className="modal__card" role="dialog" aria-modal="true" aria-labelledby="cd-title" tabIndex={-1} ref={cardRef}>
        <form className="modal__body" onSubmit={save}>
          <div className="modal__head">
            <h2 className="modal__title" id="cd-title">
              {title}
            </h2>
          </div>
          <div className="field">
            <label className="field__label" htmlFor="cd-language">
              Language
            </label>
            <select id="cd-language" className="field__input" value={language} onChange={(e) => setPicked(e.target.value as CodeLanguage)}>
              {CODE_LANGUAGES.map((l) => (
                <option key={l.id} value={l.id}>
                  {l.label}
                </option>
              ))}
            </select>
          </div>
          <div className="field">
            <label className="field__label" htmlFor="cd-code">
              Code
            </label>
            <textarea
              id="cd-code"
              className="field__input mono cd-code"
              rows={18}
              wrap="off"
              value={code}
              onChange={(e) => setCode(e.target.value)}
              spellCheck={false}
              autoCapitalize="off"
              autoCorrect="off"
              autoFocus
            />
          </div>
          <div className="modal__foot">
            <button type="button" className="btn" onClick={onClose}>
              Cancel
            </button>
            <button type="submit" className="btn btn--primary" disabled={!code.trim()}>
              Save to the board
            </button>
          </div>
        </form>
      </div>
    </div>,
    document.body,
  )
}
