import AppKit

/// The console's colours (web/src/styles.css), light and dark, as colours that
/// follow the appearance of whatever they are drawn in.
enum Theme {
    private static func pair(_ light: UInt32, _ dark: UInt32, alpha: CGFloat = 1, darkAlpha: CGFloat? = nil) -> NSColor {
        func rgb(_ hex: UInt32, _ a: CGFloat) -> NSColor {
            NSColor(srgbRed: CGFloat((hex >> 16) & 0xff) / 255, green: CGFloat((hex >> 8) & 0xff) / 255,
                    blue: CGFloat(hex & 0xff) / 255, alpha: a)
        }
        return NSColor(name: nil) { appearance in
            appearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua ? rgb(dark, darkAlpha ?? alpha) : rgb(light, alpha)
        }
    }

    static let surface = pair(0xffffff, 0x161a20)
    static let surface2 = pair(0xf4f6f8, 0x1c2129)
    static let line = pair(0xe3e7ec, 0x252b34)
    static let text = pair(0x22263a, 0xeaeef3)
    static let text2 = pair(0x4a5068, 0xaab3c0)
    static let text3 = pair(0x626a80, 0x8d98a7)
    static let pos = pair(0x11714c, 0x3ccf95)
    static let neg = pair(0xb73243, 0xff6b7a)
    /// Teal, kept for data that is streaming.
    static let live = pair(0x086e74, 0x3dd6c6)
    static let liveSoft = pair(0x087379, 0x3dd6c6, alpha: 0.07, darkAlpha: 0.08)
    static let brand = pair(0x6252e0, 0x9d91ff)
    static let leaf = pair(0x2fbf8a, 0x4fd9a5)
    static let candle = pair(0x353b52, 0xe8ecf1)

    static func tone(_ value: Double?) -> NSColor {
        guard let value, value != 0 else { return text2 }
        return value > 0 ? pos : neg
    }

    /// The system font with digits of equal width, so a ticking price does not shuffle sideways.
    static func font(_ size: CGFloat, _ weight: NSFont.Weight = .regular) -> NSFont {
        NSFont.monospacedDigitSystemFont(ofSize: size, weight: weight)
    }
}

/// The OpenFNO mark: a chart candle whose wick grows two leaves (web/public/favicon.svg).
enum Mark {
    /// Draws into a y-down box of the given size.
    static func draw(in rect: NSRect, leaf: NSColor = Theme.leaf, candle: NSColor = Theme.candle) {
        let s = rect.width / 32
        func p(_ x: CGFloat, _ y: CGFloat) -> NSPoint { NSPoint(x: rect.minX + x * s, y: rect.minY + y * s) }
        func pill(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ r: CGFloat) -> NSBezierPath {
            NSBezierPath(roundedRect: NSRect(x: rect.minX + x * s, y: rect.minY + y * s, width: w * s, height: h * s),
                         xRadius: r * s, yRadius: r * s)
        }
        leaf.setFill()
        let left = NSBezierPath()
        left.move(to: p(16, 11.4))
        left.curve(to: p(8.4, 4.6), controlPoint1: p(11.2, 11.4), controlPoint2: p(8.4, 8.6))
        left.curve(to: p(16, 11.4), controlPoint1: p(12.8, 4.6), controlPoint2: p(16, 7.2))
        left.fill()
        let right = NSBezierPath()
        right.move(to: p(16, 9.4))
        right.curve(to: p(23.6, 2.4), controlPoint1: p(16, 5.4), controlPoint2: p(18.8, 2.4))
        right.curve(to: p(16, 9.4), controlPoint1: p(23.6, 6.6), controlPoint2: p(20.6, 9.4))
        right.fill()
        pill(14.7, 9, 2.6, 7, 1.3).fill()
        candle.setFill()
        pill(10.8, 15, 10.4, 11, 2.3).fill()
        pill(14.7, 25, 2.6, 5, 1.3).fill()
    }

    /// For the menu bar: the candle takes the bar's own text colour, so it reads on any wallpaper.
    static func image(side: CGFloat) -> NSImage {
        NSImage(size: NSSize(width: side, height: side), flipped: true) { rect in
            draw(in: rect, leaf: Theme.leaf, candle: .labelColor)
            return true
        }
    }
}

/// The small line beside each price.
enum Spark {
    /// - Parameters:
    ///   - baseline: the value the move is measured from (the previous close); drawn as a dashed rule.
    ///   - dots: mark every value, for the week's handful of session closes.
    static func draw(in rect: NSRect, values: [Double], baseline: Double?, color: NSColor, dots: Bool) {
        guard values.count > 1 else { return }
        let all = values + (baseline.map { [$0] } ?? [])
        guard let lo = all.min(), let hi = all.max() else { return }
        let span = hi - lo == 0 ? 1 : hi - lo
        let inset = rect.insetBy(dx: dots ? 2.5 : 1, dy: 2.5)
        func point(_ i: Int) -> NSPoint {
            NSPoint(x: inset.minX + inset.width * CGFloat(i) / CGFloat(values.count - 1),
                    y: inset.minY + inset.height * CGFloat((hi - values[i]) / span))   // y-down
        }
        let baseY = baseline.map { inset.minY + inset.height * CGFloat((hi - $0) / span) }

        if let baseY {
            let rule = NSBezierPath()
            rule.move(to: NSPoint(x: rect.minX, y: baseY))
            rule.line(to: NSPoint(x: rect.maxX, y: baseY))
            rule.setLineDash([2, 3], count: 2, phase: 0)
            rule.lineWidth = 1
            Theme.text3.withAlphaComponent(0.55).setStroke()
            rule.stroke()

            let area = NSBezierPath()
            area.move(to: NSPoint(x: point(0).x, y: baseY))
            for i in values.indices { area.line(to: point(i)) }
            area.line(to: NSPoint(x: point(values.count - 1).x, y: baseY))
            area.close()
            color.withAlphaComponent(0.1).setFill()
            area.fill()
        }

        let line = NSBezierPath()
        line.move(to: point(0))
        for i in values.indices.dropFirst() { line.line(to: point(i)) }
        line.lineWidth = 1.5
        line.lineJoinStyle = .round
        line.lineCapStyle = .round
        color.setStroke()
        line.stroke()

        if dots {
            color.setFill()
            for i in values.indices {
                let c = point(i)
                NSBezierPath(ovalIn: NSRect(x: c.x - 1.8, y: c.y - 1.8, width: 3.6, height: 3.6)).fill()
            }
        }
    }
}
