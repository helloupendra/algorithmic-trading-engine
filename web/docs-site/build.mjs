/**
 * Static documentation site — docs/*.md → dist/docs/**, plus robots.txt and
 * sitemap.xml for the whole site.
 *
 * Why static: the console is a client-rendered app behind a sign-in, which
 * is the wrong shape for a page that has to be read by a search engine, a
 * recruiter on a phone, or someone with JavaScript off. Every doc becomes
 * real HTML with its own title, description, canonical URL, Open Graph card
 * and JSON-LD, generated at build time and served by the API next to the
 * console. No runtime, no framework: a reader gets a page.
 *
 * Runs from the Vite build (see vite.config.ts) so the desk's `vite build`
 * publishes the docs with the console — nothing extra to remember.
 */
import { promises as fs } from 'node:fs'
import path from 'node:path'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import { Marked } from 'marked'
import katex from 'katex'

const here = path.dirname(fileURLToPath(import.meta.url))
const repo = path.resolve(here, '..', '..')

export const SITE = {
  url: 'https://openfno.com',
  name: 'OpenFNO',
  // Source-available, not open source: the repository's LICENSE is PolyForm
  // Noncommercial 1.0.0 (site.test.mjs reads the file and holds this to it).
  tagline: 'Source-available algorithmic trading for Indian F&O',
  github: 'https://github.com/helloupendra/algorithmic-trading-engine',
  description:
    'OpenFNO is a source-available algorithmic trading desk for Indian F&O: live paper runs on real ticks, coverage-first backtests, options strategies with position-level risk, and a console for operators and traders.',
  // The docs home page's own search snippet (a description over 160 characters is cut mid-sentence).
  docsDescription:
    'Documentation for OpenFNO, a source-available algo trading desk for Indian F&O: architecture, modules, strategy specifications and the operating manual.',
  licence: { name: 'PolyForm Noncommercial 1.0.0', url: 'https://polyformproject.org/licenses/noncommercial/1.0.0' },
  // English as written in India: the html lang, og:locale and the JSON-LD inLanguage.
  lang: 'en-IN',
}

/**
 * Search snippets written by hand, for the pages whose first paragraph is not one: a table of contents, a sentence
 * that only introduces a list, or a note about how a rule came to be. Keyed by slug; at most 160 characters each
 * (site.test.mjs checks). Every other page is described by its own first paragraph.
 */
export const DESCRIPTIONS = {
  research:
    'The design report behind OpenFNO: a .NET control plane, a Python strategy engine, TimescaleDB and Redis, and the reasoning for each choice.',
  'modules/ai':
    'One console page for the desk’s hosted language models: which agents exist, the model chain each one walks, when each last ran, and every call in full.',
  'strategies/trend-rider-v2-ob':
    'TrendRider V2 BE with its index stop at the order block: the last 5-minute candle that closed against the trade, kept within 0.15–0.5 × ADR of the entry.',
}

/**
 * Near-duplicate specs that name one page as the original (rel=canonical). The Fulcrum variants share most of
 * their text with each other, and a search engine that crawled all fifteen indexed few of them (Search Console,
 * 19 Oct 2026). Each keeps its own page (the spec guard needs one per strategy) and its place in the navigation,
 * points at the family page, and is left out of the sitemap; the family page lists them all.
 */
export const FAMILIES = [{ slug: 'strategies/fulcrum', name: 'Fulcrum', member: /^Fulcrum.+/ }]

