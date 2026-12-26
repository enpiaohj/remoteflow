import Foundation
import Darwin
import AppKit
import ApplicationServices
import CoreGraphics
import CoreVideo
import CoreMedia
import CoreAudio
import ImageIO
import UniformTypeIdentifiers
import ScreenCaptureKit
import Security
import CryptoKit
import IOKit
import IOKit.pwr_mgt

// RemoteFlow Mac Light Agent — Native P2P Hole-Punching, Reliable Mux, Raw UDP/FEC & 256×256 Lossless Patch
// Zero external dependencies; 100% wire-compatible with C# RemoteFlow.P2p & RemoteFlow.Infrastructure.P2p.

// MARK: - Hardware-Anchored Global Device Identity (Matches C# HardwareDeviceIdentity.cs)

enum MacHardwareIdentity {
    private static let domainSalt = "remoteflow:hardware-device:v1:"

    static func readPlatformUUID() -> String? {
        let matching = IOServiceMatching("IOPlatformExpertDevice")
        let service = IOServiceGetMatchingService(kIOMainPortDefault, matching)
        if service != 0 {
            defer { IOObjectRelease(service) }
            if let prop = IORegistryEntryCreateCFProperty(service, "IOPlatformUUID" as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? String,
               !prop.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                return prop.trimmingCharacters(in: .whitespacesAndNewlines)
            }
        }
        return nil
    }

    /// Derives the exact same 32-char lowercase hex UUID as C# HardwareDeviceIdentity.DeriveStableUuid("macos", rawUuid).
    static func deriveStableUuid(rawHardwareId: String) -> String {
        let input = "\(domainSalt)macos:\(rawHardwareId.trimmingCharacters(in: .whitespacesAndNewlines).lowercased())"
        let digest = Array(SHA256.hash(data: Data(input.utf8)))
        var b = Array(digest[0..<16])
        b[6] = (b[6] & 0x0F) | 0x50
        b[8] = (b[8] & 0x3F) | 0x80
        // Match .NET new Guid(ReadOnlySpan<byte>).ToString("N") byte layout (first 3 fields little-endian).
        let order = [3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15]
        return order.map { String(format: "%02x", b[$0]) }.joined()
    }

    /// Matches C# HardwareDeviceIdentity.FormatDeviceCode(string).
    static func formatDeviceCode(deviceId: String) -> String {
        let normalized = deviceId.replacingOccurrences(of: "-", with: "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !normalized.isEmpty else { return "未生成" }
        let digest = Array(SHA256.hash(data: Data("remoteflow:code:v1:\(normalized)".utf8)))
        var val: UInt64 = 0
        for i in 0..<8 {
            val = (val << 8) | UInt64(digest[i])
        }
        let num = 100_000_000 &+ (val % 900_000_000)
        let s = String(format: "%09llu", num)
        let i3 = s.index(s.startIndex, offsetBy: 3)
        let i6 = s.index(s.startIndex, offsetBy: 6)
        return "\(s[..<i3]) \(s[i3..<i6]) \(s[i6...])"
    }
}

// MARK: - 256×256 Lossless Static RGB Patch Encoder (Matches Windows LosslessPatchEncoder.cs + player.js)

struct MacLosslessTile {
    let x: Int
    let y: Int
    let w: Int
    let h: Int
    let pngBase64: String
    let pngBytes: Int
}

struct MacLosslessBatch {
    let tiles: [MacLosslessTile]
    let eraseRects: [[Int]]
    let hasMore: Bool
}

final class MacLosslessPatchEncoder {
    static let tileWidth = 256
    static let tileHeight = 256
    // 对标 Windows LosslessPatchEncoder（64KB 单瓦片 / 240KB 单波预算），结合渐进多波补齐整屏，既清晰又不阻塞控制通道。
    static let maxTilePngBytes = 64_000
    static let maxWaveTotalBytes = 240_000

    private var prevHashes: [UInt64] = []
    private var lastW = 0
    private var lastH = 0
    private let seqLock = NSLock()
    private var seq: Int = 0
    // 使用无 ICC 配置文件的 DeviceRGB：不向 PNG 写入 sRGB iCCP 块，既每块省 ~3KB 带宽，又避免浏览器对补丁做二次色彩映射。
    private let rgbColorSpace = CGColorSpaceCreateDeviceRGB()

    func reset() {
        prevHashes.removeAll(keepingCapacity: false)
        lastW = 0
        lastH = 0
    }

    func nextSeq() -> Int {
        seqLock.lock()
        seq &+= 1
        if seq <= 0 { seq = 1 }
        let out = seq
        seqLock.unlock()
        return out
    }

    func encodeChangedBatch(pixelBuffer: CVPixelBuffer, forceAll: Bool = false, shouldAbort: (() -> Bool)? = nil) -> MacLosslessBatch {
        guard CVPixelBufferGetPixelFormatType(pixelBuffer) == kCVPixelFormatType_32BGRA else {
            return MacLosslessBatch(tiles: [], eraseRects: [], hasMore: false)
        }
        CVPixelBufferLockBaseAddress(pixelBuffer, .readOnly)
        defer { CVPixelBufferUnlockBaseAddress(pixelBuffer, .readOnly) }

        guard let basePtr = CVPixelBufferGetBaseAddress(pixelBuffer) else {
            return MacLosslessBatch(tiles: [], eraseRects: [], hasMore: false)
        }
        let width = CVPixelBufferGetWidth(pixelBuffer)
        let height = CVPixelBufferGetHeight(pixelBuffer)
        let stride = CVPixelBufferGetBytesPerRow(pixelBuffer)
        guard width > 0, height > 0, stride >= width * 4 else {
            return MacLosslessBatch(tiles: [], eraseRects: [], hasMore: false)
        }

        let cols = (width + Self.tileWidth - 1) / Self.tileWidth
        let rows = (height + Self.tileHeight - 1) / Self.tileHeight
        let total = cols * rows
        let resetAll = forceAll || width != lastW || height != lastH || prevHashes.count != total
        if resetAll {
            prevHashes = [UInt64](repeating: 0, count: total)
            lastW = width
            lastH = height
        }

        let rawBytes = basePtr.assumingMemoryBound(to: UInt8.self)
        var dirty: [(idx: Int, x: Int, y: Int, w: Int, h: Int, hash: UInt64)] = []
        dirty.reserveCapacity(resetAll ? total : 8)

        for ty in 0..<rows {
            let y0 = ty * Self.tileHeight
            let th = min(Self.tileHeight, height - y0)
            for tx in 0..<cols {
                let x0 = tx * Self.tileWidth
                let tw = min(Self.tileWidth, width - x0)
                let idx = ty * cols + tx
                let h = computeTileHash(rawBytes, stride: stride, x0: x0, y0: y0, tw: tw, th: th)
                if !resetAll && h == prevHashes[idx] { continue }
                dirty.append((idx, x0, y0, tw, th, h))
            }
        }

        guard !dirty.isEmpty else {
            return MacLosslessBatch(tiles: [], eraseRects: [], hasMore: false)
        }

        var tiles: [MacLosslessTile] = []
        var erases: [[Int]] = []
        var waveBytes = 0
        var hasMore = false

        for d in dirty {
            if shouldAbort?() == true {
                return MacLosslessBatch(tiles: [], eraseRects: [], hasMore: false)
            }
            if waveBytes >= Self.maxWaveTotalBytes {
                // 延迟到下一波发送：不提前改写 prevHashes[d.idx]，确保全屏渐进补完而非永久跳过！
                hasMore = true
                continue
            }
            prevHashes[d.idx] = d.hash
            if let png = encodeTilePng(rawBytes, stride: stride, x0: d.x, y0: d.y, tw: d.w, th: d.h),
               png.count > 0 && png.count <= Self.maxTilePngBytes {
                waveBytes += png.count
                tiles.append(MacLosslessTile(x: d.x, y: d.y, w: d.w, h: d.h, pngBase64: png.base64EncodedString(), pngBytes: png.count))
            } else if !resetAll {
                erases.append([d.x, d.y, d.w, d.h])
            }
        }
        return MacLosslessBatch(tiles: tiles, eraseRects: erases, hasMore: hasMore)
    }

    private func computeTileHash(_ buf: UnsafePointer<UInt8>, stride: Int, x0: Int, y0: Int, tw: Int, th: Int) -> UInt64 {
        var hash: UInt64 = 14695981039346656037
        let prime: UInt64 = 1099511628211
        let rowBytes = tw * 4
        for y in 0..<th {
            let rowPtr = buf.advanced(by: (y0 + y) * stride + x0 * 4)
            var x = 0
            while x + 8 <= rowBytes {
                var v: UInt64 = 0
                memcpy(&v, rowPtr.advanced(by: x), 8)
                v &= 0x00FFFFFF_00FFFFFF
                hash ^= v
                hash &*= prime
                x += 8
            }
            while x + 4 <= rowBytes {
                var v: UInt32 = 0
                memcpy(&v, rowPtr.advanced(by: x), 4)
                hash ^= UInt64(v & 0x00FFFFFF)
                hash &*= prime
                x += 4
            }
        }
        return hash
    }

    private func encodeTilePng(_ buf: UnsafePointer<UInt8>, stride: Int, x0: Int, y0: Int, tw: Int, th: Int) -> Data? {
        let tileRowBytes = tw * 4
        var compact = Data(count: tileRowBytes * th)
        compact.withUnsafeMutableBytes { dstRaw in
            guard let dst = dstRaw.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return }
            for y in 0..<th {
                memcpy(dst.advanced(by: y * tileRowBytes), buf.advanced(by: (y0 + y) * stride + x0 * 4), tileRowBytes)
            }
        }
        guard let provider = CGDataProvider(data: compact as CFData) else { return nil }
        let bitmapInfo = CGBitmapInfo(rawValue: CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue)
        guard let cgImg = CGImage(
            width: tw,
            height: th,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: tileRowBytes,
            space: rgbColorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: false,
            intent: .defaultIntent
        ) else { return nil }

        let out = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(out as CFMutableData, UTType.png.identifier as CFString, 1, nil) else {
            return nil
        }
        CGImageDestinationAddImage(dest, cgImg, nil)
        guard CGImageDestinationFinalize(dest) else { return nil }
        return out as Data
    }
}

// MARK: - P2P Config & Signal Models

struct MacP2pConfig: Codable {
    var enabled: Bool
    var baseUrl: String
    var userId: String
    var appId: String
    var keyVersion: Int
    var clientDeviceId: String
    var refreshToken: String
    var vmkBase64: String
    var allowMacStream: Bool
    var allowVnc: Bool
    var allowSsh: Bool
    var customStunServers: String?
}

struct MacP2pCandidate: Codable {
    var type: String
    var ip: String
    var port: Int
    var priority: Int
}

struct MacP2pRelayOffer: Codable {
    var host: String
    var port: Int
    var token: String
}

struct MacP2pSignalPayload: Codable {
    var service: String
    var udpSessionId: UInt32
    var sessionKeyBase64: String
    var natType: String
    var candidates: [MacP2pCandidate]
    var birthdayBasePort: Int?
    var relay: MacP2pRelayOffer?
    var portStride: Int?
}

struct MacP2pEncryptedSignal: Codable {
    var signalId: String?
    var fromDeviceId: String
    var targetDeviceId: String
    var sessionId: String
    var kind: String
    var keyVersion: Int
    var nonce: String
    var ciphertext: String
    var sentAtUtc: String?
}

// MARK: - Vault E2EE Signal Cipher (Matches C# VaultCryptography + P2pSignalCipher)

enum MacP2pSignalCipher {
    private static let entityInfo = Data("RemoteFlow/Entity/v1".utf8)
    private static let entityType = "p2p-signal"
    private static let schemaVersion: Int32 = 1

    private static func appendField(_ out: inout Data, _ text: String) {
        let bytes = Data(text.utf8)
        var lenBE = Int32(bytes.count).bigEndian
        withUnsafeBytes(of: &lenBE) { out.append(contentsOf: $0) }
        out.append(bytes)
    }

    private static func appendInt32(_ out: inout Data, _ val: Int32) {
        var vBE = val.bigEndian
        withUnsafeBytes(of: &vBE) { out.append(contentsOf: $0) }
    }

    private static func computeAad(userId: String, appId: String, entityId: String, keyVersion: Int) -> Data {
        var aad = Data()
        appendField(&aad, userId.lowercased())
        appendField(&aad, appId)
        appendField(&aad, entityType)
        appendField(&aad, entityId)
        appendInt32(&aad, schemaVersion)
        appendInt32(&aad, Int32(keyVersion))
        return aad
    }

    private static func deriveEntityKey(vmk: Data, entityId: String) -> SymmetricKey {
        HKDF<SHA256>.deriveKey(
            inputKeyMaterial: SymmetricKey(data: vmk),
            salt: Data(entityId.utf8),
            info: entityInfo,
            outputByteCount: 32
        )
    }

    static func decrypt(vmk: Data, userId: String, appId: String, signal: MacP2pEncryptedSignal) -> MacP2pSignalPayload? {
        let entityId = "\(signal.fromDeviceId.lowercased())|\(signal.targetDeviceId.lowercased())|\(signal.sessionId.lowercased())|\(signal.kind.lowercased())"
        let key = deriveEntityKey(vmk: vmk, entityId: entityId)
        let aad = computeAad(userId: userId, appId: appId, entityId: entityId, keyVersion: signal.keyVersion)
        guard let nonceData = Data(base64Encoded: signal.nonce),
              let blob = Data(base64Encoded: signal.ciphertext),
              blob.count >= 16,
              let nonce = try? AES.GCM.Nonce(data: nonceData) else { return nil }
        let ct = blob.subdata(in: 0..<(blob.count - 16))
        let tag = blob.subdata(in: (blob.count - 16)..<blob.count)
        guard let box = try? AES.GCM.SealedBox(nonce: nonce, ciphertext: ct, tag: tag),
              let plain = try? AES.GCM.open(box, using: key, authenticating: aad) else { return nil }
        return try? JSONDecoder().decode(MacP2pSignalPayload.self, from: plain)
    }

    static func encrypt(
        vmk: Data,
        userId: String,
        appId: String,
        keyVersion: Int,
        fromDeviceId: String,
        targetDeviceId: String,
        sessionId: String,
        kind: String,
        payload: MacP2pSignalPayload
    ) -> (nonceB64: String, ciphertextB64: String)? {
        let entityId = "\(fromDeviceId.lowercased())|\(targetDeviceId.lowercased())|\(sessionId.lowercased())|\(kind.lowercased())"
        let key = deriveEntityKey(vmk: vmk, entityId: entityId)
        let aad = computeAad(userId: userId, appId: appId, entityId: entityId, keyVersion: keyVersion)
        guard let plain = try? JSONEncoder().encode(payload) else { return nil }
        var nonceBytes = Data(count: 12)
        _ = nonceBytes.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, 12, $0.baseAddress!) }
        guard let nonce = try? AES.GCM.Nonce(data: nonceBytes),
              let sealed = try? AES.GCM.seal(plain, using: key, nonce: nonce, authenticating: aad) else { return nil }
        var blob = Data(capacity: sealed.ciphertext.count + sealed.tag.count)
        blob.append(sealed.ciphertext)
        blob.append(sealed.tag)
        return (nonceBytes.base64EncodedString(), blob.base64EncodedString())
    }
}

// MARK: - P2P UDP Packet Cipher (Matches C# P2pPacketCipher.cs)

enum MacP2pPacketType: UInt8 {
    case punchProbe = 0x10
    case punchAck = 0x11
    case keepAlive = 0x12
    case sessionClose = 0x13
    case streamData = 0x40
    case streamAck = 0x41
    case streamOpen = 0x42
    case streamClose = 0x43
    case mediaVideoChunk = 0x50
    case mediaAudioChunk = 0x51
    case inputFastControl = 0x52
    case mediaControl = 0x53
}

final class MacP2pPacketCipher {
    let sessionId: UInt32
    private let key: SymmetricKey
    private let sendPrefix: [UInt8] = [0x50, 0x32, 0x50, 0x53] // "P2PS" (Host)
    private let expectedRecvPrefix: [UInt8] = [0x50, 0x32, 0x50, 0x43] // "P2PC" (Controller)
    private let lock = NSLock()
    private var sendSeq: UInt64 = 0
    private var maxRecvSeq: UInt64 = 0
    private var hasRecv = false
    private var windowWords = [UInt64](repeating: 0, count: 32) // 2048-bit replay window

    init?(sessionId: UInt32, sessionKey: Data) {
        guard sessionKey.count == 32 else { return nil }
        self.sessionId = sessionId
        self.key = SymmetricKey(data: sessionKey)
    }

    func encrypt(_ plaintext: Data) -> Data? {
        lock.lock()
        sendSeq &+= 1
        let seq = sendSeq
        lock.unlock()

        var aad = Data(capacity: 4)
        var sidBE = sessionId.bigEndian
        withUnsafeBytes(of: &sidBE) { aad.append(contentsOf: $0) }

        var nonceBytes = Data(capacity: 12)
        nonceBytes.append(contentsOf: sendPrefix)
        var seqBE = seq.bigEndian
        withUnsafeBytes(of: &seqBE) { nonceBytes.append(contentsOf: $0) }

        guard let nonce = try? AES.GCM.Nonce(data: nonceBytes),
              let sealed = try? AES.GCM.seal(plaintext, using: key, nonce: nonce, authenticating: aad) else { return nil }

        var out = Data(capacity: 16 + sealed.ciphertext.count + 16)
        out.append(aad)
        out.append(nonceBytes)
        out.append(sealed.ciphertext)
        out.append(sealed.tag)
        return out
    }

