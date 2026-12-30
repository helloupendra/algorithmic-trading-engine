/**
 * Server words in plain English. The owner's pages say what is missing or
 * late; the names of settings, processes and commands go behind "Advanced"
 * (components/ui Advanced), for whoever works on the server.
 */

import type { IngestorStatus } from './types'
import { feedName, heartbeatView } from './feeds'
import type { HeartbeatView } from './feeds'
import { heartbeatFeed } from './pulse'

const SETTING_WORDS: Readonly<Record<string, string>> = {
  PIN: 'PIN',
  TOTP_SECRET: 'TOTP secret',
  API_KEY: 'API key',
  API_SECRET: 'API secret',
  CLIENT_CODE: 'client code',
  CLIENT_ID: 'client ID',
  STATIC_IP: 'static IP',
  PASSWORD: 'password',
}

/** "DHAN_TOTP_SECRET" → "TOTP secret". A name this does not know loses its vendor and its underscores. */
export function settingInWords(name: string): string {
  const own = name.replace(/^[A-Z0-9]+_/, '')
  return SETTING_WORDS[own] ?? own.toLowerCase().replace(/_/g, ' ')
}

/** "PIN and TOTP secret", "API key, client code and PIN". */
export function settingsInWords(names: readonly string[]): string {
  const words = names.map(settingInWords)
  return words.length < 2 ? (words[0] ?? '') : `${words.slice(0, -1).join(', ')} and ${words[words.length - 1]}`
}

/** A sentence from the server without the names only its own files know. */
export function withoutServerNames(text: string): string {
  return text
    .replace(/from the server's \.env/g, 'on the server')
    .replace(/ ?\([A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+\)/g, '')
}

/** "python-truedata-recap" → "TrueData replay"; "python-live-ingestor" → "FYERS". A name nobody knows stays as it is. */
export function sourceInWords(sourceName: string): string {
  const feed = heartbeatFeed(sourceName)
  if (!feed) return sourceName
  return feed.mode === 'recap' ? `${feedName(feed.key)} replay` : feedName(feed.key)
}

/** One feed's chip: its name and how it stands, in words. */
export function feedChip(row: IngestorStatus, nowMs: number): { name: string; view: HeartbeatView } {
  const view = heartbeatView(row, nowMs)
  return { name: sourceInWords(row.sourceName), view: row.isHealthy ? { ...view, label: 'Working' } : view }
}
