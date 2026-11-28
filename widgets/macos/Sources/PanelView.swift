import AppKit

/// The panel that drops down from the menu bar: a header, one row per index,
/// GIFT Nifty in the evening, and a footer. Drawn by hand so it looks the same
/// on every macOS version and can be rendered to an image for checks.
final class PanelView: NSView {
    static let width: CGFloat = 344
    private static let headerHeight: CGFloat = 42
    private static let rowHeight: CGFloat = 53
    private static let messageHeight: CGFloat = 104
    private static let footerHeight: CGFloat = 36
    private let pad: CGFloat = 14

    var model: PanelModel {
        didSet {
            setFrameSize(NSSize(width: Self.width, height: Self.height(for: model)))
            layoutButtons()
            needsDisplay = true
        }
    }
    var onOpenSite: (() -> Void)?
    var onSetKey: (() -> Void)?

    private let openButton = NSButton(title: "", target: nil, action: nil)
    private let keyButton = NSButton(title: "Set widget key…", target: nil, action: nil)
    private let backdrop = Backdrop()

    static func height(for model: PanelModel) -> CGFloat {
        headerHeight + (model.message == nil ? CGFloat(model.rows.count) * rowHeight : messageHeight) + footerHeight
    }

    init(model: PanelModel) {
        self.model = model
        super.init(frame: NSRect(x: 0, y: 0, width: Self.width, height: Self.height(for: model)))
        openButton.isBordered = false
        openButton.attributedTitle = NSAttributedString(string: "Open OpenFNO ↗", attributes: [
            .font: Theme.font(12, .semibold), .foregroundColor: Theme.brand,
        ])
        openButton.target = self
        openButton.action = #selector(openSite)
        openButton.sizeToFit()
        keyButton.bezelStyle = .rounded
        keyButton.target = self
        keyButton.action = #selector(setKey)
        keyButton.sizeToFit()
        addSubview(openButton)
        addSubview(keyButton)
        layoutButtons()
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("not used") }

    override var isFlipped: Bool { true }

    @objc private func openSite() { onOpenSite?() }
    @objc private func setKey() { onSetKey?() }

    private func layoutButtons() {
        let footerTop = bounds.height - Self.footerHeight
        openButton.setFrameOrigin(NSPoint(x: bounds.width - pad - openButton.frame.width + 4,
                                          y: footerTop + (Self.footerHeight - openButton.frame.height) / 2))
        keyButton.isHidden = !model.needsKey
        keyButton.setFrameOrigin(NSPoint(x: (bounds.width - keyButton.frame.width) / 2, y: Self.headerHeight + 52))
    }