    func decrypt(_ datagram: Data) -> Data? {
        guard datagram.count >= 32 else { return nil }
        var sidBE: UInt32 = 0
        _ = withUnsafeMutableBytes(of: &sidBE) { datagram.copyBytes(to: $0, from: 0..<4) }
        guard UInt32(bigEndian: sidBE) == sessionId else { return nil }
        guard datagram[4] == expectedRecvPrefix[0],
              datagram[5] == expectedRecvPrefix[1],
              datagram[6] == expectedRecvPrefix[2],
              datagram[7] == expectedRecvPrefix[3] else { return nil }

        var seqBE: UInt64 = 0
        _ = withUnsafeMutableBytes(of: &seqBE) { datagram.copyBytes(to: $0, from: 8..<16) }
        let seq = UInt64(bigEndian: seqBE)
        guard seq != 0, isReplayAcceptable(seq) else { return nil }

        let aad = datagram.subdata(in: 0..<4)
        let nonceData = datagram.subdata(in: 4..<16)
        let ct = datagram.subdata(in: 16..<(datagram.count - 16))
        let tag = datagram.subdata(in: (datagram.count - 16)..<datagram.count)
        guard let nonce = try? AES.GCM.Nonce(data: nonceData),
              let box = try? AES.GCM.SealedBox(nonce: nonce, ciphertext: ct, tag: tag),
              let plain = try? AES.GCM.open(box, using: key, authenticating: aad) else { return nil }

        guard commitReplayWindow(seq) else { return nil }
        return plain
    }

    private func isReplayAcceptable(_ seq: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if !hasRecv || seq > maxRecvSeq { return true }
        let diff = maxRecvSeq - seq
        if diff >= 2048 { return false }
        let w = Int(diff >> 6)
        let b = Int(diff & 63)
        return (windowWords[w] & (1 &<< b)) == 0
    }

    private func commitReplayWindow(_ seq: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if !hasRecv {
            hasRecv = true
            maxRecvSeq = seq
            windowWords = [UInt64](repeating: 0, count: 32)
            windowWords[0] = 1
            return true
        }
        if seq > maxRecvSeq {
            let shift = seq - maxRecvSeq
            if shift >= 2048 {
                windowWords = [UInt64](repeating: 0, count: 32)
            } else {
                let wordShift = Int(shift >> 6)
                let bitShift = Int(shift & 63)
                for i in stride(from: 31, through: 0, by: -1) {
                    let src = i - wordShift
                    if src < 0 {
                        windowWords[i] = 0
                    } else if bitShift == 0 {
                        windowWords[i] = windowWords[src]
                    } else {
                        let hi = windowWords[src] &<< bitShift
                        let lo = src > 0 ? (windowWords[src - 1] &>> (64 - bitShift)) : 0
                        windowWords[i] = hi | lo
                    }
                }
            }
            windowWords[0] |= 1
            maxRecvSeq = seq
            return true
        }
        let diff = maxRecvSeq - seq
        if diff >= 2048 { return false }
        let w = Int(diff >> 6)
        let b = Int(diff & 63)
        let mask: UInt64 = 1 &<< b
        if (windowWords[w] & mask) != 0 { return false }
        windowWords[w] |= mask
        return true
    }

    static func wrapRelay(sessionId: UInt32, relayToken: Data, encrypted: Data) -> Data {
        var macInput = Data([0x52, 0x46, 0x52, 0x31]) // "RFR1"
        var sidBE = sessionId.bigEndian
        withUnsafeBytes(of: &sidBE) { macInput.append(contentsOf: $0) }
        let mac = HMAC<SHA256>.authenticationCode(for: macInput, using: SymmetricKey(data: relayToken))
        var out = Data(capacity: 24 + encrypted.count)
        out.append(macInput)
        out.append(contentsOf: Data(mac).prefix(16))
        out.append(encrypted)
        return out
    }

    static func unwrapRelay(_ packet: Data, expectedSessionId: UInt32) -> Data? {
        guard packet.count >= 24 + 32 else { return nil }
        guard packet[0] == 0x52, packet[1] == 0x46, packet[2] == 0x52, packet[3] == 0x31 else { return nil }
        var sidBE: UInt32 = 0
        _ = withUnsafeMutableBytes(of: &sidBE) { packet.copyBytes(to: $0, from: 4..<8) }
        guard UInt32(bigEndian: sidBE) == expectedSessionId else { return nil }
        return packet.subdata(in: 24..<packet.count)
    }
}

// MARK: - Video Frame Fragmenter with Interleaved XOR FEC (Matches C# WinStreamWireCodec 0x50)

enum MacWinStreamWireCodec {
    static let maxChunkPayload = 1260
    static let headerSize = 15

    static func fragmentVideoFrame(
        frameId: UInt32,
        encodedFrame: Data,
        isKeyFrame: Bool,
        isHevc: Bool,
        timestampMs: UInt32,
        addXorParity: Bool = true,
        fecGroupSize: Int = 8
    ) -> [Data] {
        guard !encodedFrame.isEmpty else { return [] }
        let dataCount = (encodedFrame.count + maxChunkPayload - 1) / maxChunkPayload
        guard dataCount <= 4096 else { return [] }

        let clampedGroup = fecGroupSize <= 0 ? 0 : max(2, min(16, fecGroupSize))
        let parityCount = (addXorParity && clampedGroup > 0 && dataCount >= 2) ? min(255, (dataCount + clampedGroup - 1) / clampedGroup) : 0
        let flags: UInt8 = (isKeyFrame ? 0x01 : 0) | (isHevc ? 0x02 : 0)

        var packets: [Data] = []
        packets.reserveCapacity(dataCount + parityCount)
        var xorBufs = parityCount > 0 ? Array(repeating: [UInt8](repeating: 0, count: maxChunkPayload), count: parityCount) : []
        var lastLen: UInt16 = 0

        encodedFrame.withUnsafeBytes { raw in
            guard let base = raw.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return }
            for i in 0..<dataCount {
                let offset = i * maxChunkPayload
                let len = min(maxChunkPayload, encodedFrame.count - offset)
                if i == dataCount - 1 { lastLen = UInt16(len) }

                var pkt = Data(capacity: headerSize + len)
                appendHeader(&pkt, frameId: frameId, chunkIdx: UInt16(i), dataCount: UInt16(dataCount), parityCount: UInt8(parityCount), flags: flags, timestampMs: timestampMs)
                pkt.append(base.advanced(by: offset), count: len)
                packets.append(pkt)

                if parityCount > 0 {
                    let g = i % parityCount
                    for b in 0..<len {
                        xorBufs[g][b] ^= base[offset + b]
                    }
                }
            }
        }

        if parityCount > 0 {
            let lastGroup = (dataCount - 1) % parityCount
            for g in 0..<parityCount {
                var pkt = Data(capacity: headerSize + 2 + maxChunkPayload)
                appendHeader(&pkt, frameId: frameId, chunkIdx: UInt16(dataCount + g), dataCount: UInt16(dataCount), parityCount: UInt8(parityCount), flags: flags, timestampMs: timestampMs)
                var lenBE = (g == lastGroup ? lastLen : UInt16(maxChunkPayload)).bigEndian
                withUnsafeBytes(of: &lenBE) { pkt.append(contentsOf: $0) }
                pkt.append(contentsOf: xorBufs[g])
                packets.append(pkt)
            }
        }
        return packets
    }

    private static func appendHeader(
        _ dst: inout Data,
        frameId: UInt32,
        chunkIdx: UInt16,
        dataCount: UInt16,
        parityCount: UInt8,
        flags: UInt8,
        timestampMs: UInt32
    ) {
        dst.append(MacP2pPacketType.mediaVideoChunk.rawValue)
        var fidBE = frameId.bigEndian
        withUnsafeBytes(of: &fidBE) { dst.append(contentsOf: $0) }
        var idxBE = chunkIdx.bigEndian
        withUnsafeBytes(of: &idxBE) { dst.append(contentsOf: $0) }
        var cntBE = dataCount.bigEndian
        withUnsafeBytes(of: &cntBE) { dst.append(contentsOf: $0) }
        dst.append(parityCount)
        dst.append(flags)
        var tsBE = timestampMs.bigEndian
        withUnsafeBytes(of: &tsBE) { dst.append(contentsOf: $0) }
    }
}

// MARK: - POSIX Dual-Stack UDP Address & STUN / Candidate Gatherer

struct MacUdpEndpoint: Hashable {
    let ip: String
    let port: UInt16

    func toSockAddr6() -> sockaddr_in6? {
        var sa = sockaddr_in6()
        sa.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
        sa.sin6_family = sa_family_t(AF_INET6)
        sa.sin6_port = port.bigEndian
        if ip.contains(":") {
            if inet_pton(AF_INET6, ip, &sa.sin6_addr) == 1 { return sa }
            return nil
        } else {
            let mapped = "::ffff:\(ip)"
            if inet_pton(AF_INET6, mapped, &sa.sin6_addr) == 1 { return sa }
            return nil
        }
    }

    static func fromSockAddr(_ storage: sockaddr_storage) -> MacUdpEndpoint? {
        var st = storage
        if st.ss_family == sa_family_t(AF_INET6) {
            return withUnsafePointer(to: &st) { ptr in
                ptr.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { p6 in
                    var addr = p6.pointee.sin6_addr
                    var buf = [CChar](repeating: 0, count: Int(INET6_ADDRSTRLEN))
                    guard inet_ntop(AF_INET6, &addr, &buf, socklen_t(buf.count)) != nil else { return nil }
                    var ipStr = String(cString: buf)
                    if ipStr.lowercased().hasPrefix("::ffff:") {
                        ipStr = String(ipStr.dropFirst(7))
                    }
                    return MacUdpEndpoint(ip: ipStr, port: UInt16(bigEndian: p6.pointee.sin6_port))
                }
            }
        } else if st.ss_family == sa_family_t(AF_INET) {
            return withUnsafePointer(to: &st) { ptr in
                ptr.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { p4 in
                    var addr = p4.pointee.sin_addr
                    var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                    guard inet_ntop(AF_INET, &addr, &buf, socklen_t(buf.count)) != nil else { return nil }
                    return MacUdpEndpoint(ip: String(cString: buf), port: UInt16(bigEndian: p4.pointee.sin_port))
                }
            }
        }
        return nil
    }
}

enum MacUdpSocketHelper {
    static func createDualStackSocket() -> Int32 {
        let fd = socket(AF_INET6, SOCK_DGRAM, 0)
        guard fd >= 0 else { return -1 }
        var v6Only: Int32 = 0
        setsockopt(fd, IPPROTO_IPV6, IPV6_V6ONLY, &v6Only, socklen_t(MemoryLayout<Int32>.size))
        var sndBuf: Int32 = 2 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &sndBuf, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 2 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))

        var bindAddr = sockaddr_in6()
        bindAddr.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
        bindAddr.sin6_family = sa_family_t(AF_INET6)
        bindAddr.sin6_port = 0
        bindAddr.sin6_addr = in6addr_any
        let ok = withUnsafePointer(to: &bindAddr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in6>.size))
            }
        }
        if ok != 0 {
            close(fd)
            return -1
        }
        return fd
    }

    static func localPort(of fd: Int32) -> UInt16 {
        var sa = sockaddr_in6()
        var len = socklen_t(MemoryLayout<sockaddr_in6>.size)
        let ok = withUnsafeMutablePointer(to: &sa) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                getsockname(fd, $0, &len)
            }
        }
        return ok == 0 ? UInt16(bigEndian: sa.sin6_port) : 0
    }

    @discardableResult
    static func send(_ fd: Int32, data: Data, to endpoint: MacUdpEndpoint) -> Bool {
        guard var sa = endpoint.toSockAddr6() else { return false }
        let sent = data.withUnsafeBytes { raw in
            withUnsafePointer(to: &sa) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { saPtr in
                    sendto(fd, raw.baseAddress, data.count, 0, saPtr, socklen_t(MemoryLayout<sockaddr_in6>.size))
                }
            }
        }
        return sent == data.count
    }

    static func resolveHost(_ host: String) -> String? {
        var hints = addrinfo()
        hints.ai_socktype = SOCK_DGRAM
        hints.ai_family = AF_INET
        var res: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(host, nil, &hints, &res) == 0, let first = res else { return nil }
        defer { freeaddrinfo(res) }
        var cur: UnsafeMutablePointer<addrinfo>? = first
        while let node = cur {
            if node.pointee.ai_family == AF_INET, let sa = node.pointee.ai_addr {
                let p4 = UnsafeRawPointer(sa).assumingMemoryBound(to: sockaddr_in.self)
                var addr = p4.pointee.sin_addr
                var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                if inet_ntop(AF_INET, &addr, &buf, socklen_t(buf.count)) != nil {
                    return String(cString: buf)
                }
            }
            cur = node.pointee.ai_next
        }
        return nil
    }
}

struct MacStunGatherResult {
    let natType: String
    let mappedIp: String?
    let mappedPort: Int
    let alternatePort: Int?
    let portStride: Int?
    let hasGlobalIpv6: Bool
    let candidates: [MacP2pCandidate]
}

enum MacStunClient {
    private static let defaultServers: [(String, UInt16)] = [
        ("stun.cloudflare.com", 3478),
        ("stun.miwifi.com", 3478),
        ("stun.qq.com", 3478),
        ("stun.l.google.com", 19302),
    ]

    static func gather(fd: Int32, customServers: String? = nil) -> MacStunGatherResult {
        let localPort = Int(MacUdpSocketHelper.localPort(of: fd))
        var candidates: [MacP2pCandidate] = []
        var seen = Set<String>()
        var hasGlobalV6 = false

        // 1. Enumerate local LAN IPv4 & global IPv6 addresses
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        if getifaddrs(&ifaddr) == 0, let head = ifaddr {
            defer { freeifaddrs(head) }
            var ptr: UnsafeMutablePointer<ifaddrs>? = head
            while let ifa = ptr {
                let flags = Int32(ifa.pointee.ifa_flags)
                if (flags & IFF_UP) != 0 && (flags & IFF_LOOPBACK) == 0, let sa = ifa.pointee.ifa_addr {
                    if sa.pointee.sa_family == UInt8(AF_INET) {
                        var addr = UnsafeRawPointer(sa).assumingMemoryBound(to: sockaddr_in.self).pointee.sin_addr
                        var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                        if inet_ntop(AF_INET, &addr, &buf, socklen_t(buf.count)) != nil {
                            let ip = String(cString: buf)
                            if !ip.hasPrefix("169.254.") && seen.insert("\(ip):\(localPort)").inserted {
                                candidates.append(MacP2pCandidate(type: "Lan", ip: ip, port: localPort, priority: 1000))
                            }
                        }
                    } else if sa.pointee.sa_family == UInt8(AF_INET6) {
                        var addr = UnsafeRawPointer(sa).assumingMemoryBound(to: sockaddr_in6.self).pointee.sin6_addr
                        var buf = [CChar](repeating: 0, count: Int(INET6_ADDRSTRLEN))
                        if inet_ntop(AF_INET6, &addr, &buf, socklen_t(buf.count)) != nil {
                            let ip = String(cString: buf)
                            if !ip.lowercased().hasPrefix("fe80") && !ip.lowercased().hasPrefix("fc") && !ip.lowercased().hasPrefix("fd") && ip != "::1" {
                                hasGlobalV6 = true
                                if seen.insert("\(ip):\(localPort)").inserted {
                                    candidates.append(MacP2pCandidate(type: "Ipv6", ip: ip, port: localPort, priority: 900))
                                }
                            }
                        }
                    }
                }
                ptr = ifa.pointee.ifa_next
            }
        }

        // 2. Dual-STUN RFC 5389 Binding Probes
        var servers = defaultServers
        if let custom = customServers, !custom.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            let parsed = custom.split { $0 == "," || $0 == ";" || $0 == " " || $0 == "\n" }.compactMap { raw -> (String, UInt16)? in
                let s = String(raw).trimmingCharacters(in: .whitespacesAndNewlines)
                guard !s.isEmpty else { return nil }
                if let idx = s.lastIndex(of: ":"), let p = UInt16(s[s.index(after: idx)...]) {
                    return (String(s[..<idx]), p)
                }
                return (s, 3478)
            }
            if !parsed.isEmpty { servers = parsed }
        }

        var mappedEndpoints: [(ip: String, port: Int)] = []
        for (host, port) in servers {
            guard mappedEndpoints.count < 2 else { break }
            guard let ip = MacUdpSocketHelper.resolveHost(host) else { continue }
            if let mapped = queryStun(fd: fd, server: MacUdpEndpoint(ip: ip, port: port), timeoutMs: 900) {
                mappedEndpoints.append(mapped)
            }
        }

        var natType = "Unknown"
        var mappedIp: String? = nil
        var mappedPort = 0
        var altPort: Int? = nil
        var strideVal: Int? = nil

        if let first = mappedEndpoints.first {
            mappedIp = first.ip
            mappedPort = first.port
            if seen.insert("\(first.ip):\(first.port)").inserted {
                candidates.append(MacP2pCandidate(type: "ServerReflexive", ip: first.ip, port: first.port, priority: 500))
            }
            if mappedEndpoints.count >= 2 {
                let second = mappedEndpoints[1]
                if second.port != first.port {
                    natType = "Symmetric"
                    altPort = second.port
                    strideVal = second.port - first.port
                    if seen.insert("\(second.ip):\(second.port)").inserted {
                        candidates.append(MacP2pCandidate(type: "ServerReflexive", ip: second.ip, port: second.port, priority: 490))
                    }
                } else {
                    natType = "PortRestrictedCone"
                }
            } else {
                natType = "PortRestrictedCone"
            }
        } else {
            natType = "UdpBlocked"
        }