/** The navigation, in reading order. `src` is repo-relative; `slug` is the URL under /docs/. */
export const NAV = [
  {
    section: 'Start here',
    items: [
      { slug: '', title: 'Overview', index: true },
      { slug: 'architecture', src: 'docs/01_ARCHITECTURE_OVERVIEW.md', title: 'Architecture overview' },
      { slug: 'research', src: 'docs/RESEARCH_AND_ARCHITECTURE.md', title: 'Research & architecture' },
      { slug: 'risk-management', src: 'docs/03_ARCHITECTURE_AND_RISK_MANAGEMENT.md', title: 'Risk management' },
      { slug: 'status', src: 'docs/PROJECT_STATUS.md', title: 'Project status' },
      { slug: 'privacy', src: 'docs/PRIVACY.md', title: 'Privacy policy' },
    ],
  },
  {
    section: 'Modules',
    items: [
      { slug: 'modules/data', src: 'docs/modules/data_module.md', title: 'Data' },
      { slug: 'modules/strategies', src: 'docs/modules/strategies_module.md', title: 'Strategies & live runner' },
      { slug: 'modules/manual-orders', src: 'docs/modules/manual_orders.md', title: 'Manual orders & carried positions' },
      { slug: 'modules/backtesting', src: 'docs/modules/backtesting_module.md', title: 'Backtesting' },
      { slug: 'modules/market-replay', src: 'docs/modules/market_replay.md', title: 'Market replay' },
      { slug: 'modules/external-integrations', src: 'docs/modules/external_integrations.md', title: 'Privacy & external integrations' },
      { slug: 'modules/ai', src: 'docs/modules/ai.md', title: 'AI workspace & agents' },
      { slug: 'modules/ai-trader', src: 'docs/modules/ai_trader.md', title: 'AI Trader' },
      { slug: 'modules/ira-data-gateway', src: 'docs/modules/ira_data_gateway.md', title: 'Ira data gateway' },
      { slug: 'modules/analysis', src: 'docs/modules/analysis.md', title: 'Forecasts & analysis' },
      { slug: 'modules/market-intelligence', src: 'docs/modules/market_intelligence.md', title: 'Market intelligence' },
      { slug: 'modules/mutual-funds', src: 'docs/modules/mutual_funds_module.md', title: 'Mutual funds' },
      { slug: 'modules/option-chain', src: 'docs/modules/option_chain.md', title: 'Option chain' },
      { slug: 'modules/chart', src: 'docs/modules/chart.md', title: 'Chart & indicators' },
      { slug: 'modules/pattern-alerts', src: 'docs/modules/pattern_alerts.md', title: 'Candle pattern alerts' },
      { slug: 'modules/level-alerts', src: 'docs/modules/level_alerts.md', title: 'Level alerts' },
      { slug: 'modules/connectors', src: 'docs/modules/connectors_module.md', title: 'Connectors' },
      { slug: 'modules/dhan', src: 'docs/modules/dhan_connector.md', title: 'Dhan connector' },
      { slug: 'modules/users', src: 'docs/modules/users_module.md', title: 'Users & access' },
      { slug: 'modules/strategy-packages', src: 'docs/modules/strategy_packages.md', title: 'Strategy packages' },
      { slug: 'modules/activity-log', src: 'docs/modules/activity_log.md', title: 'Activity log' },
    ],
  },
  {
    section: 'Strategies',
    // Filled at build time from docs/strategies/*.md — every spec the test
    // guard knows about, without a hand-kept list that would go stale.
    items: [
      { slug: 'strategies', src: 'docs/strategies/README.md', title: 'Strategy specifications' },
      { slug: 'strategies/smart-money-concepts', src: 'docs/smart-money-concepts.md', title: 'Smart money concepts' },
    ],
    glob: 'docs/strategies',
  },
  {
    section: 'Operations',
    items: [
      { slug: 'ops/today', src: 'docs/modules/today.md', title: 'Today: the owner\'s page' },
      { slug: 'ops/timetable', src: 'docs/modules/desk_timetable.md', title: 'Daily timetable' },
      { slug: 'ops/sentinel', src: 'docs/modules/sentinel.md', title: 'Sentinel: the watchman' },
      { slug: 'ops/checkup', src: 'docs/modules/checkup.md', title: 'Desk checkup' },
      { slug: 'ops/pager', src: 'docs/modules/pager.md', title: 'Wake-up pager' },
    ],
  },
  {
    section: 'Run it',
    items: [
      { slug: 'deploy/local', src: 'docs/02_LOCAL_DEPLOYMENT_GUIDE.md', title: 'Local deployment' },
      { slug: 'deploy/aws', src: 'scripts/aws/README.md', title: 'Deploying to AWS' },
    ],
  },
  {
    section: 'Roadmap',
    items: [
      { slug: 'roadmap/broker-and-data-providers', src: 'docs/roadmap/broker-and-data-provider-module.md', title: 'Brokers & data providers' },
      { slug: 'roadmap/remaining-scope', src: 'docs/roadmap/remaining-scope-risk-alerts-users-trader.md', title: 'Remaining scope' },
      { slug: 'roadmap/batch-b-review', src: 'docs/roadmap/batch-b-review-fixes.md', title: 'Batch B review fixes' },
    ],
  },
]

/** Screenshots on the overview page, with what each shows. */
const GALLERY = [
  ['console-desk-2.png', 'Desk — the trading day on one sheet: results after charges, runs, P&L, checkup and the market'],
  ['console-trader-desk-2.png', 'A trader\'s Desk — the same page, scoped by the API to their own runs'],
  ['console-palette-2.png', '⌘K — one search for pages, symbols, strategies and today\'s runs'],
  ['console-option-chain-2.png', 'Option chain — OI, change, IV and build-up per strike, stamped with its capture'],
  ['console-market-factors-2.png', 'Flows — FII, DII, pro and client positions, labelled with what testing found'],
  ['console-run-history-2.png', 'Run history — every run, lots × lot size, net after charges, and why it stopped'],
  ['console-backtests-2.png', 'Backtests — coverage first, so a replay never runs on missing data'],
  ['console-checkup-2.png', 'Checkup — Sentinel\'s review, each item with what to do'],
  ['console-incidents-2.png', 'Incidents — each problem once, with its root cause and what fixed it'],
]

/* ------------------------------------------------------------------ utils */

