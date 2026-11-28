import Foundation
import Security
import ServiceManagement

/// The widget key lives in the login Keychain and nowhere else.
enum Keychain {
    static let service = "com.openfno.ticker"

    private static func item(_ service: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service, kSecAttrAccount as String: "widget-key"]
    }

    static func read(service: String = service) -> String? {
        var query = item(service)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var found: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &found) == errSecSuccess, let data = found as? Data,
              let key = String(data: data, encoding: .utf8), !key.isEmpty else { return nil }
        return key
    }

    @discardableResult
    static func save(_ key: String, service: String = service) -> Bool {
        let data = Data(key.utf8)
        let status = SecItemUpdate(item(service) as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        guard status == errSecItemNotFound else { return status == errSecSuccess }
        var fresh = item(service)
        fresh[kSecValueData as String] = data
        return SecItemAdd(fresh as CFDictionary, nil) == errSecSuccess
    }

    @discardableResult
    static func remove(service: String = service) -> Bool {
        let status = SecItemDelete(item(service) as CFDictionary)
        return status == errSecSuccess || status == errSecItemNotFound
    }
}

/// "Open at login", through the system's own login-items list.
enum LoginItem {
    static var isOn: Bool { SMAppService.mainApp.status == .enabled }

    /// Returns what macOS said when it refused, or nil when the change went through.
    static func set(_ on: Bool) -> String? {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
            return nil
        } catch {
            return error.localizedDescription
        }
    }
}