        return MacStunGatherResult(
            natType: natType,
            mappedIp: mappedIp,
            mappedPort: mappedPort,
            alternatePort: altPort,
            portStride: strideVal,
            hasGlobalIpv6: hasGlobalV6,
            candidates: candidates
        )
    }

    private static func queryStun(fd: Int32, server: MacUdpEndpoint, timeoutMs: Int) -> (ip: String, port: Int)? {
        var txId = Data(count: 12)
        _ = txId.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, 12, $0.baseAddress!) }
        var req = Data([0x00, 0x01, 0x00, 0x00, 0x21, 0x12, 0xA4, 0x42])
        req.append(txId)

        var tv = timeval(tv_sec: 0, tv_usec: __darwin_suseconds_t(timeoutMs * 1000))
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        defer {
            var zeroTv = timeval(tv_sec: 0, tv_usec: 0)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &zeroTv, socklen_t(MemoryLayout<timeval>.size))
        }

        for _ in 0..<2 {
            MacUdpSocketHelper.send(fd, data: req, to: server)
            var buf = [UInt8](repeating: 0, count: 1024)
            var from = sockaddr_storage()
            var fromLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
            let n = withUnsafeMutablePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(fd, &buf, buf.count, 0, $0, &fromLen)
                }
            }
            if n >= 20, buf[0] == 0x01, buf[1] == 0x01, Data(buf[8..<20]) == txId {
                if let parsed = parseXorMapped(buf: buf, length: n) {
                    return parsed
                }
            }
        }
        return nil
    }

    private static func parseXorMapped(buf: [UInt8], length: Int) -> (ip: String, port: Int)? {
        let msgLen = min(length, 20 + (Int(buf[2]) << 8 | Int(buf[3])))
        var off = 20
        while off + 4 <= msgLen {
            let attrType = (UInt16(buf[off]) << 8) | UInt16(buf[off + 1])
            let attrLen = (Int(buf[off + 2]) << 8) | Int(buf[off + 3])
            let valStart = off + 4
            if valStart + attrLen > msgLen { break }
            if (attrType == 0x0020 || attrType == 0x0001) && attrLen >= 8 {
                let family = buf[valStart + 1]
                if family == 0x01 {
                    let rawPort = (UInt16(buf[valStart + 2]) << 8) | UInt16(buf[valStart + 3])
                    let port = attrType == 0x0020 ? (rawPort ^ 0x2112) : rawPort
                    let b0 = attrType == 0x0020 ? (buf[valStart + 4] ^ 0x21) : buf[valStart + 4]
                    let b1 = attrType == 0x0020 ? (buf[valStart + 5] ^ 0x12) : buf[valStart + 5]
                    let b2 = attrType == 0x0020 ? (buf[valStart + 6] ^ 0xA4) : buf[valStart + 6]
                    let b3 = attrType == 0x0020 ? (buf[valStart + 7] ^ 0x42) : buf[valStart + 7]
                    return ("\(b0).\(b1).\(b2).\(b3)", Int(port))
                }
            }
            off = valStart + ((attrLen + 3) & ~3)
        }
        return nil
    }
}

// MARK: - Bidirectional Hole Puncher (Direct + Birthday Paradox + BYO Relay)

final class MacP2pPunchedLink {
    let fd: Int32
    let cipher: MacP2pPacketCipher
    private let lock = NSLock()
    private var _remoteEndpoint: MacUdpEndpoint
    let relayToken: Data?
    let modeLabel: String
    let rttMs: Int
    private var closed = false

    var remoteEndpoint: MacUdpEndpoint {
        lock.lock(); defer { lock.unlock() }
        return _remoteEndpoint
    }

    init(fd: Int32, cipher: MacP2pPacketCipher, remoteEndpoint: MacUdpEndpoint, relayToken: Data?, modeLabel: String, rttMs: Int) {
        self.fd = fd
        self.cipher = cipher
        self._remoteEndpoint = remoteEndpoint
        self.relayToken = relayToken
        self.modeLabel = modeLabel
        self.rttMs = rttMs
    }

    func updateRemoteEndpointIfNeeded(_ ep: MacUdpEndpoint) {
        guard relayToken == nil, ep.port > 0 else { return }
        lock.lock()
        _remoteEndpoint = ep
        lock.unlock()
    }

    @discardableResult
    func sendEncrypted(_ plaintext: Data) -> Bool {
        lock.lock()
        if closed { lock.unlock(); return false }
        let ep = _remoteEndpoint
        lock.unlock()
        guard let enc = cipher.encrypt(plaintext) else { return false }
        let wire = relayToken != nil ? MacP2pPacketCipher.wrapRelay(sessionId: cipher.sessionId, relayToken: relayToken!, encrypted: enc) : enc
        return MacUdpSocketHelper.send(fd, data: wire, to: ep)
    }

    func decodeIncoming(_ raw: Data) -> Data? {
        if relayToken != nil, let inner = MacP2pPacketCipher.unwrapRelay(raw, expectedSessionId: cipher.sessionId) {
            return cipher.decrypt(inner)
        }
        return cipher.decrypt(raw)
    }

    func closeSocket() {
        lock.lock()
        if !closed {
            closed = true
            close(fd)
        }
        lock.unlock()
    }
}

enum MacP2pHolePuncher {
    static func punch(
        primaryFd: Int32,
        cipher: MacP2pPacketCipher,
        localNat: String,
        remoteNat: String,
        remoteCandidates: [MacP2pCandidate],
        relayOffer: MacP2pRelayOffer?,
        remoteBasePort: Int?,
        remotePortStride: Int?
    ) -> MacP2pPunchedLink? {
        let anySym = (localNat == "Symmetric" || remoteNat == "Symmetric")
        let overallBudgetSec = relayOffer != nil ? (anySym ? 9.5 : 5.5) : (anySym ? 8.0 : 3.5)
        let deadlineNs = DispatchTime.now().uptimeNanoseconds + UInt64(overallBudgetSec * 1_000_000_000)

        var targets: [(ep: MacUdpEndpoint, type: String)] = []
        var seen = Set<MacUdpEndpoint>()
        for c in remoteCandidates.prefix(32) {
            guard c.port > 0 && c.port <= 65535 else { continue }
            let ep = MacUdpEndpoint(ip: c.ip, port: UInt16(c.port))
            if seen.insert(ep).inserted { targets.append((ep, c.type)) }
        }

        let relayToken = relayOffer.map { Data($0.token.utf8) }
        var relayEp: MacUdpEndpoint? = nil
        if let ro = relayOffer, ro.port > 0 && ro.port <= 65535, let ip = MacUdpSocketHelper.resolveHost(ro.host) {
            relayEp = MacUdpEndpoint(ip: ip, port: UInt16(ro.port))
        }

        let lock = NSLock()
        var winner: (fd: Int32, ep: MacUdpEndpoint, viaRelay: Bool, mode: String, rttMs: Int)? = nil
        var probeTimes: [UInt32: UInt64] = [:]
        var nextProbe: UInt32 = UInt32.random(in: 1...0x7FFF_FFFF)
        var extraFds: [Int32] = []
        var done = false
        let sema = DispatchSemaphore(value: 0)

        func makeProbe(_ type: MacP2pPacketType, probeId: UInt32, ticks: Int64) -> Data {
            var d = Data(capacity: 13)
            d.append(type.rawValue)
            var pidBE = probeId.bigEndian
            withUnsafeBytes(of: &pidBE) { d.append(contentsOf: $0) }
            var tBE = ticks.bigEndian
            withUnsafeBytes(of: &tBE) { d.append(contentsOf: $0) }
            return d
        }

        func sendProbe(fd: Int32, ep: MacUdpEndpoint, viaRelay: Bool) {
            lock.lock()
            nextProbe &+= 1
            let pid = nextProbe
            let now = DispatchTime.now().uptimeNanoseconds
            probeTimes[pid] = now
            lock.unlock()
            let plain = makeProbe(.punchProbe, probeId: pid, ticks: Int64(bitPattern: now))
            guard let enc = cipher.encrypt(plain) else { return }
            let wire = (viaRelay && relayToken != nil) ? MacP2pPacketCipher.wrapRelay(sessionId: cipher.sessionId, relayToken: relayToken!, encrypted: enc) : enc
            MacUdpSocketHelper.send(fd, data: wire, to: ep)
        }

        func handleIncoming(fd: Int32, from: MacUdpEndpoint, raw: Data) {
            var viaRelay = false
            let plainOpt: Data?
            if let rt = relayToken, let inner = MacP2pPacketCipher.unwrapRelay(raw, expectedSessionId: cipher.sessionId) {
                plainOpt = cipher.decrypt(inner)
                viaRelay = true
            } else {
                plainOpt = cipher.decrypt(raw)
            }
            guard let plain = plainOpt, plain.count >= 13 else { return }
            let ptype = plain[0]
            var pidBE: UInt32 = 0
            _ = withUnsafeMutableBytes(of: &pidBE) { plain.copyBytes(to: $0, from: 1..<5) }
            let pid = UInt32(bigEndian: pidBE)
            var ticksBE: Int64 = 0
            _ = withUnsafeMutableBytes(of: &ticksBE) { plain.copyBytes(to: $0, from: 5..<13) }
            let sentTicks = Int64(bigEndian: ticksBE)

            if ptype == MacP2pPacketType.punchProbe.rawValue {
                let ack = makeProbe(.punchAck, probeId: pid, ticks: sentTicks)
                if let enc = cipher.encrypt(ack) {
                    let wire = (viaRelay && relayToken != nil) ? MacP2pPacketCipher.wrapRelay(sessionId: cipher.sessionId, relayToken: relayToken!, encrypted: enc) : enc
                    MacUdpSocketHelper.send(fd, data: wire, to: from)
                }
                sendProbe(fd: fd, ep: from, viaRelay: viaRelay)
            } else if ptype == MacP2pPacketType.punchAck.rawValue {
                let now = DispatchTime.now().uptimeNanoseconds
                lock.lock()
                let sentNs = probeTimes[pid] ?? UInt64(bitPattern: sentTicks)
                let rtt = now >= sentNs ? min(9999, Int((now - sentNs) / 1_000_000)) : 20
                if winner == nil || (winner!.viaRelay && !viaRelay) {
                    let mode = viaRelay ? "自有中继" : (from.ip.contains(":") ? "IPv6 UDP" : (isPrivateLanIp(from.ip) ? "内网 UDP" : "P2P UDP"))
                    let firstWin = (winner == nil)
                    winner = (fd, from, viaRelay, mode, rtt)
                    if !viaRelay && firstWin {
                        // 留出 220ms 双向确认窗口（与 C# P2pHolePuncher 对齐），继续回复 PunchAck 确保对端也锁定同一 4 元组。
                        DispatchQueue.global(qos: .userInteractive).asyncAfter(deadline: .now() + .milliseconds(anySym ? 220 : 120)) {
                            lock.lock()
                            done = true
                            lock.unlock()
                            sema.signal()
                        }
                    }
                }
                lock.unlock()
            }
        }

        func startRecvLoop(fd: Int32) {
            DispatchQueue.global(qos: .userInteractive).async {
                var tv = timeval(tv_sec: 0, tv_usec: 150_000)
                setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
                var buf = [UInt8](repeating: 0, count: 2048)
                while DispatchTime.now().uptimeNanoseconds < deadlineNs {
                    lock.lock()
                    let isDone = done
                    lock.unlock()
                    if isDone { break }
                    var from = sockaddr_storage()
                    var fromLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
                    let n = withUnsafeMutablePointer(to: &from) {
                        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                            recvfrom(fd, &buf, buf.count, 0, $0, &fromLen)
                        }
                    }
                    if n > 0, let ep = MacUdpEndpoint.fromSockAddr(from) {
                        handleIncoming(fd: fd, from: ep, raw: Data(buf[0..<n]))
                    }
                }
            }
        }

        startRecvLoop(fd: primaryFd)

        // Send loop (direct + two-wave paced birthday paradox + relay fallback, aligned 1:1 with C# P2pHolePuncher)
        DispatchQueue.global(qos: .userInteractive).async {
            var birthdayWave1Started = false
            var birthdayWave2Started = false
            var relayStarted = false
            let srflx = targets.first { $0.type.caseInsensitiveCompare("Upnp") == .orderedSame }?.ep
                ?? targets.first { $0.type.caseInsensitiveCompare("ServerReflexive") == .orderedSame }?.ep
                ?? targets.first { !isPrivateLanIp($0.ep.ip) && !$0.ep.ip.contains(":") }?.ep
            let isBothSym = (localNat == "Symmetric" && remoteNat == "Symmetric")
            let startNs = DispatchTime.now().uptimeNanoseconds
            var sprayedPorts = Set<Int>()

            func isStopped() -> Bool {
                lock.lock(); let d = done || winner != nil; lock.unlock()
                return d || DispatchTime.now().uptimeNanoseconds >= deadlineNs
            }

            func sprayPaced(ip: String, ports: [Int]) {
                var sent = 0
                for p in ports {
                    if isStopped() { break }
                    guard p >= 1024 && p <= 65535 else { continue }
                    if sprayedPorts.insert(p).inserted {
                        sendProbe(fd: primaryFd, ep: MacUdpEndpoint(ip: ip, port: UInt16(p)), viaRelay: false)
                        sent += 1
                        if (sent & 31) == 0 { usleep(2000) }
                    }
                }
            }

            while DispatchTime.now().uptimeNanoseconds < deadlineNs {
                if isStopped() { break }

                for t in targets {
                    sendProbe(fd: primaryFd, ep: t.ep, viaRelay: false)
                }

                let elapsedMs = Int((DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000)
                if anySym && !birthdayWave1Started && elapsedMs >= 240, let srflxEp = srflx {
                    birthdayWave1Started = true
                    let base = (remoteBasePort != nil && remoteBasePort! >= 1024 && remoteBasePort! <= 65535) ? remoteBasePort! : Int(srflxEp.port)
                    let strideStep = (remotePortStride != nil && remotePortStride! != 0 && abs(remotePortStride!) <= 64) ? remotePortStride! : 1

                    if localNat == "Symmetric" {
                        // 单边 Symmetric（260 端口）或双边 Symmetric↔Symmetric（160 端口 × 步长/邻域交叉打孔）
                        let sockCount = isBothSym ? 160 : 260
                        var predicted: [Int] = []
                        if isBothSym {
                            predicted.reserveCapacity(256)
                            for i in 1...64 { predicted.append(((base + i * strideStep - 1024) % 64511 + 64511) % 64511 + 1024) }
                            for d in 1...64 {
                                predicted.append(((base + d - 1024) % 64511 + 64511) % 64511 + 1024)
                                predicted.append(((base - d - 1024) % 64511 + 64511) % 64511 + 1024)
                            }
                            while predicted.count < 256 { predicted.append(Int.random(in: 1025...65534)) }
                        }
                        var created: [Int32] = []
                        for idx in 0..<sockCount {
                            if isStopped() { break }
                            let s = MacUdpSocketHelper.createDualStackSocket()
                            if s >= 0 {
                                created.append(s)
                                lock.lock(); extraFds.append(s); lock.unlock()
                                startRecvLoop(fd: s)
                                let dstEp = isBothSym
                                    ? MacUdpEndpoint(ip: srflxEp.ip, port: UInt16(predicted[idx % predicted.count]))
                                    : srflxEp
                                sendProbe(fd: s, ep: dstEp, viaRelay: false)
                                if isBothSym {
                                    let dstEp2 = MacUdpEndpoint(ip: srflxEp.ip, port: UInt16(predicted[(idx * 3 + 31) % predicted.count]))
                                    sendProbe(fd: s, ep: dstEp2, viaRelay: false)
                                }
                                if (created.count & 31) == 0 { usleep(2000) }
                            }
                        }
                        DispatchQueue.global(qos: .userInteractive).asyncAfter(deadline: .now() + .milliseconds(1500)) {
                            for (idx, s) in created.enumerated() {
                                if isStopped() { break }
                                let dstEp = isBothSym
                                    ? MacUdpEndpoint(ip: srflxEp.ip, port: UInt16(predicted[(idx + 97) % predicted.count]))
                                    : srflxEp
                                sendProbe(fd: s, ep: dstEp, viaRelay: false)
                                if (idx & 31) == 31 { usleep(2000) }
                            }
                        }
                    }

                    if remoteNat == "Symmetric" {
                        // Cone 端（768 端口）或双 Symmetric 主口辅助（320 端口）步长 + 邻域 + 随机喷射
                        let wave1Count = isBothSym ? 320 : 768
                        var wave1: [Int] = []
                        wave1.reserveCapacity(wave1Count)
                        for i in 1...min(128, wave1Count / 4) {
                            wave1.append(((base + i * strideStep - 1024) % 64511 + 64511) % 64511 + 1024)
                        }
                        for d in 1...min(128, wave1Count / 4) {
                            wave1.append(((base + d - 1024) % 64511 + 64511) % 64511 + 1024)
                            wave1.append(((base - d - 1024) % 64511 + 64511) % 64511 + 1024)
                        }
                        while wave1.count < wave1Count {
                            wave1.append(Int.random(in: 1025...65534))
                        }
                        DispatchQueue.global(qos: .userInteractive).async {
                            sprayPaced(ip: srflxEp.ip, ports: wave1)
                        }
                    }
                }

                // Wave 2（2.0s 触发，640 / 256 个新鲜随机端口）
                if birthdayWave1Started && !birthdayWave2Started && elapsedMs >= 2000,
                   remoteNat == "Symmetric", let srflxEp = srflx {
                    birthdayWave2Started = true
                    let wave2Count = isBothSym ? 256 : 640
                    var wave2: [Int] = []
                    wave2.reserveCapacity(wave2Count)
                    for _ in 0..<wave2Count { wave2.append(Int.random(in: 1025...65534)) }
                    DispatchQueue.global(qos: .userInteractive).async {
                        sprayPaced(ip: srflxEp.ip, ports: wave2)
                    }
                }

                if let rEp = relayEp, (relayStarted || elapsedMs >= (anySym ? 5000 : 2200)) {
                    relayStarted = true
                    sendProbe(fd: primaryFd, ep: rEp, viaRelay: true)
                }

                usleep(90_000)
            }
            sema.signal()
        }

        _ = sema.wait(timeout: .now() + overallBudgetSec)
        lock.lock()
        done = true
        let result = winner
        let extrasToClose = extraFds
        lock.unlock()

        let winFd = result?.fd ?? -1
        for s in extrasToClose where s != winFd {
            close(s)
        }
        if winFd != primaryFd && winFd >= 0 {
            close(primaryFd)
        }

        guard let w = result else {
            close(primaryFd)
            return nil
        }
        // Clear receive timeout on winning socket
        var zeroTv = timeval(tv_sec: 0, tv_usec: 0)
        setsockopt(w.fd, SOL_SOCKET, SO_RCVTIMEO, &zeroTv, socklen_t(MemoryLayout<timeval>.size))
        return MacP2pPunchedLink(
            fd: w.fd,
            cipher: cipher,
            remoteEndpoint: w.ep,
            relayToken: w.viaRelay ? relayToken : nil,
            modeLabel: w.mode,
            rttMs: w.rttMs
        )
    }