const esc = (s) =>
  String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')

function slugify(text) {
  return String(text)
    .toLowerCase()
    .replace(/<[^>]+>/g, '')
    .replace(/&[a-z]+;/g, '')
    .replace(/[^a-z0-9\s-]/g, '')
    .trim()
    .replace(/\s+/g, '-')
    .replace(/-+/g, '-')
    .slice(0, 80)
}

/** The day of the last commit that touched any of these repo-relative paths. */
function gitDate(...files) {
  try {
    const out = execFileSync('git', ['log', '-1', '--format=%cI', '--', ...files], { cwd: repo, encoding: 'utf8' }).trim()
    if (out) return out.slice(0, 10)
  } catch {
    /* not a git checkout: fall back to today */
  }
  return new Date().toISOString().slice(0, 10)
}

/** The day a file first entered the repository (an article's datePublished), or null outside a git checkout. */
function gitFirstDate(file) {
  try {
    const out = execFileSync('git', ['log', '--diff-filter=A', '--follow', '--format=%cI', '--', file], { cwd: repo, encoding: 'utf8' }).trim()
    if (out) return out.split('\n').pop().slice(0, 10)
  } catch {
    /* not a git checkout */
  }
  return null
}

/**
 * Plain text of the first real paragraph — the page's description. A provenance line ("Source: `strategies/…py`
 * (…Strategy). Every rule below is read from the code…", which opens every strategy spec) is skipped for the paragraph
 * after it: as the description it put a file path in every strategy page's search snippet (Search Console, 19 Oct 2026).
 */
export function firstParagraph(md, prefix = '', max = 158) {
  const lines = md.split('\n')
  let i = 0
  // A numbered list is skipped too: a report's table of contents is not its description.
  const skippable = (line) =>
    line.trim() === '' || /^#/.test(line) || /^!\[/.test(line) || /^<!--/.test(line) || /^\|/.test(line) || /^[-*>]/.test(line) || /^\d+\.\s/.test(line) || /^```/.test(line)
  let para = []
  for (;;) {
    while (i < lines.length && skippable(lines[i])) {
      if (/^```/.test(lines[i])) {
        i++
        while (i < lines.length && !/^```/.test(lines[i])) i++
      }
      i++
    }
    para = []
    while (i < lines.length && lines[i].trim() !== '' && !/^#/.test(lines[i]) && !/^```/.test(lines[i])) para.push(lines[i++])
    if (para.length === 0 || !/^Source:/i.test(para[0].trim()) || i >= lines.length) break
  }
  // Code spans are set aside while emphasis marks are removed, so an identifier keeps its underscores
  // (otm_offset_steps used to read "otmoffsetsteps") and <StrategyName>.md keeps its bracket.
  const codes = []
  let text = para
    // a list that follows its lead-in without a blank line reads on as a sentence: "…one: the news; the filings; …"
    .map((line) => line.replace(/^\s*[-*]\s+/, ''))
    .join(' ')
    .replace(/`([^`]*)`/g, (_, code) => `\u0000${codes.push(code) - 1}\u0000`)
    .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/(\*\*|__)(?=\S)(.+?)(?<=\S)\1/g, '$2')
    .replace(/(^|[\s(“"])([*_])(?=\S)([^*_]+?)(?<=\S)\2(?=[\s).,;:!?”"]|$)/g, '$1$3')
    .replace(/\u0000(\d+)\u0000/g, (_, n) => codes[+n])
    .replace(/\s+/g, ' ')
    .trim()
  // "…live on one console page. The page shows:" — the sentence that only introduces a list is dropped.
  if (/:$/.test(text)) {
    const cut = text.lastIndexOf('. ')
    text = cut > 40 ? text.slice(0, cut + 1) : text.replace(/:$/, '.')
  }
  if (prefix) text = `${prefix}${text}`
  return text.length > max ? text.slice(0, max - 3).replace(/\s+\S*$/, '') + '…' : text
}

/** The first sentence of that paragraph, whole: a line in a list of pages, where a cut snippet would read as broken. */
export function firstSentence(md) {
  const text = firstParagraph(md, '', Infinity)
  return /^(.+?[.!?])(?=\s|$)/.exec(text)?.[1] ?? text
}

/* ------------------------------------------------------------- markdown */

/** `$$…$$` and inline `$…$` rendered by KaTeX before Markdown sees them, outside code. */
function renderMath(md) {
  if (!md.includes('$')) return md
  const parts = md.split(/(```[\s\S]*?```|`[^`\n]*`)/g)
  return parts
    .map((part, i) => {
      if (i % 2 === 1) return part
      return part
        .replace(/\$\$([\s\S]+?)\$\$/g, (_, tex) => {
          try {
            return `\n\n<div class="math">${katex.renderToString(tex.trim(), { displayMode: true, throwOnError: false })}</div>\n\n`
          } catch {
            return _
          }
        })
        .replace(/(^|[^\\$])\$([^\s$][^$\n]*?[^\s$]|[^\s$])\$(?![\d$])/g, (m, pre, tex) => {
          try {
            return pre + katex.renderToString(tex, { throwOnError: false })
          } catch {
            return m
          }
        })
    })
    .join('')
}

