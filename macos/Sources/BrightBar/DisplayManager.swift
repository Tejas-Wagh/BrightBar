import AppKit
import Combine
import CoreGraphics
import ServiceManagement

enum ControlMethod: String {
    case builtIn    // Mac panel, via DisplayServices
    case ddc        // external monitor backlight, via DDC/CI
    case software   // gamma dimming, any display
}

/// How well an external display speaks DDC/CI; decides the control method automatically.
enum DDCSupport: String {
    case notApplicable = "-"
    case noChannel = "no channel"
    case rejected = "rejects commands"
    case writeOnly = "accepts commands, doesn't report level"
    case full = "full"
}

struct ManagedDisplay: Identifiable, Equatable {
    let id: CGDirectDisplayID
    let name: String
    let isBuiltIn: Bool
    let ddc: DDCSupport
    let ddcMax: UInt16
    let prefsKey: String
    var method: ControlMethod
    var brightness: Double    // 0...1

    var methodLabel: String {
        switch method {
        case .builtIn: return "Built-in display"
        case .ddc: return "Hardware brightness (DDC)"
        case .software: return "Software dimming"
        }
    }
}

enum Prefs {
    /// Last level sent to a display that accepts DDC but can't report its level.
    static func ddcLevel(_ key: String) -> Double? {
        UserDefaults.standard.object(forKey: "ddc.\(key)") as? Double
    }
    static func setDDCLevel(_ v: Double, _ key: String) {
        UserDefaults.standard.set(v, forKey: "ddc.\(key)")
    }
    static func softwareLevel(_ key: String) -> Double? {
        UserDefaults.standard.object(forKey: "software.\(key)") as? Double
    }
    static func setSoftwareLevel(_ v: Double, _ key: String) {
        UserDefaults.standard.set(v, forKey: "software.\(key)")
    }
}

/// Finds displays and reads their current brightness. Blocking (DDC reads take ~50 ms each):
/// call it off the main thread.
enum DisplayScanner {
    static func activeDisplays() -> [CGDirectDisplayID] {
        var count: UInt32 = 0
        guard CGGetActiveDisplayList(0, nil, &count) == .success, count > 0 else { return [] }
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(count))
        guard CGGetActiveDisplayList(count, &ids, &count) == .success else { return [] }
        // In a mirror set, keep only the display being mirrored.
        return ids.prefix(Int(count)).filter { CGDisplayMirrorsDisplay($0) == kCGNullDirectDisplay }
    }

    static func screenNames() -> [CGDirectDisplayID: String] {
        var names: [CGDirectDisplayID: String] = [:]
        for screen in NSScreen.screens {
            if let n = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber {
                names[n.uint32Value] = screen.localizedName
            }
        }
        return names
    }

    static func scan(names: [CGDirectDisplayID: String]) -> ([ManagedDisplay], [CGDirectDisplayID: DDCService]) {
        let ids = activeDisplays()
        let externals = ids.filter { CGDisplayIsBuiltin($0) == 0 }
        let services = DDCDiscovery.services(for: externals)

        let displays: [ManagedDisplay] = ids.map { id in
            let isBuiltIn = CGDisplayIsBuiltin(id) != 0
            let key = "\(CGDisplayVendorNumber(id))-\(CGDisplayModelNumber(id))-\(CGDisplaySerialNumber(id))"
            let name = names[id] ?? (isBuiltIn ? "Built-in Display" : "Display \(id)")

            if isBuiltIn, let level = BuiltInBrightness.get(id) {
                return ManagedDisplay(id: id, name: name, isBuiltIn: true, ddc: .notApplicable,
                                      ddcMax: 100, prefsKey: key, method: .builtIn, brightness: level)
            }

            // Hardware (DDC) whenever the display takes DDC commands, otherwise software dimming.
            let support: DDCSupport
            var method = ControlMethod.ddc
            var ddcMax: UInt16 = 100
            var brightness: Double
            switch services[id]?.probe(vcp: DDCService.brightnessVCP) {
            case .reply(let current, let max)?:
                support = .full
                ddcMax = max
                brightness = Double(current) / Double(max)
            case .acceptsWrites?:
                support = .writeOnly
                brightness = Prefs.ddcLevel(key) ?? 0.5
            case .unsupported?:
                support = .rejected
                method = .software
                brightness = Prefs.softwareLevel(key) ?? 1
            case nil:
                support = .noChannel
                method = .software
                brightness = Prefs.softwareLevel(key) ?? 1
            }
            return ManagedDisplay(id: id, name: name, isBuiltIn: isBuiltIn, ddc: support, ddcMax: ddcMax,
                                  prefsKey: key, method: method, brightness: brightness)
        }
        // Built-in first, then externals in macOS's order.
        return (displays.sorted { $0.isBuiltIn && !$1.isBuiltIn }, services)
    }
}

final class DisplayManager: ObservableObject {
    @Published private(set) var displays: [ManagedDisplay] = []
    @Published private(set) var isScanning = false
    @Published var shortcutsAvailable = true
    @Published private(set) var launchAtLogin = SMAppService.mainApp.status == .enabled