    private static func isPrivateLanIp(_ ip: String) -> Bool {
        ip.hasPrefix("10.") || ip.hasPrefix("192.168.") || ip.hasPrefix("172.16.") || ip.hasPrefix("172.17.") ||
        ip.hasPrefix("172.18.") || ip.hasPrefix("172.19.") || ip.hasPrefix("172.2") || ip.hasPrefix("172.30.") || ip.hasPrefix("172.31.")
    }
}

// MARK: - Reliable Stream Mux over Encrypted P2P UDP (Matches C# P2pReliableMux.cs)

final class MacP2pMuxStream {
    let streamId: UInt32
    private weak var mux: MacP2pReliableMux?
    private let lock = NSLock()
    private var nextSendSeq: UInt32 = 1
    private var nextExpectedRecvSeq: UInt32 = 1
    private var reorder: [UInt32: Data] = [:]
    private var unacked: [UInt32: (data: Data, sentNs: UInt64, retries: Int)] = [:]
    private var remoteClosed = false
    private var remoteFinalSeq: UInt32 = 0
    private var localClosed = false

    var onData: ((Data) -> Void)?
    var onClosed: (() -> Void)?

    init(mux: MacP2pReliableMux, streamId: UInt32) {
        self.mux = mux
        self.streamId = streamId
    }

    func send(_ data: Data) {
        guard !data.isEmpty else { return }
        let chunkMax = 1180
        var offset = 0
        var burst = 0
        while offset < data.count {
            let end = min(offset + chunkMax, data.count)
            let slice = data.subdata(in: offset..<end)
            offset = end

            // 轻量发送窗口流控（上限 48 在途包）：防止大块静态 PNG 补丁瞬间打爆路由器 NAT UDP 缓冲连累视频丢包。
            var waited = 0
            while waited < 120 {
                lock.lock()
                let isClosed = localClosed
                let inFlight = unacked.count
                lock.unlock()
                if isClosed { return }
                if inFlight < 48 { break }
                usleep(1000)
                waited += 1
            }

            lock.lock()
            if localClosed { lock.unlock(); return }
            let seq = nextSendSeq
            nextSendSeq &+= 1
            unacked[seq] = (slice, DispatchTime.now().uptimeNanoseconds, 0)
            lock.unlock()

            mux?.sendDataFrame(streamId: streamId, seq: seq, payload: slice)
            burst += 1
            if (burst & 15) == 0 && offset < data.count {
                usleep(200)
            }
        }
    }

    func closeGracefully() {
        lock.lock()
        if localClosed { lock.unlock(); return }
        localClosed = true
        let finalSeq = nextSendSeq &- 1
        lock.unlock()
        mux?.sendCloseFrame(streamId: streamId, finalSeq: finalSeq)
        mux?.removeStream(streamId)
    }

    func handleIncomingData(seq: UInt32, payload: Data) {
        var delivered: [Data] = []
        var ackSeq: UInt32 = 1
        var sack: UInt64 = 0
        var finished = false

        lock.lock()
        if seq == nextExpectedRecvSeq {
            delivered.append(payload)
            nextExpectedRecvSeq &+= 1
            while let buffered = reorder.removeValue(forKey: nextExpectedRecvSeq) {
                delivered.append(buffered)
                nextExpectedRecvSeq &+= 1
            }
        } else if Int32(bitPattern: seq &- nextExpectedRecvSeq) > 0 && reorder.count < 256 {
            reorder[seq] = payload
        }
        ackSeq = nextExpectedRecvSeq
        for k in reorder.keys {
            let diff = Int32(bitPattern: k &- nextExpectedRecvSeq)
            if diff >= 1 && diff <= 64 {
                sack |= (1 &<< UInt64(diff - 1))
            }
        }
        if remoteClosed && nextExpectedRecvSeq > remoteFinalSeq {
            finished = true
        }
        let dataCb = onData
        let closeCb = onClosed
        lock.unlock()

        mux?.sendAckFrame(streamId: streamId, nextExpectedSeq: ackSeq, sackMask: sack)
        for d in delivered { dataCb?(d) }
        if finished { closeCb?() }
    }

    func handleIncomingAck(nextExpected: UInt32, sackMask: UInt64) {
        lock.lock()
        for seq in Array(unacked.keys) {
            if Int32(bitPattern: seq &- nextExpected) < 0 {
                unacked.removeValue(forKey: seq)
            } else {
                let diff = Int32(bitPattern: seq &- nextExpected)
                if diff >= 1 && diff <= 64 && (sackMask & (1 &<< UInt64(diff - 1))) != 0 {
                    unacked.removeValue(forKey: seq)
                }
            }
        }
        lock.unlock()
    }

    func handleIncomingClose(finalSeq: UInt32) {
        var shouldClose = false
        lock.lock()
        remoteClosed = true
        remoteFinalSeq = finalSeq
        if nextExpectedRecvSeq > finalSeq { shouldClose = true }
        let cb = onClosed
        lock.unlock()
        if shouldClose { cb?() }
    }

    func retransmitExpired(nowNs: UInt64) -> Bool {
        var toResend: [(UInt32, Data)] = []
        var dead = false
        lock.lock()
        for (seq, entry) in unacked {
            // 对标 C# P2pReliableMux：初始 RTO 45ms，单包丢失 1 个 RTT 内快速重传，避免 90~140ms 控制卡顿。
            let rtoNs = UInt64(min(800, 45 * (1 << min(entry.retries, 4)))) * 1_000_000
            if nowNs >= entry.sentNs && (nowNs - entry.sentNs) >= rtoNs {
                if entry.retries >= 18 {
                    dead = true
                    break
                }
                unacked[seq] = (entry.data, nowNs, entry.retries + 1)
                toResend.append((seq, entry.data))
            }
        }
        lock.unlock()
        if dead { return false }
        for (seq, data) in toResend {
            mux?.sendDataFrame(streamId: streamId, seq: seq, payload: data)
        }
        return true
    }

    func abort() {
        lock.lock()
        localClosed = true
        let cb = onClosed
        onData = nil
        onClosed = nil
        unacked.removeAll()
        reorder.removeAll()
        lock.unlock()
        cb?()
    }
}

final class MacP2pReliableMux {
    let link: MacP2pPunchedLink
    private let lock = NSLock()
    private var streams: [UInt32: MacP2pMuxStream] = [:]
    private var closed = false
    private var lastPeerRecvNs = DispatchTime.now().uptimeNanoseconds
    private var lastSendNs = DispatchTime.now().uptimeNanoseconds
    private var readSource: DispatchSourceRead?
    private var timer: DispatchSourceTimer?
    private let ioQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.mux", qos: .userInteractive)

    var onIncomingStream: ((UInt32, String, MacP2pMuxStream) -> Void)?
    var onRawDatagram: ((UInt8, Data) -> Void)?
    var onClosed: (() -> Void)?

    init(link: MacP2pPunchedLink) {
        self.link = link
        let flags = fcntl(link.fd, F_GETFL, 0)
        _ = fcntl(link.fd, F_SETFL, flags | O_NONBLOCK)

        let src = DispatchSource.makeReadSource(fileDescriptor: link.fd, queue: ioQueue)
        src.setEventHandler { [weak self] in self?.drainSocket() }
        src.resume()
        self.readSource = src

        let t = DispatchSource.makeTimerSource(queue: ioQueue)
        // 对标 C# P2pReliableMux 15ms 重传节拍（原 50ms 导致任何控制丢包额外空等 50ms）。
        t.schedule(deadline: .now() + 0.015, repeating: 0.015)
        t.setEventHandler { [weak self] in self?.tick() }
        t.resume()
        self.timer = t
    }

    func sendRawDatagram(_ plaintext: Data) {
        lastSendNs = DispatchTime.now().uptimeNanoseconds
        _ = link.sendEncrypted(plaintext)
    }

    func sendDataFrame(streamId: UInt32, seq: UInt32, payload: Data) {
        var pkt = Data(capacity: 9 + payload.count)
        pkt.append(MacP2pPacketType.streamData.rawValue)
        var sidBE = streamId.bigEndian; withUnsafeBytes(of: &sidBE) { pkt.append(contentsOf: $0) }
        var seqBE = seq.bigEndian; withUnsafeBytes(of: &seqBE) { pkt.append(contentsOf: $0) }
        pkt.append(payload)
        sendRawDatagram(pkt)
    }

    func sendAckFrame(streamId: UInt32, nextExpectedSeq: UInt32, sackMask: UInt64) {
        var pkt = Data(capacity: 17)
        pkt.append(MacP2pPacketType.streamAck.rawValue)
        var sidBE = streamId.bigEndian; withUnsafeBytes(of: &sidBE) { pkt.append(contentsOf: $0) }
        var expBE = nextExpectedSeq.bigEndian; withUnsafeBytes(of: &expBE) { pkt.append(contentsOf: $0) }
        var sackBE = sackMask.bigEndian; withUnsafeBytes(of: &sackBE) { pkt.append(contentsOf: $0) }
        sendRawDatagram(pkt)
    }

    func sendCloseFrame(streamId: UInt32, finalSeq: UInt32) {
        var pkt = Data(capacity: 9)
        pkt.append(MacP2pPacketType.streamClose.rawValue)
        var sidBE = streamId.bigEndian; withUnsafeBytes(of: &sidBE) { pkt.append(contentsOf: $0) }
        var fBE = finalSeq.bigEndian; withUnsafeBytes(of: &fBE) { pkt.append(contentsOf: $0) }
        sendRawDatagram(pkt)
    }

    func removeStream(_ id: UInt32) {
        lock.lock(); streams.removeValue(forKey: id); lock.unlock()
    }

    private func drainSocket() {
        var buf = [UInt8](repeating: 0, count: 4096)
        while !closed {
            var from = sockaddr_storage()
            var fromLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
            let n = withUnsafeMutablePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(link.fd, &buf, buf.count, 0, $0, &fromLen)
                }
            }
            if n <= 0 { break }
            guard let plain = link.decodeIncoming(Data(buf[0..<n])), !plain.isEmpty else { continue }
            lastPeerRecvNs = DispatchTime.now().uptimeNanoseconds
            let ptype = plain[0]
            if ptype != MacP2pPacketType.punchProbe.rawValue && ptype != MacP2pPacketType.punchAck.rawValue,
               let ep = MacUdpEndpoint.fromSockAddr(from) {
                link.updateRemoteEndpointIfNeeded(ep)
            }

            switch ptype {
            case MacP2pPacketType.keepAlive.rawValue:
                break
            case MacP2pPacketType.sessionClose.rawValue:
                closeMux(sendSessionClose: false)
                return
            case MacP2pPacketType.streamOpen.rawValue where plain.count >= 5:
                var sidBE: UInt32 = 0
                _ = withUnsafeMutableBytes(of: &sidBE) { plain.copyBytes(to: $0, from: 1..<5) }
                let sid = UInt32(bigEndian: sidBE)
                let svc = String(data: plain.subdata(in: 5..<plain.count), encoding: .utf8) ?? ""
                lock.lock()
                let existing = streams[sid]
                lock.unlock()
                if existing != nil {
                    sendAckFrame(streamId: sid, nextExpectedSeq: 1, sackMask: 0)
                    break
                }
                let st = MacP2pMuxStream(mux: self, streamId: sid)
                lock.lock(); streams[sid] = st; lock.unlock()
                sendAckFrame(streamId: sid, nextExpectedSeq: 1, sackMask: 0)
                onIncomingStream?(sid, svc, st)
            case MacP2pPacketType.streamData.rawValue where plain.count >= 9:
                var sidBE: UInt32 = 0; var seqBE: UInt32 = 0
                _ = withUnsafeMutableBytes(of: &sidBE) { plain.copyBytes(to: $0, from: 1..<5) }
                _ = withUnsafeMutableBytes(of: &seqBE) { plain.copyBytes(to: $0, from: 5..<9) }
                let sid = UInt32(bigEndian: sidBE)
                let seq = UInt32(bigEndian: seqBE)
                lock.lock(); let st = streams[sid]; lock.unlock()
                st?.handleIncomingData(seq: seq, payload: plain.subdata(in: 9..<plain.count))
            case MacP2pPacketType.streamAck.rawValue where plain.count >= 17:
                var sidBE: UInt32 = 0; var expBE: UInt32 = 0; var sackBE: UInt64 = 0
                _ = withUnsafeMutableBytes(of: &sidBE) { plain.copyBytes(to: $0, from: 1..<5) }
                _ = withUnsafeMutableBytes(of: &expBE) { plain.copyBytes(to: $0, from: 5..<9) }
                _ = withUnsafeMutableBytes(of: &sackBE) { plain.copyBytes(to: $0, from: 9..<17) }
                let sid = UInt32(bigEndian: sidBE)
                lock.lock(); let st = streams[sid]; lock.unlock()
                st?.handleIncomingAck(nextExpected: UInt32(bigEndian: expBE), sackMask: UInt64(bigEndian: sackBE))
            case MacP2pPacketType.streamClose.rawValue where plain.count >= 9:
                var sidBE: UInt32 = 0; var fBE: UInt32 = 0
                _ = withUnsafeMutableBytes(of: &sidBE) { plain.copyBytes(to: $0, from: 1..<5) }
                _ = withUnsafeMutableBytes(of: &fBE) { plain.copyBytes(to: $0, from: 5..<9) }
                let sid = UInt32(bigEndian: sidBE)
                lock.lock(); let st = streams[sid]; lock.unlock()
                st?.handleIncomingClose(finalSeq: UInt32(bigEndian: fBE))
            case MacP2pPacketType.mediaVideoChunk.rawValue,
                 MacP2pPacketType.mediaAudioChunk.rawValue,
                 MacP2pPacketType.inputFastControl.rawValue,
                 MacP2pPacketType.mediaControl.rawValue:
                onRawDatagram?(ptype, plain)
            default:
                break
            }
        }
    }

    private func tick() {
        let now = DispatchTime.now().uptimeNanoseconds
        if now > lastPeerRecvNs && (now - lastPeerRecvNs) > 60_000_000_000 {
            closeMux(sendSessionClose: true)
            return
        }
        if now > lastSendNs && (now - lastSendNs) > 15_000_000_000 {
            sendRawDatagram(Data([MacP2pPacketType.keepAlive.rawValue]))
        }
        lock.lock()
        let currentStreams = Array(streams.values)
        lock.unlock()
        for st in currentStreams {
            if !st.retransmitExpired(nowNs: now) {
                st.abort()
                removeStream(st.streamId)
            }
        }
    }

    func closeMux(sendSessionClose: Bool = true) {
        lock.lock()
        if closed { lock.unlock(); return }
        closed = true
        let all = Array(streams.values)
        streams.removeAll()
        let cb = onClosed
        onClosed = nil
        lock.unlock()

        if sendSessionClose {
            _ = link.sendEncrypted(Data([MacP2pPacketType.sessionClose.rawValue]))
        }
        timer?.cancel(); timer = nil
        readSource?.cancel(); readSource = nil
        for s in all { s.abort() }
        link.closeSocket()
        cb?()
    }
}

// MARK: - Strict 127.0.0.1 Loopback TCP Bridge for Standard VNC / SSH / Legacy TLS MacStream

final class MacP2pLoopbackBridge {
    static func bridge(stream: MacP2pMuxStream, localPort: UInt16) {
        DispatchQueue.global(qos: .userInitiated).async {
            let fd = socket(AF_INET, SOCK_STREAM, 0)
            guard fd >= 0 else { stream.closeGracefully(); return }
            var noDelay: Int32 = 1
            setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &noDelay, socklen_t(MemoryLayout<Int32>.size))

            var addr = sockaddr_in()
            addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            addr.sin_family = sa_family_t(AF_INET)
            addr.sin_port = localPort.bigEndian
            addr.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))
            let ok = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
            guard ok == 0 else {
                close(fd)
                stream.closeGracefully()
                return
            }

            let lock = NSLock()
            var isClosed = false
            func shutdownAll() {
                lock.lock()
                if isClosed { lock.unlock(); return }
                isClosed = true
                lock.unlock()
                close(fd)
                stream.closeGracefully()
            }

            stream.onData = { data in
                data.withUnsafeBytes { raw in
                    guard let base = raw.baseAddress else { return }
                    var sent = 0
                    while sent < data.count {
                        let w = Darwin.send(fd, base.advanced(by: sent), data.count - sent, 0)
                        if w <= 0 { shutdownAll(); return }
                        sent += w
                    }
                }
            }
            stream.onClosed = { shutdownAll() }

            var buf = [UInt8](repeating: 0, count: 16 * 1024)
            while true {
                let n = recv(fd, &buf, buf.count, 0)
                if n <= 0 { break }
                stream.send(Data(buf[0..<n]))
            }
            shutdownAll()
        }
    }
}

// MARK: - Remote Desktop Drag-and-Drop File Receiver (~/Desktop, max 200MB, atomic .rfpart)

final class MacHostFileReceiver {
    static let maxFileBytes: Int64 = 200 * 1024 * 1024
    private final class Pending {
        let finalPath: String
        let tempPath: String
        let handle: FileHandle
        var written: Int64 = 0
        init(finalPath: String, tempPath: String, handle: FileHandle) {
            self.finalPath = finalPath
            self.tempPath = tempPath
            self.handle = handle
        }
    }

    private let lock = NSLock()
    private var active: [String: Pending] = [:]

    static func sanitizeFileName(_ raw: String) -> String {
        let base = (raw as NSString).lastPathComponent.trimmingCharacters(in: .whitespacesAndNewlines)
        if base.isEmpty || base == "." || base == ".." { return "" }
        let forbidden = CharacterSet(charactersIn: "/\\:\0<>\"|?*")
        var cleaned = base.unicodeScalars.map { forbidden.contains($0) ? "_" : String($0) }.joined()
        if cleaned.count > 120 { cleaned = String(cleaned.prefix(120)) }
        return cleaned
    }