function makeMarked(page, slugToUrl) {
  const marked = new Marked({ gfm: true, breaks: false })
  const seen = new Map()
  const toc = []
  marked.use({
    renderer: {
      heading({ tokens, depth }) {
        const html = this.parser.parseInline(tokens)
        // A heading with inline math carries KaTeX's MathML twin (plus the TeX
        // source as an annotation); drop it so the id and the contents entry
        // read the visible text once, not three times.
        const visible = html.replace(/<span class="katex-mathml">[\s\S]*?<\/math><\/span>/g, '')
        let id = slugify(visible) || `section-${toc.length + 1}`
        const n = seen.get(id) ?? 0
        seen.set(id, n + 1)
        if (n > 0) id = `${id}-${n}`
        // The document's H1 is the page title, rendered by the layout.
        if (depth === 1) return ''
        // Already HTML-escaped by the inline parser; tags are dropped, entities kept.
        if (depth <= 3) toc.push({ depth, id, text: visible.replace(/<[^>]+>/g, '') })
        return `<h${depth} id="${id}"><a class="anchor" href="#${id}" aria-label="Link to this section">#</a>${html}</h${depth}>\n`
      },
      code({ text, lang }) {
        if (lang === 'mermaid') {
          page.hasMermaid = true
          return `<pre class="mermaid">${esc(text)}</pre>\n`
        }
        const cls = lang ? ` class="language-${esc(lang)}"` : ''
        return `<pre><code${cls}>${esc(text)}</code></pre>\n`
      },
      table({ header, rows }) {
        const th = header.map((c) => `<th${c.align ? ` style="text-align:${c.align}"` : ''}>${this.parser.parseInline(c.tokens)}</th>`).join('')
        const body = rows
          .map((r) => `<tr>${r.map((c) => `<td${c.align ? ` style="text-align:${c.align}"` : ''}>${this.parser.parseInline(c.tokens)}</td>`).join('')}</tr>`)
          .join('')
        return `<div class="tablewrap"><table><thead><tr>${th}</tr></thead><tbody>${body}</tbody></table></div>\n`
      },
      image({ href, title, text }) {
        // Badges from shields.io are README furniture, not documentation, and
        // the site's content-security policy would refuse them anyway.
        if (/shields\.io|badge/.test(href)) return ''
        let src = href
        if (!/^https?:/.test(href)) {
          const base = path.posix.dirname(page.src.replace(/\\/g, '/'))
          const rel = path.posix.normalize(path.posix.join(base, href))
          src = rel.startsWith('docs/') ? `/docs/${rel.slice(5)}` : `${SITE.github}/blob/main/${rel}?raw=true`
        }
        return `<figure><img src="${esc(src)}" alt="${esc(text || '')}" loading="lazy"${title ? ` title="${esc(title)}"` : ''}>${text ? `<figcaption>${esc(text)}</figcaption>` : ''}</figure>`
      },
      link({ href, title, tokens }) {
        const inner = this.parser.parseInline(tokens)
        let url = href
        let external = /^https?:/.test(href)
        if (!external && !href.startsWith('#') && !href.startsWith('mailto:')) {
          const base = path.posix.dirname(page.src.replace(/\\/g, '/'))
          const [file, hash] = href.split('#')
          const rel = path.posix.normalize(path.posix.join(base, file))
          const target = slugToUrl.get(rel)
          if (target) url = `${target}${hash ? `#${hash}` : ''}`
          else {
            url = `${SITE.github}/blob/main/${rel}`
            external = true
          }
        }
        const attrs = external ? ' target="_blank" rel="noopener"' : ''
        return `<a href="${esc(url)}"${title ? ` title="${esc(title)}"` : ''}${attrs}>${inner}</a>`
      },
    },
  })
  return { marked, toc }
}

/* -------------------------------------------------------------- layout */

function jsonLd(obj) {
  return `<script type="application/ld+json">${JSON.stringify(obj).replace(/</g, '\\u003c')}</script>`
}

/** The navigation actually built: sections whose source files exist here. */
let nav = NAV
/** Whether this checkout builds the privacy page, so the footer never links to a page that is not there. */
let hasPrivacy = false

function navHtml(current) {
  return nav.map(
    (g) => `<div class="nav__group"><div class="nav__label">${esc(g.section)}</div>${g.items
      .map((it) => `<a class="nav__item${it.slug === current ? ' is-active' : ''}" href="${urlFor(it.slug)}"${it.slug === current ? ' aria-current="page"' : ''}>${esc(it.title)}</a>`)
      .join('')}</div>`,
  ).join('')
}

