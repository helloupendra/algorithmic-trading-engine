import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'

import type { UpstoxProfileCard } from '../../lib/upstox'
import { UpstoxProfileRows, UpstoxTestPanel } from './UpstoxPanel'

const profile: UpstoxProfileCard = {
  userId: '••••34',
  userName: 'Test User',
  email: 'so•••@example.test',
  broker: 'UPSTOX',
  userType: 'individual',
  isActive: true,
  poa: false,
  ddpi: null,
  exchanges: ['NSE', 'NFO', 'BSE'],
  products: ['D', 'I'],
  orderTypes: ['LIMIT'],
}

describe('UpstoxProfileRows', () => {
  it('shows the profile Upstox answered with, each value by its label', () => {
    const html = renderToStaticMarkup(<UpstoxProfileRows profile={profile} />)
    for (const [label, value] of [
      ['Name', 'Test User'],
      ['User id', '••••34'],
      ['Email', 'so•••@example.test'],
      ['Broker', 'UPSTOX'],
      ['Active', 'Yes'],
      ['POA', 'No'],
      ['DDPI', 'Not given'],
      ['Exchanges', 'NSE, NFO, BSE'],
    ]) {
      expect(html).toContain(`<span>${label}</span><span>${value}</span>`)
    }
  })
})

describe('UpstoxTestPanel', () => {
  it('renders the test button and the token form before any test', () => {
    const html = renderToStaticMarkup(
      <QueryClientProvider client={new QueryClient()}>
        <UpstoxTestPanel />
      </QueryClientProvider>,
    )
    expect(html).toContain('Test API')
    expect(html).toContain('Connect with a token')
    expect(html).toContain('type="password"')
  })
})
