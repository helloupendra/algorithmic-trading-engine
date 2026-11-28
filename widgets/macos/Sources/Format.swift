import Foundation

/// Numbers and times the way the console writes them: Indian digit grouping,
/// a real minus sign, and India time whatever the Mac's own time zone is.
enum Fmt {
    private static let india = TimeZone(identifier: "Asia/Kolkata")!

    private static func number(_ decimals: Int) -> NumberFormatter {
        let f = NumberFormatter()
        f.locale = Locale(identifier: "en_IN")
        f.numberStyle = .decimal
        f.minimumFractionDigits = decimals
        f.maximumFractionDigits = decimals
        return f
    }
    private static let two = number(2)
    private static let none = number(0)

    static func price(_ value: Double?, decimals: Int = 2) -> String {
        guard let value else { return "—" }
        return (decimals == 0 ? none : two).string(from: NSNumber(value: abs(value))) ?? "—"
    }

    static func sign(_ value: Double) -> String { value > 0 ? "+" : value < 0 ? "−" : "" }

    /// "+107.55", "−277.30"
    static func signed(_ value: Double?) -> String {
        guard let value else { return "—" }
        return sign(value) + price(value)
    }

    /// "+0.42%", "−1.07%"
    static func percent(_ value: Double?) -> String {
        guard let value else { return "—" }
        return sign(value) + String(format: "%.2f%%", abs(value))
    }

    /// "▲ 0.42%", "▼ 1.07%": for a place where colour may not carry the direction.
    static func arrowPercent(_ value: Double?, gap: String = " ") -> String {
        guard let value else { return "—" }
        return arrow(value) + gap + String(format: "%.2f%%", abs(value))
    }

    static func arrow(_ value: Double?) -> String {
        guard let value, value != 0 else { return "" }
        return value > 0 ? "▲" : "▼"
    }

    /// The server writes UTC times with or without a fraction of a second.
    static func date(_ iso: String?) -> Date? {
        guard let iso else { return nil }
        let plain = ISO8601DateFormatter()
        if let d = plain.date(from: iso) { return d }
        let fractional = ISO8601DateFormatter()
        fractional.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return fractional.date(from: iso)
    }

    static func ist(_ date: Date, _ pattern: String) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_GB")
        f.timeZone = india
        f.dateFormat = pattern
        return f.string(from: date)
    }

    /// "Opens Mon 09:15 IST", or "Opens 09:15 IST" when that is later the same day in India.
    static func opens(_ next: Date, now: Date) -> String {
        let sameDay = ist(next, "yyyy-MM-dd") == ist(now, "yyyy-MM-dd")
        return "Opens " + ist(next, sameDay ? "HH:mm" : "EEE HH:mm") + " IST"
    }
}