export const urlFor = (slug) => (slug ? `/docs/${slug}/` : '/docs/')

/** The <title>: at most 60 characters, and a strategy page says what it is rather than a bare class name. */
export function pageTitle(page) {
  if (page.index) return `${SITE.name} Docs — algorithmic trading for Indian F&O`
  return `${page.title}${page.spec ? ' strategy spec' : ''} · ${SITE.name} Docs`
}

function layout({ page, body, toc, prev, next, description, dateModified, datePublished }) {
  const url = `${SITE.url}${urlFor(page.slug)}`
  // A variant of a family names the family page as the original; every other page names itself.
  const canonical = `${SITE.url}${urlFor(page.canonical ?? page.slug)}`
  const title = pageTitle(page)
  const cardTitle = page.index ? `${SITE.name} Docs` : `${page.title}${page.spec ? ' strategy spec' : ''}`
  const crumbs = [{ name: 'Docs', url: `${SITE.url}/docs/` }]
  if (!page.index) crumbs.push({ name: page.title, url })
  const tocHtml =
    toc.length > 1
      ? `<nav class="toc" aria-label="On this page"><div class="toc__title">On this page</div><ol>${toc
          .map((t) => `<li class="toc__l${t.depth}"><a href="#${t.id}">${t.text}</a></li>`)
          .join('')}</ol></nav>`
      : ''
  return `<!doctype html>
<html lang="${SITE.lang}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${esc(title)}</title>
<meta name="description" content="${esc(description)}">
<link rel="canonical" href="${canonical}">
${canonical === url ? `<link rel="alternate" hreflang="${SITE.lang}" href="${url}">\n<link rel="alternate" hreflang="x-default" href="${url}">` : ''}
<meta name="robots" content="index,follow,max-image-preview:large">
<meta name="theme-color" content="#f6f8f9" media="(prefers-color-scheme: light)">
<meta name="theme-color" content="#0e1115" media="(prefers-color-scheme: dark)">
<meta property="og:type" content="article">
<meta property="og:site_name" content="${SITE.name}">
<meta property="og:locale" content="${SITE.lang.replace('-', '_')}">
<meta property="og:title" content="${esc(cardTitle)}">
<meta property="og:description" content="${esc(description)}">
<meta property="og:url" content="${canonical}">
<meta property="og:image" content="${SITE.url}/brand/og-image.png">
<meta property="og:image:width" content="1200">
<meta property="og:image:height" content="630">
<meta name="twitter:card" content="summary_large_image">
<meta name="twitter:title" content="${esc(cardTitle)}">
<meta name="twitter:description" content="${esc(description)}">
<meta name="twitter:image" content="${SITE.url}/brand/og-image.png">
<link rel="icon" type="image/svg+xml" href="/favicon.svg">
<link rel="apple-touch-icon" href="/apple-touch-icon.png">
<link rel="preload" href="/fonts/geist-latin.woff2" as="font" type="font/woff2" crossorigin>
<link rel="preload" href="/fonts/geist-mono-latin.woff2" as="font" type="font/woff2" crossorigin>
<link rel="stylesheet" href="/docs/assets/docs.css">
${page.hasMath ? '<link rel="stylesheet" href="/docs/assets/katex/katex.min.css">' : ''}
${jsonLd({
  '@context': 'https://schema.org',
  '@type': page.index ? 'CollectionPage' : 'TechArticle',
  headline: page.index ? `${SITE.name} documentation` : page.title,
  description,
  url,
  mainEntityOfPage: { '@type': 'WebPage', '@id': canonical },
  image: `${SITE.url}/brand/og-image.png`,
  ...(datePublished ? { datePublished } : {}),
  dateModified,
  inLanguage: SITE.lang,
  // The same nodes the homepage declares (#site, #org), so the pages read as one site.
  isPartOf: { '@type': 'WebSite', '@id': `${SITE.url}/#site`, name: SITE.name, url: `${SITE.url}/` },
  author: { '@type': 'Organization', '@id': `${SITE.url}/#org`, name: SITE.name, url: `${SITE.url}/` },
  publisher: { '@type': 'Organization', '@id': `${SITE.url}/#org`, name: SITE.name, url: `${SITE.url}/`, logo: { '@type': 'ImageObject', url: `${SITE.url}/brand/openfno-mark-512.png` } },
})}
${jsonLd({
  '@context': 'https://schema.org',
  '@type': 'BreadcrumbList',
  itemListElement: [{ '@type': 'ListItem', position: 1, name: 'Home', item: SITE.url }, ...crumbs.map((c, i) => ({ '@type': 'ListItem', position: i + 2, name: c.name, item: c.url }))],
})}
</head>
<body class="docs">
<a class="skip" href="#content">Skip to content</a>
<header class="top">
  <div class="top__wrap">
    <a class="brand" href="/" aria-label="${SITE.name} home"><svg viewBox="0 0 32 32" width="26" height="26" aria-hidden="true" focusable="false"><path fill="var(--leaf)" d="M16 11.4C11.2 11.4 8.4 8.6 8.4 4.6C12.8 4.6 16 7.2 16 11.4Z"/><path fill="var(--leaf)" d="M16 9.4C16 5.4 18.8 2.4 23.6 2.4C23.6 6.6 20.6 9.4 16 9.4Z"/><rect fill="var(--leaf)" x="14.7" y="9" width="2.6" height="7" rx="1.3"/><rect fill="var(--candle)" x="10.8" y="15" width="10.4" height="11" rx="2.3"/><rect fill="var(--candle)" x="14.7" y="25" width="2.6" height="5" rx="1.3"/></svg><span>OpenFNO</span></a>
    <span class="top__sep" aria-hidden="true">/</span>
    <a class="top__docs" href="/docs/">Docs</a>
    <button class="top__menu" type="button" aria-label="Menu" aria-controls="sidenav" aria-expanded="false">☰</button>
    <nav class="top__links" aria-label="Site">
      <a href="/">Home</a>
      <a href="${SITE.github}" target="_blank" rel="noopener">GitHub</a>
      <a class="top__cta" href="/login">Open the console</a>
    </nav>
  </div>
