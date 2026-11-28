import AppKit

/// What the menu bar shows.
enum TickerMode: String, CaseIterable {
    /// All three while there is room, one at a time when the menu bar is crowded.
    case automatic
    case all
    case single

    var label: String {
        switch self {
        case .automatic: return "Automatic"
        case .all: return "All three"
        case .single: return "One at a time"
        }
    }
}

/// The menu-bar text. It has the same shape in every market state: a price and
/// the direction of the last session. Only the live dot comes and goes.
enum Ticker {
    private static let short = ["NIFTY": "NIFTY", "BANKNIFTY": "BANK", "SENSEX": "SENSEX"]

    private struct Piece {
        let text: String
        let size: CGFloat
        let color: NSColor
        var lift: CGFloat = 0
    }

    private static func pieces(_ quotes: Quotes?, single: Int?, problem: Problem?) -> [Piece] {
        guard let q = quotes, !q.indices.isEmpty else {
            let hint: String
            switch problem {
            case .noKey: hint = "OpenFNO · add key"
            case .keyRejected: hint = "OpenFNO · key not accepted"
            default: hint = "OpenFNO"
            }
            return [Piece(text: hint, size: 12.5, color: .secondaryLabelColor)]
        }
        var out: [Piece] = []
        if q.anyLive { out.append(Piece(text: "● ", size: 6.5, color: Theme.live, lift: 2.4)) }

        func item(_ index: IndexQuote, name: String, withPercent: Bool) {
            out.append(Piece(text: name + " ", size: 11, color: .secondaryLabelColor))
            out.append(Piece(text: Fmt.price(index.price, decimals: 0), size: 12.5, color: .labelColor))
            guard let move = index.changePercent, move != 0 else { return }
            if withPercent {
                out.append(Piece(text: " " + Fmt.arrowPercent(move, gap: ""), size: 11, color: Theme.tone(move)))
            } else {
                out.append(Piece(text: " " + Fmt.arrow(move), size: 9.5, color: Theme.tone(move), lift: 1))
            }
        }

        if let single {
            let index = q.indices[single % q.indices.count]
            item(index, name: index.key, withPercent: true)
        } else {
            for (i, index) in q.indices.enumerated() {
                if i > 0 { out.append(Piece(text: "   ", size: 11, color: .labelColor)) }
                item(index, name: short[index.key] ?? index.key, withPercent: false)
            }
        }
        return out
    }

    static func title(_ quotes: Quotes?, single: Int?, problem: Problem?) -> NSAttributedString {
        let out = NSMutableAttributedString(string: " ")
        for piece in pieces(quotes, single: single, problem: problem) {
            out.append(NSAttributedString(string: piece.text, attributes: [
                .font: Theme.font(piece.size, .semibold),
                .foregroundColor: piece.color,
                .baselineOffset: piece.lift,
            ]))
        }
        return out
    }

    /// The same words without the styling, for VoiceOver and for checks.
    static func text(_ quotes: Quotes?, single: Int?, problem: Problem?) -> String {
        pieces(quotes, single: single, problem: problem).map(\.text).joined()
    }
}
