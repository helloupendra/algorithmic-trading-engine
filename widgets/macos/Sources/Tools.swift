import AppKit

/// `--selftest <mock folder>`: checks the decoding, the wording and the polling
/// pace against the mock responses, without opening anything on screen.
enum SelfTest {
    static func run(mockFolder: String) -> Int32 {
        var failures = 0
        func expect(_ got: String, _ want: String, _ what: String) {
            if got == want { print("  ok   \(what)") } else { failures += 1; print("  FAIL \(what): got \"\(got)\", want \"\(want)\"") }
        }
        func expect(_ condition: Bool, _ what: String) { expect(condition ? "yes" : "no", "yes", what) }
        func load(_ name: String) -> Quotes? {
            guard let data = FileManager.default.contents(atPath: "\(mockFolder)/\(name).json") else { return nil }
            return try? Quotes.decode(data)
        }

        expect(Fmt.price(123456.78), "1,23,456.78", "Indian digit grouping")
        expect(Fmt.percent(-1.07), "−1.07%", "a real minus sign")

        guard let open = load("open"), let evening = load("evening"), let weekend = load("weekend"), let holiday = load("holiday") else {
            print("  FAIL the four mock responses in \(mockFolder) did not decode")
            return 1
        }

        // the menu bar: one shape in every state, only the dot comes and goes
        expect(Ticker.text(open, single: nil, problem: nil), "● NIFTY 25,715 ▲   BANK 63,425 ▲   SENSEX 83,189 ▼", "ticker, market open")
        expect(Ticker.text(weekend, single: nil, problem: nil), "NIFTY 25,607 ▼   BANK 63,041 ▼   SENSEX 83,339 ▼", "ticker, weekend")
        expect(Ticker.text(open, single: 1, problem: nil), "● BANKNIFTY 63,425 ▲0.61%", "ticker, one at a time")
        expect(Ticker.text(nil, single: nil, problem: .noKey), "OpenFNO · add key", "ticker, no key yet")

        // the panel
        let now = Date()
        var model = PanelModel.make(open, problem: nil, lastGood: now)
        expect(model.head == .status("NSE open"), "open: the header says NSE open")
        expect(model.live && model.rows.count == 3, "open: live dot, three rows")
        expect(model.rows[0].subValue, "+107.55 · +0.42%", "open: the day's change")
        expect(model.footer, "Updated 11:42:05 IST", "open: updated time, in India time")

        model = PanelModel.make(evening, problem: nil, lastGood: now)
        expect(model.head == .chip("Fri close"), "evening: chip Fri close")
        expect(!model.live && model.rows.count == 4, "evening: no dot on the indices, a fourth row")
        expect(model.rows[3].name + " " + model.rows[3].tag, "GIFT Nifty LIVE", "evening: GIFT Nifty is the live row")
        expect(model.rows[0].subValue, "−277.30 · −1.07%", "evening: the day's change stays")
        expect(model.footer, "GIFT Nifty updated 20:14:00 IST", "evening: footer")

        model = PanelModel.make(weekend, problem: nil, lastGood: now)
        expect(model.rows.map { "\($0.subLabel) \($0.subValue)" }.joined(separator: " | "),
               "This week ▼ 0.75% | This week ▼ 2.47% | This week ▼ 0.69%", "weekend: the week, not the day")
        expect(model.rows[0].line.count == 5 && model.rows[0].dots, "weekend: the line is the week's five closes")
        expect(model.footer, "Opens Mon 09:15 IST", "weekend: footer")

        model = PanelModel.make(holiday, problem: nil, lastGood: now)
        expect(model.head == .chip("Guru Nanak Jayanti"), "holiday: the chip carries the holiday's name")
        expect(model.footer, "Opens Wed 09:15 IST", "holiday: footer")

        let everyWord = [open, evening, weekend, holiday].flatMap { q -> [String] in
            let m = PanelModel.make(q, problem: nil, lastGood: now)
            return [Ticker.text(q, single: nil, problem: nil), m.footer] + m.rows.flatMap { [$0.tag, $0.subLabel, $0.subValue] }
        }.joined(separator: " ").lowercased()
        expect(!everyWord.contains("closed"), "no state says the market is closed")

        // trouble
        expect((try? Quotes.decode(Data("{ not json".utf8))) == nil, "broken JSON is refused, not fatal")
        let sparse = try? Quotes.decode(Data(#"{"state":"lunch","indices":[{"key":"NIFTY","name":"NIFTY 50","price":null}]}"#.utf8))
        expect(sparse?.state == .evening, "an unknown state reads as a quiet evening")
        expect(Ticker.text(sparse, single: nil, problem: nil), "NIFTY —", "a missing price shows a dash")
        model = PanelModel.make(weekend, problem: .unreachable, lastGood: Fmt.date("2026-11-29T04:35:00Z"))
        expect(model.footer, "Last update 10:05:00 IST · reconnecting", "offline: the last good time is shown")
        expect(PanelModel.make(nil, problem: .noKey, lastGood: nil).needsKey, "no key: the panel asks for one")

        // polling
        expect(QuoteStore.interval(state: .open, failures: 0) == 3 && QuoteStore.interval(state: .preopen, failures: 0) == 3, "3 s while the market trades")
        expect(QuoteStore.interval(state: .weekend, failures: 0) == 60 && QuoteStore.interval(state: .evening, failures: 0) == 60, "60 s otherwise")
        expect(QuoteStore.interval(state: .open, failures: 2) == 12 && QuoteStore.interval(state: .open, failures: 20) == 300, "waits longer after failures, up to 5 minutes")
        expect(QuoteStore.interval(state: nil, failures: 1) == 6, "a bad first answer is retried within seconds")

        // the Keychain, under a name of its own so a real key is never touched
        let scratch = Keychain.service + ".selftest"
        expect(Keychain.save("abc-123", service: scratch) && Keychain.read(service: scratch) == "abc-123", "Keychain: a key is saved and read back")
        expect(Keychain.save("xyz-789", service: scratch) && Keychain.read(service: scratch) == "xyz-789", "Keychain: a new key replaces the old one")
        expect(Keychain.remove(service: scratch) && Keychain.read(service: scratch) == nil, "Keychain: the key can be removed")

        print(failures == 0 ? "All checks passed" : "\(failures) check(s) failed")
        return failures == 0 ? 0 : 1
    }
}

/// `--snapshot <response.json> <folder>`: draws the menu-bar ticker and the
/// panel for one response, in light and dark, as PNG files.
enum Snapshot {
    static func run(response: String, folder: String) -> Int32 {
        guard let data = FileManager.default.contents(atPath: response), let quotes = try? Quotes.decode(data) else {
            print("could not read \(response)")
            return 1
        }
        _ = NSApplication.shared
        let name = URL(fileURLWithPath: response).deletingPathExtension().lastPathComponent
        for (label, appearance) in [("light", NSAppearance.Name.aqua), ("dark", .darkAqua)] {
            let look = NSAppearance(named: appearance)
            let panel = PanelView(model: .make(quotes, problem: nil, lastGood: Date()))
            panel.appearance = look
            write(panel, "\(folder)/\(name)-\(label)-panel.png")
            for (kind, single) in [("ticker", nil), ("ticker-single", Optional(1))] {
                let bar = BarPreview(title: Ticker.title(quotes, single: single, problem: nil))
                bar.appearance = look
                write(bar, "\(folder)/\(name)-\(label)-\(kind).png")
            }
        }
        return 0
    }

    private static func write(_ view: NSView, _ path: String) {
        let size = view.bounds.size
        guard let image = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(size.width * 2), pixelsHigh: Int(size.height * 2),
                                           bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                           colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { return }
        image.size = size
        view.cacheDisplay(in: view.bounds, to: image)
        try? image.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
        print("wrote \(path)")
    }
}

/// A strip of menu bar with the mark and the ticker on it, for the snapshot only.
private final class BarPreview: NSView {
    private let title: NSAttributedString

    init(title: NSAttributedString) {
        self.title = title
        super.init(frame: NSRect(x: 0, y: 0, width: title.size().width + 44, height: 26))
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isFlipped: Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        NSColor.windowBackgroundColor.setFill()
        bounds.fill()
        Mark.image(side: 16).draw(in: NSRect(x: 10, y: 5, width: 16, height: 16))
        title.draw(at: NSPoint(x: 28, y: (bounds.height - title.size().height) / 2))
    }
}
