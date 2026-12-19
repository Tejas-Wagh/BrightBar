import CoreGraphics
import Foundation
import IOKit

// Apple Silicon exposes each external display's DDC/CI channel as an IOAVService.
// These functions are exported by IOKit but not in its public headers.
@_silgen_name("IOAVServiceCreateWithService")
private func IOAVServiceCreateWithService(_ allocator: CFAllocator?, _ service: io_service_t) -> Unmanaged<CFTypeRef>?

@_silgen_name("IOAVServiceReadI2C")
private func IOAVServiceReadI2C(
    _ service: CFTypeRef, _ chipAddress: UInt32, _ offset: UInt32,
    _ buffer: UnsafeMutableRawPointer, _ length: UInt32) -> IOReturn

@_silgen_name("IOAVServiceWriteI2C")
private func IOAVServiceWriteI2C(
    _ service: CFTypeRef, _ chipAddress: UInt32, _ dataAddress: UInt32,
    _ buffer: UnsafeMutableRawPointer, _ length: UInt32) -> IOReturn

/// One external monitor's DDC/CI channel: lets us set the monitor's real backlight.
final class DDCService {
    static let brightnessVCP: UInt8 = 0x10

    private let service: CFTypeRef
    private let chipAddress: UInt32 = 0x37   // DDC/CI 7-bit address (0x6E on the wire)
    private let dataAddress: UInt32 = 0x51   // host "source" address

    init(service: CFTypeRef) { self.service = service }

    private static func checksum(_ bytes: ArraySlice<UInt8>) -> UInt8 {
        bytes.reduce(UInt8(0x6E ^ 0x51), ^)
    }

    /// Sets a VCP feature (e.g. 0x10 brightness). Sent twice: many monitors drop the odd packet.
    @discardableResult
    func write(vcp: UInt8, value: UInt16) -> Bool {
        var packet: [UInt8] = [0x84, 0x03, vcp, UInt8(value >> 8), UInt8(value & 0xFF), 0]
        packet[5] = Self.checksum(packet[0..<5])
        var ok = false
        for _ in 0..<2 {
            usleep(10_000)
            if IOAVServiceWriteI2C(service, chipAddress, dataAddress, &packet, UInt32(packet.count)) == kIOReturnSuccess {
                ok = true
            }
        }
        return ok
    }

    enum Probe {
        case reply(current: UInt16, max: UInt16)  // full DDC/CI support
        case acceptsWrites                        // takes commands but never answers
        case unsupported                          // nothing acknowledges on the bus
    }

    /// Asks for a VCP feature's current and maximum value, and reports how well the display speaks DDC.
    func probe(vcp: UInt8) -> Probe {
        var acknowledged = false
        for _ in 0..<3 {
            var request: [UInt8] = [0x82, 0x01, vcp, 0]
            request[3] = Self.checksum(request[0..<3])
            guard IOAVServiceWriteI2C(service, chipAddress, dataAddress, &request, UInt32(request.count)) == kIOReturnSuccess else {
                usleep(20_000)
                continue
            }
            acknowledged = true
            usleep(50_000)
            var reply = [UInt8](repeating: 0, count: 12)
            guard IOAVServiceReadI2C(service, chipAddress, dataAddress, &reply, UInt32(reply.count)) == kIOReturnSuccess else {
                continue
            }
            // reply: [src, len, 0x02 (VCP reply), result, vcp, type, maxHi, maxLo, curHi, curLo, checksum]
            guard reply[2] == 0x02, reply[3] == 0x00, reply[4] == vcp else { continue }
            let maxValue = UInt16(reply[6]) << 8 | UInt16(reply[7])
            let current = UInt16(reply[8]) << 8 | UInt16(reply[9])
            guard maxValue > 0 else { continue }
            return .reply(current: min(current, maxValue), max: maxValue)
        }
        return acknowledged ? .acceptsWrites : .unsupported
    }
}

/// Finds the DDC channel for each external display and pairs it with its CGDirectDisplayID.
enum DDCDiscovery {
    private struct Candidate {
        let service: DDCService
        let vendor: Int?
        let model: Int?
        let serial: Int?
        let name: String?
    }

    static func services(for externals: [CGDirectDisplayID]) -> [CGDirectDisplayID: DDCService] {
        #if arch(arm64)
        guard !externals.isEmpty else { return [:] }
        var candidates = findCandidates()
        var result: [CGDirectDisplayID: DDCService] = [:]
        var unmatched: [CGDirectDisplayID] = []

        // Best match first by EDID vendor / model / serial.
        for display in externals {
            let scored = candidates.enumerated().map { (index, c) -> (Int, Int) in
                var score = 0
                if c.vendor == Int(CGDisplayVendorNumber(display)) { score += 1 }
                if c.model == Int(CGDisplayModelNumber(display)) { score += 1 }
                let serial = Int(CGDisplaySerialNumber(display))
                if serial != 0, c.serial == serial { score += 2 }
                return (index, score)
            }
            if let best = scored.max(by: { $0.1 < $1.1 }), best.1 >= 2 {
                result[display] = candidates.remove(at: best.0).service
            } else {
                unmatched.append(display)
            }
        }
        // Whatever is left (identical monitors, missing EDID): pair in registry order.
        for (display, candidate) in zip(unmatched, candidates) {
            result[display] = candidate.service
        }
        return result
        #else
        return [:]  // Intel Macs use a different I2C path; they fall back to software dimming.
        #endif
    }

    /// Walks the I/O registry: each framebuffer (AppleCLCD2 / IOMobileFramebufferShim) carries the
    /// display's EDID attributes and is followed by its DCPAVServiceProxy, which owns the I2C bus.
    private static func findCandidates() -> [Candidate] {
        var iterator = io_iterator_t()
        let root = IORegistryGetRootEntry(kIOMainPortDefault)
        guard IORegistryEntryCreateIterator(root, kIOServicePlane, IOOptionBits(kIORegistryIterateRecursively), &iterator) == KERN_SUCCESS else {
            return []
        }
        defer { IOObjectRelease(iterator) }

        var found: [Candidate] = []
        var lastAttributes: [String: Any]?
        while case let entry = IOIteratorNext(iterator), entry != 0 {
            defer { IOObjectRelease(entry) }
            var nameBuffer = [CChar](repeating: 0, count: 128)
            IORegistryEntryGetName(entry, &nameBuffer)
            let name = String(cString: nameBuffer)

            if name.contains("AppleCLCD2") || name.contains("IOMobileFramebufferShim") {
                let attrs = IORegistryEntryCreateCFProperty(entry, "DisplayAttributes" as CFString, kCFAllocatorDefault, 0)?
                    .takeRetainedValue() as? [String: Any]
                lastAttributes = attrs?["ProductAttributes"] as? [String: Any]
            } else if name == "DCPAVServiceProxy" {
                defer { lastAttributes = nil }
                let location = IORegistryEntryCreateCFProperty(entry, "Location" as CFString, kCFAllocatorDefault, 0)?
                    .takeRetainedValue() as? String
                guard location == "External",
                      let av = IOAVServiceCreateWithService(kCFAllocatorDefault, entry)?.takeRetainedValue()
                else { continue }
                found.append(Candidate(
                    service: DDCService(service: av),
                    vendor: lastAttributes?["LegacyManufacturerID"] as? Int,
                    model: lastAttributes?["ProductID"] as? Int,
                    serial: lastAttributes?["SerialNumber"] as? Int,
                    name: lastAttributes?["ProductName"] as? String))
            }
        }
        return found
    }
}
