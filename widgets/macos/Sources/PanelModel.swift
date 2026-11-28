import Foundation

/// Why there is nothing fresh to show.
enum Problem: Equatable {
    case noKey, keyRejected, unreachable
}

/// Everything the panel shows, worked out from one response. Plain values, so
/// the wording can be checked without a screen.
struct PanelModel {
    enum Head: Equatable {
        case status(String), chip(String), none
    }

    struct Row {
        let name: String
        /// "NSE", "BSE", "LIVE" or "as of 20:00 IST"
        let tag: String
        let tagIsLive: Bool
        let price: String
        /// "This week" on a weekend or holiday, otherwise empty.
        let subLabel: String
        /// "+107.55 · +0.42%" by day, "▼ 0.75%" for the week.
        let subValue: String
        /// Its sign picks green or red.
        let tone: Double?
        let line: [Double]
        let baseline: Double?
        let dots: Bool
        /// The GIFT Nifty row stands apart from the three indices.
        let highlighted: Bool
    }

    let head: Head
    let live: Bool
    let rows: [Row]
    let footer: String
    /// Shown in place of the rows when there are no prices yet.
    let message: String?
    let needsKey: Bool

    static func make(_ quotes: Quotes?, problem: Problem?, lastGood: Date?, now: Date = Date()) -> PanelModel {
        guard let q = quotes else {
            let message: String
            switch problem {
            case .noKey: message = "Add your widget key to see prices."
            case .keyRejected: message = "The server did not accept this widget key."
            case .unreachable: message = "Cannot reach OpenFNO. Trying again."
            case nil: message = "Loading prices…"
            }
            return PanelModel(head: .none, live: false, rows: [], footer: "", message: message,
                              needsKey: problem == .noKey || problem == .keyRejected)
        }

        let head: Head
        if q.state.isTrading {
            var line = q.state == .preopen ? "Pre-open" : "NSE open"
            if q.state == .open, let closes = Fmt.date(q.sessionCloseUtc) { line += " · closes \(Fmt.ist(closes, "HH:mm")) IST" }
            head = .status(line)
        } else if let chip = q.chip, !chip.isEmpty {
            head = .chip(chip)
        } else {
            head = .none
        }

        var rows = q.indices.map { index -> Row in
            if q.state.showsWeek {
                return Row(name: index.name, tag: index.exchange ?? "", tagIsLive: false, price: Fmt.price(index.price),
                           subLabel: "This week", subValue: Fmt.arrowPercent(index.weekChangePercent), tone: index.weekChangePercent,
                           line: (index.week ?? []).map(\.close), baseline: index.week?.first?.close, dots: true, highlighted: false)
            }
            return Row(name: index.name, tag: index.exchange ?? "", tagIsLive: false, price: Fmt.price(index.price),
                       subLabel: "", subValue: "\(Fmt.signed(index.change)) · \(Fmt.percent(index.changePercent))", tone: index.changePercent,
                       line: index.intraday ?? [], baseline: index.previousClose, dots: false, highlighted: false)
        }

        let giftLive = q.gift?.live == true
        if q.state == .evening, let gift = q.gift, gift.price != nil {
            let seen = Fmt.date(gift.updatedUtc).map { "as of \(Fmt.ist($0, "HH:mm")) IST" } ?? ""
            rows.append(Row(name: gift.name ?? "GIFT Nifty", tag: giftLive ? "LIVE" : seen, tagIsLive: giftLive, price: Fmt.price(gift.price),
                            subLabel: "", subValue: "\(Fmt.signed(gift.change)) · \(Fmt.percent(gift.changePercent))", tone: gift.changePercent,
                            line: [], baseline: nil, dots: false, highlighted: true))
        }

        let footer: String
        if problem != nil, let lastGood {
            footer = "Last update \(Fmt.ist(lastGood, "HH:mm:ss")) IST · reconnecting"
        } else if q.state.isTrading, let seen = q.indices.compactMap({ Fmt.date($0.updatedUtc) }).max() ?? Fmt.date(q.serverUtc) {
            footer = "Updated \(Fmt.ist(seen, "HH:mm:ss")) IST"
        } else if q.state == .evening, giftLive, let seen = Fmt.date(q.gift?.updatedUtc) {
            footer = "GIFT Nifty updated \(Fmt.ist(seen, "HH:mm:ss")) IST"
        } else if let next = Fmt.date(q.nextOpenUtc) {
            footer = Fmt.opens(next, now: Fmt.date(q.serverUtc) ?? now)
        } else {
            footer = ""
        }

        return PanelModel(head: head, live: q.anyLive, rows: rows, footer: footer, message: nil, needsKey: false)
    }
}
