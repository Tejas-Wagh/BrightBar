import AppKit
import Combine
import SwiftUI

@main
enum Entry {
    static func main() {
        if CLI.run(Array(CommandLine.arguments.dropFirst())) { return }
        let app = NSApplication.shared
        let delegate = AppDelegate()
        app.delegate = delegate
        app.setActivationPolicy(.accessory)  // menu bar only, no Dock icon
        withExtendedLifetime(delegate) { app.run() }
    }
}

/// The menu bar icon (a sun) and the brightness panel that drops down from it.
/// The panel is a real menu, so opening it leaves the app you're working in active.
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private let manager = DisplayManager()
    private var statusItem: NSStatusItem!
    private let menu = NSMenu()
    private lazy var menuHost = NSHostingView(rootView: AnyView(MenuView().environmentObject(manager)))
    private var sizeUpdates: AnyCancellable?
    private var fallbackWindow: NSWindow?
    private var hotKeys: HotKeys?
    private let hud = BrightnessHUD()

    func applicationDidFinishLaunching(_ notification: Notification) {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        statusItem.autosaveName = "BrightBar"
        statusItem.isVisible = true
        if let button = statusItem.button {
            let image = NSImage(systemSymbolName: "sun.max.fill", accessibilityDescription: "Brightness")
            image?.isTemplate = true
            button.image = image
            button.toolTip = "Brightness"
        }

        buildMenu()
        statusItem.menu = menu

        hotKeys = HotKeys { [weak self] action in self?.handleShortcut(action) }
        manager.shortcutsAvailable = hotKeys?.allRegistered ?? false

        DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in self?.reportStatusItem() }
    }

    private func buildMenu() {
        menu.delegate = self
        let panel = NSMenuItem()
        panel.view = menuHost
        menu.addItem(panel)

        // While a menu is open, key equivalents only reach menu items, not SwiftUI buttons.
        let quit = NSMenuItem(title: "Quit", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        quit.isHidden = true
        quit.allowsKeyEquivalentWhenHidden = true
        menu.addItem(quit)

        // The panel's height changes when displays come and go, possibly while it's open.
        sizeUpdates = manager.objectWillChange
            .receive(on: DispatchQueue.main)
            .sink { [weak self] in self?.fitMenu() }
    }

    func menuNeedsUpdate(_ menu: NSMenu) { fitMenu() }

    private func fitMenu() {
        let size = menuHost.fittingSize
        if menuHost.frame.size != size { menuHost.setFrameSize(size) }
    }

    private func handleShortcut(_ action: HotKeys.Action) {
        let up = action == .upHere || action == .upAll
        let targets: [CGDirectDisplayID]
        switch action {
        case .upHere, .downHere: targets = manager.displayUnderPointer.map { [$0] } ?? []
        case .upAll, .downAll: targets = manager.displays.map(\.id)
        }
        for id in targets {
            if let display = manager.step(id, up: up) { hud.show(display) }
        }
    }

    /// Opening the app again (Finder, Spotlight) shows the panel, even if the icon is hidden.
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        // Opening a menu blocks until it closes. From a run loop block, not a main-queue one,
        // the main queue keeps running meanwhile and the open panel stays up to date.
        RunLoop.main.perform { self.showPanel() }
        return false
    }

    func applicationWillTerminate(_ notification: Notification) {
        SoftwareDimmer.resetAll()  // never leave a monitor dimmed after quitting
    }

    private func showPanel() {
        if let button = statusItem.button, iconIsOnScreen {
            button.performClick(nil)
        } else {
            showFallbackWindow()
        }
    }

    /// False when macOS hides the icon (behind the notch, or turned off in Settings > Menu Bar).
    private var iconIsOnScreen: Bool {
        guard let window = statusItem.button?.window else { return false }
        return statusItem.isVisible && window.occlusionState.contains(.visible)
            && NSScreen.screens.contains { $0.frame.intersects(window.frame) }
    }

    private func showFallbackWindow() {
        if fallbackWindow == nil {
            let w = NSWindow(contentRect: .zero, styleMask: [.titled, .closable], backing: .buffered, defer: false)
            w.title = "Brightness"
            w.isReleasedWhenClosed = false
            w.contentViewController = NSHostingController(rootView: MenuView().environmentObject(manager))
            w.center()
            fallbackWindow = w
        }
        NSApp.activate(ignoringOtherApps: true)
        fallbackWindow?.makeKeyAndOrderFront(nil)
    }

    private func reportStatusItem() {
        let window = statusItem.button?.window
        print("status item: isVisible=\(statusItem.isVisible) windowFrame=\(window.map { NSStringFromRect($0.frame) } ?? "none") "
              + "occlusionVisible=\(window?.occlusionState.contains(.visible) ?? false) onScreen=\(iconIsOnScreen) "
              + "shortcuts=\(hotKeys?.allRegistered == true ? "all registered" : "some unavailable")")
        fflush(stdout)
    }
}

