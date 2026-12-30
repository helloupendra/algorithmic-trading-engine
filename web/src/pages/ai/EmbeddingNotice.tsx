/**
 * Said on AI → Overview, AI → Memory and the docs search while no embedding
 * model answers: search and memory then go by matching words, which is weaker.
 * Nothing is shown while the model works.
 */
import { clockTime, modelName, useEmbeddingState } from '../../lib/ai'
import { useNow } from './common'

export function EmbeddingNotice() {
  const state = useEmbeddingState().data
  const now = useNow(60_000)
  if (!state || state.working) return null
  return (
    <div className="alert alert--warn" role="status">
      <span>
        <b>Search is weaker right now: it matches words, not meaning.</b> The model that reads meaning (
        <span title={state.model}>{modelName(state.model)}</span>) is not answering
        {state.lastWorkedUtc ? `; it last worked ${clockTime(state.lastWorkedUtc, now)}` : ''}. Notes and docs are found only when
        they share words with the question. It goes back to meaning by itself when the model answers.
        {state.error && (
          <span className="cell-sub" title={state.error}>
            The model said: {state.error.length > 160 ? `${state.error.slice(0, 160)}…` : state.error}
          </span>
        )}
      </span>
    </div>
  )
}
