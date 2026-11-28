# Price widget API

One read-only endpoint feeds the OpenFNO price widgets: the macOS menu-bar
ticker, the Android home-screen widget, the Windows strip and the iOS widget
(through the Scriptable app). It carries prices and nothing else — no orders,
no positions, no account data — so a widget key can sit on a phone without
putting the desk at risk.

## Request

```
GET https://openfno.com/api/widget/quotes
X-Widget-Key: <key>
```

- **Keys** live in the server's `.env` as `WIDGET_KEYS`, comma-separated, one
  per device, so one lost phone is one key removed. A missing or wrong key
  answers `401` and nothing else.
- **Poll** every 3 seconds at most while the market is open (the menu bar and
  the strip), every minute or more elsewhere. The server caches the answer for
  a second, so polling faster only returns the same body.

## Response

```json
{
  "serverUtc": "2026-11-29T10:05:00Z",
  "state": "weekend",
  "chip": "Fri close",
  "holidayName": null,
  "nextOpenUtc": "2026-11-30T03:45:00Z",
  "sessionDate": "2026-11-27",
  "indices": [
    {
      "key": "NIFTY",
      "name": "NIFTY 50",
      "exchange": "NSE",
      "price": 25607.20,
      "change": -277.30,
      "changePercent": -1.07,
      "previousClose": 25884.50,
      "weekChange": -193.40,
      "weekChangePercent": -0.75,
      "updatedUtc": "2026-11-27T09:59:00Z",
      "live": false,
      "intraday": [25884.5, 25870.1, 25602.4],
      "week": [
        { "date": "2026-11-20", "close": 25800.60 },
        { "date": "2026-11-23", "close": 25366.40 }
      ]
    }
  ],
  "gift": {
    "name": "GIFT Nifty",
    "price": 25684.50,
    "change": 77.30,
    "changePercent": 0.30,
    "updatedUtc": "2026-11-27T14:40:00Z",
    "live": true
  }
}
```

| Field | Meaning |
|---|---|
| `state` | `open` (09:15–15:30 IST on a trading day), `preopen` (09:00–09:15), `evening` (a trading day outside those hours), `weekend`, `holiday` |
| `chip` | What a closed widget shows instead of the word "closed": `"Fri close"`, `"Close"`, the holiday's short name. `null` while the market is open |
| `holidayName` | The exchange holiday's short display name on a holiday, otherwise `null` |
| `nextOpenUtc` | When the next session opens |
| `sessionDate` | The IST date the prices and the day change belong to |
| `indices` | Always three, in this order: `NIFTY` (NIFTY 50), `BANKNIFTY` (BANK NIFTY), `SENSEX` |
| `price`, `change`, `changePercent` | Last traded price; change and % against the previous session's close. `null` when the feed has not seen the symbol |
| `weekChange`, `weekChangePercent` | Against the last close of the previous week. Widgets show these on weekends and holidays |
| `live` | True only while the market is open and the quote is under a minute old: draw the live dot |
| `intraday` | Closes every 5 minutes through `sessionDate`, oldest first, for the day's line |
| `week` | Session closes from the previous week's last close to `sessionDate`, for the week's line |
| `gift` | GIFT Nifty (NSE IX), when the platform has a quote for it; `live` when it is under ten minutes old. `null` otherwise |

Numbers are plain JSON numbers in index points; `changePercent` is in percent
(−1.07 means −1.07%). Times are UTC; widgets show IST.

## What a widget shows

- **Open:** price, the day's change, the live dot, the day's line.
- **Evening (a trading day after the close):** the day's close and change, the
  `chip`, and GIFT Nifty as the live line when `gift.live`.
- **Weekend and holiday:** price, the week's change, the week's line, the `chip`.
- Never the word "closed". The only sign that prices are still is the missing
  live dot.
