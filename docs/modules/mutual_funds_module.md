# Mutual funds

Every Indian mutual fund scheme and its daily NAV, from AMFI's public files,
cleaned into a scheme master the desk can trust (Phase 1: the tables, the
nightly sync, the history backfill, a freshness check and a coverage page), and
on top of it a **fund analyst report** for any scheme (Phase 2, below): returns,
a worked ₹ SIP and lump sum, risk, the benchmark and category comparisons, the
expense ratio and the direct-versus-regular gap, each figure with its dates and
its source.

Facts only. Nothing here rates or recommends a fund: that needs SEBI Research
Analyst or Investment Adviser registration, which the desk does not hold. A
position in the category is a rank by a stated return among stated peers ("4th
of 31 by 3-year return"), never "best" or "top". No broker is involved: Dhan,
FYERS and Angel document no mutual fund API.

Code:
- `src/AlgoTrading.Infrastructure/Services/MutualFunds/`: the parser
  (`AmfiNavParser`), the daily sync (`MutualFundNavSync`), the history backfill
  (`MutualFundHistory`), the writes (`MutualFundStore`), the schedule
  (`MutualFundSchedule`) and the reads (`MutualFundQueries`);
- `src/AlgoTrading.Api/Services/MutualFundNavSyncService.cs` and
  `MutualFundBackfillService.cs`: the two hosted services;
- `src/AlgoTrading.Api/Controllers/MutualFundsController.cs`;
- console: **Data → Fund data** (`/data/mutual-funds`, admin): what is
  collected.

Phase 2 (the fund report):
- `Services/MutualFunds/Analytics/`: the arithmetic (`FundAnalytics`, on a
  `NavSeries`), category peer groups and benchmark choice
  (`FundClassification.cs`);
- `MutualFundBenchmarkSync`, `MutualFundTerSync`, `MutualFundStatsJob`: the
  nightly jobs, scheduled by `MutualFundAnalyticsSchedule`
  (`MutualFundAnalyticsState.cs`) and run by
  `src/AlgoTrading.Api/Services/MutualFundAnalyticsService.cs`;
- `MutualFundReports` (reads) and `MutualFundReportBuilder` (builds);
- `src/AlgoTrading.Api/Services/MutualFunds/MutualFundSummaryWriter.cs`: the
  written summary;
- `FundTypes.cs` and `FundTypeFigures.cs`: the fund types (SEBI's categories
  however AMFI spells them, the index funds by what they track) and each
  type's past figures; `MutualFundTypesService`: their reads;
- console: the **Mutual funds** workspace for every signed-in person (below):
  Start here at `/funds`, the explorer at `/funds/explore`, the report at
  `/funds/{code}`, the comparison at `/funds/compare?codes=` and the
  calculators at `/funds/calculators`.

## Sources

| What | Where | Notes |
| --- | --- | --- |
| Today's NAV of every scheme | `https://portal.amfiindia.com/spages/NAVAll.txt` | About 1.5 MB, semicolon-separated, one line per scheme with its latest NAV. The old `www.amfiindia.com/spages/NAVAll.txt` redirects here. 14,441 schemes on 1 Nov 2026. |
| NAV history | `https://portal.amfiindia.com/DownloadNAVHistoryReport_Po.aspx?tp=1&frmdt=01-Apr-2020&todt=29-Jun-2020` | `tp` is the scheme type: 1 open-ended, 2 close-ended, 3 interval funds. Dates as `dd-MMM-yyyy`. All schemes of the type in one answer. Starts on 1 Apr 2006. Gzipped on request. |
| A check, never a source | `https://api.mfapi.in/mf/{code}` | mfapi.in, a free mirror of AMFI's history. `GET api/MutualFunds/{code}/check` compares it with what we stored. |
| Benchmarks: NSE total-return indices | `POST https://www.niftyindices.com/BackPage/getTotalReturnIndexString` | The request niftyindices.com's own historical-data page makes: `{"cinfo":"{'name':'NIFTY 50','startDate':'01-Oct-2025','endDate':'30-Sep-2026','indexName':'NIFTY 50'}"}`, answered with a JSON array, newest first (`"Date":"30 Oct 2026","TotalReturnsIndex":"35043.45"`). The page allows a year a request; under a second each; `[]` for a range with no values. No cookie needed (1 Nov 2026). History from 30 Jun 1999 (NIFTY 50) and 1 Apr 2005 (the newer indices). |
| Total expense ratio | `https://www.amfiindia.com/api/populate-te-rdata-revised?MF_ID=All&Month=10-2026&strCat=-1&strType=-1&excel=true` | AMFI's TER page's download: one workbook a month, every scheme's TER for every day, the regular and direct plans side by side. About 4.4 MB, 62,000 rows, 20–30 s to produce. The page's JSON form serves 100 rows a request (625 a month), so it is not used. |
| Risk-free rate (Sharpe, Sortino) | RBI, National Summary Data Page (`rbi.org.in/Scripts/BS_NSDPDisplay.aspx?param=4`, "Ratios and Rates") | The 91-day Treasury Bill (primary) yield, read by hand and set in configuration with its date: 5.73% for the week ended 16 Oct 2026. Not fetched. |

AMFI's own page says 90 days per history request; the server answered a
105-day window too, but the backfill keeps to 90. A 90-day open-ended window
is 40–80 MB of text, and AMFI takes from a few seconds to two minutes to
produce it. A whole window, all three types, held 113,000 NAVs in 2006,
578,000 in 2020 (close-ended FMPs were many then), 445,000 in 2023 and
540,000 in 2026.

## Schedule

All times IST. Decided in `MutualFundSchedule.cs`; the result of every sync is
kept in `system_settings` (`mutualfunds.sync.last`), so a restart neither
repeats a sync nor forgets a failure.

| When | What |
| --- | --- |
| 23:30, every day | The daily file. AMFI publishes each business day's NAVs by about 23:00. Weekends and holidays too: liquid and overnight funds publish a NAV for calendar days, and the file holds only each scheme's latest one. |
| 07:00, when needed | The daily file again, only if the 23:30 run failed or did not reach the newest business day. |
| an hour after a failure | The daily file again. |
| a few minutes after the API starts | The first sync on a new server; afterwards the rules above make up anything missed while the API was down (a missed 07:00 still runs at 10:00). |

A **business day** is a weekday the NSE calendar does not close, the closest
public rule to AMFI's (AMFI publishes no holiday list). The NAV day **due** at
any moment is the last business day on or before the date 23 hours 30 minutes
earlier: on Tuesday at 07:00 that is Monday; on Monday at 23:00 it is still
Friday.

The history backfill (below) never starts by itself.

The fund report's jobs run after the NAV sync, one after another in one
service (`MutualFundAnalyticsService`), never 09:00–15:40 IST on trading days
(15:55 from 7 Dec 2026) and never while the NAV sync runs:

| When | What |
| --- | --- |
| 23:45, every day | The benchmark TRIs: the last ten days of each index, then any history not yet fetched. Then AMFI's TER for the current month (and the month before during a month's first five days). |
| 07:15, when needed | Either again, only if the 23:45 run failed or the TRIs fell short of the business day due. |
| an hour after a failure | That job again. |
| when a newer full NAV day is stored | The category ranking. While the NAV history backfill fills older years, again at most every six hours, so more schemes get their 3 and 5-year figures. |
| when an admin asks | `POST api/MutualFunds/analytics/{benchmarks,ter,stats}`: at the service's next look outside market hours. |

