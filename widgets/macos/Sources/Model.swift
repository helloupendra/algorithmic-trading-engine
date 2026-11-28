import Foundation

/// What the server says the market is doing. A value this build does not know
/// reads as a quiet evening instead of failing the whole response.
enum MarketState: String, Decodable {
    case open, preopen, evening, weekend, holiday

    init(from decoder: Decoder) throws {
        let raw = try decoder.singleValueContainer().decode(String.self)
        self = MarketState(rawValue: raw) ?? .evening
    }

    /// Prices are moving, so the widget polls fast.
    var isTrading: Bool { self == .open || self == .preopen }
    /// There is no day to show, so the widget shows the week.
    var showsWeek: Bool { self == .weekend || self == .holiday }
}

struct WeekClose: Decodable {
    let date: String
    let close: Double
}

struct IndexQuote: Decodable {
    let key: String
    let name: String
    let exchange: String?
    let price, change, changePercent, previousClose: Double?
    let weekChange, weekChangePercent: Double?
    let updatedUtc: String?
    let live: Bool?
    let intraday: [Double]?
    let week: [WeekClose]?
}

struct GiftQuote: Decodable {
    let name: String?
    let price, change, changePercent: Double?
    let updatedUtc: String?
    let live: Bool?
}

/// GET /api/widget/quotes, as described in docs/widget-api.md.
struct Quotes: Decodable {
    let serverUtc: String?
    let state: MarketState
    let chip: String?
    let holidayName: String?
    let nextOpenUtc: String?
    /// Not in the contract yet. When the server sends it, the panel says when the session closes.
    let sessionCloseUtc: String?
    let sessionDate: String?
    let indices: [IndexQuote]
    let gift: GiftQuote?

    static func decode(_ data: Data) throws -> Quotes {
        try JSONDecoder().decode(Quotes.self, from: data)
    }

    var anyLive: Bool { indices.contains { $0.live == true } }
}