    func begin(id: String, fileName: String, expectedSize: Int64) -> (Bool, String) {
        if id.isEmpty || expectedSize < 0 || expectedSize > Self.maxFileBytes {
            return (false, "文件超过 200 MB 上限或参数无效")
        }
        let safe = Self.sanitizeFileName(fileName)
        if safe.isEmpty { return (false, "文件名不合法") }

        let desktop = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Desktop")
        try? FileManager.default.createDirectory(at: desktop, withIntermediateDirectories: true)
        var target = desktop.appendingPathComponent(safe)
        let stem = target.deletingPathExtension().lastPathComponent
        let ext = target.pathExtension
        var n = 1
        while FileManager.default.fileExists(atPath: target.path) && n < 1000 {
            let candidate = ext.isEmpty ? "\(stem) (\(n))" : "\(stem) (\(n)).\(ext)"
            target = desktop.appendingPathComponent(candidate)
            n += 1
        }
        let tempPath = target.path + ".rfpart"
        FileManager.default.createFile(atPath: tempPath, contents: nil)
        guard let fh = FileHandle(forWritingAtPath: tempPath) else {
            return (false, "无法在桌面创建临时文件")
        }
        lock.lock()
        active[id] = Pending(finalPath: target.path, tempPath: tempPath, handle: fh)
        lock.unlock()
        return (true, "")
    }

    func appendChunk(id: String, base64: String) -> Bool {
        guard let chunk = Data(base64Encoded: base64) else { return false }
        lock.lock()
        guard let p = active[id] else { lock.unlock(); return false }
        if p.written + Int64(chunk.count) > Self.maxFileBytes {
            lock.unlock()
            cancel(id: id)
            return false
        }
        p.handle.write(chunk)
        p.written += Int64(chunk.count)
        lock.unlock()
        return true
    }

    func finish(id: String) -> (Bool, String, String) {
        lock.lock()
        guard let p = active.removeValue(forKey: id) else {
            lock.unlock()
            return (false, "", "传输会话不存在")
        }
        lock.unlock()
        try? p.handle.close()
        do {
            if FileManager.default.fileExists(atPath: p.finalPath) {
                try FileManager.default.removeItem(atPath: p.finalPath)
            }
            try FileManager.default.moveItem(atPath: p.tempPath, toPath: p.finalPath)
            let name = (p.finalPath as NSString).lastPathComponent
            return (true, name, "已保存到 Mac 桌面：\(name)")
        } catch {
            try? FileManager.default.removeItem(atPath: p.tempPath)
            return (false, "", "保存文件失败：\(error.localizedDescription)")
        }
    }

    func cancel(id: String) {
        lock.lock()
        guard let p = active.removeValue(forKey: id) else { lock.unlock(); return }
        lock.unlock()
        try? p.handle.close()
        try? FileManager.default.removeItem(atPath: p.tempPath)
    }

    func disposeAll() {
        lock.lock()
        let all = Array(active.values)
        active.removeAll()
        lock.unlock()
        for p in all {
            try? p.handle.close()
            try? FileManager.default.removeItem(atPath: p.tempPath)
        }
    }
}

// MARK: - Low-Latency 48kHz Stereo IMA-ADPCM Audio Encoder (Wire-Compatible with C# WinStreamAudioCodec 0x51)

final class MacImaAdpcmEncoder {
    private static let frameSamplesPerChannel = 960 // 20ms @ 48kHz
    private static let headerBytes = 14
    private static let indexTable: [Int] = [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8]
    private static let stepTable: [Int] = [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ]

    private var ring = [Int16](repeating: 0, count: frameSamplesPerChannel * 2)
    private var filledPairs = 0
    private var leftIdx = 0
    private var rightIdx = 0
    private var seq: UInt16 = 1
    private var silentStreak = 100
    private let startNs = DispatchTime.now().uptimeNanoseconds

    func ingestSampleBuffer(_ sampleBuffer: CMSampleBuffer, onPacket: (Data) -> Void) {
        guard CMSampleBufferDataIsReady(sampleBuffer),
              let fmtDesc = CMSampleBufferGetFormatDescription(sampleBuffer),
              let asbdPtr = CMAudioFormatDescriptionGetStreamBasicDescription(fmtDesc) else { return }
        let asbd = asbdPtr.pointee
        let numFrames = CMSampleBufferGetNumSamples(sampleBuffer)
        guard numFrames > 0 else { return }

        let isFloat = (asbd.mFormatFlags & kAudioFormatFlagIsFloat) != 0
        let isNonInterleaved = (asbd.mFormatFlags & kAudioFormatFlagIsNonInterleaved) != 0
        let channels = max(1, Int(asbd.mChannelsPerFrame))

        var blockBuffer: CMBlockBuffer?
        let ablSize = MemoryLayout<AudioBufferList>.size + MemoryLayout<AudioBuffer>.size * max(0, channels - 1)
        let rawAbl = UnsafeMutableRawPointer.allocate(byteCount: ablSize, alignment: MemoryLayout<AudioBufferList>.alignment)
        defer { rawAbl.deallocate() }
        let ablPtr = rawAbl.bindMemory(to: AudioBufferList.self, capacity: 1)

        let status = CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(
            sampleBuffer,
            bufferListSizeNeededOut: nil,
            bufferListOut: ablPtr,
            bufferListSize: ablSize,
            blockBufferAllocator: nil,
            blockBufferMemoryAllocator: nil,
            flags: kCMSampleBufferFlag_AudioBufferList_Assure16ByteAlignment,
            blockBufferOut: &blockBuffer
        )
        guard status == noErr else { return }

        let buffers = UnsafeMutableAudioBufferListPointer(ablPtr)
        guard !buffers.isEmpty else { return }

        @inline(__always)
        func toInt16(_ f: Float) -> Int16 {
            let clamped = max(-1.0, min(1.0, f))
            return Int16(clamped * 32767.0)
        }

        if isFloat && asbd.mBitsPerChannel == 32 {
            if isNonInterleaved {
                guard let lPtr = buffers[0].mData?.assumingMemoryBound(to: Float.self) else { return }
                let rPtr = buffers.count >= 2 ? (buffers[1].mData?.assumingMemoryBound(to: Float.self) ?? lPtr) : lPtr
                let count = min(numFrames, Int(buffers[0].mDataByteSize) / 4)
                for i in 0..<count {
                    pushPair(l: toInt16(lPtr[i]), r: toInt16(rPtr[i]), onPacket: onPacket)
                }
            } else {
                guard let ptr = buffers[0].mData?.assumingMemoryBound(to: Float.self) else { return }
                let count = min(numFrames, Int(buffers[0].mDataByteSize) / (4 * channels))
                for i in 0..<count {
                    let l = ptr[i * channels]
                    let r = channels >= 2 ? ptr[i * channels + 1] : l
                    pushPair(l: toInt16(l), r: toInt16(r), onPacket: onPacket)
                }
            }
        } else if !isFloat && asbd.mBitsPerChannel == 16 && !isNonInterleaved {
            guard let ptr = buffers[0].mData?.assumingMemoryBound(to: Int16.self) else { return }
            let count = min(numFrames, Int(buffers[0].mDataByteSize) / (2 * channels))
            for i in 0..<count {
                let l = ptr[i * channels]
                let r = channels >= 2 ? ptr[i * channels + 1] : l
                pushPair(l: l, r: r, onPacket: onPacket)
            }
        }
    }

    private func pushPair(l: Int16, r: Int16, onPacket: (Data) -> Void) {
        ring[filledPairs * 2] = l
        ring[filledPairs * 2 + 1] = r
        filledPairs += 1
        if filledPairs >= Self.frameSamplesPerChannel {
            emitFrame(onPacket: onPacket)
            filledPairs = 0
        }
    }

    private func emitFrame(onPacket: (Data) -> Void) {
        var silent = true
        for s in ring {
            if s > 48 || s < -48 { silent = false; break }
        }
        if silent {
            silentStreak += 1
            if silentStreak > 15 { return } // 300ms 静音后自动 DTX 零发送
        } else {
            silentStreak = 0
        }

        let totalBytes = Self.headerBytes + (Self.frameSamplesPerChannel - 1)
        var pkt = Data(count: totalBytes)
        let tsMs = UInt32(truncatingIfNeeded: (DispatchTime.now().uptimeNanoseconds &- startNs) / 1_000_000)
        let curSeq = seq
        seq &+= 1

        var leftPred = Int(ring[0])
        var rightPred = Int(ring[1])
        leftIdx = max(0, min(88, leftIdx))
        rightIdx = max(0, min(88, rightIdx))

        pkt.withUnsafeMutableBytes { raw in
            guard let b = raw.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return }
            b[0] = MacP2pPacketType.mediaAudioChunk.rawValue
            b[1] = UInt8((curSeq >> 8) & 0xFF)
            b[2] = UInt8(curSeq & 0xFF)
            b[3] = UInt8((tsMs >> 24) & 0xFF)
            b[4] = UInt8((tsMs >> 16) & 0xFF)
            b[5] = UInt8((tsMs >> 8) & 0xFF)
            b[6] = UInt8(tsMs & 0xFF)
            b[7] = 0x03 // stereo + 48kHz
            let lp = UInt16(bitPattern: Int16(leftPred))
            b[8] = UInt8(lp & 0xFF)
            b[9] = UInt8((lp >> 8) & 0xFF)
            b[10] = UInt8(leftIdx)
            let rp = UInt16(bitPattern: Int16(rightPred))
            b[11] = UInt8(rp & 0xFF)
            b[12] = UInt8((rp >> 8) & 0xFF)
            b[13] = UInt8(rightIdx)

            for i in 1..<Self.frameSamplesPerChannel {
                let lNib = encodeSample(Int(ring[i * 2]), predictor: &leftPred, index: &leftIdx)
                let rNib = encodeSample(Int(ring[i * 2 + 1]), predictor: &rightPred, index: &rightIdx)
                b[Self.headerBytes + (i - 1)] = UInt8((lNib & 0x0F) | ((rNib & 0x0F) << 4))
            }
        }
        onPacket(pkt)
    }

    @inline(__always)
    private func encodeSample(_ sample: Int, predictor: inout Int, index: inout Int) -> Int {
        var step = Self.stepTable[index]
        var diff = sample - predictor
        var nibble = 0
        if diff < 0 { nibble = 8; diff = -diff }
        var delta = step >> 3
        if diff >= step { nibble |= 4; diff -= step; delta += step }
        step >>= 1
        if diff >= step { nibble |= 2; diff -= step; delta += step }
        step >>= 1
        if diff >= step { nibble |= 1; delta += step }
        predictor += (nibble & 8) != 0 ? -delta : delta
        if predictor > 32767 { predictor = 32767 } else if predictor < -32768 { predictor = -32768 }
        index += Self.indexTable[nibble]
        if index < 0 { index = 0 } else if index > 88 { index = 88 }
        return nibble
    }
}

func macPasteboardExtractPng(maxBytes: Int = 2 * 1024 * 1024) -> Data? {
    let pb = NSPasteboard.general
    if let png = pb.data(forType: .png), png.count > 32, png.count <= maxBytes {
        return png
    }
    if let img = NSImage(pasteboard: pb),
       let tiff = img.tiffRepresentation,
       let rep = NSBitmapImageRep(data: tiff),
       let png = rep.representation(using: .png, properties: [:]),
       png.count > 32, png.count <= maxBytes {
        return png
    }
    return nil
}

// MARK: - Native P2P MacStream Session (Raw Encrypted UDP Video + Interleaved XOR FEC + 256×256 Lossless Patch)

@available(macOS 13.0, *)
final class P2pMacStreamSession: NSObject, SCStreamOutput, SCStreamDelegate {
    private let mux: MacP2pReliableMux
    private let ctlStream: MacP2pMuxStream
    private let queue = DispatchQueue(label: "cn.remoteflow.mac-p2p.session", qos: .userInteractive)
    private let videoQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.video", qos: .userInteractive)
    private let inputQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.input", qos: .userInteractive)
    private let sendQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.tx", qos: .userInteractive)
    private let patchQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.patch", qos: .utility)
    private let audioQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.audio", qos: .userInteractive)
    private let fileReceiver = MacHostFileReceiver()
    private let audioEncoder = MacImaAdpcmEncoder()
    private var audioEnabled = true

    private var lineBuffer = Data()
    private var closed = false
    var isActive: Bool { !closed }
    private var stream: SCStream?
    private var encoder: H264Encoder?
    private let patchEncoder = MacLosslessPatchEncoder()
    private var latestPixelBuffer: CVPixelBuffer?
    private var lastFrameNs: UInt64 = 0
    private var recentDirtyStartNs: UInt64 = 0
    private var recentDirtyCount: Int = 0
    private var patchSentForStatic = false
    private var patchVisibleOnClient = false
    private var patchResetAll = true
    private var patchGen: UInt64 = 0
    private var patchTimer: DispatchSourceTimer?

    private var frameSeq: UInt32 = 1
    private var preferHevc = true
    private var displayBounds = CGRect(x: 0, y: 0, width: 1440, height: 900)
    private var displayScale: Double = 2.0
    private var captureWidth = 1440
    private var captureHeight = 900
    private var viewportMaxW = 0
    private var viewportMaxH = 0
    private var activeDisplayIndex = 0
    private var totalDisplays = 1
    private var currentQuality = "balanced"
    private var currentFps = 60
    private var baseBitrateKbps = 12000
    private var adaptiveBitrateKbps = 12000
    private var adaptiveFecGroupSize = 8
    private var goodNetStreak = 0

    private let statLock = NSLock()
    private var sentFramesInWindow = 0
    private var sentBytesInWindow = 0
    private var droppedFramesInWindow = 0
    private var encodeUsSumInWindow: Int64 = 0

    private let eventSource: CGEventSource? = {
        let src = CGEventSource(stateID: .hidSystemState)
        src?.localEventsSuppressionInterval = 0.0
        return src
    }()
    private let moveLock = NSLock()
    private var pendingMovePoint: CGPoint?
    private var moveScheduled = false
    private var lastCursorPoint: CGPoint?
    private var leftButtonDown = false
    private var rightButtonDown = false
    private var activeModKeys: Set<CGKeyCode> = []
    private var lastClipboardChangeCount = NSPasteboard.general.changeCount
    private var clipboardTimer: DispatchSourceTimer?
    private var statsTimer: DispatchSourceTimer?
    private var cursorTimer: DispatchSourceTimer?
    private var lastCursorSeed: Int32 = -1
    private var lastCursorPng: Data?
    private let cursorSeedFn: (@convention(c) () -> Int32)? = {
        guard let sym = dlsym(UnsafeMutableRawPointer(bitPattern: -2), "CGSCurrentCursorSeed") else { return nil }
        return unsafeBitCast(sym, to: (@convention(c) () -> Int32).self)
    }()
    private var sleepAssertionID: IOPMAssertionID = 0
    private var hasSleepAssertion = false
    private let onClosed: ((P2pMacStreamSession) -> Void)?

    var liveStatusSummary: String {
        let codecLabel = (encoder?.isHevc == true) ? "HEVC" : "H.264"
        let hwLabel = (encoder?.isHardware == true) ? "硬编" : "软编"
        return "\(codecLabel) \(hwLabel) · \(captureWidth)×\(captureHeight) · \(mux.link.modeLabel)"
    }

    init(mux: MacP2pReliableMux, ctlStream: MacP2pMuxStream, onClosed: ((P2pMacStreamSession) -> Void)? = nil) {
        self.mux = mux
        self.ctlStream = ctlStream
        self.onClosed = onClosed
        super.init()

        ctlStream.onData = { [weak self] data in
            self?.queue.async { self?.handleControlBytes(data) }
        }
        ctlStream.onClosed = { [weak self] in
            self?.stop()
        }
        mux.onRawDatagram = { [weak self] ptype, plain in
            guard let self = self, !self.closed else { return }
            if ptype == MacP2pPacketType.mediaControl.rawValue && plain.count > 1 {
                let jsonPayload = plain.subdata(in: 1..<plain.count)
                // 极速路径：原始加密 UDP 上的鼠标移动 / 滚轮 / IDR 绕过主控制队列与二次 JSON 解析，直接进入 inputQueue（0ms 排队）。
                self.handleFastRawControl(jsonPayload)
            }
        }
    }