    /// A popover draws its own chrome, arrow included, in the system's material.
    /// A view of our surface colour behind everything makes the arrow match the panel.
    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        guard let chrome = window?.contentView?.superview, backdrop.superview !== chrome else { return }
        backdrop.frame = chrome.bounds
        backdrop.autoresizingMask = [.width, .height]
        chrome.addSubview(backdrop, positioned: .below, relativeTo: chrome.subviews.first)
    }

    // MARK: drawing

    private func attributed(_ string: String, _ size: CGFloat, _ weight: NSFont.Weight, _ color: NSColor, kern: CGFloat = 0) -> NSAttributedString {
        NSAttributedString(string: string, attributes: [.font: Theme.font(size, weight), .foregroundColor: color, .kern: kern])
    }

    /// Draws text with its top-left corner at `point`, or its top-right corner when `rightEdge` is set. Returns the width used.
    @discardableResult
    private func put(_ text: NSAttributedString, at point: NSPoint, rightEdge: Bool = false) -> CGFloat {
        let size = text.size()
        text.draw(at: NSPoint(x: rightEdge ? point.x - size.width : point.x, y: point.y))
        return size.width
    }

    private func dot(centre: NSPoint, radius: CGFloat = 3.5) {
        Theme.live.withAlphaComponent(0.24).setFill()
        NSBezierPath(ovalIn: NSRect(x: centre.x - radius - 3, y: centre.y - radius - 3, width: (radius + 3) * 2, height: (radius + 3) * 2)).fill()
        Theme.live.setFill()
        NSBezierPath(ovalIn: NSRect(x: centre.x - radius, y: centre.y - radius, width: radius * 2, height: radius * 2)).fill()
    }

    private func hairline(_ y: CGFloat) {
        Theme.line.setFill()
        NSRect(x: 0, y: y, width: bounds.width, height: 1).fill()
    }

    override func draw(_ dirtyRect: NSRect) {
        Theme.surface.setFill()
        bounds.fill()
        let right = bounds.width - pad

        // header
        Mark.draw(in: NSRect(x: pad, y: 12, width: 18, height: 18))
        put(attributed("OpenFNO", 13, .semibold, Theme.text), at: NSPoint(x: pad + 26, y: 12.5))
        switch model.head {
        case .status(let line):
            let width = put(attributed(line, 11, .regular, Theme.text2), at: NSPoint(x: right, y: 14), rightEdge: true)
            if model.live { dot(centre: NSPoint(x: right - width - 11, y: 21)) }
        case .chip(let name):
            let label = attributed(name, 10, .semibold, Theme.text2, kern: 0.2)
            let size = label.size()
            let pill = NSRect(x: right - size.width - 16, y: 11.5, width: size.width + 16, height: 19)
            let path = NSBezierPath(roundedRect: pill.insetBy(dx: 0.5, dy: 0.5), xRadius: 9, yRadius: 9)
            Theme.surface2.setFill()
            path.fill()
            Theme.line.setStroke()
            path.stroke()
            label.draw(at: NSPoint(x: pill.minX + 8, y: pill.minY + (pill.height - size.height) / 2))
        case .none:
            break
        }

        var y = Self.headerHeight
        if let message = model.message {
            hairline(y)
            let text = attributed(message, 12.5, .regular, Theme.text2)
            text.draw(at: NSPoint(x: (bounds.width - text.size().width) / 2, y: y + 22))
            y += Self.messageHeight
        }

        for row in model.rows {
            if row.highlighted {
                Theme.liveSoft.setFill()
                NSRect(x: 0, y: y, width: bounds.width, height: Self.rowHeight).fill()
            }
            hairline(y)
            put(attributed(row.name, 13, .semibold, Theme.text), at: NSPoint(x: pad, y: y + 9))
            if row.tagIsLive {
                dot(centre: NSPoint(x: pad + 3.5, y: y + 35.5), radius: 3)
                put(attributed(row.tag, 10, .semibold, Theme.live, kern: 0.8), at: NSPoint(x: pad + 13, y: y + 29))
            } else {
                put(attributed(row.tag, 10, .medium, Theme.text3, kern: 0.8), at: NSPoint(x: pad, y: y + 29))
            }
            Spark.draw(in: NSRect(x: 112, y: y + 12, width: 88, height: 30), values: row.line,
                       baseline: row.baseline, color: Theme.tone(row.tone), dots: row.dots)
            put(attributed(row.price, 15.5, .semibold, Theme.text, kern: -0.15), at: NSPoint(x: right, y: y + 7), rightEdge: true)
            let value = put(attributed(row.subValue, 11.5, .medium, Theme.tone(row.tone)), at: NSPoint(x: right, y: y + 29), rightEdge: true)
            if !row.subLabel.isEmpty {
                put(attributed(row.subLabel, 11.5, .medium, Theme.text3), at: NSPoint(x: right - value - 5, y: y + 29), rightEdge: true)
            }
            y += Self.rowHeight
        }

        // footer
        Theme.surface2.setFill()
        NSRect(x: 0, y: y, width: bounds.width, height: Self.footerHeight).fill()
        hairline(y)
        put(attributed(model.footer, 11, .regular, Theme.text3), at: NSPoint(x: pad, y: y + 11))
    }
}

private final class Backdrop: NSView {
    override func draw(_ dirtyRect: NSRect) {
        Theme.surface.setFill()
        bounds.fill()
    }
}
