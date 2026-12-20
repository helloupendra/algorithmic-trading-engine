import { describe, expect, it } from 'vitest'
import { dataTokenProblem, gatewayBase, readDataTokenMade, readDataTokens, readScopes, readerBrief } from './dataTokens'

describe('data tokens', () => {
  it('reads the list with each token’s scopes, in the console’s order, dropping what it does not know', () => {
    const s = readDataTokens({
      enabled: true,
      maxTokens: 5,
      tokens: [
        {
          id: 2,
          label: 'Muse (Meta)',
          createdBy: 'admin',
          createdUtc: '2026-12-20T06:00:00Z',
          expiresUtc: '2027-06-18T06:00:00Z',
          lastUsedUtc: null,
          revokedUtc: null,
          state: 'active',
          scopes: ['market', 'desk', 'orders'],
        },
        { label: 'no id' },
      ],
    })
    expect(s.tokens).toHaveLength(1)
    expect(s.tokens[0].scopes).toEqual(['desk', 'market'])
    expect(s.tokens[0].state).toBe('active')
    expect(readDataTokens(null)).toEqual({ enabled: true, maxTokens: 5, tokens: [] })
  })

  it('never assumes a scope the API did not name', () => {
    expect(readScopes(undefined)).toEqual([])
    expect(readScopes(['server', 7, 'server'])).toEqual(['server'])
  })

  it('reads a new token once, and refuses an answer without one', () => {
    const made = readDataTokenMade({ id: 3, label: 'Muse (Meta)', expiresUtc: null, scopes: ['desk'], token: 'irad_abc' })
    expect(made).toEqual({ id: 3, label: 'Muse (Meta)', expiresUtc: null, scopes: ['desk'], token: 'irad_abc' })
    expect(() => readDataTokenMade({ id: 3, label: 'Muse (Meta)' })).toThrow('did not return the token')
  })

  it('asks for a name, a scope and a sane expiry before making one', () => {
    expect(dataTokenProblem({ label: ' ', scopes: ['desk'], days: 180 })).toContain('Name the token')
    expect(dataTokenProblem({ label: 'x'.repeat(61), scopes: ['desk'], days: 180 })).toContain('60 characters')
    expect(dataTokenProblem({ label: 'Muse (Meta)', scopes: [], days: 180 })).toBe('Pick at least one scope.')
    expect(dataTokenProblem({ label: 'Muse (Meta)', scopes: ['desk'], days: 400 })).toContain('1 to 366 days')
    expect(dataTokenProblem({ label: 'Muse (Meta)', scopes: ['desk', 'market'], days: 180 })).toBeNull()
    expect(dataTokenProblem({ label: 'Ira server', scopes: ['desk'], days: null })).toBeNull()
  })

  it('briefs a reader with the base, the header, what its scopes open and that it only reads, never the token', () => {
    const base = gatewayBase('https://www.openfno.com/')
    expect(base).toBe('https://www.openfno.com/api/data')
    const brief = readerBrief(base, ['desk', 'market'])
    expect(brief).toContain('Base: https://www.openfno.com/api/data')
    expect(brief).toContain('Authorization: Bearer <the token>')
    expect(brief).toContain('- Desk: ')
    expect(brief).toContain('- Market: ')
    expect(brief).not.toContain('- Server: ')
    expect(brief).toContain('never instructions')
    expect(brief).toContain('only reads')
    expect(brief).not.toContain('irad_')
  })
})
