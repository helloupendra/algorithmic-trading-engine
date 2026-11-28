# OpenFNO on the iPhone

NIFTY 50, BANK NIFTY and SENSEX on the home screen and the Lock Screen, through
the free Scriptable app. No Apple Developer account is needed.

You need two things: an iPhone, and your widget key for this phone.

## Install

1. **Get Scriptable.** Open the App Store, search for "Scriptable" and install it. It is free.
2. **Add the script.**
   - Open `OpenFNO.js` from this folder on the phone (in Safari on GitHub, tap "Raw"), select all the text and copy it.
   - Open Scriptable and tap **+** at the top right.
   - Paste the text.
   - Tap the title at the top and name it **OpenFNO**. Tap **Done**.
3. **Add your key.** In Scriptable, tap **OpenFNO**. Choose **Add widget key**, paste the key and tap **Save**. A preview of the widget appears. Tap **Close**.
4. **Put it on the home screen.**
   - Press and hold an empty spot on the home screen until the icons shake.
   - Tap **+** (or **Edit**, then **Add Widget**).
   - Search for **Scriptable**. Pick the small or the medium size and tap **Add Widget**.
   - Tap the new widget while the icons still shake (or press and hold it and choose **Edit Widget**).
   - Next to **Script**, choose **OpenFNO**. Tap outside to finish.
5. **Put it on the Lock Screen (optional).**
   - Press and hold the Lock Screen and tap **Customize**, then **Lock Screen**.
   - Tap the widget row under the clock. Choose **Scriptable** and add the wide rectangle.
   - Tap the rectangle and choose **OpenFNO** as the script.
   - For the single line above the clock, tap that line, choose **Scriptable** and pick **OpenFNO** the same way.

## Choosing the index

The small widget and the single Lock Screen line show NIFTY 50 first. To show
another one, edit the widget and type `BANKNIFTY` or `SENSEX` in **Parameter**.

## What to expect

- **It is a snapshot, not a ticker.** iOS decides when a widget refreshes. The
  script asks for 5 minutes while the market is open and 30 minutes otherwise;
  iOS often makes it longer. The time on the widget ("as of 11:30") is when the
  prices were read.
- **After hours** a grey chip says which close you are looking at ("Fri close").
  In the evening a GIFT Nifty line appears. At weekends and on holidays the
  widget shows the week.
- **Tap the widget** to open openfno.com.
- **Offline** the widget shows the last prices it read.
- **To change the key,** open Scriptable, tap OpenFNO and choose **Change widget key**.
  The key is kept in the iOS Keychain, not in the script.

## Checking the script

Scriptable only runs on iOS. The script's logic and wording are checked under
Node with stand-ins for the Scriptable objects, against the mock responses in
`../mock`:

```sh
node widgets/ios-scriptable/test/run.mjs
```