</header>
<div class="shell">
  <aside class="side" id="sidenav"><nav aria-label="Documentation">${navHtml(page.slug)}</nav></aside>
  <main class="main" id="content">
    <nav class="crumbs" aria-label="Breadcrumb"><a href="/">Home</a><span>/</span><a href="/docs/">Docs</a>${page.index ? '' : `<span>/</span><span aria-current="page">${esc(page.title)}</span>`}</nav>
    <article class="doc">
      ${page.index ? '' : `<h1>${esc(page.title)}</h1><p class="doc__meta">Updated <time datetime="${dateModified}">${dateModified}</time> · <a href="${SITE.github}/blob/main/${esc(page.src)}" target="_blank" rel="noopener">Edit on GitHub</a>${page.family ? ` · Part of the <a href="${urlFor(page.family.slug)}">${esc(page.family.name)} family</a>` : ''}</p>`}
      ${body}
    </article>
    <nav class="pager" aria-label="Previous and next">
      ${prev ? `<a class="pager__prev" href="${urlFor(prev.slug)}"><small>Previous</small>${esc(prev.title)}</a>` : '<span></span>'}
      ${next ? `<a class="pager__next" href="${urlFor(next.slug)}"><small>Next</small>${esc(next.title)}</a>` : '<span></span>'}
    </nav>
    <footer class="foot">
      <span>© ${new Date().getFullYear()} ${SITE.name} · source-available, <a href="${SITE.licence.url}" target="_blank" rel="noopener">${SITE.licence.name}</a></span>
      <span><a href="${SITE.github}" target="_blank" rel="noopener">Source</a> · <a href="/docs/deploy/local/">Run it yourself</a>${hasPrivacy ? ' · <a href="/docs/privacy/">Privacy</a>' : ''}</span>
    </footer>
  </main>
  ${tocHtml ? `<aside class="aside">${tocHtml}</aside>` : ''}
</div>
${page.hasMermaid ? '<script src="/docs/assets/mermaid.min.js" defer></script>' : ''}
<script src="/docs/assets/docs.js" defer></script>
</body>
</html>
`
}

function indexBody() {
  const cards = nav.flatMap((g) => g.items.filter((it) => !it.index).map((it) => ({ ...it, section: g.section })))
  const featured = [
    ['architecture', 'How the pieces fit: a .NET control plane, a Python engine, TimescaleDB, Redis, a React console.'],
    ['modules/strategies', 'The live runner: lots × lot size, three levels of risk rules, one stop pipeline.'],
    ['modules/backtesting', 'Coverage first — a replay never runs on data that is not there.'],
    ['strategies/ghost-tangent-crossings', 'A strategy spec with the maths, the exits, and a worked example from a real run.'],
    ['deploy/local', 'Run the whole platform on your machine in an afternoon.'],
    ['research', 'The research behind the design: what was tried, what was measured, what was kept.'],
  ]
  return `
<section class="hero">
  <p class="hero__kicker">Documentation</p>
  <h1>${SITE.tagline}.</h1>
  <p class="hero__lead">${esc(SITE.description)} These pages are the design, the modules, the strategy specifications and the operating manual — written for the engineer who will run it and the trader who will trust it.</p>
  <div class="hero__actions">
    <a class="btn btn--primary" href="/docs/architecture/">Start with the architecture</a>
    <a class="btn" href="${SITE.github}" target="_blank" rel="noopener">Source on GitHub</a>
  </div>
</section>

<section class="cards" aria-label="Featured">
  ${featured
    .map(([slug, blurb]) => {
      const it = cards.find((c) => c.slug === slug)
      if (!it) return ''
      return `<a class="card" href="${urlFor(slug)}"><span class="card__section">${esc(it.section)}</span><span class="card__title">${esc(it.title)}</span><span class="card__blurb">${esc(blurb)}</span></a>`
    })
    .join('')}
