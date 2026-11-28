import AppKit

/// The menu-bar item, the panel behind it and the menu on a right-click.
final class AppDelegate: NSObject, NSApplicationDelegate {
    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private let store = QuoteStore()
    private let popover = NSPopover()
    private lazy var panel = PanelView(model: model())

    /// Which index a one-at-a-time ticker is showing.
    private var turn = 0
    /// Automatic mode: the menu bar had no room for all three.
    private var crowded = false

    private var mode: TickerMode {
        get { TickerMode(rawValue: UserDefaults.standard.string(forKey: "tickerMode") ?? "") ?? .automatic }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: "tickerMode") }
    }
    private var oneAtATime: Bool { mode == .single || (mode == .automatic && crowded) }

    func applicationDidFinishLaunching(_ notification: Notification) {
        installEditMenu()
        if let button = item.button {
            button.image = Mark.image(side: 16)
            button.imagePosition = .imageLeading
            button.target = self
            button.action = #selector(clicked)
            button.sendAction(on: [.leftMouseUp, .rightMouseUp])
        }
        let controller = NSViewController()
        controller.view = panel
        popover.contentViewController = controller
        popover.behavior = .transient
        popover.animates = false
        panel.onOpenSite = { [weak self] in self?.openSite() }
        panel.onSetKey = { [weak self] in self?.askForKey() }

        store.onChange = { [weak self] in self?.render() }
        render()
        store.refresh()

        let rotate = Timer(timeInterval: 4, repeats: true) { [weak self] _ in self?.everyFewSeconds() }
        RunLoop.main.add(rotate, forMode: .common)
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main) { [weak self] _ in
            self?.crowded = false   // a new screen may have room again
            self?.render()
        }
        if Config.key == nil {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [weak self] in self?.askForKey() }
        }
    }

    private func model() -> PanelModel {
        PanelModel.make(store.quotes, problem: store.problem, lastGood: store.lastGood)
    }

    private func render() {
        let single = oneAtATime ? turn : nil
        item.button?.attributedTitle = Ticker.title(store.quotes, single: single, problem: store.problem)
        item.button?.setAccessibilityLabel(Ticker.text(store.quotes, single: single, problem: store.problem))
        panel.model = model()
        if popover.isShown { popover.contentSize = panel.frame.size }
    }

    private func everyFewSeconds() {
        turn += 1
        // macOS hides a status item it has no room for. When that happens to the
        // three-index ticker, fall back to the narrower one-at-a-time form.
        if mode == .automatic, !crowded, store.quotes != nil, let window = item.button?.window,
           !window.occlusionState.contains(.visible) {
            crowded = true
        }
        if oneAtATime { render() }
    }

    // MARK: clicks

    @objc private func clicked() {
        let event = NSApp.currentEvent
        if event?.type == .rightMouseUp || event?.modifierFlags.contains(.control) == true {
            showMenu()
        } else {
            togglePanel()
        }
    }

    private func togglePanel() {
        guard let button = item.button else { return }
        if popover.isShown {
            popover.performClose(nil)
            return
        }
        store.refresh()
        popover.contentSize = panel.frame.size
        NSApp.activate(ignoringOtherApps: true)
        popover.show(relativeTo: button.bounds, of: button, preferredEdge: .minY)
    }

    private func showMenu() {
        popover.performClose(nil)
        let menu = NSMenu()
        func add(_ title: String, _ action: Selector, on: Bool = false, represents: Any? = nil) {
            let entry = NSMenuItem(title: title, action: action, keyEquivalent: "")
            entry.target = self
            entry.state = on ? .on : .off
            entry.representedObject = represents
            menu.addItem(entry)
        }
        add("Set widget key…", #selector(askForKey))
        add("Refresh now", #selector(refreshNow))
        menu.addItem(.separator())
        let heading = NSMenuItem(title: "Menu bar shows", action: nil, keyEquivalent: "")
        heading.isEnabled = false
        menu.addItem(heading)
        for choice in TickerMode.allCases {
            add(choice.label, #selector(chooseMode(_:)), on: choice == mode, represents: choice.rawValue)
        }
        menu.addItem(.separator())
        add("Open at login", #selector(toggleLogin), on: LoginItem.isOn)
        menu.addItem(.separator())
        add("Quit OpenFNO Ticker", #selector(quit))

        item.menu = menu
        item.button?.performClick(nil)
        item.menu = nil
    }

    @objc private func refreshNow() { store.refresh() }

    @objc private func chooseMode(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let choice = TickerMode(rawValue: raw) else { return }
        mode = choice
        crowded = false
        render()
    }

    @objc private func toggleLogin() {
        if let refusal = LoginItem.set(!LoginItem.isOn) { tell("Open at login could not be changed.", refusal) }
    }

    @objc private func quit() { NSApp.terminate(nil) }

    private func openSite() {
        popover.performClose(nil)
        NSWorkspace.shared.open(Config.site)
    }

    // MARK: the key

    @objc private func askForKey() {
        popover.performClose(nil)
        let alert = NSAlert()
        alert.messageText = "OpenFNO widget key"
        alert.informativeText = "Paste the key for this Mac. It is kept in your Keychain and sent only to openfno.com."
        let field = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 280, height: 24))
        field.placeholderString = "Widget key"
        alert.accessoryView = field
        alert.addButton(withTitle: "Save")
        alert.addButton(withTitle: "Cancel")
        alert.window.initialFirstResponder = field
        NSApp.activate(ignoringOtherApps: true)
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        let key = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !key.isEmpty else { return }
        if Keychain.save(key) {
            store.refresh()
        } else {
            tell("The key could not be saved.", "The Keychain refused it.")
        }
    }

    private func tell(_ message: String, _ detail: String) {
        let alert = NSAlert()
        alert.messageText = message
        alert.informativeText = detail
        NSApp.activate(ignoringOtherApps: true)
        alert.runModal()
    }

    /// An app without a Dock icon has no menu bar of its own, and without an
    /// Edit menu ⌘V does nothing. This one is never seen; it only carries the shortcuts.
    private func installEditMenu() {
        let edit = NSMenu(title: "Edit")
        edit.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        edit.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        let holder = NSMenuItem()
        holder.submenu = edit
        let main = NSMenu()
        main.addItem(holder)
        NSApp.mainMenu = main
    }
}
