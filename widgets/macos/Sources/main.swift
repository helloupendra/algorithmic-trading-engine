import AppKit

// OpenFNO Ticker: NIFTY 50, BANK NIFTY and SENSEX in the macOS menu bar.
//
//   OpenFNO Ticker                                   the app
//   OpenFNO Ticker --selftest <mock folder>          check the logic against the mock responses
//   OpenFNO Ticker --snapshot <response.json> <dir>  draw the ticker and the panel as PNG files

let arguments = CommandLine.arguments
if let flag = arguments.firstIndex(of: "--selftest"), arguments.count > flag + 1 {
    exit(SelfTest.run(mockFolder: arguments[flag + 1]))
}
if let flag = arguments.firstIndex(of: "--snapshot"), arguments.count > flag + 2 {
    exit(Snapshot.run(response: arguments[flag + 1], folder: arguments[flag + 2]))
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