    private func handleFastRawControl(_ data: Data) {
        guard let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: data) else { return }
        switch msg.t {
        case "mouse":
            if msg.a == "down" || msg.a == "up" {
                moveLock.lock(); pendingMovePoint = nil; moveLock.unlock()
                inputQueue.async { [weak self] in self?.handleMouse(msg) }
            } else if let nx = msg.x, let ny = msg.y {
                let pt = mapPoint(nx: nx, ny: ny)
                moveLock.lock()
                pendingMovePoint = pt
                let shouldDispatch = !moveScheduled
                if shouldDispatch { moveScheduled = true }
                moveLock.unlock()
                if shouldDispatch { inputQueue.async { [weak self] in self?.drainCoalescedMove() } }
            }
        case "wheel":
            inputQueue.async { [weak self] in self?.handleWheel(msg) }
        case "idr":
            encoder?.requestKeyframe()
        case "net_fb":
            applyNetworkFeedback(jsonData: data)
        default:
            queue.async { [weak self] in self?.handleControlJson(data) }
        }
    }

    func stop() {
        queue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            self.closed = true
            self.clipboardTimer?.cancel(); self.clipboardTimer = nil
            self.statsTimer?.cancel(); self.statsTimer = nil
            self.cursorTimer?.cancel(); self.cursorTimer = nil
            self.patchTimer?.cancel(); self.patchTimer = nil
            self.latestPixelBuffer = nil
            if let s = self.stream { s.stopCapture { _ in }; self.stream = nil }
            self.encoder?.invalidate(); self.encoder = nil
            self.fileReceiver.disposeAll()
            if self.hasSleepAssertion {
                IOPMAssertionRelease(self.sleepAssertionID)
                self.hasSleepAssertion = false
            }
            self.inputQueue.async { [weak self] in self?.releaseAllModifiers(forceAll: false) }
            self.mux.onRawDatagram = nil
            self.ctlStream.closeGracefully()
            self.onClosed?(self)
        }
    }

    private func sendCtlJson(_ dict: [String: Any]) {
        guard !closed, var data = try? JSONSerialization.data(withJSONObject: dict) else { return }
        data.append(0x0A) // newline-delimited JSON
        ctlStream.send(data)
    }

    private func handleControlBytes(_ data: Data) {
        lineBuffer.append(data)
        while let nl = lineBuffer.firstIndex(of: 0x0A) {
            let line = lineBuffer.subdata(in: 0..<nl)
            lineBuffer.removeSubrange(0...nl)
            if !line.isEmpty { handleControlJson(line) }
        }
        if lineBuffer.count > 512 * 1024 { lineBuffer.removeAll() }
    }

    private func handleControlJson(_ data: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let t = obj["t"] as? String else { return }

        switch t {
        case "hello":
            currentQuality = (obj["quality"] as? String) ?? "balanced"
            activeDisplayIndex = max(0, (obj["displayIndex"] as? Int) ?? 0)
            viewportMaxW = max(0, (obj["maxWidth"] as? Int) ?? 0)
            viewportMaxH = max(0, (obj["maxHeight"] as? Int) ?? 0)
            preferHevc = ((obj["codec"] as? String) ?? "hevc") == "hevc"
            applyQualityPreset(currentQuality)
            acquireNoSleepAssertion()
            startCaptureAndReplyHello()
        case "ping":
            if let ts = obj["ts"] { sendCtlJson(["t": "pong", "ts": ts]) }
        case "idr":
            encoder?.requestKeyframe()
        case "net_fb":
            applyNetworkFeedback(jsonData: data)
        case "mouse":
            if let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: data) {
                if msg.a == "down" || msg.a == "up" {
                    moveLock.lock(); pendingMovePoint = nil; moveLock.unlock()
                    inputQueue.async { [weak self] in self?.handleMouse(msg) }
                } else if let nx = msg.x, let ny = msg.y {
                    let pt = mapPoint(nx: nx, ny: ny)
                    moveLock.lock()
                    pendingMovePoint = pt
                    let shouldDispatch = !moveScheduled
                    if shouldDispatch { moveScheduled = true }
                    moveLock.unlock()
                    if shouldDispatch { inputQueue.async { [weak self] in self?.drainCoalescedMove() } }
                }
            }
        case "wheel":
            if let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: data) {
                inputQueue.async { [weak self] in self?.handleWheel(msg) }
            }
        case "key":
            if let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: data) {
                inputQueue.async { [weak self] in self?.handleKey(msg) }
            }
        case "mods_reset":
            inputQueue.async { [weak self] in self?.releaseAllModifiers(forceAll: true) }
        case "text":
            if let s = obj["s"] as? String, !s.isEmpty {
                inputQueue.async { [weak self] in self?.injectUnicodeText(s) }
            }
        case "clip":
            if let s = obj["s"] as? String {
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setString(s, forType: .string)
                lastClipboardChangeCount = pb.changeCount
            }
        case "clip_img":
            if let b64 = obj["d"] as? String, let png = Data(base64Encoded: b64), png.count <= 2 * 1024 * 1024 {
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setData(png, forType: .png)
                lastClipboardChangeCount = pb.changeCount
            }
        case "file_begin":
            let id = (obj["id"] as? String) ?? ""
            let name = (obj["name"] as? String) ?? ""
            let size = (obj["size"] as? NSNumber)?.int64Value ?? 0
            let (ok, err) = fileReceiver.begin(id: id, fileName: name, expectedSize: size)
            if !ok { sendCtlJson(["t": "file_done", "id": id, "ok": false, "name": name, "msg": err]) }
        case "file_chunk":
            if let id = obj["id"] as? String, let b64 = obj["d"] as? String {
                _ = fileReceiver.appendChunk(id: id, base64: b64)
            }
        case "file_end":
            let id = (obj["id"] as? String) ?? ""
            let (ok, savedName, msg) = fileReceiver.finish(id: id)
            sendCtlJson(["t": "file_done", "id": id, "ok": ok, "name": savedName, "msg": msg])
        case "audio":
            audioEnabled = (obj["on"] as? Bool) ?? true
        case "cfg":
            var needRestart = false
            if let q = obj["quality"] as? String, q != currentQuality { currentQuality = q; needRestart = true }
            if let d = obj["display"] as? Int, max(0, d) != activeDisplayIndex { activeDisplayIndex = max(0, d); needRestart = true }
            if let c = obj["codec"] as? String {
                let wantHevc = (c == "hevc")
                if wantHevc != preferHevc {
                    preferHevc = wantHevc
                    sendCtlJson(["t": "codec", "codec": wantHevc ? "hevc" : "h264"])
                    needRestart = true
                }
            }
            if let mw = obj["maxW"] as? Int, let mh = obj["maxH"] as? Int {
                viewportMaxW = max(0, mw); viewportMaxH = max(0, mh)
                let (nw, nh) = computeCaptureDimensions(logicalW: Int(displayBounds.width), logicalH: Int(displayBounds.height), scale: displayScale)
                if abs(nw - captureWidth) >= 64 || abs(nh - captureHeight) >= 48 { needRestart = true }
            }
            applyQualityPreset(currentQuality)
            if needRestart { restartCapture() }
        case "restart":
            sendCtlJson(["t": "notice", "msg": "正在重启 Mac 轻代理…"])
            stop()
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) { exit(0) }
        case "open_perm":
            let kind = (obj["kind"] as? String) ?? "screen"
            DispatchQueue.main.async {
                if kind == "reveal" {
                    NSWorkspace.shared.activateFileViewerSelecting([Bundle.main.bundleURL])
                    return
                }
                let bundlePath = Bundle.main.bundlePath
                if bundlePath.hasSuffix(".app") {
                    let proc = Process()
                    proc.executableURL = URL(fileURLWithPath: "/usr/bin/open")
                    proc.arguments = ["-n", bundlePath, "--args", "--request-perm", kind]
                    if (try? proc.run()) != nil { return }
                }
                let urlStr = kind == "access"
                    ? "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"
                    : "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"
                if let url = URL(string: urlStr) { NSWorkspace.shared.open(url) }
            }
        default:
            break
        }
    }

    private func applyQualityPreset(_ quality: String) {
        let isLan = (mux.link.modeLabel == "内网 UDP")
        switch quality {
        case "smooth":
            currentFps = 60
            baseBitrateKbps = isLan ? 8000 : 5000
        case "retina":
            #if arch(arm64)
            currentFps = 60
            #else
            currentFps = 35
            #endif
            baseBitrateKbps = isLan ? 28000 : 18000
        default:
            currentFps = 60
            baseBitrateKbps = isLan ? 16000 : 10000
        }
        adaptiveBitrateKbps = baseBitrateKbps
    }

    private func computeCaptureDimensions(logicalW: Int, logicalH: Int, scale: Double) -> (Int, Int) {
        let nativeW = Int(Double(logicalW) * scale)
        let nativeH = Int(Double(logicalH) * scale)
        let qualityMaxW: Int
        switch currentQuality {
        case "smooth": qualityMaxW = min(logicalW, 1440)
        case "retina": qualityMaxW = min(nativeW, 3840)
        default: qualityMaxW = min(nativeW, 1920)
        }
        var targetW = nativeW <= qualityMaxW ? nativeW : Int(Double(nativeW) * Double(qualityMaxW) / Double(max(1, nativeW)))
        var targetH = nativeW <= qualityMaxW ? nativeH : Int(Double(nativeH) * Double(qualityMaxW) / Double(max(1, nativeW)))

        if currentQuality != "retina" && viewportMaxW >= 960 && viewportMaxH >= 540 {
            let vpRatio = min(1.0, (Double(viewportMaxW) * 1.05) / Double(max(1, targetW)), (Double(viewportMaxH) * 1.05) / Double(max(1, targetH)))
            if vpRatio < 0.88 {
                targetW = Int(Double(targetW) * vpRatio)
                targetH = Int(Double(targetH) * vpRatio)
            }
        }
        let alignedW = max(320, (targetW + 8) & ~15)
        let alignedH = max(240, Int((Double(alignedW) * Double(nativeH) / Double(max(1, nativeW))).rounded()) & ~1)
        return (min(nativeW, alignedW) & ~1, min(nativeH, alignedH) & ~1)
    }

    private func startCaptureAndReplyHello() {
        let accessOk = AXIsProcessTrusted()
        SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { [weak self] content, error in
            guard let self = self, !self.closed else { return }
            guard error == nil, let displays = content?.displays, !displays.isEmpty else {
                let b = CGDisplayBounds(CGMainDisplayID())
                self.sendCtlJson([
                    "t": "hello_ack", "ok": true, "agentVersion": kAgentVersion, "agentBuild": kAgentBuild,
                    "width": max(640, Int(b.width)), "height": max(480, Int(b.height)),
                    "pixelWidth": max(640, Int(b.width)), "pixelHeight": max(480, Int(b.height)),
                    "scaleFactor": 1.0, "screenRecording": false, "accessibility": accessOk,
                    "displayCount": 0, "activeDisplay": 0, "codec": "h264", "transport": self.mux.link.modeLabel
                ])
                self.startTimers()
                return
            }

            self.totalDisplays = displays.count
            let idx = min(self.activeDisplayIndex, displays.count - 1)
            self.activeDisplayIndex = idx
            let display = displays[idx]
            self.displayBounds = CGDisplayBounds(display.displayID)
            let mode = CGDisplayCopyDisplayMode(display.displayID)
            let scale = (mode != nil && self.displayBounds.width > 0) ? Double(mode!.pixelWidth) / Double(self.displayBounds.width) : 2.0
            self.displayScale = max(1.0, scale)

            let (capW, capH) = self.computeCaptureDimensions(logicalW: Int(self.displayBounds.width), logicalH: Int(self.displayBounds.height), scale: self.displayScale)
            self.captureWidth = capW
            self.captureHeight = capH
            self.patchQueue.async { [weak self] in self?.patchEncoder.reset() }

            let enc = H264Encoder { [weak self] isKey, isHevc, tsUs, encUs, annexB in
                self?.sendVideoFrameOverP2p(isKey: isKey, isHevc: isHevc, tsUs: tsUs, encUs: encUs, annexB: annexB)
            }
            enc.configure(width: capW, height: capH, fps: self.currentFps, bitrateKbps: self.adaptiveBitrateKbps, preferHevc: self.preferHevc)
            self.encoder = enc

            let filter = SCContentFilter(display: display, excludingWindows: [])
            let scCfg = SCStreamConfiguration()
            scCfg.width = capW
            scCfg.height = capH
            scCfg.scalesToFit = true
            scCfg.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(self.currentFps))
            scCfg.pixelFormat = kCVPixelFormatType_32BGRA
            scCfg.colorSpaceName = CGColorSpace.sRGB
            scCfg.showsCursor = false
            // queueDepth = 5：避免 latestPixelBuffer 钉住 1 帧 IOSurface 时采集池饥饿掉帧。
            scCfg.queueDepth = 5
            scCfg.capturesAudio = true
            scCfg.excludesCurrentProcessAudio = true
            scCfg.sampleRate = 48000
            scCfg.channelCount = 2

            let scStream = SCStream(filter: filter, configuration: scCfg, delegate: self)
            do {
                try scStream.addStreamOutput(self, type: .screen, sampleHandlerQueue: self.videoQueue)
                try? scStream.addStreamOutput(self, type: .audio, sampleHandlerQueue: self.audioQueue)
                scStream.startCapture { [weak self] capErr in
                    guard let self = self, !self.closed else { return }
                    if capErr != nil { self.stream = nil }
                    self.sendCtlJson([
                        "t": "hello_ack",
                        "ok": true,
                        "agentVersion": kAgentVersion,
                        "agentBuild": kAgentBuild,
                        "width": Int(self.displayBounds.width),
                        "height": Int(self.displayBounds.height),
                        "pixelWidth": capW,
                        "pixelHeight": capH,
                        "scaleFactor": self.displayScale,
                        "screenRecording": capErr == nil,
                        "accessibility": AXIsProcessTrusted(),
                        "displayCount": displays.count,
                        "activeDisplay": idx,
                        "codec": enc.isHevc ? "hevc" : "h264",
                        "transport": self.mux.link.modeLabel
                    ])
                    self.startTimers()
                }
                self.stream = scStream
            } catch {
                self.sendCtlJson(["t": "hello_ack", "ok": false, "error": "启动 ScreenCaptureKit 失败：\(error.localizedDescription)"])
            }
        }
    }

    private func restartCapture() {
        if patchVisibleOnClient {
            patchVisibleOnClient = false
            sendCtlJson(["t": "patch_clear", "seq": patchEncoder.nextSeq()])
        }
        if let s = stream {
            s.stopCapture { [weak self] _ in
                self?.stream = nil
                self?.startCaptureAndReplyHello()
            }
        } else {
            startCaptureAndReplyHello()
        }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        if type == .audio {
            guard !closed, audioEnabled else { return }
            audioEncoder.ingestSampleBuffer(sampleBuffer) { [weak self] pkt in
                guard let self = self, !self.closed, self.audioEnabled else { return }
                self.mux.sendRawDatagram(pkt)
            }
            return
        }
        guard type == .screen, !closed, CMSampleBufferDataIsReady(sampleBuffer),
              let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }

        let nowNs = DispatchTime.now().uptimeNanoseconds
        statLock.lock()
        latestPixelBuffer = pixelBuffer
        lastFrameNs = nowNs
        patchSentForStatic = false
        patchGen &+= 1
        if nowNs >= recentDirtyStartNs && (nowNs - recentDirtyStartNs) <= 200_000_000 {
            recentDirtyCount += 1
        } else {
            recentDirtyStartNs = nowNs
            recentDirtyCount = 1
        }
        // 仅连续动态（200ms 内 >= 2 帧）才清补丁层并强制下次全屏重补，杜绝弹出菜单产生 256×256 孤岛框框。
        let needClearPatch = patchVisibleOnClient && recentDirtyCount >= 2
        if needClearPatch {
            patchVisibleOnClient = false
            patchResetAll = true
        }
        statLock.unlock()

        if needClearPatch {
            let seq = patchEncoder.nextSeq()
            queue.async { [weak self] in self?.sendCtlJson(["t": "patch_clear", "seq": seq]) }
        }

        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        if let enc = encoder, !enc.encode(pixelBuffer: pixelBuffer, pts: pts) {
            statLock.lock(); droppedFramesInWindow += 1; statLock.unlock()
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        sendCtlJson(["t": "notice", "msg": "画面采集已中断：\(error.localizedDescription)"])
    }

    private func applyNetworkFeedback(jsonData: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any] else { return }
        let loss = (obj["loss"] as? Double) ?? 0.0
        let jitter = (obj["jitter"] as? Int) ?? 0
        let isLan = (obj["lan"] as? Bool) ?? (mux.link.modeLabel == "内网 UDP")

        statLock.lock()
        if loss >= 0.05 {
            adaptiveFecGroupSize = 3
        } else if loss >= 0.02 {
            adaptiveFecGroupSize = 4
        } else if loss < 0.003 && isLan {
            adaptiveFecGroupSize = 0
        } else {
            adaptiveFecGroupSize = 8
        }

        let floorKbps = currentQuality == "smooth" ? 1500 : (currentQuality == "retina" ? 4000 : 2500)
        var nextKbps = adaptiveBitrateKbps
        if loss >= 0.04 || jitter >= 45 {
            goodNetStreak = 0
            nextKbps = max(floorKbps, Int(Double(adaptiveBitrateKbps) * 0.78))
        } else if loss >= 0.015 || jitter >= 25 {
            goodNetStreak = 0
            nextKbps = max(floorKbps, Int(Double(adaptiveBitrateKbps) * 0.90))
        } else if loss < 0.005 && jitter < 12 {
            goodNetStreak += 1
            if goodNetStreak >= 2 {
                goodNetStreak = 0
                nextKbps = min(baseBitrateKbps, Int(Double(adaptiveBitrateKbps) * 1.12) + 400)
            }
        }
        let changed = abs(nextKbps - adaptiveBitrateKbps) >= 300
        if changed { adaptiveBitrateKbps = nextKbps }
        statLock.unlock()

        if changed {
            encoder?.updateBitrate(bitrateKbps: nextKbps)
        }
    }

    private func sendVideoFrameOverP2p(isKey: Bool, isHevc: Bool, tsUs: Int64, encUs: Int64, annexB: Data) {
        guard !closed else { return }
        statLock.lock()
        let fid = frameSeq
        frameSeq &+= 1
        sentFramesInWindow += 1
        sentBytesInWindow += annexB.count
        encodeUsSumInWindow += encUs
        let fecGroup = adaptiveFecGroupSize
        statLock.unlock()

        let tsMs = UInt32(truncatingIfNeeded: max(0, tsUs / 1000))
        let useFec = fecGroup > 0 && (isKey || fecGroup <= 4 || annexB.count > 10_000)
        let packets = MacWinStreamWireCodec.fragmentVideoFrame(
            frameId: fid,
            encodedFrame: annexB,
            isKeyFrame: isKey,
            isHevc: isHevc,
            timestampMs: tsMs,
            addXorParity: useFec,
            fecGroupSize: max(3, fecGroup)
        )
        sendQueue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            let pacing = packets.count > 24
            for (idx, pkt) in packets.enumerated() {
                self.mux.sendRawDatagram(pkt)
                if pacing && (idx % 10) == 9 { usleep(100) }
            }
        }
    }

    private func startTimers() {
        if statsTimer != nil { return }

        // 256×256 无损静态 RGB 补丁运行在独立低优先级 patchQueue（对标 Windows 后台任务），绝不阻塞鼠标/键盘/控制流。
        let pt = DispatchSource.makeTimerSource(queue: patchQueue)
        pt.schedule(deadline: .now() + 0.12, repeating: 0.12)
        pt.setEventHandler { [weak self] in
            self?.tryEmitStaticLosslessPatch()
        }
        pt.resume()
        patchTimer = pt

        let clip = DispatchSource.makeTimerSource(queue: queue)
        clip.schedule(deadline: .now() + 0.5, repeating: 0.6)
        clip.setEventHandler { [weak self] in
            guard let self = self, !self.closed else { return }
            let pb = NSPasteboard.general
            if pb.changeCount != self.lastClipboardChangeCount {
                self.lastClipboardChangeCount = pb.changeCount
                if let str = pb.string(forType: .string), !str.isEmpty, str.utf8.count <= 256 * 1024 {
                    self.sendCtlJson(["t": "clip", "s": str])
                } else if let png = macPasteboardExtractPng() {
                    self.sendCtlJson(["t": "clip_img", "d": png.base64EncodedString()])
                }
            }
        }
        clip.resume()
        clipboardTimer = clip

        let st = DispatchSource.makeTimerSource(queue: queue)
        st.schedule(deadline: .now() + 2.0, repeating: 2.0)
        st.setEventHandler { [weak self] in
            guard let self = self, !self.closed else { return }
            self.statLock.lock()
            let frames = self.sentFramesInWindow
            let bytes = self.sentBytesInWindow
            let dropped = self.droppedFramesInWindow
            let encSum = self.encodeUsSumInWindow
            self.sentFramesInWindow = 0; self.sentBytesInWindow = 0; self.droppedFramesInWindow = 0; self.encodeUsSumInWindow = 0
            self.statLock.unlock()

            let screenNow = (self.stream != nil) || CGPreflightScreenCaptureAccess()
            let accessNow = AXIsProcessTrusted()
            if screenNow && self.stream == nil { self.startCaptureAndReplyHello() }
            let avgEncMs = frames > 0 ? (Double(encSum) / Double(frames) / 1000.0) : 0.0
            self.sendCtlJson([
                "t": "stat",
                "fps": Double(frames) / 2.0,
                "bitrateKbps": Int(Double(bytes * 8) / 2000.0),
                "dropped": dropped,
                "encMs": (avgEncMs * 10.0).rounded() / 10.0,
                "screenRecording": screenNow,
                "accessibility": accessNow,
                "width": self.captureWidth,
                "height": self.captureHeight
            ])
        }
        st.resume()
        statsTimer = st

        let ct = DispatchSource.makeTimerSource(queue: queue)
        ct.schedule(deadline: .now() + 0.1, repeating: 0.04)
        ct.setEventHandler { [weak self] in self?.checkAndSendCursorShape() }
        ct.resume()
        cursorTimer = ct
    }

    private func tryEmitStaticLosslessPatch() {
        guard !closed else { return }
        let nowNs = DispatchTime.now().uptimeNanoseconds
        statLock.lock()
        let pb = latestPixelBuffer
        let idleNs = nowNs >= lastFrameNs ? (nowNs - lastFrameNs) : 0
        let alreadySent = patchSentForStatic
        if pb == nil || alreadySent || idleNs < 200_000_000 {
            statLock.unlock()
            return
        }
        let forceAll = patchResetAll
        let myGen = patchGen
        patchResetAll = false
        patchSentForStatic = true
        statLock.unlock()

        func isStale() -> Bool {
            if closed { return true }
            statLock.lock()
            let changed = (patchGen != myGen)
            statLock.unlock()
            return changed
        }

        guard let pixelBuf = pb else { return }
        let fw = CVPixelBufferGetWidth(pixelBuf)
        let fh = CVPixelBufferGetHeight(pixelBuf)
        let batch = patchEncoder.encodeChangedBatch(pixelBuffer: pixelBuf, forceAll: forceAll, shouldAbort: isStale)
        guard !isStale(), (!batch.tiles.isEmpty || !batch.eraseRects.isEmpty) else { return }

        let seq = patchEncoder.nextSeq()
        if !batch.eraseRects.isEmpty {
            sendCtlJson(["t": "patch_erase", "seq": seq, "rects": batch.eraseRects])
        }
        for (idx, tile) in batch.tiles.enumerated() {
            if isStale() { return }
            sendCtlJson([
                "t": "patch", "seq": seq, "fw": fw, "fh": fh,
                "x": tile.x, "y": tile.y, "w": tile.w, "h": tile.h, "d": tile.pngBase64
            ])
            if idx + 1 < batch.tiles.count { usleep(1500) }
        }
        if !batch.tiles.isEmpty && !isStale() {
            statLock.lock(); patchVisibleOnClient = true; statLock.unlock()
        }
        if batch.hasMore && !isStale() {
            statLock.lock(); patchSentForStatic = false; statLock.unlock()
        }
    }

    private func checkAndSendCursorShape() {
        guard !closed else { return }
        if let seedFn = cursorSeedFn {
            let seed = seedFn()
            if seed == lastCursorSeed { return }
            lastCursorSeed = seed
        }
        DispatchQueue.main.async { [weak self] in
            guard let self = self, !self.closed else { return }
            let cur = NSCursor.currentSystem ?? NSCursor.arrow
            let img = cur.image
            let srcW = max(1.0, Double(img.size.width))
            let srcH = max(1.0, Double(img.size.height))
            let scale = min(1.0, 32.0 / max(srcW, srcH))
            let lw = max(8, min(32, Int((srcW * scale).rounded())))
            let lh = max(8, min(32, Int((srcH * scale).rounded())))
            guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: lw, pixelsHigh: lh, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { return }
            NSGraphicsContext.saveGraphicsState()
            if let gctx = NSGraphicsContext(bitmapImageRep: rep) {
                NSGraphicsContext.current = gctx
                gctx.imageInterpolation = .high
                img.draw(in: NSRect(x: 0, y: 0, width: lw, height: lh), from: NSRect(origin: .zero, size: img.size), operation: .copy, fraction: 1.0, respectFlipped: true, hints: nil)
            }
            NSGraphicsContext.restoreGraphicsState()
            guard let png = rep.representation(using: .png, properties: [:]), png != self.lastCursorPng else { return }
            self.lastCursorPng = png
            let hx = max(0, min(lw - 1, Int((Double(cur.hotSpot.x) * Double(lw) / srcW).rounded())))
            let hy = max(0, min(lh - 1, Int((Double(cur.hotSpot.y) * Double(lh) / srcH).rounded())))
            let b64 = png.base64EncodedString()
            self.queue.async { [weak self] in self?.sendCtlJson(["t": "cur", "b64": b64, "hx": hx, "hy": hy]) }
        }
    }

    private func mapPoint(nx: Double, ny: Double) -> CGPoint {
        CGPoint(
            x: displayBounds.origin.x + max(0.0, min(1.0, nx)) * displayBounds.width,
            y: displayBounds.origin.y + max(0.0, min(1.0, ny)) * displayBounds.height
        )
    }

    private func drainCoalescedMove() {
        moveLock.lock()
        let pt = pendingMovePoint
        pendingMovePoint = nil
        moveScheduled = false
        moveLock.unlock()
        guard let target = pt else { return }
        let evType: CGEventType = leftButtonDown ? .leftMouseDragged : (rightButtonDown ? .rightMouseDragged : .mouseMoved)
        let cgBtn: CGMouseButton = rightButtonDown ? .right : .left
        if let ev = CGEvent(mouseEventSource: eventSource, mouseType: evType, mouseCursorPosition: target, mouseButton: cgBtn) {
            ev.post(tap: .cghidEventTap)
        }
        lastCursorPoint = target
    }

    private func syncCursorBeforeAction(_ pt: CGPoint, forceWarp: Bool) {
        let needSync = forceWarp || lastCursorPoint == nil || hypot(pt.x - lastCursorPoint!.x, pt.y - lastCursorPoint!.y) > 0.5
        guard needSync else { return }
        _ = CGWarpMouseCursorPosition(pt)
        _ = CGAssociateMouseAndMouseCursorPosition(1)
        if let moveEv = CGEvent(mouseEventSource: eventSource, mouseType: .mouseMoved, mouseCursorPosition: pt, mouseButton: .left) {
            moveEv.post(tap: .cghidEventTap)
        }
        lastCursorPoint = pt
    }

    private func handleMouse(_ msg: ClientControlMsg) {
        guard let nx = msg.x, let ny = msg.y else { return }
        let pt = mapPoint(nx: nx, ny: ny)
        let btn = msg.b ?? 0
        let clicks = Int64(max(1, msg.clicks ?? 1))
        let evType: CGEventType
        let cgBtn: CGMouseButton
        switch msg.a {
        case "down":
            syncCursorBeforeAction(pt, forceWarp: btn == 2)
            if btn == 2 { rightButtonDown = true; evType = .rightMouseDown; cgBtn = .right }
            else if btn == 1 { evType = .otherMouseDown; cgBtn = .center }
            else { leftButtonDown = true; evType = .leftMouseDown; cgBtn = .left }
        case "up":
            if btn == 2 { rightButtonDown = false; evType = .rightMouseUp; cgBtn = .right }
            else if btn == 1 { evType = .otherMouseUp; cgBtn = .center }
            else { leftButtonDown = false; evType = .leftMouseUp; cgBtn = .left }
        default:
            evType = leftButtonDown ? .leftMouseDragged : (rightButtonDown ? .rightMouseDragged : .mouseMoved)
            cgBtn = rightButtonDown ? .right : .left
        }
        if let m = msg.mods { reconcileModifiers(mask: m) }
        if let ev = CGEvent(mouseEventSource: eventSource, mouseType: evType, mouseCursorPosition: pt, mouseButton: cgBtn) {
            if let m = msg.mods { ev.flags = MacKeyMap.flags(from: m) }
            if msg.a == "down" || msg.a == "up" { ev.setIntegerValueField(.mouseEventClickState, value: clicks) }
            ev.post(tap: .cghidEventTap)
        }
        lastCursorPoint = pt
    }

    private func handleWheel(_ msg: ClientControlMsg) {
        if let nx = msg.x, let ny = msg.y { syncCursorBeforeAction(mapPoint(nx: nx, ny: ny), forceWarp: false) }
        if let ev = CGEvent(scrollWheelEvent2Source: eventSource, units: .pixel, wheelCount: 2, wheel1: Int32(msg.dy ?? 0), wheel2: Int32(msg.dx ?? 0), wheel3: 0) {
            ev.post(tap: .cghidEventTap)
        }
    }

    private static let allModifierKeys: [(CGKeyCode, Int, CGEventFlags)] = [
        (0x38, 1, .maskShift), (0x3C, 1, .maskShift),
        (0x3B, 2, .maskControl), (0x3E, 2, .maskControl),
        (0x3A, 4, .maskAlternate), (0x3D, 4, .maskAlternate),
        (0x37, 8, .maskCommand), (0x36, 8, .maskCommand),
    ]

    private func reconcileModifiers(mask: Int) {
        let sysFlags = CGEventSource.flagsState(.combinedSessionState)
        for (vk, bit, flag) in Self.allModifierKeys where (mask & bit) == 0 && (activeModKeys.contains(vk) || sysFlags.contains(flag)) {
            activeModKeys.remove(vk)
            if let up = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: false) {
                up.flags = MacKeyMap.flags(from: mask)
                up.post(tap: .cghidEventTap)
            }
        }
    }

    private func releaseAllModifiers(forceAll: Bool) {
        let sysFlags = CGEventSource.flagsState(.combinedSessionState)
        for (vk, _, flag) in Self.allModifierKeys where forceAll || activeModKeys.contains(vk) || sysFlags.contains(flag) {
            activeModKeys.remove(vk)
            if let up = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: false) {
                up.flags = []
                up.post(tap: .cghidEventTap)
            }
        }
    }

    private func handleKey(_ msg: ClientControlMsg) {
        guard let code = msg.code, let vk = MacKeyMap.codeMap[code] else { return }
        let isDown = (msg.a == "down")
        if Self.allModifierKeys.contains(where: { $0.0 == vk }) {
            if isDown { activeModKeys.insert(vk) } else { activeModKeys.remove(vk) }
        } else if let m = msg.mods {
            reconcileModifiers(mask: m)
        }
        if let ev = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: isDown) {
            if let m = msg.mods { ev.flags = MacKeyMap.flags(from: m) }
            ev.post(tap: .cghidEventTap)
        }
    }

    private func injectUnicodeText(_ text: String) {
        let utf16 = Array(text.utf16)
        guard !utf16.isEmpty else { return }
        if let down = CGEvent(keyboardEventSource: eventSource, virtualKey: 0, keyDown: true),
           let up = CGEvent(keyboardEventSource: eventSource, virtualKey: 0, keyDown: false) {
            down.keyboardSetUnicodeString(stringLength: utf16.count, unicodeString: utf16)
            up.keyboardSetUnicodeString(stringLength: utf16.count, unicodeString: utf16)
            down.post(tap: .cghidEventTap)
            up.post(tap: .cghidEventTap)
        }
    }

    private func acquireNoSleepAssertion() {
        let res = IOPMAssertionCreateWithName(kIOPMAssertionTypeNoDisplaySleep as CFString, IOPMAssertionLevel(kIOPMAssertionLevelOn), "RemoteFlow Mac P2P Stream" as CFString, &sleepAssertionID)
        hasSleepAssertion = (res == kIOReturnSuccess)
    }
}