Each benchmark's history back to `BenchmarkFrom` (1 Jan 2006, before AMFI's NAV
history begins) is fetched **once, by itself**, unlike the NAV backfill: about 21
one-year requests an index, 189 in all, 2.5 s apart, about ten minutes on the
first night. It resumes where it stopped; a window that comes back empty ends that
index's history (the index did not exist yet).

## Tables

`mf_schemes`, one row per AMFI scheme code (a code is one plan and one option
of a fund, so "UTI Nifty 50 Index Fund" is 120716 direct growth and 100822
regular growth, and more):

| Column | |
| --- | --- |
| `SchemeCode` | AMFI's code, the key |
| `IsinGrowth`, `IsinReinvest` | AMFI's "ISIN Div Payout/ ISIN Growth" and "ISIN Div Reinvestment"; null unless a well-formed ISIN |
| `Amc`, `SchemeName` | the AMC line the scheme sits under; the name as AMFI writes it (the base name in the daily file) |
| `Plan` | `direct`, `regular` or `unknown` |
| `Option` | `growth`, `idcw`, `other` (bonus, unclaimed amounts) or `unknown`; `OptionLabel` keeps AMFI's words ("Monthly IDCW Option") |
| `Category` | the section line, e.g. `Open Ended Schemes(Equity Scheme - Large Cap Fund)` |
| `FirstNavDate`, `LastNavDate`, `LastNav` | the stored NAV range and the newest NAV |
| `IsActive` | a NAV within 30 days of the newest NAV day in AMFI's latest file (not of today: a sync that has failed for a week must not retire every scheme) |
| `FirstSeenUtc`, `LastSeenUtc` | when a sync first and last read it |

`mf_nav`: `SchemeCode`, `Date`, `Nav` (`numeric`, exactly as AMFI wrote it,
2 to 8 decimals), `Source` (`amfi-daily` or `amfi-history`). Primary key
(`SchemeCode`, `Date`). A TimescaleDB hypertable on `Date` with 90-day chunks,
compressed once a chunk is 30 days old (segmented by scheme, ordered by date).
Measured locally: a full 90-day chunk of about 540,000 NAVs is 55 MB before
compression and 6 MB after. No retention policy.

How the two sources merge:
- **The daily file** decides the name, AMC, category and ISINs, and the plan
  or option when it states one. It writes a NAV only for a day newer than the
  scheme's stored last day, or the same day with a different value (AMFI's
  correction). Dormant schemes keep a years-old NAV in the file; it is written
  once. NAVs, master and active flags go in one transaction.
- **The history** adds schemes the master lacks (closed and merged ones, marked
  inactive) and fills only what is unknown or empty. Its full NAV names often
  state what the daily file leaves blank: 119527, blank in the daily file, is
  "Aditya Birla Sun Life Large Cap Fund-DIRECT - IDCW" in the history.
- A NAV day already stored with the same value is never rewritten, so every
  run, and every repeat of a run, is idempotent.

Phase 2 adds three tables:

`mf_benchmark_tri`: `IndexName` (niftyindices.com's name, e.g. `NIFTY 50`),
`Date`, `Value` (`numeric`, as published). Key (`IndexName`, `Date`). A
hypertable with one-year chunks, compressed after 30 days, segmented by index.
About 5,000 rows an index from 2006.

`mf_ter`: `NsdlSchemeCode` (AMFI's TER key; for the rows AMFI files under "NSDL
Code not allocated", which several schemes share, `name:` and the name key),
`Date`, `SchemeName`, `NameKey` (the name reduced to words), `SchemeType`,
`Category`, `RegularTer`, `DirectTer` (percent a year; null when AMFI gives
none). Key (`NsdlSchemeCode`, `Date`), index (`NameKey`, `Date`). A hypertable
with one-year chunks, compressed after 90 days (the current month is reread every
night). About 62,000 rows a month. Only the two plans' total TER is kept: AMFI's
components changed with SEBI's 2026 TER rules (base expense ratio, brokerage,
transaction cost, statutory levies, in place of base TER, 6A(b), 6A(c), GST), and
the parser finds the totals by their headers in either layout.

`mf_scheme_stats`: one row per ranked scheme: `AsOfDate`, `PeerKey`, `Plan`,
`Return1y/3y/5y` (fractions), `Rank1y/3y/5y`, `Peers1y/3y/5y`, `ComputedUtc`.
Replaced by each run; not a time series.

`mf_type_stats` (since 8 Dec 2026): one row per fund type with figures, the
median direct growth fund of the type: `TypeId`, `AsOfDate`, `Funds`,
`Median1y/3y/5y/10y` with the funds behind each, `Quartile1_5y` and
`Quartile3_5y` (the 25th and 75th percentile of the 5-year return),
`MedianVolatility`, `WorstFall` (the median of each fund's largest fall from a
high since `WorstFallFrom`, 1 Jan 2016, counting only the `WorstFallFunds`
funds with a NAV before `WorstFallAliveBefore`, 1 Jul 2019, so that every one
went through March 2020), `ComputedUtc`. Since 8 Dec 2026 also
`Quartile1_10y` and `Quartile3_10y`, and the typical fund's fall: of the funds
behind `WorstFall`, the one whose own largest fall is nearest the median (the
lower scheme code on a tie), as `TypicalFallScheme`, `TypicalFall`,
`TypicalFallPeak` (the first day at the high), `TypicalFallTrough` and
`TypicalFallRecovered` (null when not back at the high yet), so Start here can
say "from Jan 2020 to Mar 2020 a typical fund of this type fell from ₹1,00,000
to ₹62,052, and was back by Nov 2020". Since 8 Dec 2026 also `WorstYear`: the
median of each fund's worst 12 months in a row since 1 Jan 2016 (for every NAV
day, the change from the last NAV on or before the same day a year earlier,
within 7 days so a gap is not read as a year; the lowest of those), among the
`WorstYearFunds` funds open before 1 Jul 2019, with `WorstYearStart` and
`WorstYearEnd` of the fund nearest the median. It is the Fund types table's
"Worst year": what money put in on the unluckiest day and taken out a year
later did. A calendar year would hide a fall inside it (the Nifty 50 ended 2020
up after falling 38% in March). The middle fund's 12 months need not be when
most of the type had theirs, so `WorstYearCommonMonth` (the first of the month)
and `WorstYearCommonFunds` give the month in which the most funds' worst 12
months ended (the middle fund's month on a tie, else the earliest): 15 of 16
balanced advantage funds ended theirs in March 2020, the middle one in
September 2025. The console then names both ("middle fund Sep 2024 to Sep
2025; 15 of 16 funds' worst 12 months ended Mar 2020"). Fractions. Written by the stats job in
the same run and transaction as `mf_scheme_stats`, from the same checked NAVs
(NAV jumps taken out); replaced each run. A percentile is Excel's
PERCENTILE.INC (linear between the two nearest funds).

The jobs' state is in `system_settings`, one small key each
(`mutualfunds.analytics.benchmarks`, `.benchmarks.history`, `.ter`, `.stats`,
`.requested`), since a value may not exceed 2,000 characters.

## Endpoints

The reads are open to every signed-in person, with no grant: the console's
Mutual funds section is in every account, a trader's and a view-only one's
(since 7 Dec 2026; before that they needed the `market-data` grant). The rest
are admin-only.

| | |
| --- | --- |
| `GET api/MutualFunds/coverage` | Schemes and active schemes by plan, option, category and AMC; NAV rows (TimescaleDB's estimate above 2 million), first and last date, the newest full NAV day, the day due and how many business days behind; the last sync; the backfill. The desk checkup reads it. |
| `GET api/MutualFunds/schemes?search=&plan=&option=&active=&take=` | Name or AMC containing the text (any case), or the exact code or ISIN; active first. `take` up to 200. Each answer carries its fund type (`typeId`), for the plain name. |
| `GET api/MutualFunds/explore?search=&type=&category=&plan=&option=&fullHistory=&sort=&dir=&skip=&take=` | The fund explorer: active growth and IDCW schemes, searched (name, AMC, code or ISIN), filtered by fund type (an id from `types`, both AMFI spellings as one; 400 for an unknown id), category key (kept for old addresses), plan (`direct`, `regular`) and option (`growth`, `idcw`); `fullHistory=true` leaves out the schemes with too little history for figures (under a year of NAVs to the latest, or a growth option the nightly ranking has no row for; an IDCW option with a year of NAVs stays, its row saying why it has none) and `shortHistory` counts them either way; sorted by `name`, `return1y`, `return3y`, `return5y`, `return10y`, `ter` or `volatility` (`dir` `asc` or `desc`; a return runs highest first, the rest lowest first), schemes without the figure last; `take` up to 100. Each row carries its `typeId`. With every category and every fund type (in four families, with its count and the AMFI names its schemes are filed under), and notes on what the figures are. See [The fund explorer](#the-fund-explorer). |
| `GET api/MutualFunds/{code}/nav?from=&to=` | One scheme's NAVs as AMFI publishes them, oldest first; dates `yyyy-MM-dd`, either may be left out. With `jumps`: the one-day changes in them that are not market moves, by the rule every return uses (see [NAV jumps](#nav-jumps-that-are-not-market-moves)). |
| `POST api/MutualFunds/sync` | Runs the daily sync now and answers with its result. Admin-only. |
| `POST api/MutualFunds/backfill?from=&maxWindows=&restart=` | Starts or resumes the history backfill. Admin-only. |
| `DELETE api/MutualFunds/backfill` | Pauses it before its next request. Admin-only. |
| `GET api/MutualFunds/{code}/check` | Our NAVs against mfapi.in's, day by day. Admin-only. |
| `GET api/MutualFunds/{code}/report?asOf=` | The fund report (below), to the scheme's last NAV on or before `asOf` (its last NAV when left out). 404 `{message}` for an unknown scheme or one with no NAV by then. |
| `GET api/MutualFunds/{code}/report/summary?asOf=` | The report's written summary, or the reason there is none. Slow the first time (a model call). The console no longer calls it (see The written summary). A Viewer gets only a kept one. |
| `GET api/MutualFunds/compare?codes=a,b,c,d` | 2 to 4 schemes' reports, all ending on the newest NAV day every one of them has. 400 for a bad list, 404 for an unknown code. |
| `GET api/MutualFunds/types` | Every fund type (id, plain name, family, whether it is for a beginner) with its past figures from `mf_type_stats` (null until the stats job has run), and notes on what the figures are. See [Fund types](#fund-types). |
| `GET api/MutualFunds/types/{id}/funds?take=3` | A type's funds by one fixed rule, the same for every type: direct plan, growth, at least 5 years of NAVs, no lock-in (an ELSS scheme holds money for 3 years; AMFI files ELSS index funds such as 360 ONE ELSS Tax Saver Nifty 50 Index Fund with the index funds, so the scheme's name counts as well as its category: `FundTypes.LockInYears`), lowest TER first (unknown TER last), then name and code. With the rule in words, the type's direct growth funds and how many meet the rule. `take` 1 to 5 (400 otherwise); 404 for an unknown type. |
| `POST api/MutualFunds/analytics/{job}` | `benchmarks`, `ter` or `stats`: run that job at the service's next look outside market hours. Admin-only. |

`coverage` also carries `analytics`: the benchmarks stored (rows, range,
history complete), the TER's latest day and schemes, the ranking's day and
schemes, each job's last run and the jobs asked for.

## The history backfill

`POST api/MutualFunds/backfill` (admin). It reads AMFI's history in 90-day
windows, newest first, from yesterday back to 1 Apr 2006 (`from=` stops it
earlier), each window as open-ended, close-ended and interval schemes in turn.

- **Paced and light.** One request at a time, 2.5 s before each
  (`MutualFunds:RequestPaceSeconds`); each answer is streamed and written 5,000
  NAVs per statement, so memory stays flat whatever the window's size.
- **Resumable by window.** The state (`mutualfunds.backfill` in
  `system_settings`) records the first day of the oldest window finished. A
  run stopped anywhere, a pause or a restart repeats at most one window, and
  repeating it writes nothing new. Once asked for, it carries on after deploys
  until it is done or paused.
- **Out of the desk's way.** It does not run from 08:40 IST on NSE trading days
  (ahead of the 08:45 morning job) to 15:40 (15:55 from 7 Dec 2026), nor while
  MCX is in session, when the crude strategies run live on the same small
  server. So on a trading day it runs from the MCX close (23:30 or 23:55) to
  08:40, which is more than the whole backfill needs, and all weekend. No request
  starts within 5 minutes of that edge, and a request still going when it comes
  is stopped there and its window repeated, which writes nothing new.
- **Failures.** A request that fails, or takes longer than 20 minutes, is
  tried again after 30 s, 2 and 5 minutes, each time only if the backfill may
  still run; then the backfill waits an hour and tries that window again. An
  open-ended window that comes back empty is a failure, never a gap: every
  window since 2006 has open-ended NAVs.
- **Compression as it goes.** After each window it compresses the chunks it has
  finished with, so it never leaves gigabytes for the 12-hourly policy job to
  compress in one go, perhaps during a session.
- `maxWindows=N` stops after N windows (a trial); `restart=true` starts again
  from yesterday.

Measured on a Mac against AMFI (1 Nov 2026), six windows: 17 s to 2 minutes
a window. From yesterday back to April 2006 is 84 windows: expect about 30–40
million NAVs, two to four hours on the server, and roughly 400 MB once
compressed (3–4 GB before). Follow it on the
coverage page or in `coverage` → `backfill`; check a few schemes with
`GET api/MutualFunds/{code}/check` when it is done.

## Freshness

The [desk checkup](checkup.md) (before the open, weekly and on request) reads
`coverage`: two business days without a new full NAV day is worth a look,
with the last sync's result; one day behind at 08:55 is a note. A "full" NAV
day has NAVs for at least half as many schemes as the busiest day of the
fortnight before it, so a Sunday with only the liquid funds' NAVs never passes
for a fresh file.

## Known data-quality issues

From the files of 1 Nov 2026 and the history windows read while building this:

- **Blank plans and options.** 5,709 of 14,441 daily rows have no Plan and
  5,715 no Option. A blank plan is read from the name ("Direct" first, since
  "Regular" can also be an IDCW frequency, as in "Direct Plan - Regular
  Dividend"); a blank option from the name, with fund-name words such as
  "Growth Fund" and "Dividend Yield" taken out first, then from the ISINs (only
  an IDCW option has a reinvestment ISIN). What none of them says stays
  `unknown`: ETFs, and plans from before direct plans existed (2013) such as
  "Retail Plan", "Institutional Plan" or "Plan B".
- **One option, many spellings.** Growth is "Growth", "Growth Option",
  "GROWTH", "GROWTH OPTION", "Direct Growth", "Cumulative"; IDCW in dozens of
  forms ("Payout of Income Distribution cum capital withdrawal option",
  "Daily - IDCW", "Dividend Option"…). The console writes "Growth" or "IDCW" for
  them, never AMFI's spelling (`schemeOptionText`); AMFI's label shows only for
  another option, where it says more ("Bonus Option").
- **Dormant schemes.** About 5,400 rows carry a last NAV from 2008–2025 (617
  from 2018). They are stored once and marked inactive.
- **NAVs that are not NAVs.** 241 rows have no usable NAV, mostly 0.0000 for
  written-off segregated portfolios. AMFI may also write "N.A.". Neither is
  stored: a missing day is a gap.
- **ISIN fields.** "-" for none, "Redeemed", a code that is not an ISIN
  ("HDFCNIVODG"), and trailing spaces. Only well-formed ISINs are kept. A few
  growth ISINs belong to two scheme codes, so ISIN is not unique. Rows from
  2006 have no ISINs at all.
- **Look-alike schemes.** Some funds list two codes with the same name, plan
  and option (Axis Children's Fund: 135762 and 135764 are both direct growth);
  the name alone does not tell them apart.
- **Categories change name.** "Equity Scheme - Large Cap Fund" and "Equity
  Schemes - Large Cap Fund" both occur, and older sections ("Open Ended
  Schemes(Income)", "Growth") hold schemes classified before SEBI's 2017
  categories. Categories are stored as AMFI writes them (the history's
  "Open Ended Schemes ( Income )" tidied to the daily file's spacing); mapping
  them to SEBI's categories is Phase 2.
- **Weekend NAVs.** Liquid and overnight funds have NAVs for weekends: 827
  schemes dated Saturday 31 Oct and 712 Sunday 1 Nov in the daily file. Some
  have Sunday NAVs but not Saturday's. mfapi.in lacks some of these.
- **Two name forms.** The daily file gives the base name ("UTI Nifty 50 Index
  Fund") with plan and option in their own columns; the history gives the full
  NAV name ("UTI Nifty 50 Index Fund - Growth Option- Direct").
- **No data looks like success.** For a range with no NAVs (before April 2006,
  or no interval fund that week) AMFI answers HTTP 200 with its download form
  in HTML. The parser tells the form from a file by the header line.
- **Encoding.** UTF-8 with CRLF line ends; a section line carries a curly
  apostrophe ("Children’s Fund").

Spot checks against mfapi.in on 1 Nov 2026 (UTI Nifty 50 direct and regular,
a liquid fund and one more scheme) matched on every common day. 30 Oct 2026:
162.3751 (120716, direct growth) and 159.8799 (100822, regular growth), as in
AMFI's file; the parser tests hold both.

## The fund report (Phase 2)

For one scheme, as of its last NAV (or a day asked for):

- **What history it rests on**: "NAVs from 1 Sep 2016 to 30 Oct 2026 (2,503
  days with a NAV)", and whether that is the scheme's whole history. It is only
  once the NAV backfill has covered at least a week before the first stored NAV
  and found nothing (or the backfill is done, or the history reaches April
  2006). Until then the report says older NAVs may still arrive, and the longer
  periods stay empty with that reason. While the backfill runs (2–4 hours once
  started) many schemes are in this state.
- **Returns**: 1, 3, 5 and 10-year annualised returns; each calendar year (the
  current one year to date); the trailing 3-year return on every day it exists
  (lowest, highest, median, share below zero, share above the benchmark).
- **Worked ₹ examples**, for each period: ₹10,000 a month on the first NAV day
  of each month, valued on the as-of day, with its XIRR; and ₹2,00,000 invested
  on the SIP's first day. No stamp duty, exit load or tax.
- **Risk**: annualised volatility (3 years, or 1), Sharpe and Sortino with the
  risk-free rate named, the deepest fall over 3, 5, 10 years and the whole
  stored history with its peak, trough and recovery date ("not recovered by"
  otherwise), and the fall from the highest NAV stored.
- **Against the benchmark**: the benchmark's return over the same dates and the
  difference (the tracking difference for an index fund), beta, upside and
  downside capture, and for an index fund or ETF the tracking error.
- **Category**: the scheme's rank by 1, 3 and 5-year return among its peers (its fund type, or the funds that copy the same index),
  with the peers' median, highest and lowest, from the nightly ranking.
- **Cost**: the TER in effect (both plans, and this plan's), the middle TER of
  the peers in the nightly ranking that have one (`PeerTerMedianPct`, with
  their count), and the direct-versus-regular gap in ₹ on the same SIP and
  lump sum, from the two plans' own NAVs.
- **Sources** (each with its as-of day), **notes** for every gap, and the
  disclaimer: information about past NAVs, not investment advice.

An IDCW option's report says that its NAV falls by each payout, so its returns
leave the payouts out. A figure that cannot be computed is null with its reason;
"not known yet" is never shown as a number.

### In short, and Detailed figures (console)

The console's report opens on an **In short** box (`lib/fundReportShort.ts`,
`inShort`): up to five lines worked out from the report's own figures by fixed
rules, with no model asked. What the fund is (its type in plain words, usual
risk and what it holds, linked to its card on Fund types); what ₹5,000 a month
would have grown to over the last 5 and 10 years (the worked SIP examples
scaled from ₹10,000, rounded to ₹100); its deepest fall told in rupees
("₹1,00,000 in it on 17 Jan 2020 showed as ₹61,800 on 23 Mar 2020, and was
back by 24 Nov 2020, 8 months after the low"); its yearly cost beside the
middle cost of its peers (given only when 2 or more peers have a TER); and for
an index fund, how many points a year it trailed or led its index over 5
years (else 3, 1 or 10), the tracking difference. A line whose figures the
report lacks is left out. On a report as of an earlier day the sums are dated
instead of "today".

Sharpe and Sortino, the benchmark panel (beta, capture, tracking error) and
the rolling returns sit below the cost under a folded **Detailed figures**
section; the trailing returns, worked examples, calendar years, volatility
and falls stay open.

### How each figure is computed

The rules are written once, here; `FundAnalytics` follows them, and an
independent Python implementation of the same text checks it
(`tests/AlgoTrading.UnitTests/Fixtures/MutualFunds/Analytics/reference.py`).

- **Lookups.** A period starts on the first NAV **on or after** its anniversary
  (an N-year period to E starts on or after the same day N years before E;
  29 Feb becomes 28 Feb). A NAV found that way is usable only **within 7 days**
  of the day wanted: a longer gap is a hole in the history, not a start.
- **Coverage.** An N-year figure needs the stored series to start on or before
  the anniversary. Otherwise: "not enough history: the NAVs start on …, after …".
- **Annualised return**: (NAV_E / NAV_S) ^ (365 / days) − 1, over the actual
  days between the two NAVs.
- **Calendar year Y**: from the last NAV of Y−1 (in its last week) to the last
  NAV of Y (in its last week), or to E for the current year (year to date). Not
  annualised.
- **Rolling 3-year**: the trailing 3-year return as it stood on each NAV day.
  Against a benchmark, a window counts when the benchmark has a value on its end
  day and within 7 days before its start; "above" means strictly higher.
- **SIP**: 12N instalments, the last in E's month, each on the first NAV day on
  or after the 1st (within 7 days); units = Σ 10,000 / NAV; value = units ×
  NAV_E. XIRR solves Σ amount / (1 + r) ^ (days / 365) = 0 by bisection (one
  root: payments, then one value). **Lump sum**: ₹2,00,000 on the SIP's first
  instalment day.
- **Volatility**: the sample standard deviation (n − 1) of the returns between
  consecutive NAVs over the last 3 years (1 when the history is shorter), ×
  √(returns a year), where returns a year = returns / (days / 365.25): about 248
  for an equity fund, 326–365 for a liquid fund with weekend NAVs.
- **Sharpe** = mean(r − rf/P) / sd(r) × √P; **Sortino** = mean(r − rf/P) /
  √(Σ min(0, r − rf/P)² / n) × √P, with P the returns a year and rf the
  configured yearly rate.
- **Drawdown**: the lowest NAV / running peak − 1 in the window; the peak is the
  first day the peak value was reached; the recovery is the first day after the
  trough with the NAV back at that peak.
- **Benchmark periods**: the benchmark's value on E itself (when the TRI is not
  yet updated for E, the comparison is empty with that reason) and its last value
  within 7 days on or before the fund's start, annualised over the fund's days.
- **Beta**: cov / var (n − 1) of the returns between consecutive days both series
  have, over 3 years from the last common day (1 when shorter). **Tracking
  error**: the annualised sample standard deviation of the daily return
  difference over 1 year (SEBI's disclosure convention). **Capture**: 36 monthly
  returns ending on the last common day, each month from the first common day on
  or after the same day a month earlier; downside capture = geometric-mean fund
  return / geometric-mean benchmark return × 100 over the months the benchmark
  fell, upside over the months it rose; at least 3 such months.
- **Direct versus regular**: the same SIP and lump sum on both plans' series as
  of the report's day; gap = direct − regular, in rupees.

### Benchmarks

| Index (niftyindices.com) | Compared with |
| --- | --- |
| NIFTY 50, NIFTY NEXT 50, NIFTY 100, NIFTY 500, NIFTY MIDCAP 150, NIFTY SMALLCAP 250, NIFTY LARGEMIDCAP 250, NIFTY BANK, NIFTY500 MULTICAP 50:25:25 | Index funds and ETFs whose name names the index: its words followed by nothing or by "Index", "ETF", "Fund", "BeES", "Plan" and the like, so "Nifty 50 Equal Weight", "Nifty 100 Low Volatility 30" or "Nifty Private Bank" match nothing. |
| NIFTY 100 | Large Cap funds |
| NIFTY LARGEMIDCAP 250 | Large & Mid Cap |
| NIFTY MIDCAP 150 | Mid Cap |
| NIFTY SMALLCAP 250 | Small Cap |
| NIFTY500 MULTICAP 50:25:25 | Multi Cap |
| NIFTY 500 | Flexi Cap, Focused, Value, Contra, Dividend Yield, ELSS |

The category mapping is AMFI's first-tier benchmark list (SEBI circular of 27 Oct
2021), NSE's index of each NSE/BSE pair, and the report says so: "the usual
benchmark of the category; the fund's own SID may name another". Debt and hybrid
schemes (whose benchmarks are CRISIL's), sectoral and thematic funds (each its
own index), pre-2017 categories and index funds on other indices show "Benchmark
not collected yet" or "No benchmark", with the reason. Total-return indices, not
price indices: a NAV includes reinvested dividends, so a price index would flatter
every fund.

### Category comparison

Peers (`FundPeers`, since 8 Dec 2026) are the active schemes of the same fund
type (`FundTypes`), same plan, growth option, with a NAV on the day ranked. A
type is one SEBI category under either of AMFI's names for it: the daily file
writes SEBI's 2017 names and the sections renamed in 2026 side by side ("Debt
Scheme - Short Duration Fund" and "Income/Debt Oriented Schemes - Short Term
Fund", "Equity Scheme - Large Cap Fund" and "Equity Schemes - Large Cap Fund"),
and read apart a category looked a third of its size. Until 8 Dec the groups were
AMFI's spellings, with only the obvious ones folded.

An index fund or an ETF is ranked only against funds of its kind (index funds
apart from ETFs) that copy the same index, read from the scheme's name: the run
of words from the index's provider (Nifty, BSE, Sensex, CRISIL, MSCI, FTSE,
Nasdaq, NYSE, Hang Seng, S&P) without the wrapper's words (Index, Fund, ETF,
BeES, Exchange Traded, Maturity), the plan's, or a former name, with months and
a few spellings made one ("April 2033" and "Apr 2033", "Large Midcap" and
"LargeMidcap", "3 to 6 Months" and "3-6 Months", "S&P BSE Sensex" and "BSE
Sensex", "Nifty" alone as the Nifty 50). Ranked among every index fund, UTI
Nifty 50 Index Fund (direct) was 189th of 245 on 7 Dec 2026, a place that
described the Nifty 50 against midcap and sector indices rather than the fund.
On the stored names of 8 Dec 2026, 27 direct-plan index funds copy the Nifty 50,
19 the Nifty Next 50, 16 the Nifty Midcap 150 and 11 the BSE Sensex; a fund
alone on its index shows "Only one ranked". Gold and silver ETFs all follow the
metal's price and rank by type. Close-ended, interval and life-cycle schemes keep
AMFI's category and scheme type; pre-2017 sections ("Income", "Growth") have no
peer group. The report names the group ("Index funds that track Nifty 50") and
says on what basis.

A rank is 1 for the highest return, shared on ties, among the peers with a return
for the period; while the NAV backfill runs, the 3 and 5-year counts are smaller,
and the report says so.

### TER and the gap between plans

AMFI's TER file names a scheme, not each plan and option, so a scheme is matched
by its base name reduced to words (`NameKey`: "Axis Children's Fund" and the
file's escaped "Axis Children&apos;s Fund" both become "axis childrens fund"),
and only when exactly one TER scheme has that name; otherwise the report says
why. On the files of 1 Nov 2026, 2,160 of 2,172 TER names matched the daily
file's base names exactly, and the other 10 differ only by that escaped
apostrophe. The TER shown is the newest within 45 days before the report's day.
The direct-versus-regular gap does not use the TER: it comes from the two plans'
own NAVs, so it holds whatever the expense ratio was over the years.

### The written summary

The console does not show it: the report page's In short box, worked out by
fixed rules, took its place, so the page never waits on a model or shows an
empty section. The endpoint and the writer remain.

A pseudo-agent, **Fund Analyst** (`fund-analyst`), describes the report in one
paragraph, through the analyst tier's Amazon Bedrock models only (NVIDIA's free
tier may not serve platform users). `MutualFundSummaryWriter` shows it only when
every number, date and time is the report's (`AiFactCheck`) and no advice or
rating word appears: the Portfolio guard (`PortfolioAdviceGuard`: English, Hindi
and Hinglish) plus best, worst, top, star, rating, outperform, underperform,
safe and guaranteed. The scheme's, AMC's, category's and benchmark's names are
taken out before the wording check, so "Target Maturity" or "Opportunities Fund"
in a name is not read as advice. A paragraph that fails is sent back once with
what failed; a second failure leaves the page without a summary, and it says
why. A summary that passed is kept in memory for 12 hours per scheme, day and
facts. Without a Bedrock model there is no summary; the report is complete
without it.

A view-only account (`Viewer`) is given a summary only when one is already
kept; it never makes the desk ask a model, and otherwise reads that no summary
has been written for this report yet.

### The fund explorer

`MutualFundExplorer` serves the console's explorer from the nightly ranking
(`mf_scheme_stats`), so a request computes nothing: the active growth and IDCW
schemes and the ranking are read into memory (about nine thousand rows) and
kept for five minutes, and each request filters, sorts and pages that.

Since 7 Dec 2026 the ranking also stores, per scheme:

* the **10-year** trailing return, rank and peers, by the same rules as 1, 3
  and 5 years;
* the **volatility**: the report's figure (annualised volatility of daily NAV
  returns over 3 years, or 1 when the history is shorter);
* the plan's **TER**: the report's match of AMFI's disclosure by the scheme's
  name within 45 days of the NAV day, none when two TER schemes share the name.

The columns arrive with migration `20261207173829_MutualFundExplorerFigures`
and are blank until the ranking next runs (after 23:45 IST, or at once with
`POST api/MutualFunds/analytics/stats`).

An IDCW option shows no figures: its NAV falls by each payout, so its NAV
change is not what a holder earned; the growth option of the same scheme shows
them. AUM is not collected, so it is neither shown nor sortable. A sort is the
reader's choice of column; a place among peers is a rank by a stated past
return, never a rating.

Since 8 Dec 2026 the console opens the explorer on direct plans and growth
options, the figures someone new to funds compares, and leaves out the schemes
with too little history for figures (`ShortHistory`: under a year of NAVs to
the latest, or a growth option the ranking has no row for). On 8 Dec 2026 that
was 401 of the 1,846 active direct growth schemes, rows of dashes that had
filled a page sorted by name; a box names how many and brings them back.

Since 8 Dec 2026 the ranking reads each eligible scheme's daily NAVs from a
month before the 10-year anniversary, 100 schemes a read (no read holds more
than a few hundred thousand rows; about eight million rows a night), checks
them for NAV jumps (below) and computes every period, the volatility and the
row's `NavNote` from the checked series. Migration
`20261207192406_MutualFundNavNote` adds the note.

### NAV jumps that are not market moves

AMFI's history carries a scheme's NAV as published. When an AMC changes a
unit's face value (₹10 to ₹1,000, as many liquid and overnight funds did), the
NAV jumps by a power of ten in a day, and read as a return that made a liquid
fund's 10-year return 68% a year. Found on 8 Dec 2026 in the explorer: Edelweiss
Liquid Fund (×100 on 2 Jul 2017), UTI Overnight Fund (×100 on 3 May 2018) and
ICICI Prudential Overnight Fund (×10 on 17 Aug 2022).

One rule (`Analytics/NavJumps.cs`) for every place a return is computed: the
nightly ranking (the explorer's figures and the category places), the fund
report, the comparison and the calculators (the NAV endpoint sends the jumps
and the console applies them, `checkedNavs` in `web/src/lib/fundCalc.ts`).
Each stored NAV is set against the stored NAV before it, when the two are at
most 31 days apart:

| Ratio (NAV over the NAV before) | Read as | Treatment |
| --- | --- | --- |
| Within 3% of 10, 100, 1,000 or 10,000, or of 0.1, 0.01, 0.001, 0.0001 | The unit's face value changed | Every NAV before it is multiplied by that power of ten (what a holder's units were converted at), so returns run across it; today's NAV stays AMFI's. |
| Otherwise 1.5 or more, or 0.5 or less; for a debt fund also 1.1 or more | Not a market move (a merger, a write-back, a bad value) | Not computed across: the NAVs used start on the newest such day, and every period, worked example and figure that would span it is blank with the reason. |

An equity fund's worst day was about −13%, so the bounds leave every market day
alone. A debt fund's fall keeps the general bound: a credit write-down is a real
loss and must show. A one-day typo by a power of ten undoes itself (two unit
changes that cancel). The report says each jump in its notes and, for a cut,
in its history line; the explorer says the scheme's newest jump under the
table; the calculators say it above the result.

### Checks

- `MutualFundAnalyticsReferenceTests`: six schemes' real NAVs (mfapi.in) and four
  NIFTY TRIs (niftyindices.com), 1 Sep 2016 to 30 Oct 2026, against the
  independent Python implementation's numbers to 1e-9: UTI Nifty 50 direct and
  regular, Mirae Asset Large Cap, Nippon India Small Cap, HDFC Liquid (weekend
  NAVs) and UTI Nifty Next 50 (too young for 10 years).
- The module research note's worked example reproduces: UTI Nifty 50 Index Fund
  direct (120716) as of 30 Oct 2026: ₹10,000 a month from 1 Nov 2021 (60
  instalments) is ₹6,79,412, XIRR 4.92% (regular ₹6,77,240, 4.79%); ₹2,00,000
  from 1 Nov 2021 is ₹2,69,565 (₹2,68,021); 1, 3 and 5-year returns −10.16%,
  7.38%, 6.16%; the deepest 5-year fall −15.91% (17 Jan to 17 Jun 2022,
  recovered 1 Nov 2022). Its tracking error against the NIFTY 50 TRI over the
  year is 0.02%, its TER 0.25% direct and 0.37% regular.
- Against a scratch TimescaleDB (1 Nov 2026): the benchmark sync stored 9 indices
  from 2016 in two minutes, matching an independent fetch of the NIFTY 50 TRI on
  all 2,518 days; the TER sync read 62,774 rows; a warm report took 50–90 ms and
  four compared 0.4–0.65 s.

### Fund types

AMFI writes a scheme's category as its section line, and the words changed:
SEBI's 2017 categorisation ("Income/Debt Oriented Schemes - Short Term Fund"
before, "Debt Scheme - Short Duration Fund" after) and AMFI's 2026 sections
("Index Funds - Equity Funds", "Exchange Traded Funds (ETFs) - Other ETF").
`FundTypes.Of(category, schemeName)` reads either spelling to one type with a
plain name, in four families (debt, hybrid, equity, other). Index funds and the
"other" ETFs are split by what the scheme's name says it tracks: the Nifty 50
itself (a name with "Nifty 50" and none of next, equal, value, quality, alpha,
low (volatility), momentum, enhanced, shariah or arbitrage), another share
index, or a bond index (gilt, SDL, G-Sec, CRISIL-IBX, bond, AAA, T-bill and so
on). "SBI Nifty Index Fund" says no "50", so it is an other-index fund. Close
ended, interval and life-cycle schemes, and the pre-2017 categories nobody can
buy into any more, are kept but marked not for a beginner. Every category in
`mf_schemes` on 7 Dec 2026 (118 section lines) has a type;
`MutualFundTypesTests` holds the list.

The type's figures are the median of its direct growth funds; a fund counts for
a period when it has the whole period, so the 10-year median rests on fewer
funds than the 1-year one and says how many.

The console's words for each type (a plain name, what it is, who it is for, its
usual risk and how long money usually stays in it) are in
`web/src/lib/fundTypes.ts`, one entry per id; `MutualFundTypesTests` fails if
a type has none. They follow SEBI's circular SEBI/HO/IMD/DF3/CIR/P/2017/114 of
6 Oct 2017 and its later changes (multi cap 25% each from 2021, flexi cap) and
AMFI's investor education. The usual risk is the riskometer's six steps in
four (Low: Low and Low to Moderate; Medium: Moderate and Moderately High; High;
Very high), labelled as the type's usual level: a fund's own riskometer is on
its factsheet.

## The Mutual funds workspace (console)

Since 7 Dec 2026 the console has a **Mutual funds** workspace for every
signed-in person, an admin's, a trader's and a view-only account's, with no
grant. A view-only account lands on its Start here when it signs in
(`homeFor`, see [Users](users_module.md)). Its pages are in `web/src/pages/funds/`; the arithmetic is in
`web/src/lib/fundCalc.ts` and the wording helpers in
`web/src/lib/mutualFunds.ts`.

| Page | URL | What it shows |
| --- | --- | --- |
| Start here | `/funds` | The first screen, for someone new to money: short questions, one a screen, with big buttons and a Back button (income, spending, a costly loan, emergency money and how much of it, when the money is needed, what the reader would do if ₹1,00,000 showed ₹70,000), "Your plan so far" filling in beside them, then a printable plan whose answers stay editable. Opened from the budget helper's "Plan this", the pay and the expenses come in the link's state (`startHereState`, read back by `answersFromState`), never the address, and it opens on the first question still to answer (`openingScreen`), or on the stop screen when less than ₹500 is left. English or Hinglish (the words in `web/src/lib/startHereText.ts`; the choice kept in the browser). The rule and the table are in `web/src/lib/startHere.ts` (below). |
| Fund types | `/funds/types` | Every type in plain words. "How each fund type did": a table of the types for a beginner (close-ended, interval, life cycle and pre-2017 types left out), sortable by any column, 5-year growth highest first: avg yearly growth over 5 and 10 years, worst year (with its months) and usual risk; above it three or four sentences written from the figures (`typeSentences`: the fastest and slowest 5-year growth, the deepest and the mildest worst year, share funds against debt funds; a type with fewer than 3 funds over the period is left out of them; in the table such a figure is greyed with its count and sorted after the others; the worst year's months are the middle fund's, with the month most of the type's funds' worst 12 months ended beside them when that is another). Then a card a type in four families (debt "Safe-ish, for money needed soon", hybrid, equity, other "Copies of an index, and other wrappers"): what it is, who it is for, usual risk, how long money usually stays, and its figures (median 1/3/5/10-year growth, the middle half over 5 years when 4 or more funds are that old, the biggest fall since 2016 with its months, "in Jun 2019" when it began and ended in one, the worst year, volatility), with a link to its direct growth funds in the explorer. `/funds/types#liquid` lands on a card; Start here links each type in a plan there ("Why this type? See how it did"). Sources listed at the foot. |
| More tools | `/funds/tools` | One link each to the explorer, compare, the calculators, the goal and the budget. |
| Explore | `/funds/explore` | The explorer: search, fund type (in `<optgroup>` families, the plain name with the count; the AMFI names it covers in a tooltip and in grey under the filters, and the type's card above the list), plan and option filters, a sort and its direction, 50 rows a page, all kept in the address so a view can be shared. Opens on direct plans, growth options, sorted by name, without the funds with too little history (a box, "Show funds with too little history", says how many and lists them; the address writes `plan=all`, `option=all`, `history=all` for the other choices). A line each says what direct and regular, growth and IDCW mean. Each row: "Avg yearly growth" over the past 1, 3, 5 and 10 years with the place among peers, "Ups and downs (volatility)", "Yearly cost (TER)" and "Price of 1 unit (NAV)", the term in brackets and in the header's tooltip. Ticks pick 2 to 4 schemes to compare. |
| A scheme's report | `/funds/{code}` | The fund report (above), its type line with the scheme's lock-in when it has one ("Nifty 50 index fund · 3-year lock-in", as in the explorer, Compare and the search), opening on its In short box (its deepest fall with, for a fund whose NAVs start after its type's typical fall began, that fall too, from the types answer's `typicalFall`: a young fund's own deepest fall would read as "falls less"), with Sharpe, Sortino, the benchmark panel and rolling returns folded under Detailed figures; a growth option links to the calculators with the scheme picked. Lit as More tools in the tab strip, like Explore, Compare and the calculators. |
| Compare | `/funds/compare?codes=` | 2 to 4 reports side by side, in the order of the address. The first rows are the report's In short figures (`compareInShort`): the type and its usual risk, ₹5,000 a month over 5 and 10 years, ₹1,00,000 at the deepest fall with its low and recovery days (for a fund whose NAVs start after its type's typical fall began, that fall under it: "Its NAVs start on 16 Jul 2021, after a typical fund of its type fell from ₹1,00,000 to about ₹61,900 (Jan 2020 to Mar 2020)"; and when a fund's NAVs start after another's deepest fall began, one line in "Read with these" says the deepest falls cover different dates, `compareFallNote`), the TER beside the middle of its peers, and, when one of the funds copies an index, the tracking difference. With fewer than two picked: an "Add a fund" search (growth options, each answer with its plain type; the calculators use the same search) and an example, "the 3 lowest-cost Nifty 50 index funds": the explorer's direct growth Nifty 50 index funds with figures, lowest TER first (`lowestCostQuery`), so it follows the TER file; until that answers it opens the explorer sorted that way. |
| Calculators | `/funds/calculators?code=` | A monthly SIP or a lump sum on the scheme's real past NAVs from a day the reader picks (five years before the last NAV until then), with what was put in, what it was worth, the gain, XIRR (a SIP) or CAGR (a lump sum; none under a year), the value line and a year-end table. Without `code` it opens on an example, UTI Nifty 50 Index Fund direct growth (120716, `EXAMPLE_SCHEME`), and says so; "Change scheme" (`?code=` empty) opens the search, each answer with its plain type. A goal calculator: "How much money do you want?", "In how many years?" and "Growth a year, past", a choice of Liquid, Short duration, Balanced advantage and Nifty 50 index funds, each with its middle fund's past yearly growth (`pastRate`: over 10 years, or 5 when fewer than 3 funds are 10 years old; a type with neither cannot be picked), or "Custom: a rate you type"; it opens on Nifty 50 index funds. Beside the answer, the same target at the edges of the type's middle half of funds over the same years (4 or more funds), or 2 points either side of a typed rate. Every rupee box groups its digits the Indian way as they are typed, as Start here's do (`useGroupedDigits`). A budget helper: take-home pay less the month's expenses; when something is left, "Plan this ₹X → Start here" opens Start here with questions 1 and 2 answered. |

On a phone (checked at 390px wide) nothing is cut: every table on these pages
keeps its first column in place while the rest scrolls sideways
(`.table--sticky`: the explorer, Fund types, a report's tables, Compare, the
calculator's year-end table, Start here's "See the numbers"), or becomes one
card a row (Start here's fund lists); `funds.test.tsx` fails on a table that
does neither. A name column is 140px there, so the first figure shows beside
it, and a budget line puts what it is on its own row above the amount.

How Start here works it out, the same for every reader:
- left = income − spending; nothing left, or under ₹500 (the smallest SIP most
  funds take), ends after the spending question on a kind screen with three
  ways to free up money, the amount said exactly;
- 20% of it stays in the bank, 80% goes into funds, to ₹100; when that is under
  ₹500 the plan starts at ₹500 and says so;
- a credit card bill or personal loan not paid in full each month comes first
  ("It costs 18–40% a year, more than any fund has grown", with the fastest
  10-year median of the five types beside it): 80% of the invested amount goes
  to it and the rest, at least ₹500 (nothing when under ₹1,000 is invested),
  starts the emergency money in a liquid fund; the plan below is the one for
  once the loan is cleared;
- emergency money is 6 months of spending: "none" counts as ₹0 kept aside,
  "some" as the amount the reader then gives, "6 months or more" as there
  already. Until it is there, half goes to a liquid fund for it (with the
  months it takes; under 3 months is called quick) and half to the goal's
  type, then the full amount to the goal's type; once there, all of it. When
  either half would be under ₹500, all of it goes to the emergency money first.
  When the emergency money is still filling at the goal's date (the years the
  "when" answer starts the growth figure on: 1, 2, 4 or 10), the plan says to
  start a new one once the goal is done instead of "after that, put the full
  ₹X in ..." (`fillsPastGoal`);
- a goal within a year: everything in one liquid fund line;
- the type: within a year, liquid; 1 to 3 years, short duration; 3 to 5 years,
  conservative hybrid for a reader who would take the money out after a fall,
  balanced advantage otherwise; 5 years or more, balanced advantage for that
  reader, a Nifty 50 index fund otherwise. Built on AMFI's investor education
  (mutualfundssahihai.com) and SEBI's categorisation circular of 6 Oct 2017;
- under each type: three funds by the fixed rule of
  `GET api/MutualFunds/types/{id}/funds`, why the type fits, what can go wrong
  and how the type did. Every sentence with a figure takes it from
  `mf_type_stats` (and the funds listed): the typical fund's fall as a story in
  rupees with its months, the median and the middle half (25th to 75th
  percentile, told only from 4 funds or more) over 5 and 10 years, the median largest fall, the funds' cost,
  the comparison with a liquid or a Nifty 50 index fund. A sentence whose
  figure is not known is left out, never written with a gap;
- what the goal's money could grow to, with a years slider (1 to 20, starting
  at 1, 2, 4 or 10 years, one per answer to the "when" question), at the type's
  median 10-year return for 10 years or more and 5-year return otherwise,
  compounded monthly as the goal calculator does, counting the half amount
  until the emergency money is there and the full one after; with the same at
  the 25th and 75th percentile returns as a band. A chart draws it year by
  year: one line, the band shaded, one axis, a tooltip on hover, tap or arrow
  keys, and a table of the same numbers. Rounded to ₹1,000, past, not promised;
- the plan replayed on real past NAVs over the last 5 and 10 years: 60 and
  120 monthly instalments, the last in the month of the figures, as the fund
  report's worked examples count them (2 Jan 2017 to 1 Dec 2026 for figures to
  7 Dec 2026), each bought at the first NAV of its month (within 7 days) of
  the first listed fund of each type with prices from then, the NAVs
  checked for jumps first; "put in ₹X; worth ₹Y" and the day it was furthest
  below what had been put in by then. A type with no listed fund that old says
  so;
- every plan amount rounded to ₹100. The strongest wording is "fits you".

Which questions come depends on the answers (`questionsFor`): the stop after
spending, "how much is kept aside" only after "some", and the "after a fall"
question only for money kept 3 years or more, the only answers where it
changes the type; the count ("Question 3 of 7") follows. Each question says why
it is asked. The "when" question opens with what the loan and the emergency
money mean for the rest (half goes to emergency money first, all of it, or all
of it to the goal). "Your plan so far" sits beside the questions on a wide
screen and is a bar above the bottom tabs on a phone (`planSoFar`); it shows
what comes in from the first answer, then what is left. On the
plan, every answer is a chip ("Salary ₹50,000 ✎"); tapping one opens its
control in place and the plan is worked out again at once; an answer a change
makes necessary opens by itself. Amount boxes group the digits as they are
typed (35,000; 1,50,000). Fund names AMFI writes in capitals are shown with
capital first letters, acronyms (SBI, HDFC, ETF, ...) kept, and TrustMF spelt
its own way (`tidyName`). `startHere.test.ts` runs all 72 answers, every
question branch, the plan so far, the growth path and the replay on made-up
NAVs; `startHereText.test.ts` checks the two languages have the same keys and
that the type sentences take their figures from the stats; `funds.test.tsx`
renders the plan with a loan, without, within a year, at the stop and in
Hinglish.

An old explorer address (`/funds?search=…`, `category`, `plan`, `option`,
`sort`, `dir`, `page`) opens `/funds/explore` with the same words.

How the calculators count: the NAVs are first checked for jumps that are not
market moves, as every return is ([NAV jumps](#nav-jumps-that-are-not-market-moves)).
Each instalment is put in at the NAV of its day
of the month, or of the next NAV day within 7 days (a month with none is
skipped and said); the 31st becomes the month's last day; the units are valued
at the last NAV stored. No exit load, stamp duty or tax. The scheme's whole
stored NAV history is read once (`GET api/MutualFunds/{code}/nav`), so a new
start day is worked out in the browser. The goal calculator compounds the
chosen yearly rate monthly as (1 + rate)^(1/12) − 1, each instalment at the
start of its month. The budget helper stores nothing; its link hands Start
here two numbers in the browser's history entry, so they reach no server.

The legal line, held once, as the footer, on every page that shows a fund
(`FundsDisclaimer`: Start here, Fund types, More tools, the explorer, a
report, a comparison, the calculators and Data → Fund data). It is the only
disclaimer on a page: the panels do not repeat "past, not promised", and the
API's own `disclaimer` field on a report and a comparison is not shown above
it. Its two sentences are one paragraph:

> Mutual fund investments are subject to market risks, read all scheme related
> documents carefully.
>
> Information and calculators only, not investment advice. For a personal plan,
> consult a SEBI-registered investment adviser.

Facts and arithmetic only: no "best", "top pick", star rating, recommendation
or allocation; a return is always labelled past; a place among peers is a fact
about a stated past return; the goal's rate is a type's past growth, labelled
past, or the reader's own, never a forecast; the budget says what is left and
offers Start here, never what to do with it.
`mutualFunds.test.ts` scans every page's visible words for ranking and advice
words, and `funds.test.tsx` renders Start here, More tools, the explorer and
the calculators with both legal lines, and checks the calculators, a report
and a comparison hold one disclaimer.

The old addresses `/data/mutual-funds/{code}` and
`/data/mutual-funds/compare` redirect to `/funds/...`.

## Configuration

`MutualFunds` in appsettings:

| Key | Default | |
| --- | --- | --- |
| `SyncEnabled` | true | the daily sync |
| `BackfillEnabled` | true | whether the backfill may run at all; it still starts only when asked |
| `RequestPaceSeconds` | 2.5 | the pause before each history request |
| `DailyUrl`, `HistoryUrl`, `SpotCheckUrl` | AMFI's and mfapi.in's | in case a source moves |
| `AnalyticsEnabled` | true | the fund report's jobs (benchmarks, TER, ranking) |
| `BenchmarkBackfillEnabled` | true | each index's history back to `BenchmarkFrom`, fetched once by itself |
| `BenchmarkFrom` | 2006-01-01 | |
| `BenchmarkUrl`, `TerUrl` | niftyindices.com's and AMFI's | in case a source moves |
| `RiskFreeRatePct`, `RiskFreeRateSource`, `RiskFreeRateAsOf` | 5.73, RBI NSDP 91-day T-bill, 2026-10-16 | the rate Sharpe and Sortino use, stated on every report; update the three together, or remove the rate to leave Sharpe and Sortino out (the report then says why) |