</section>

<section class="gallery" aria-label="What it looks like">
  <h2 id="what-it-looks-like">What it looks like</h2>
  <p>The console, as it runs today. Operators see everything; traders see their own runs, the market, and their own broker.</p>
  <div class="gallery__grid">
    ${GALLERY.map(([file, caption]) => `<figure><a href="/docs/image/${file}" target="_blank" rel="noopener"><img src="/docs/image/${file}" alt="${esc(caption)}" loading="lazy" width="1440" height="900"></a><figcaption>${esc(caption)}</figcaption></figure>`).join('')}
  </div>
</section>

<section class="all" aria-label="All pages">
  <h2 id="all-pages">All pages</h2>
  ${nav.map((g) => `<h3>${esc(g.section)}</h3><ul>${g.items.filter((it) => !it.index).map((it) => `<li><a href="${urlFor(it.slug)}">${esc(it.title)}</a></li>`).join('')}</ul>`).join('')}
</section>
`
}

/* ------------------------------------------------------------------ main */

export async function buildDocs({ outDir }) {
  const docsOut = path.join(outDir, 'docs')
  await fs.rm(docsOut, { recursive: true, force: true })
  await fs.mkdir(path.join(docsOut, 'assets'), { recursive: true })

  // Some sources are private to the working copy (docs/roadmap is
  // gitignored — planning notes, not documentation). A deployment without
  // them builds the pages it has instead of failing the whole console build.
  const exists = async (rel) => fs.access(path.join(repo, rel)).then(() => true, () => false)
  nav = []
  for (const g of NAV) {
    const items = []
    for (const it of g.items) {
      if (it.index || (await exists(it.src))) items.push(it)
      else console.warn(`docs-site: skipping ${it.slug} — ${it.src} is not in this checkout`)
    }
    if (g.glob) {
      // One page per strategy spec, registry name as the title, kebab-case as the slug.
      const files = (await fs.readdir(path.join(repo, g.glob))).filter((f) => f.endsWith('.md') && f !== 'README.md').sort()
      for (const f of files) {
        const name = f.slice(0, -3)
        const slug = `strategies/${name.replace(/([a-z0-9])([A-Z])/g, '$1-$2').replace(/([A-Z]+)([A-Z][a-z])/g, '$1-$2').toLowerCase()}`
        const family = FAMILIES.find((fam) => fam.member.test(name))
        items.push({ slug, src: `${g.glob}/${f}`, title: name, spec: true, ...(family ? { canonical: family.slug, family } : {}) })
      }
    }
    if (items.length) nav.push({ ...g, items })
  }
  const flat = nav.flatMap((g) => g.items)
  const slugToUrl = new Map(flat.filter((it) => it.src).map((it) => [it.src.replace(/\\/g, '/'), urlFor(it.slug)]))
  // The repo README is linked from a few docs; it has no page here.
  slugToUrl.set('README.md', `${SITE.github}#readme`)
  hasPrivacy = flat.some((it) => it.slug === 'privacy')

  // First every page's source, description and dates: a family page lists its variants with their
  // descriptions, and the docs home is as new as its newest page.
  const drafts = []
  for (const item of flat) {
    const page = { ...item, hasMermaid: false, hasMath: false }
    if (page.index) {
      drafts.push({ page })
      continue
    }
    const raw = await fs.readFile(path.join(repo, page.src), 'utf8')
    // A spec's description leads with its name: two variants with the same Idea sentence still differ.
    const description = DESCRIPTIONS[page.slug] ?? (firstParagraph(raw, page.spec ? `${page.title}: ` : '') || `${page.title} — ${SITE.name} documentation.`)
    drafts.push({ page, raw, description, dateModified: gitDate(page.src), datePublished: gitFirstDate(page.src) })
  }
  const newest = drafts.reduce((max, d) => (d.dateModified && d.dateModified > max ? d.dateModified : max), gitDate('web/docs-site'))

  const pages = []
  for (let i = 0; i < drafts.length; i++) {
    const { page, raw } = drafts[i]
    let { description, dateModified, datePublished } = drafts[i]
    let body
    let toc = []
    if (page.index) {
      body = indexBody()
      description = SITE.docsDescription
      // The page is the navigation: it changes when a page is added or updated, not on every deploy.
      dateModified = newest
    } else {
      const withMath = renderMath(raw)
      page.hasMath = withMath !== raw
      const { marked, toc: t } = makeMarked(page, slugToUrl)
      body = await marked.parse(withMath)
      toc = t
      const family = FAMILIES.find((fam) => fam.slug === page.slug)
      const members = family ? drafts.filter((d) => d.page.family?.slug === family.slug) : []
      if (members.length) {
        const id = `the-${slugify(family.name)}-family`
        toc.push({ depth: 2, id, text: `The ${esc(family.name)} family` })
        body += `<h2 id="${id}"><a class="anchor" href="#${id}" aria-label="Link to this section">#</a>The ${esc(family.name)} family</h2>
<p>The other strategies in the ${esc(family.name)} family, each with its own specification:</p>
<ul>${members.map((d) => `<li><a href="${urlFor(d.page.slug)}">${esc(d.page.title)}</a> — ${esc(firstSentence(d.raw))}</li>`).join('')}</ul>\n`
      }
    }
    const prev = i > 0 ? flat[i - 1] : null
    const next = i < flat.length - 1 ? flat[i + 1] : null
    const html = layout({ page, body, toc, prev, next, description, dateModified, datePublished })
    const dir = page.slug ? path.join(docsOut, page.slug) : docsOut
    await fs.mkdir(dir, { recursive: true })
    await fs.writeFile(path.join(dir, 'index.html'), html)
    pages.push({ url: `${SITE.url}${urlFor(page.slug)}`, lastmod: dateModified, hasMermaid: page.hasMermaid, canonical: `${SITE.url}${urlFor(page.canonical ?? page.slug)}` })
  }

  // Assets: stylesheet, behaviour, KaTeX, mermaid, the screenshots.
  await fs.copyFile(path.join(here, 'docs.css'), path.join(docsOut, 'assets', 'docs.css'))
  await fs.copyFile(path.join(here, 'docs.js'), path.join(docsOut, 'assets', 'docs.js'))
  const katexDist = path.dirname(fileURLToPath(import.meta.resolve('katex/dist/katex.min.css')))
  await fs.mkdir(path.join(docsOut, 'assets', 'katex'), { recursive: true })
  await fs.copyFile(path.join(katexDist, 'katex.min.css'), path.join(docsOut, 'assets', 'katex', 'katex.min.css'))
  await fs.cp(path.join(katexDist, 'fonts'), path.join(docsOut, 'assets', 'katex', 'fonts'), { recursive: true })
  if (pages.some((p) => p.hasMermaid)) {
    const mermaid = fileURLToPath(import.meta.resolve('mermaid/dist/mermaid.min.js'))
    await fs.copyFile(mermaid, path.join(docsOut, 'assets', 'mermaid.min.js'))
  }
  await fs.cp(path.join(repo, 'docs', 'image'), path.join(docsOut, 'image'), { recursive: true })

  // Site-wide: robots and the sitemap. The console itself is behind a sign-in
  // and is asked not to be indexed; the landing page and the docs are.
  await fs.writeFile(path.join(outDir, 'robots.txt'), robotsTxt())
  // The homepage is web/home.html with its styles and script in src/home, so
  // its date is theirs rather than the build's: a lastmod that moves on every
  // deploy tells a crawler nothing. (It read index.html and src/pages/landing
  // until 23 Nov 2026, which stopped being the homepage on 8 Nov.)
  await fs.writeFile(path.join(outDir, 'sitemap.xml'), sitemapXml(pages, gitDate('web/home.html', 'web/src/home')))
  return pages.length
}