    private var services: [CGDirectDisplayID: DDCService] = [:]
    /// All I2C traffic goes through this one serial queue so reads and writes never overlap.
    private let ddcQueue = DispatchQueue(label: "local.brightbar.ddc", qos: .userInitiated)
    private let pendingLock = NSLock()
    private var pendingDDC: [CGDirectDisplayID: UInt16] = [:]
    private var lastUserChange = Date.distantPast
    private var scanGeneration = 0
    private var observers: [NSObjectProtocol] = []
    private var pollTimer: Timer?

    init() {
        reload()
        observers.append(NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main
        ) { [weak self] _ in self?.reload() })
        observers.append(NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification, object: nil, queue: .main
        ) { [weak self] _ in self?.reapplySoftwareDimming() })
        // Keep the built-in slider in step with the keyboard brightness keys.
        pollTimer = Timer.scheduledTimer(withTimeInterval: 1.5, repeats: true) { [weak self] _ in
            self?.pollBuiltIn()
        }
    }

    var averageBrightness: Double {
        guard !displays.isEmpty else { return 0 }
        return displays.map(\.brightness).reduce(0, +) / Double(displays.count)
    }

    func reload() {
        scanGeneration += 1
        let generation = scanGeneration
        let names = DisplayScanner.screenNames()
        isScanning = true
        ddcQueue.async { [weak self] in
            let (list, services) = DisplayScanner.scan(names: names)
            DispatchQueue.main.async {
                guard let self, generation == self.scanGeneration else { return }
                self.services = services
                self.displays = list
                self.isScanning = false
                self.reapplySoftwareDimming()
            }
        }
    }

    func setBrightness(_ id: CGDirectDisplayID, _ value: Double) {
        guard let i = displays.firstIndex(where: { $0.id == id }) else { return }
        displays[i].brightness = min(max(value, 0), 1)
        lastUserChange = Date()
        apply(displays[i])
    }

    /// One shortcut press: move to the next 10% mark up or down. Returns the updated display.
    @discardableResult
    func step(_ id: CGDirectDisplayID, up: Bool) -> ManagedDisplay? {
        guard let d = displays.first(where: { $0.id == id }) else { return nil }
        let tenths = d.brightness * 10
        let next = up ? (tenths + 1e-6).rounded(.down) + 1 : (tenths - 1e-6).rounded(.up) - 1
        setBrightness(id, next / 10)
        return displays.first(where: { $0.id == id })
    }

    /// The display the mouse pointer is on (falls back to the first one).
    var displayUnderPointer: CGDirectDisplayID? {
        let point = NSEvent.mouseLocation
        let screen = NSScreen.screens.first { NSMouseInRect(point, $0.frame, false) }
        let id = (screen?.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value
        if let id, displays.contains(where: { $0.id == id }) { return id }
        return displays.first?.id
    }

    func setAll(_ value: Double) {
        for d in displays { setBrightness(d.id, value) }
    }

    func setLaunchAtLogin(_ enabled: Bool) {
        do {
            if enabled { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            NSLog("BrightBar: launch at login: \(error.localizedDescription)")
        }
        launchAtLogin = SMAppService.mainApp.status == .enabled
    }

    func restoreSoftwareDimming() { SoftwareDimmer.resetAll() }

    private func apply(_ d: ManagedDisplay) {
        switch d.method {
        case .builtIn:
            BuiltInBrightness.set(d.id, d.brightness)
        case .ddc:
            enqueueDDC(d.id, UInt16((d.brightness * Double(d.ddcMax)).rounded()))
            if d.ddc == .writeOnly { Prefs.setDDCLevel(d.brightness, d.prefsKey) }
        case .software:
            SoftwareDimmer.apply(d.id, level: d.brightness)
            Prefs.setSoftwareLevel(d.brightness, d.prefsKey)
        }
    }

    /// Slider drags produce many values; only the latest pending one per display is sent.
    private func enqueueDDC(_ id: CGDirectDisplayID, _ value: UInt16) {
        guard let service = services[id] else { return }
        pendingLock.lock()
        let alreadyQueued = pendingDDC[id] != nil
        pendingDDC[id] = value
        pendingLock.unlock()
        guard !alreadyQueued else { return }
        ddcQueue.async { [weak self] in
            guard let self else { return }
            self.pendingLock.lock()
            let latest = self.pendingDDC.removeValue(forKey: id)
            self.pendingLock.unlock()
            if let latest { service.write(vcp: DDCService.brightnessVCP, value: latest) }
        }
    }

    /// macOS resets gamma tables on display changes and wake; start from a clean table and re-dim.
    private func reapplySoftwareDimming() {
        SoftwareDimmer.resetAll()
        for d in displays where d.method == .software {
            SoftwareDimmer.apply(d.id, level: d.brightness)
        }
    }

    private func pollBuiltIn() {
        guard Date().timeIntervalSince(lastUserChange) > 1.5 else { return }
        for (i, d) in displays.enumerated() where d.method == .builtIn {
            if let level = BuiltInBrightness.get(d.id), abs(level - d.brightness) > 0.005 {
                displays[i].brightness = level
            }
        }
    }
}
