# Price widgets

NIFTY 50, BANK NIFTY and SENSEX outside the console. Every widget reads one
endpoint, `GET /api/widget/quotes` (see `docs/widget-api.md`), with a key of
its own, and gets prices only: no orders, no positions, no account data.

A widget never says the market is closed. After hours the live dot is simply
absent and a grey chip names the close on show ("Fri close"). On a weekday
evening GIFT Nifty is the live line; at weekends and on exchange holidays the
week replaces the day.

`mock/` holds one response for each state (`open`, `evening`, `weekend`,
`holiday`), so a client can be built and checked without the server. The closes
in them are real, 20 to 27 November 2026. The open-market prices, GIFT Nifty and
the intraday lines are invented.

## macOS: OpenFNO Ticker

A menu-bar app in Swift and AppKit. It is built with the Swift compiler alone,
so the Command Line Tools are enough and Xcode is not needed.

```sh
widgets/macos/build.sh --install   # build, run the self-test, copy the app to ~/Applications
```

- **Menu bar:** all three indices, each with its price and the direction of the
  last session. The live dot is there only while the quotes are live. On a
  crowded menu bar it shows one index at a time, with its % change.
- **Click:** the panel. Price, change and the day's line for each index; GIFT
  Nifty as a fourth row in the evening; "This week" and the week's line at
  weekends and on holidays; when it was updated, and a link to openfno.com.
- **Right-click:** set the widget key, choose what the menu bar shows, open at
  login, quit.
- **Polling:** every 3 seconds while the market trades, every 60 seconds
  otherwise. After a failure it waits longer each time, up to 5 minutes, and
  keeps showing the last good prices with their time.
- **The key** is asked for on the first run and kept in the login Keychain,
  never in a file.

The app is signed ad hoc, which is enough to run it on the Mac that built it.
A rebuild changes that signature, so macOS may ask again before the new build
reads the key from the Keychain.

Checks that need no server and no screen:

```sh
app="widgets/macos/build/OpenFNO Ticker.app/Contents/MacOS/OpenFNO Ticker"
"$app" --selftest widgets/mock                         # decoding, wording, polling pace, Keychain
"$app" --snapshot widgets/mock/evening.json /tmp/shots  # the ticker and the panel as PNG, light and dark
```

To run the app itself against a mock, serve the folder and point the app at it:

```sh
python3 -m http.server 8765 --directory widgets/mock &
OPENFNO_WIDGET_URL=http://127.0.0.1:8765/weekend.json OPENFNO_WIDGET_KEY=test "$app"
```

## iOS: through Scriptable

One script for the free Scriptable app, so no Apple Developer account is
needed: `ios-scriptable/OpenFNO.js`. It draws the small and medium home-screen
widgets and the rectangular and inline Lock Screen widgets. The install steps
for the phone are in `ios-scriptable/README.md`.

iOS decides when a widget refreshes, so these are snapshots with their time on
them, not tickers. The key is asked for once inside Scriptable and kept in the
iOS Keychain.

```sh
node widgets/ios-scriptable/test/run.mjs   # the script's logic, against the mock responses
```

## Android

A small app, **OpenFNO**, with a 4×1 strip and a 2×2 square home-screen widget
(`widgets/android/`, Kotlin, no third-party libraries). The key is stored encrypted under
the Android Keystore; the widgets refresh about once a minute while the market moves and
the screen is on. Build, install and cadence: `widgets/android/README.md`.