// MARK: - AppsCloud P2P Signaling & Host Coordinator (Heartbeat + SSE + Offer -> Punch -> Session)

final class MacP2pHostCoordinator {
    private let configPath: String
    private let listenPort: UInt16
    private var config: MacP2pConfig
    private var vmk: Data
    private let lock = NSLock()
    private let refreshLock = NSLock()
    private var accessToken: String?
    private var accessExpiry: Date = .distantPast
    private var authRevoked = false
    private var revokedConfigMtime: Date?
    private var rateLimitedUntil: Date = .distantPast
    private var myDeviceId: String = ""
    private var lastNatType: String = "Unknown"
    private var lastHasIpv6 = false
    private var running = false
    private var activeMuxes: [String: MacP2pReliableMux] = [:]
    private var activeP2pStreamSession: AnyObject?
    private var seenOffers: [String: Date] = [:]
    private var heartbeatTimer: DispatchSourceTimer?
    private var sseTask: URLSessionDataTask?
    private let queue = DispatchQueue(label: "cn.remoteflow.mac-p2p.coord", qos: .utility)

    var statusText: String {
        lock.lock(); defer { lock.unlock() }
        let code = MacHardwareIdentity.formatDeviceCode(deviceId: myDeviceId.isEmpty ? config.clientDeviceId : myDeviceId)
        if !running { return "P2P 直连：未启动" }
        if authRevoked { return "P2P 直连：云端凭据已失效，请从主控端重新下发" }
        if myDeviceId.isEmpty { return "P2P 直连：正在上线…（\(code)）" }
        return "P2P 已上线 · 识别码 \(code)"
    }