/**
 * Paths a crawler is asked not to fetch: the sign-in, the busiest console
 * pages, the API and the hubs. Every console route also answers with
 * X-Robots-Tag: noindex (Program.cs); this list only spares the crawl.
 */
const CRAWL_DISALLOW = ['/desk', '/admin', '/trader', '/login', '/invite/', '/api/', '/hubs/']

/** robots.txt for the whole site: the homepage and the docs open, the console's paths above closed. */
export function robotsTxt() {
  return `User-agent: *\nAllow: /\n${CRAWL_DISALLOW.map((p) => `Disallow: ${p}\n`).join('')}\nSitemap: ${SITE.url}/sitemap.xml\n`
}

/**
 * sitemap.xml: the homepage first, then every docs page as buildDocs collected them ({ url, lastmod, canonical? }).
 * A page that names another as its canonical is left out: a sitemap lists the addresses to index.
 */
export function sitemapXml(pages, homeLastmod) {
  const own = pages.filter((p) => !p.canonical || p.canonical === p.url)
  const urls = [{ url: `${SITE.url}/`, lastmod: homeLastmod, priority: '1.0' }, ...own.map((p) => ({ ...p, priority: p.url.endsWith('/docs/') ? '0.9' : '0.7' }))]
  return `<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">\n${urls
    .map((u) => `  <url><loc>${u.url}</loc><lastmod>${u.lastmod}</lastmod><priority>${u.priority}</priority></url>`)
    .join('\n')}\n</urlset>\n`
}

// Direct run: node docs-site/build.mjs [outDir]
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const outDir = path.resolve(process.argv[2] ?? path.join(here, '..', 'dist'))
  buildDocs({ outDir }).then((n) => console.log(`docs: ${n} pages → ${outDir}/docs`))
}