/// `BrightBar --list` / `BrightBar --set <n|all> <0-100>`: scripting and testing without the UI.
enum CLI {
    static func run(_ args: [String]) -> Bool {
        guard let command = args.first else { return false }
        switch command {
        case "--list":
            list()
        case "--set":
            guard args.count == 3, let percent = Double(args[2]) else { usage(); exit(2) }
            set(target: args[1], value: percent / 100)
        case "--ddc":
            guard args.count == 3, let n = Int(args[1]), let percent = Double(args[2]) else { usage(); exit(2) }
            forceDDC(index: n, value: percent / 100)
        case "--preview":
            preview()
        case "--help", "-h":
            usage()
        default:
            return false  // e.g. arguments macOS adds at launch
        }
        return true
    }

    private static func scan() -> [ManagedDisplay] {
        _ = NSApplication.shared
        return DisplayScanner.scan(names: DisplayScanner.screenNames()).0
    }

    private static func list() {
        for (n, d) in scan().enumerated() {
            let ddc = d.isBuiltIn ? "" : "  DDC: \(d.ddc.rawValue)"
            print("\(n)  \(d.name)  [\(d.methodLabel)]  \(Int((d.brightness * 100).rounded()))%  (id \(d.id))\(ddc)")
        }
    }

    private static func set(target: String, value: Double) {
        _ = NSApplication.shared
        let (displays, services) = DisplayScanner.scan(names: DisplayScanner.screenNames())
        let chosen: [ManagedDisplay]
        if target == "all" {
            chosen = displays
        } else if let n = Int(target), displays.indices.contains(n) {
            chosen = [displays[n]]
        } else {
            print("No display \(target). Run --list."); exit(1)
        }
        for d in chosen {
            let ok: Bool
            switch d.method {
            case .builtIn:
                ok = BuiltInBrightness.set(d.id, value)
            case .ddc:
                ok = services[d.id]?.write(vcp: DDCService.brightnessVCP,
                                           value: UInt16((value * Double(d.ddcMax)).rounded())) ?? false
            case .software:
                print("\(d.name): software dimming only lasts while the app is running; use the menu bar app.")
                continue
            }
            print("\(d.name): \(ok ? "set to \(Int((value * 100).rounded()))%" : "failed")")
        }
    }

    /// Sends a DDC brightness write even to a display that didn't answer a read (max assumed 100).
    private static func forceDDC(index: Int, value: Double) {
        _ = NSApplication.shared
        let (displays, services) = DisplayScanner.scan(names: DisplayScanner.screenNames())
        guard displays.indices.contains(index), let service = services[displays[index].id] else {
            print("Display \(index) has no DDC channel."); exit(1)
        }
        let d = displays[index]
        let ok = service.write(vcp: DDCService.brightnessVCP, value: UInt16((value * Double(d.ddcMax)).rounded()))
        print("\(d.name): DDC brightness \(Int((value * 100).rounded()))% \(ok ? "sent" : "write failed")")
    }

    /// Shows the menu panel in an ordinary window (handy for development and screenshots).
    private static func preview() {
        let app = NSApplication.shared
        app.setActivationPolicy(.regular)
        let manager = DisplayManager()
        let window = NSWindow(contentRect: .zero, styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.title = "BrightBar"
        window.contentView = NSHostingView(rootView: MenuView().environmentObject(manager))
        window.setContentSize(window.contentView!.fittingSize)
        window.center()
        window.makeKeyAndOrderFront(nil)
        app.activate(ignoringOtherApps: true)
        withExtendedLifetime(manager) { app.run() }
    }

    private static func usage() {
        print("""
        BrightBar: brightness for the Mac display and external monitors.
          (no arguments)        run the menu bar app
          --list                list displays and their brightness
          --set <n|all> <0-100> set brightness of display n (from --list) or all
          --ddc <n> <0-100>     force a DDC brightness write to display n
        """)
    }
}
