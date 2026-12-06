/**
 * Strategy Lab — what can be written in a condition box (section 3 of the
 * design), searchable, beside the form. A click puts the example into the
 * box last clicked, at its caret; with no box picked yet it is copied.
 */

import { useEffect, useMemo, useState } from 'react'
import { Panel } from '../../components/ui'
import { IconSearch } from '../../components/icons'
import { LAB_REFERENCE_GROUPS, searchReference } from '../../lib/lab'

export type InsertOutcome = { done: 'inserted'; into: string } | { done: 'copied' } | { done: 'none' }

export function ReferencePanel({ onInsert }: { onInsert: (text: string) => InsertOutcome }) {
  const [query, setQuery] = useState('')
  const [flash, setFlash] = useState('')
  const found = useMemo(() => searchReference(query), [query])
  const groups = LAB_REFERENCE_GROUPS.map((group) => ({ group, items: found.filter((r) => r.group === group) })).filter((g) => g.items.length > 0)

  useEffect(() => {
    if (!flash) return
    const t = setTimeout(() => setFlash(''), 4000)
    return () => clearTimeout(t)
  }, [flash])

  function pick(write: string) {
    const outcome = onInsert(write)
    setFlash(
      outcome.done === 'inserted'
        ? `Put ${write} into ${outcome.into}.`
        : outcome.done === 'copied'
          ? `Copied ${write}. Click a condition box first to put it there.`
          : 'Click a condition box first, then an example.',
    )
  }

  return (
    <aside className="sl-ref" aria-label="Indicators and fields">
      <Panel title="Indicators and fields">
        <div className="sl-ref__body">
          <p className="sl-ref__note">Click a box in the form, then an example here to put it in. Numbers in brackets can be changed.</p>
          <label className="bt-search" style={{ flex: 'none', width: '100%' }}>
            <IconSearch />
            <input
              type="search"
              className="field__input field__input--sm"
              placeholder="Search: rsi, previous day, crossover…"
              value={query}
              aria-label="Search indicators and fields"
              onChange={(e) => setQuery(e.target.value)}
            />
          </label>
          <p className="sl-ref__flash" role="status" aria-live="polite">
            {flash}
          </p>
          <div className="sl-ref__list">
            {groups.length === 0 ? (
              <p className="empty" style={{ margin: 0 }}>
                Nothing matches “{query}”.
              </p>
            ) : (
              groups.map(({ group, items }) => (
                <section key={group} className="sl-ref__group">
                  <h3>{group}</h3>
                  <ul>
                    {items.map((r) => (
                      <li key={r.write}>
                        <button
                          type="button"
                          className="sl-ref__item"
                          // Keep the caret in the box the owner was typing in.
                          onMouseDown={(e) => e.preventDefault()}
                          onClick={() => pick(r.write)}
                          title={`Insert ${r.write}`}
                        >
                          <code>{r.write}</code>
                          <span>{r.means}</span>
                        </button>
                      </li>
                    ))}
                  </ul>
                </section>
              ))
            )}
          </div>
        </div>
      </Panel>
    </aside>
  )
}