    var activeSessionSummary: String? {
        lock.lock(); defer { lock.unlock() }
        if #available(macOS 13.0, *), let s = activeP2pStreamSession as? P2pMacStreamSession, s.isActive {
            return s.liveStatusSummary
        }
        return nil
    }

    init?(configPath: String, listenPort: UInt16) {
        self.configPath = configPath
        self.listenPort = listenPort
        guard let raw = try? Data(contentsOf: URL(fileURLWithPath: configPath)),
              let cfg = try? JSONDecoder().decode(MacP2pConfig.self, from: raw),
              cfg.enabled,
              !cfg.baseUrl.isEmpty,
              !cfg.refreshToken.isEmpty,
              let vmkData = Data(base64Encoded: cfg.vmkBase64),
              vmkData.count == 32 else { return nil }
        self.config = cfg
        self.vmk = vmkData
    }

    func start() {
        lock.lock()
        if running { lock.unlock(); return }
        running = true
        lock.unlock()

        let code = MacHardwareIdentity.formatDeviceCode(deviceId: config.clientDeviceId)
        fputs("[MacP2p] starting host coordinator: deviceCode=\(code) baseUrl=\(config.baseUrl) caps=\(allowedCapabilities().joined(separator: ","))\n", stderr)
        fflush(stderr)

        queue.async { [weak self] in
            self?.sendPresenceOnce()
        }

        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now() + 15.0, repeating: 15.0)
        t.setEventHandler { [weak self] in self?.sendPresenceOnce() }
        t.resume()
        heartbeatTimer = t

        DispatchQueue.global(qos: .utility).async { [weak self] in
            self?.runSseLoop()
        }
    }

    func stop() {
        lock.lock()
        if !running { lock.unlock(); return }
        running = false
        let muxes = Array(activeMuxes.values)
        activeMuxes.removeAll()
        lock.unlock()

        heartbeatTimer?.cancel(); heartbeatTimer = nil
        sseTask?.cancel(); sseTask = nil
        for m in muxes { m.closeMux(sendSessionClose: true) }

        // Best-effort offline notice (1.5s bounded) — reuse cached token only; never trigger refresh on shutdown.
        lock.lock()
        let cachedTok = (!authRevoked && accessExpiry.timeIntervalSinceNow > 5) ? accessToken : nil
        lock.unlock()
        if let token = cachedTok, let url = apiUrl("api/v1/p2p/presence") {
            let sema = DispatchSemaphore(value: 0)
            var req = URLRequest(url: url, timeoutInterval: 1.5)
            req.httpMethod = "DELETE"
            req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
            URLSession.shared.dataTask(with: req) { _, _, _ in sema.signal() }.resume()
            _ = sema.wait(timeout: .now() + 1.5)
        }
    }

    private func apiUrl(_ relative: String) -> URL? {
        let base = config.baseUrl.hasSuffix("/") ? config.baseUrl : (config.baseUrl + "/")
        return URL(string: base + relative)
    }

    private func currentConfigMtime() -> Date? {
        (try? FileManager.default.attributesOfItem(atPath: configPath)[.modificationDate]) as? Date
    }

    /// 当主控端重新通过 SSH 下发新凭据时，自动热加载 config.json 并恢复云端信令。
    private func tryReloadConfigIfUpdatedLocked() -> Bool {
        let mtime = currentConfigMtime()
        if let prev = revokedConfigMtime, let cur = mtime, cur <= prev {
            return false
        }
        guard let raw = try? Data(contentsOf: URL(fileURLWithPath: configPath)),
              let cfg = try? JSONDecoder().decode(MacP2pConfig.self, from: raw),
              cfg.enabled,
              !cfg.baseUrl.isEmpty,
              !cfg.refreshToken.isEmpty,
              cfg.refreshToken != config.refreshToken,
              let vmkData = Data(base64Encoded: cfg.vmkBase64),
              vmkData.count == 32 else {
            return false
        }
        config = cfg
        vmk = vmkData
        accessToken = nil
        accessExpiry = .distantPast
        authRevoked = false
        revokedConfigMtime = nil
        rateLimitedUntil = .distantPast
        fputs("[MacP2p] detected re-provisioned config.json; resuming cloud signaling\n", stderr)
        fflush(stderr)
        return true
    }

    private func parseRetryAfterSeconds(_ response: HTTPURLResponse?) -> TimeInterval {
        if let raw = response?.value(forHTTPHeaderField: "Retry-After")?.trimmingCharacters(in: .whitespacesAndNewlines),
           let secs = Double(raw), secs > 0 {
            return min(max(secs, 15.0), 600.0)
        }
        return 60.0
    }

    private func ensureAccessToken(forceRefresh: Bool = false) -> String? {
        // 快速路径：有效令牌直接返回，不争用刷新互斥锁。
        lock.lock()
        if !forceRefresh, !authRevoked, let tok = accessToken, accessExpiry.timeIntervalSinceNow > 30 {
            lock.unlock()
            return tok
        }
        lock.unlock()

        // 串行化刷新请求，彻底避免 heartbeat 与 SSE 线程并发提交同一个 RefreshToken 触发服务端家族吊销。
        refreshLock.lock()
        defer { refreshLock.unlock() }

        lock.lock()
        if authRevoked {
            if !tryReloadConfigIfUpdatedLocked() {
                lock.unlock()
                return nil
            }
        }
        let now = Date()
        if rateLimitedUntil > now {
            lock.unlock()
            return nil
        }
        if !forceRefresh, let tok = accessToken, accessExpiry.timeIntervalSinceNow > 30 {
            lock.unlock()
            return tok
        }
        let rt = config.refreshToken
        lock.unlock()

        guard let url = apiUrl("api/v1/auth/refresh"),
              let body = try? JSONSerialization.data(withJSONObject: ["refreshToken": rt]) else { return nil }
        var req = URLRequest(url: url, timeoutInterval: 15)
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = body

        let sema = DispatchSemaphore(value: 0)
        var respData: Data?
        var httpResp: HTTPURLResponse?
        URLSession.shared.dataTask(with: req) { d, r, _ in
            respData = d
            httpResp = r as? HTTPURLResponse
            sema.signal()
        }.resume()
        _ = sema.wait(timeout: .now() + 16)

        let statusCode = httpResp?.statusCode ?? 0
        if statusCode == 401 {
            lock.lock()
            accessToken = nil
            accessExpiry = .distantPast
            authRevoked = true
            revokedConfigMtime = currentConfigMtime()
            lock.unlock()
            fputs("[MacP2p] auth refresh rejected (401); pausing cloud signaling until config.json is re-provisioned\n", stderr)
            fflush(stderr)
            return nil
        }
        if statusCode == 429 {
            let waitSec = parseRetryAfterSeconds(httpResp)
            lock.lock()
            rateLimitedUntil = Date().addingTimeInterval(waitSec)
            lock.unlock()
            fputs("[MacP2p] auth refresh rate-limited (429); backing off for \(Int(waitSec))s\n", stderr)
            fflush(stderr)
            return nil
        }

        guard statusCode == 200, let data = respData,
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let newAccess = json["accessToken"] as? String,
              let newRefresh = json["refreshToken"] as? String else {
            fputs("[MacP2p] auth refresh failed: httpStatus=\(statusCode)\n", stderr)
            fflush(stderr)
            return nil
        }

        let expiryStr = json["expiresAt"] as? String ?? ""
        let expiry = parseIsoDate(expiryStr) ?? Date().addingTimeInterval(600)

        lock.lock()
        accessToken = newAccess
        accessExpiry = expiry
        let changed = (newRefresh != config.refreshToken)
        if changed { config.refreshToken = newRefresh }
        let updatedCfg = config
        lock.unlock()

        if changed { persistConfigAtomic(updatedCfg) }
        return newAccess
    }

    private func persistConfigAtomic(_ cfg: MacP2pConfig) {
        guard let data = try? JSONEncoder().encode(cfg) else { return }
        let tmp = configPath + ".tmp"
        if FileManager.default.createFile(atPath: tmp, contents: data, attributes: [.posixPermissions: 0o600]) {
            _ = rename(tmp, configPath)
        }
    }

    private func allowedCapabilities() -> [String] {
        var caps: [String] = []
        if config.allowMacStream { caps.append("macstream") }
        if config.allowVnc { caps.append("vnc") }
        if config.allowSsh { caps.append("ssh") }
        return caps
    }

    private func sendPresenceOnce() {
        lock.lock()
        let isRunning = running
        let natUnknown = (lastNatType == "Unknown")
        lock.unlock()
        guard isRunning else { return }

        if natUnknown {
            let probeFd = MacUdpSocketHelper.createDualStackSocket()
            if probeFd >= 0 {
                let g = MacStunClient.gather(fd: probeFd, customServers: config.customStunServers)
                close(probeFd)
                lock.lock()
                lastNatType = g.natType
                lastHasIpv6 = g.hasGlobalIpv6
                lock.unlock()
            }
        }

        guard let token = ensureAccessToken(), let url = apiUrl("api/v1/p2p/presence") else { return }
        lock.lock()
        let nat = lastNatType
        let hasV6 = lastHasIpv6
        lock.unlock()

        let hostName = Host.current().localizedName ?? ProcessInfo.processInfo.hostName
        let bodyObj: [String: Any] = [
            "deviceName": hostName,
            "platform": "macos",
            "appVersion": kAgentBuild,
            "agentMode": "agent",
            "capabilities": allowedCapabilities(),
            "natType": nat,
            "hasIpv6": hasV6,
            "protocolVersion": 1
        ]
        guard let body = try? JSONSerialization.data(withJSONObject: bodyObj) else { return }

        var req = URLRequest(url: url, timeoutInterval: 10)
        req.httpMethod = "PUT"
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = body

        let sema = DispatchSemaphore(value: 0)
        var respData: Data?
        var status = 0
        URLSession.shared.dataTask(with: req) { d, r, _ in
            respData = d
            status = (r as? HTTPURLResponse)?.statusCode ?? 0
            sema.signal()
        }.resume()
        _ = sema.wait(timeout: .now() + 12)

        if status == 401 {
            _ = ensureAccessToken(forceRefresh: true)
            return
        }
        if status == 429 {
            lock.lock()
            rateLimitedUntil = Date().addingTimeInterval(60.0)
            lock.unlock()
            fputs("[MacP2p] presence rate-limited (429); backing off 60s\n", stderr)
            fflush(stderr)
            return
        }
        if status == 200, let data = respData,
           let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let devId = obj["deviceId"] as? String {
            lock.lock()
            let firstOnline = myDeviceId.isEmpty
            myDeviceId = devId
            lock.unlock()
            if firstOnline {
                fputs("[MacP2p] presence online: deviceId=\(devId) code=\(MacHardwareIdentity.formatDeviceCode(deviceId: devId)) nat=\(nat) ipv6=\(hasV6)\n", stderr)
                fflush(stderr)
            }
        } else if status != 200 {
            fputs("[MacP2p] presence update failed: httpStatus=\(status)\n", stderr)
            fflush(stderr)
        }
    }

    private func runSseLoop() {
        var backoff: TimeInterval = 1.0
        while true {
            lock.lock(); let isRunning = running; lock.unlock()
            if !isRunning { break }

            if let token = ensureAccessToken(), let url = apiUrl("api/v1/p2p/signals/stream") {
                var req = URLRequest(url: url, timeoutInterval: 3600)
                req.httpMethod = "GET"
                req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
                req.setValue("text/event-stream", forHTTPHeaderField: "Accept")

                let receiver = SseReceiver { [weak self] jsonStr in
                    backoff = 1.0
                    self?.handleSseDataLine(jsonStr)
                }
                let session = URLSession(configuration: .ephemeral, delegate: receiver, delegateQueue: nil)
                let task = session.dataTask(with: req)
                lock.lock(); sseTask = task; lock.unlock()
                task.resume()
                receiver.waitFinished()
                session.invalidateAndCancel()
                if receiver.statusCode == 401 {
                    _ = ensureAccessToken(forceRefresh: true)
                } else if receiver.statusCode == 429 {
                    lock.lock()
                    rateLimitedUntil = Date().addingTimeInterval(60.0)
                    lock.unlock()
                }
            }

            lock.lock()
            let stillRunning = running
            let paused = authRevoked || rateLimitedUntil > Date()
            lock.unlock()
            if !stillRunning { break }
            let sleepSec = paused ? 15.0 : backoff
            var remaining = sleepSec
            while remaining > 0 {
                let step = min(remaining, 1.0)
                Thread.sleep(forTimeInterval: step)
                remaining -= step
                lock.lock(); let ok = running; lock.unlock()
                if !ok { return }
            }
            if !paused {
                backoff = min(backoff * 2.0, 15.0)
            }
        }
    }

    private func handleSseDataLine(_ jsonStr: String) {
        guard let data = jsonStr.data(using: .utf8),
              let sig = try? JSONDecoder().decode(MacP2pEncryptedSignal.self, from: data) else { return }
        let kind = sig.kind.lowercased()
        if kind == "offer" {
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                self?.handleIncomingOffer(sig)
            }
        } else if kind == "bye" {
            lock.lock()
            let mux = activeMuxes.removeValue(forKey: sig.sessionId.lowercased())
            lock.unlock()
            mux?.closeMux(sendSessionClose: false)
        }
    }

    private func handleIncomingOffer(_ offerSig: MacP2pEncryptedSignal) {
        guard offerSig.fromDeviceId.lowercased() != offerSig.targetDeviceId.lowercased() else { return }
        let sidKey = offerSig.sessionId.lowercased()
        lock.lock()
        let now = Date()
        seenOffers = seenOffers.filter { now.timeIntervalSince($0.value) < 180 }
        if seenOffers[sidKey] != nil || activeMuxes.count >= 16 {
            lock.unlock()
            return
        }
        seenOffers[sidKey] = now
        lock.unlock()

        guard let offer = MacP2pSignalCipher.decrypt(vmk: vmk, userId: config.userId, appId: config.appId, signal: offerSig) else {
            fputs("[MacP2p] failed to decrypt incoming offer \(offerSig.sessionId)\n", stderr)
            fflush(stderr)
            return
        }
        let reqService = offer.service.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        fputs("[MacP2p] incoming offer \(offerSig.sessionId): service=\(reqService) from=\(offerSig.fromDeviceId) remoteNat=\(offer.natType) cands=\(offer.candidates.count)\n", stderr)
        fflush(stderr)
        guard allowedCapabilities().contains(reqService),
              let sessionKey = Data(base64Encoded: offer.sessionKeyBase64),
              sessionKey.count == 32 else { return }

        let udpFd = MacUdpSocketHelper.createDualStackSocket()
        guard udpFd >= 0 else { return }

        let localGather = MacStunClient.gather(fd: udpFd, customServers: config.customStunServers)
        lock.lock()
        lastNatType = localGather.natType
        lastHasIpv6 = localGather.hasGlobalIpv6
        lock.unlock()

        let answerPayload = MacP2pSignalPayload(
            service: reqService,
            udpSessionId: offer.udpSessionId,
            sessionKeyBase64: offer.sessionKeyBase64,
            natType: localGather.natType,
            candidates: localGather.candidates,
            birthdayBasePort: localGather.alternatePort ?? (localGather.mappedPort > 0 ? localGather.mappedPort : nil),
            relay: offer.relay,
            portStride: localGather.portStride
        )

        guard let enc = MacP2pSignalCipher.encrypt(
            vmk: vmk,
            userId: config.userId,
            appId: config.appId,
            keyVersion: config.keyVersion,
            fromDeviceId: offerSig.targetDeviceId,
            targetDeviceId: offerSig.fromDeviceId,
            sessionId: offerSig.sessionId,
            kind: "answer",
            payload: answerPayload
        ) else { close(udpFd); return }

        guard sendSignal(
            targetDeviceId: offerSig.fromDeviceId,
            sessionId: offerSig.sessionId,
            kind: "answer",
            keyVersion: config.keyVersion,
            nonce: enc.nonceB64,
            ciphertext: enc.ciphertextB64
        ) else { close(udpFd); return }

        guard let cipher = MacP2pPacketCipher(sessionId: offer.udpSessionId, sessionKey: sessionKey) else { close(udpFd); return }
        guard let link = MacP2pHolePuncher.punch(
            primaryFd: udpFd,
            cipher: cipher,
            localNat: localGather.natType,
            remoteNat: offer.natType,
            remoteCandidates: offer.candidates,
            relayOffer: offer.relay,
            remoteBasePort: offer.birthdayBasePort,
            remotePortStride: offer.portStride
        ) else {
            fputs("[MacP2p] hole punch failed for session \(offerSig.sessionId) (localNat=\(localGather.natType) remoteNat=\(offer.natType))\n", stderr)
            fflush(stderr)
            return
        }
        fputs("[MacP2p] hole punch succeeded for session \(offerSig.sessionId): mode=\(link.modeLabel) rtt=\(link.rttMs)ms remote=\(link.remoteEndpoint.ip):\(link.remoteEndpoint.port)\n", stderr)
        fflush(stderr)

        let mux = MacP2pReliableMux(link: link)
        mux.onClosed = { [weak self] in
            self?.lock.lock()
            self?.activeMuxes.removeValue(forKey: sidKey)
            self?.lock.unlock()
        }
        mux.onIncomingStream = { [weak self] _, svcName, stream in
            guard let self = self else { stream.closeGracefully(); return }
            let normalized = svcName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if normalized == "macstream-ctl" && reqService == "macstream" {
                if #available(macOS 13.0, *) {
                    self.lock.lock()
                    let prev = self.activeP2pStreamSession as? P2pMacStreamSession
                    let session = P2pMacStreamSession(mux: mux, ctlStream: stream) { [weak self] closedSession in
                        self?.lock.lock()
                        if (self?.activeP2pStreamSession as? P2pMacStreamSession) === closedSession {
                            self?.activeP2pStreamSession = nil
                        }
                        self?.lock.unlock()
                    }
                    self.activeP2pStreamSession = session
                    self.lock.unlock()
                    prev?.stop()
                } else {
                    stream.closeGracefully()
                }
            } else if normalized == reqService {
                let port: UInt16
                switch normalized {
                case "vnc": port = 5900
                case "ssh": port = 22
                case "macstream": port = self.listenPort
                default: stream.closeGracefully(); return
                }
                MacP2pLoopbackBridge.bridge(stream: stream, localPort: port)
            } else {
                stream.closeGracefully()
            }
        }

        lock.lock()
        activeMuxes[sidKey] = mux
        lock.unlock()
    }

    private func sendSignal(targetDeviceId: String, sessionId: String, kind: String, keyVersion: Int, nonce: String, ciphertext: String) -> Bool {
        for attempt in 0..<2 {
            guard let token = ensureAccessToken(forceRefresh: attempt > 0), let url = apiUrl("api/v1/p2p/signals") else { return false }
            let obj: [String: Any] = [
                "targetDeviceId": targetDeviceId,
                "sessionId": sessionId,
                "kind": kind,
                "keyVersion": keyVersion,
                "nonce": nonce,
                "ciphertext": ciphertext
            ]
            guard let body = try? JSONSerialization.data(withJSONObject: obj) else { return false }
            var req = URLRequest(url: url, timeoutInterval: 10)
            req.httpMethod = "POST"
            req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
            req.httpBody = body

            let sema = DispatchSemaphore(value: 0)
            var status = 0
            URLSession.shared.dataTask(with: req) { _, r, _ in
                status = (r as? HTTPURLResponse)?.statusCode ?? 0
                sema.signal()
            }.resume()
            _ = sema.wait(timeout: .now() + 11)
            if (200...299).contains(status) { return true }
            if status != 401 { return false }
        }
        return false
    }

    private func parseIsoDate(_ str: String) -> Date? {
        let f1 = ISO8601DateFormatter()
        f1.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let d = f1.date(from: str) { return d }
        let f2 = ISO8601DateFormatter()
        f2.formatOptions = [.withInternetDateTime]
        return f2.date(from: str)
    }

    private final class SseReceiver: NSObject, URLSessionDataDelegate {
        private let onDataLine: (String) -> Void
        private let doneSema = DispatchSemaphore(value: 0)
        private var buf = Data()
        private var currentEvent: String?
        var statusCode = 0

        init(onDataLine: @escaping (String) -> Void) { self.onDataLine = onDataLine }

        func waitFinished() { doneSema.wait() }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse, completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
            statusCode = (response as? HTTPURLResponse)?.statusCode ?? 0
            completionHandler(statusCode == 200 ? .allow : .cancel)
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
            buf.append(data)
            while let nl = buf.firstIndex(of: 0x0A) {
                var lineData = buf.subdata(in: 0..<nl)
                buf.removeSubrange(0...nl)
                if lineData.last == 0x0D { lineData.removeLast() }
                guard let line = String(data: lineData, encoding: .utf8) else { continue }
                if line.isEmpty { currentEvent = nil; continue }
                if line.hasPrefix(":") { continue }
                if line.lowercased().hasPrefix("event:") {
                    currentEvent = line.dropFirst(6).trimmingCharacters(in: .whitespaces)
                } else if line.lowercased().hasPrefix("data:") && (currentEvent == nil || currentEvent?.lowercased() == "signal") {
                    let json = line.dropFirst(5).trimmingCharacters(in: .whitespaces)
                    if !json.isEmpty { onDataLine(json) }
                }
            }
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            doneSema.signal()
        }
    }
}
