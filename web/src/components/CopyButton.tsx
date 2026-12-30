import { useEffect, useState } from 'react'

/**
 * Copies `text`: an answer, a phone token, a block of code. Falls back
 * to a hidden selection where the clipboard API is not allowed (plain http).
 */
export function CopyButton({
  text,
  label = 'Copy',
  className = 'btn btn--ghost btn--sm ai-copy',
}: {
  text: string
  label?: string
  className?: string
}) {
  const [said, setSaid] = useState<string | null>(null)
  useEffect(() => {
    if (!said) return
    const id = window.setTimeout(() => setSaid(null), 1600)
    return () => window.clearTimeout(id)
  }, [said])
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text)
      setSaid('Copied')
    } catch {
      const area = document.createElement('textarea')
      area.value = text
      area.setAttribute('readonly', '')
      area.style.position = 'fixed'
      area.style.opacity = '0'
      document.body.appendChild(area)
      area.select()
      const ok = document.execCommand('copy')
      area.remove()
      setSaid(ok ? 'Copied' : 'Copy failed')
    }
  }
  return (
    <button type="button" className={className} onClick={() => void copy()}>
      {said ?? label}
    </button>
  )
}
