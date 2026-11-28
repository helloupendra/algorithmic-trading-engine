import Foundation

enum Config {
    static let site = URL(string: "https://openfno.com")!

    /// The live endpoint. A developer can point the app at a mock with the
    /// OPENFNO_WIDGET_URL environment variable or the "endpoint" default.
    static var endpoint: URL {
        let override = ProcessInfo.processInfo.environment["OPENFNO_WIDGET_URL"] ?? UserDefaults.standard.string(forKey: "endpoint")
        return override.flatMap { URL(string: $0) } ?? URL(string: "https://openfno.com/api/widget/quotes")!
    }

    /// The widget key: from the Keychain, or from OPENFNO_WIDGET_KEY for a run against a mock.
    static var key: String? {
        if let fromEnvironment = ProcessInfo.processInfo.environment["OPENFNO_WIDGET_KEY"], !fromEnvironment.isEmpty { return fromEnvironment }
        return Keychain.read()
    }
}

/// Fetches the quotes and keeps the last good answer. It polls every 3 seconds
/// while the market trades and every minute otherwise, and waits longer after
/// each failure, so a dead network or a rejected key is not hammered.
final class QuoteStore {
    private(set) var quotes: Quotes?
    private(set) var problem: Problem?
    /// When the last good answer arrived.
    private(set) var lastGood: Date?
    var onChange: (() -> Void)?

    private var failures = 0
    private var timer: Timer?
    private var task: URLSessionDataTask?
    private let session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = 10
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        return URLSession(configuration: configuration)
    }()

    static let longestWait: TimeInterval = 300

    /// Until the first answer the state is unknown, and the quick pace applies:
    /// a bad first response should not leave the menu bar empty for minutes.
    static func interval(state: MarketState?, failures: Int) -> TimeInterval {
        let base: TimeInterval = state?.isTrading ?? true ? 3 : 60
        guard failures > 0 else { return base }
        return min(base * pow(2, Double(min(failures, 8))), longestWait)
    }

    /// Asks now, and from then on at the pace the answer calls for.
    func refresh() {
        timer?.invalidate()
        task?.cancel()
        guard let key = Config.key else {
            quotes = nil
            problem = .noKey
            onChange?()
            return
        }
        var request = URLRequest(url: Config.endpoint)
        request.setValue(key, forHTTPHeaderField: "X-Widget-Key")
        task = session.dataTask(with: request) { [weak self] data, response, error in
            DispatchQueue.main.async { self?.finish(data: data, response: response, error: error) }
        }
        task?.resume()
    }

    private func finish(data: Data?, response: URLResponse?, error: Error?) {
        if (error as? URLError)?.code == .cancelled { return }
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 401 || status == 403 {
            problem = .keyRejected
            failures = 8
        } else if error == nil, (200..<300).contains(status), let data, let fresh = try? Quotes.decode(data) {
            quotes = fresh
            problem = nil
            failures = 0
            lastGood = Date()
        } else {
            problem = .unreachable
            failures += 1
        }
        onChange?()

        let wait = Self.interval(state: quotes?.state, failures: failures)
        let next = Timer(timeInterval: wait, repeats: false) { [weak self] _ in self?.refresh() }
        RunLoop.main.add(next, forMode: .common)
        timer = next
    }
}
