import { describe, expect, it } from 'vitest'
import { agreementLine, registeredLine, type ServerIpAnswer } from './system'

const a = (source: string, ip: string | null, error: string | null = null): ServerIpAnswer => ({ source, ip, error })

describe('agreementLine', () => {
  it('says how many sources agree', () => {
    const answers = [a('https://api.ipify.org', '203.0.113.7'), a('https://checkip.amazonaws.com', '203.0.113.7'), a('https://ipv4.icanhazip.com', '203.0.113.7')]
    expect(agreementLine({ ip: '203.0.113.7', agreed: 3, asked: 3, answers })).toBe('3 of 3 sources agree')
  })

  it('names an odd answer and a failed source', () => {
    const answers = [a('https://api.ipify.org', '192.0.2.1'), a('https://checkip.amazonaws.com', '203.0.113.7'), a('https://ipv4.icanhazip.com', null, 'HTTP 503')]
    expect(agreementLine({ ip: '203.0.113.7', agreed: 1, asked: 3, answers })).toBe(
      '1 of 3 sources agree · api.ipify.org said 192.0.2.1 · ipv4.icanhazip.com: HTTP 503',
    )
  })

  it('says nobody answered rather than show an address', () => {
    expect(agreementLine({ ip: null, agreed: 0, asked: 1, answers: [a('https://api.ipify.org', null, 'no answer within 5 s')] })).toBe(
      'No source answered (no answer within 5 s)',
    )
  })
})

describe('registeredLine', () => {
  it('an unset static IP names the setting to fill', () => {
    expect(registeredLine({ name: 'Angel One (SmartAPI)', setting: 'ANGEL_STATIC_IP', ip: null, matches: null }, '203.0.113.7')).toEqual({
      tone: 'neutral',
      text: 'not set (ANGEL_STATIC_IP)',
    })
  })

  it('a match is good news', () => {
    expect(registeredLine({ name: 'Angel One (SmartAPI)', setting: 'ANGEL_STATIC_IP', ip: '203.0.113.7', matches: true }, '203.0.113.7').tone).toBe('pos')
  })

  it('a mismatch says the broker refuses and what both must name', () => {
    const line = registeredLine({ name: 'Angel One (SmartAPI)', setting: 'ANGEL_STATIC_IP', ip: '10.0.0.4', matches: false }, '203.0.113.7')
    expect(line.tone).toBe('neg')
    expect(line.text).toBe('10.0.0.4 · not the server\'s IP: the broker refuses calls until ANGEL_STATIC_IP and the broker app both name 203.0.113.7')
  })

  it('cannot compare without the server address', () => {
    expect(registeredLine({ name: 'x', setting: 'ANGEL_STATIC_IP', ip: '10.0.0.4', matches: null }, null).tone).toBe('neutral')
  })
})
