# OpenFNO on Android

Two home-screen widgets fed by `GET /api/widget/quotes` (docs/widget-api.md):

- **Strip (4×1):** the sprout and the market's word on the left, a tinted tile per
  index. Made two rows tall it also draws the day's line in each tile.
- **Square (2×2):** a row per index and, in the evening, GIFT Nifty as the live row.
  Made three columns wide it draws the lines.

A closed market never says "closed": the live dot goes, a grey chip says which close
is on show ("Fri close", a holiday's name), weekends and holidays show the week.

## Build

```sh
export ANDROID_HOME=~/Library/Android/sdk
./gradlew :app:testDebugUnitTest      # formatting, parsing, what each state shows, refresh pace
./gradlew :app:assembleDebug          # app/build/outputs/apk/debug/app-debug.apk
./gradlew :app:bundleRelease          # app/build/outputs/bundle/release/app-release.aab (unsigned)
```

A Play upload is signed with the owner's upload key, which never lives in this
repository: sign the bundle with it (or let Play App Signing hold it) before uploading.

## Use

1. Install the APK, open **OpenFNO**, paste this phone's widget key and tap **Save key**.
   The key is encrypted with a key that never leaves the Android Keystore.
2. Long-press the home screen → **Widgets** → **OpenFNO**, and drag the strip or the square.
3. A tap refreshes the widget and opens openfno.com.

Debug builds can show the four sample answers (`src/debug/assets/mock`) from the app's screen.

## Refresh cadence

A chain of one-shot jobs (`Refresh.kt`), each scheduling the next:

- **About every minute** while the market is open or in pre-open, and in the evening
  while GIFT Nifty trades — but only while the screen is on. A job's delay runs on a
  non-waking alarm, so a sleeping phone is never woken for a price; the overdue job runs
  as the screen comes back on.
- **Every 30 minutes** otherwise, shortened so the first refresh of a new day lands at
  the pre-open.

Android allows nothing faster for a widget without a foreground service, which would
keep a notification up and cost battery. A minute is the honest floor; the widget shows
the time it last read the prices when that is older than a few minutes.
