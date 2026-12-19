import SwiftUI

struct MenuView: View {
    @EnvironmentObject private var manager: DisplayManager

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text("Brightness").font(.headline)
                Spacer()
                if manager.isScanning { ProgressView().controlSize(.small) }
            }

            if manager.displays.count > 1 {
                VStack(alignment: .leading, spacing: 6) {
                    RowHeader(icon: "rectangle.on.rectangle", title: "All displays",
                              percent: manager.averageBrightness)
                    BrightnessSlider(value: Binding(
                        get: { manager.averageBrightness },
                        set: { manager.setAll($0) }))
                }
                Divider()
            }

            ForEach(manager.displays) { display in
                DisplayRow(display: display)
            }

            if manager.displays.isEmpty && !manager.isScanning {
                Text("No displays found").foregroundStyle(.secondary)
            }

            Divider()

            VStack(alignment: .leading, spacing: 3) {
                Text("Keyboard shortcuts").font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                Caption(HotKeys.hint)
                if !manager.shortcutsAvailable {
                    Caption("Some shortcuts are taken by another app.")
                }
            }

                        Toggle("Launch at login", isOn: Binding(
                get: { manager.launchAtLogin },
                set: { manager.setLaunchAtLogin($0) }))

            HStack {
                Button("Rescan displays") { manager.reload() }
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }
                    .keyboardShortcut("q")
            }
        }
        .padding(16)
        .frame(width: 320)
    }
}

private struct DisplayRow: View {
    @EnvironmentObject private var manager: DisplayManager
    let display: ManagedDisplay

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            RowHeader(icon: display.isBuiltIn ? "laptopcomputer" : "display",
                      title: display.name, percent: display.brightness)
            BrightnessSlider(value: Binding(
                get: { display.brightness },
                set: { manager.setBrightness(display.id, $0) }))

            switch (display.method, display.ddc) {
            case (.software, _):
                Caption("Dims below this display's own brightness setting (it doesn't accept DDC).")
            case (.ddc, .writeOnly):
                Caption("This display doesn't report its level, so the slider starts where you last left it.")
            default:
                EmptyView()
            }
        }
    }
}

private struct RowHeader: View {
    let icon: String
    let title: String
    let percent: Double

    var body: some View {
        HStack(spacing: 6) {
            Image(systemName: icon).foregroundStyle(.secondary).frame(width: 18)
            Text(title).font(.subheadline.weight(.medium)).lineLimit(1)
            Spacer()
            Text("\(Int((percent * 100).rounded()))%")
                .font(.subheadline).monospacedDigit().foregroundStyle(.secondary)
        }
    }
}

private struct BrightnessSlider: View {
    @Binding var value: Double

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "sun.min").foregroundStyle(.secondary)
            Slider(value: $value, in: 0...1)
            Image(systemName: "sun.max").foregroundStyle(.secondary)
        }
    }
}

private struct Caption: View {
    let text: String
    init(_ text: String) { self.text = text }
    var body: some View {
        Text(text).font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
    }
}
