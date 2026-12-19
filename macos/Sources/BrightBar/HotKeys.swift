import AppKit
import Carbon.HIToolbox
import SwiftUI

/// System-wide shortcuts (work in any app, no Accessibility permission needed):
///   ⌃⌥↑ / ⌃⌥↓     brightness of the screen under the pointer
///   ⌃⌥⇧↑ / ⌃⌥⇧↓   all screens
final class HotKeys {
    enum Action: UInt32 {
        case upHere = 1, downHere, upAll, downAll
    }

    static let hint = "⌃⌥↑ / ⌃⌥↓  screen under the pointer\n⌃⌥⇧↑ / ⌃⌥⇧↓  all screens"

    private static var onAction: ((Action) -> Void)?
    private var refs: [EventHotKeyRef] = []
    private var handler: EventHandlerRef?
    private(set) var allRegistered = true

    init(onAction: @escaping (Action) -> Void) {
        HotKeys.onAction = onAction

        var pressed = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, event, _ in
            var id = EventHotKeyID()
            GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                              nil, MemoryLayout<EventHotKeyID>.size, nil, &id)
            if let action = HotKeys.Action(rawValue: id.id) {
                DispatchQueue.main.async { HotKeys.onAction?(action) }
            }
            return noErr
        }, 1, &pressed, nil, &handler)

        let base = UInt32(controlKey | optionKey)
        let shift = UInt32(shiftKey)
        register(.upHere, kVK_UpArrow, base)
        register(.downHere, kVK_DownArrow, base)
        register(.upAll, kVK_UpArrow, base | shift)
        register(.downAll, kVK_DownArrow, base | shift)
    }

    private func register(_ action: Action, _ keyCode: Int, _ modifiers: UInt32) {
        var ref: EventHotKeyRef?
        let id = EventHotKeyID(signature: OSType(0x4242_4152) /* 'BBAR' */, id: action.rawValue)
        let status = RegisterEventHotKey(UInt32(keyCode), modifiers, id, GetApplicationEventTarget(), 0, &ref)
        if status == noErr, let ref { refs.append(ref) } else { allRegistered = false }
    }

    deinit {
        refs.forEach { UnregisterEventHotKey($0) }
        if let handler { RemoveEventHandler(handler) }
    }
}

/// The on-screen level indicator shown on a display when a shortcut changes its brightness.
final class BrightnessHUD {
    private final class Entry {
        let panel: NSPanel
        let host: NSHostingView<HUDView>
        var hideWork: DispatchWorkItem?
        init(panel: NSPanel, host: NSHostingView<HUDView>) { self.panel = panel; self.host = host }
    }

    private var entries: [CGDirectDisplayID: Entry] = [:]

    func show(_ display: ManagedDisplay) {
        guard let screen = NSScreen.screens.first(where: {
            ($0.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value == display.id
        }) else { return }

        let entry = entries[display.id] ?? makeEntry(for: display.id)
        entry.host.rootView = HUDView(name: display.name, level: display.brightness)
        let size = entry.host.fittingSize
        let frame = screen.frame
        entry.panel.setFrame(NSRect(x: frame.midX - size.width / 2, y: frame.minY + frame.height * 0.12,
                                    width: size.width, height: size.height), display: true)
        entry.panel.alphaValue = 1
        entry.panel.orderFrontRegardless()

        entry.hideWork?.cancel()
        let work = DispatchWorkItem { [weak entry] in
            guard let entry else { return }
            NSAnimationContext.runAnimationGroup({ ctx in
                ctx.duration = 0.25
                entry.panel.animator().alphaValue = 0
            }, completionHandler: {
                if entry.panel.alphaValue == 0 { entry.panel.orderOut(nil) }
            })
        }
        entry.hideWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.3, execute: work)
    }

    private func makeEntry(for id: CGDirectDisplayID) -> Entry {
        let panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 240, height: 140),
                            styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.ignoresMouseEvents = true
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]

        let blur = NSVisualEffectView()
        blur.material = .hudWindow
        blur.blendingMode = .behindWindow
        blur.state = .active
        blur.wantsLayer = true
        blur.layer?.cornerRadius = 18
        blur.layer?.masksToBounds = true

        let host = NSHostingView(rootView: HUDView(name: "", level: 0))
        host.translatesAutoresizingMaskIntoConstraints = false
        blur.addSubview(host)
        NSLayoutConstraint.activate([
            host.leadingAnchor.constraint(equalTo: blur.leadingAnchor),
            host.trailingAnchor.constraint(equalTo: blur.trailingAnchor),
            host.topAnchor.constraint(equalTo: blur.topAnchor),
            host.bottomAnchor.constraint(equalTo: blur.bottomAnchor),
        ])
        panel.contentView = blur

        let entry = Entry(panel: panel, host: host)
        entries[id] = entry
        return entry
    }
}

struct HUDView: View {
    let name: String
    let level: Double

    var body: some View {
        VStack(spacing: 10) {
            Image(systemName: level < 0.5 ? "sun.min.fill" : "sun.max.fill")
                .font(.system(size: 34, weight: .medium))
            Text(name)
                .font(.system(size: 12, weight: .medium))
                .lineLimit(1)
            HStack(spacing: 10) {
                GeometryReader { geo in
                    ZStack(alignment: .leading) {
                        Capsule().fill(Color.primary.opacity(0.15))
                        Capsule().fill(Color.primary).frame(width: geo.size.width * min(max(level, 0), 1))
                    }
                }
                .frame(height: 6)
                Text("\(Int((level * 100).rounded()))%")
                    .font(.system(size: 12).monospacedDigit())
                    .frame(width: 40, alignment: .trailing)
            }
        }
        .padding(.horizontal, 20)
        .padding(.vertical, 18)
        .frame(width: 240)
    }
}
