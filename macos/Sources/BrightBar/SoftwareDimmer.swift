import CoreGraphics

/// Fallback for monitors without DDC (TVs, HDMI on some Macs, AirPlay, Sidecar):
/// scales the display's gamma table. Dims the picture, not the backlight.
/// macOS undoes this when the app quits.
enum SoftwareDimmer {
    private struct Table { let r: [CGGammaValue], g: [CGGammaValue], b: [CGGammaValue] }
    private static var originals: [CGDirectDisplayID: Table] = [:]

    /// Lowest output factor, so a slider at 0 never makes the screen fully black.
    static let floor: Float = 0.1

    static func apply(_ display: CGDirectDisplayID, level: Double) {
        guard let original = original(for: display) else { return }
        let factor = floor + (1 - floor) * Float(min(max(level, 0), 1))
        let r = original.r.map { $0 * factor }
        let g = original.g.map { $0 * factor }
        let b = original.b.map { $0 * factor }
        CGSetDisplayTransferByTable(display, UInt32(r.count), r, g, b)
    }

    static func reset(_ display: CGDirectDisplayID) {
        guard let t = originals[display] else { return }
        CGSetDisplayTransferByTable(display, UInt32(t.r.count), t.r, t.g, t.b)
    }

    static func resetAll() {
        CGDisplayRestoreColorSyncSettings()
        originals.removeAll()
    }

    /// Forget saved tables (after a display change macOS rebuilds them).
    static func invalidate() { originals.removeAll() }

    private static func original(for display: CGDirectDisplayID) -> Table? {
        if let t = originals[display] { return t }
        let capacity = CGDisplayGammaTableCapacity(display)
        guard capacity > 0 else { return nil }
        var r = [CGGammaValue](repeating: 0, count: Int(capacity))
        var g = r, b = r
        var count: UInt32 = 0
        guard CGGetDisplayTransferByTable(display, capacity, &r, &g, &b, &count) == .success, count > 0 else { return nil }
        let t = Table(r: Array(r.prefix(Int(count))), g: Array(g.prefix(Int(count))), b: Array(b.prefix(Int(count))))
        originals[display] = t
        return t
    }
}
