import Foundation
import ObjectiveC
import Darwin
import AppKit
import ApplicationServices
import CoreGraphics
import CoreVideo
import CoreMedia
import CoreAudio
import AudioToolbox
import ImageIO
import UniformTypeIdentifiers
import ScreenCaptureKit
import Security
import CryptoKit
import IOKit
import IOKit.pwr_mgt

// RemoteFlow Mac Light Agent — Native P2P Hole-Punching, Reliable Mux, Raw UDP/FEC & 256×256 Lossless Patch
// Zero external dependencies; 100% wire-compatible with C# RemoteFlow.P2p & RemoteFlow.Infrastructure.P2p.

private let kMacP2pLogLock = NSLock()
private let kMacP2pLogFormatter: DateFormatter = {
    let f = DateFormatter()
    f.locale = Locale(identifier: "en_US_POSIX")
    f.dateFormat = "HH:mm:ss.SSS"
    return f
}()

func macP2pLog(_ message: String) {
    kMacP2pLogLock.lock()
    let ts = kMacP2pLogFormatter.string(from: Date())
    fputs("[\(ts)] [MacP2p] \(message)\n", stderr)
    fflush(stderr)
    kMacP2pLogLock.unlock()
}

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
    let didResetAll: Bool
    let width: Int
    let height: Int
    let gridTotal: Int
    let committedEntries: [(Int, UInt64)]

    static let empty = MacLosslessBatch(
        tiles: [],
        eraseRects: [],
        hasMore: false,
        didResetAll: false,
        width: 0,
        height: 0,
        gridTotal: 0,
        committedEntries: []
    )
}

/// macOS 14+ 按需单次抓取 4:4:4 sRGB 静态帧供无损文字补丁使用（仅在静屏 >= 200ms 后由后台 patchQueue 调用，60fps 动态画面零开销）。
@available(macOS 14.0, *)
func captureStaticRgbScreenshot(filter: SCContentFilter, width: Int, height: Int) -> CGImage? {
    let cfg = SCStreamConfiguration()
    cfg.width = width
    cfg.height = height
    cfg.scalesToFit = true
    cfg.pixelFormat = kCVPixelFormatType_32BGRA
    cfg.colorSpaceName = CGColorSpace.sRGB
    cfg.showsCursor = false
    let sema = DispatchSemaphore(value: 0)
    let capLock = NSLock()
    var captured: CGImage?
    var capErr: Error?
    SCScreenshotManager.captureImage(contentFilter: filter, configuration: cfg) { img, err in
        capLock.lock()
        captured = img
        capErr = err
        capLock.unlock()
        sema.signal()
    }
    let waitRes = sema.wait(timeout: .now() + .milliseconds(500))
    capLock.lock()
    let imgResult = captured
    let errResult = capErr
    capLock.unlock()
    if imgResult == nil {
        let reason = waitRes == .timedOut ? "timeout(500ms)" : (errResult?.localizedDescription ?? "nil")
        fputs("[MacPatch] captureStaticRgbScreenshot failed (\(width)x\(height)): \(reason)\n", stderr)
        fflush(stderr)
    }
    return imgResult
}

final class MacLosslessPatchEncoder {
    static let tileWidth = 256
    static let tileHeight = 256
    // 单瓦片与单波字节预算（内网宽裕、公网克制，避免公网控制流队头阻塞；内网 1~2 波极速收敛）。
    static let maxTilePngBytes = 64_000
    static let ultraMaxTilePngBytes = 128_000
    static let maxWaveTotalBytes = 300_000
    static let ultraMaxWaveTotalBytes = 480_000
    static let wanMaxWaveTotalBytes = 150_000
    static let wanUltraMaxWaveTotalBytes = 220_000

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

    /// 仅当本波无损补丁确认无中断发送完成后提交瓦片指纹，杜绝中途打断污染 prevHashes 导致旧壁纸/旧 Dock 残片永久贴死！
    func commitBatch(_ batch: MacLosslessBatch) {
        if batch.didResetAll && batch.gridTotal > 0 {
            prevHashes = [UInt64](repeating: 0, count: batch.gridTotal)
            lastW = batch.width
            lastH = batch.height
        }
        for (idx, h) in batch.committedEntries {
            if idx >= 0 && idx < prevHashes.count {
                prevHashes[idx] = h
            }
        }
    }

    func nextSeq() -> Int {
        seqLock.lock()
        seq &+= 1
        if seq <= 0 { seq = 1 }
        let out = seq
        seqLock.unlock()
        return out
    }

    func encodeChangedBatch(
        pixelBuffer: CVPixelBuffer,
        forceAll: Bool = false,
        maxTilePngBytes: Int = MacLosslessPatchEncoder.maxTilePngBytes,
        maxWaveTotalBytes: Int = MacLosslessPatchEncoder.maxWaveTotalBytes,
        maxEncodeAttempts: Int = Int.max,
        ultraMode: Bool = false,
        shouldAbort: (() -> Bool)? = nil
    ) -> MacLosslessBatch {
        guard CVPixelBufferGetPixelFormatType(pixelBuffer) == kCVPixelFormatType_32BGRA else {
            return MacLosslessBatch.empty
        }
        CVPixelBufferLockBaseAddress(pixelBuffer, .readOnly)
        defer { CVPixelBufferUnlockBaseAddress(pixelBuffer, .readOnly) }

        guard let basePtr = CVPixelBufferGetBaseAddress(pixelBuffer) else {
            return MacLosslessBatch.empty
        }
        let width = CVPixelBufferGetWidth(pixelBuffer)
        let height = CVPixelBufferGetHeight(pixelBuffer)
        let stride = CVPixelBufferGetBytesPerRow(pixelBuffer)
        guard width > 0, height > 0, stride >= width * 4 else {
            return MacLosslessBatch.empty
        }
        return encodeChangedBatchFromRawBgra(
            basePtr.assumingMemoryBound(to: UInt8.self),
            width: width,
            height: height,
            stride: stride,
            forceAll: forceAll,
            maxTilePngBytes: maxTilePngBytes,
            maxWaveTotalBytes: maxWaveTotalBytes,
            maxEncodeAttempts: maxEncodeAttempts,
            ultraMode: ultraMode,
            shouldAbort: shouldAbort
        )
    }

    /// 将 SCScreenshotManager 抓取的静态 4:4:4 CGImage 转为紧凑 BGRA 缓冲并执行内容分类无损瓦片编码。
    func encodeChangedBatchFromCgImage(
        _ cgImage: CGImage,
        forceAll: Bool = false,
        maxTilePngBytes: Int = MacLosslessPatchEncoder.maxTilePngBytes,
        maxWaveTotalBytes: Int = MacLosslessPatchEncoder.maxWaveTotalBytes,
        maxEncodeAttempts: Int = Int.max,
        ultraMode: Bool = false,
        shouldAbort: (() -> Bool)? = nil
    ) -> MacLosslessBatch {
        let width = cgImage.width
        let height = cgImage.height
        guard width > 0, height > 0 else {
            return MacLosslessBatch.empty
        }
        let stride = width * 4
        var bgra = Data(count: stride * height)
        let bitmapInfo = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue
        let drawn = bgra.withUnsafeMutableBytes { raw -> Bool in
            guard let ptr = raw.baseAddress,
                  let ctx = CGContext(
                      data: ptr,
                      width: width,
                      height: height,
                      bitsPerComponent: 8,
                      bytesPerRow: stride,
                      space: rgbColorSpace,
                      bitmapInfo: bitmapInfo
                  ) else { return false }
            ctx.interpolationQuality = .none
            ctx.draw(cgImage, in: CGRect(x: 0, y: 0, width: width, height: height))
            return true
        }
        guard drawn else {
            return MacLosslessBatch.empty
        }
        return bgra.withUnsafeBytes { raw in
            guard let base = raw.baseAddress?.assumingMemoryBound(to: UInt8.self) else {
                return MacLosslessBatch.empty
            }
            return encodeChangedBatchFromRawBgra(
                base,
                width: width,
                height: height,
                stride: stride,
                forceAll: forceAll,
                maxTilePngBytes: maxTilePngBytes,
                maxWaveTotalBytes: maxWaveTotalBytes,
                maxEncodeAttempts: maxEncodeAttempts,
                ultraMode: ultraMode,
                shouldAbort: shouldAbort
            )
        }
    }

    private func encodeChangedBatchFromRawBgra(
        _ rawBytes: UnsafePointer<UInt8>,
        width: Int,
        height: Int,
        stride: Int,
        forceAll: Bool,
        maxTilePngBytes: Int,
        maxWaveTotalBytes: Int,
        maxEncodeAttempts: Int,
        ultraMode: Bool,
        shouldAbort: (() -> Bool)?
    ) -> MacLosslessBatch {
        let cols = (width + Self.tileWidth - 1) / Self.tileWidth
        let rows = (height + Self.tileHeight - 1) / Self.tileHeight
        let total = cols * rows
        var resetAll = forceAll || width != lastW || height != lastH || prevHashes.count != total

        var dirty: [(idx: Int, x: Int, y: Int, w: Int, h: Int, hash: UInt64)] = []
        dirty.reserveCapacity(resetAll ? total : 8)
        // 缓存第一遍已计算的全屏指纹：若触发大面积切换升级 resetAll=true，直接复用无需重扫 33MB 像素。
        var pass1Hashes = [UInt64](repeating: 0, count: total)
        var changedExistingCount = 0
        var hasUncommittedZero = false

        for ty in 0..<rows {
            let y0 = ty * Self.tileHeight
            let th = min(Self.tileHeight, height - y0)
            for tx in 0..<cols {
                let x0 = tx * Self.tileWidth
                let tw = min(Self.tileWidth, width - x0)
                let idx = ty * cols + tx
                let h = computeTileHash(rawBytes, stride: stride, x0: x0, y0: y0, tw: tw, th: th)
                pass1Hashes[idx] = h
                if !resetAll {
                    let prev = prevHashes[idx]
                    if prev == 0 {
                        hasUncommittedZero = true
                    } else if h == prev {
                        continue
                    } else {
                        changedExistingCount += 1
                    }
                }
                dirty.append((idx, x0, y0, tw, th, h))
            }
        }

        // 大面积画面切换（如切窗口/关弹窗）自动升级为全量清空重建（wipe:true），物理清空客户端离屏缓存杜绝旧窗口残片：
        // 关键防死循环守卫：仅当上一轮全屏补丁已完全收敛（!hasUncommittedZero）且「已有历史指纹的修改块」>= 12 或占比 >= 35% 时才触发，
        // 绝不把公网 220KB 预算下尚未发完的 prevHashes==0 续传块误判为切窗，避免无限反复 wipe 重发同一批小瓦片！
        if !resetAll && !hasUncommittedZero && total > 0 && (changedExistingCount >= 12 || changedExistingCount * 100 >= total * 35) {
            resetAll = true
            dirty.removeAll(keepingCapacity: true)
            for ty in 0..<rows {
                let y0 = ty * Self.tileHeight
                let th = min(Self.tileHeight, height - y0)
                for tx in 0..<cols {
                    let x0 = tx * Self.tileWidth
                    let tw = min(Self.tileWidth, width - x0)
                    let idx = ty * cols + tx
                    dirty.append((idx, x0, y0, tw, th, pass1Hashes[idx]))
                }
            }
        }

        guard !dirty.isEmpty else {
            return MacLosslessBatch(
                tiles: [],
                eraseRects: [],
                hasMore: false,
                didResetAll: resetAll,
                width: width,
                height: height,
                gridTotal: total,
                committedEntries: []
            )
        }

        // 延迟 Base64 编码至预算筛选之后：避免 70%~85% 超预算被丢弃的瓦片白做 Base64 与堆字符串分配。
        var candidates: [(idx: Int, hash: UInt64, x: Int, y: Int, w: Int, h: Int, png: Data)] = []
        candidates.reserveCapacity(dirty.count)
        var erases: [[Int]] = []
        var committed: [(Int, UInt64)] = []
        committed.reserveCapacity(dirty.count)
        var attempts = 0
        var hasMore = false

        // 阶段一：对变化瓦片分类并编码；纯渐变/超上限块立即提交指纹并（非全量重置时）通知擦除旧缓存。
        for d in dirty {
            if shouldAbort?() == true {
                return MacLosslessBatch.empty
            }
            if attempts >= maxEncodeAttempts {
                hasMore = true
                continue
            }
            attempts += 1
            let uiClass = classifyTileForLosslessPatch(rawBytes, stride: stride, x0: d.x, y0: d.y, tw: d.w, th: d.h)
            if uiClass == 0 {
                committed.append((d.idx, d.hash))
                if !resetAll { erases.append([d.x, d.y, d.w, d.h]) }
                continue
            }
            let effectivePngCap: Int
            if uiClass == 3 {
                // 纯色/极平坦 UI 背景留白（如终端/IDE/侧边栏底色，PNG 仅 ~0.3–3KB）：以极低 8KB 上限补齐，杜绝窗口内挖出透明孤岛方块；
                // 含细微噪点抖动的平滑天空壁纸 PNG 通常 >15KB，仍会被自动拦截跳过。
                effectivePngCap = min(maxTilePngBytes, 8_192)
            } else if !ultraMode && uiClass == 1 {
                effectivePngCap = min(maxTilePngBytes, 36_000)
            } else {
                effectivePngCap = maxTilePngBytes
            }
            if let png = encodeTilePng(rawBytes, stride: stride, x0: d.x, y0: d.y, tw: d.w, th: d.h),
               png.count > 0 && png.count <= effectivePngCap {
                candidates.append((d.idx, d.hash, d.x, d.y, d.w, d.h, png))
            } else {
                committed.append((d.idx, d.hash))
                if !resetAll { erases.append([d.x, d.y, d.w, d.h]) }
            }
        }

        // 阶段二：小瓦片优先排序（文字/菜单/IDE 仅数 KB，首波毫秒级锐化），对齐 Windows LosslessPatchEncoder。
        if candidates.count > 1 {
            candidates.sort { $0.png.count < $1.png.count }
        }

        var tiles: [MacLosslessTile] = []
        tiles.reserveCapacity(candidates.count)
        var waveBytes = 0
        for c in candidates {
            if !tiles.isEmpty && waveBytes + c.png.count > maxWaveTotalBytes {
                // 超出单波预算：不提交指纹，留待下一波渐进补完。
                hasMore = true
                continue
            }
            committed.append((c.idx, c.hash))
            tiles.append(MacLosslessTile(x: c.x, y: c.y, w: c.w, h: c.h, pngBase64: c.png.base64EncodedString(), pngBytes: c.png.count))
            waveBytes += c.png.count
        }
        return MacLosslessBatch(
            tiles: tiles,
            eraseRects: erases,
            hasMore: hasMore,
            didResetAll: resetAll,
            width: width,
            height: height,
            gridTotal: total,
            committedEntries: committed
        )
    }

    /// 极速（<0.02ms）4px 采样内容分类：
    /// • 返回 0：平滑渐变/虚化壁纸（既无锐利边缘又非平坦纯色），H.264/HEVC 已无损还原，跳过无损补丁避免桌面“刷两次”；
    /// • 返回 1：低平坦度自然照片/纹理（如桌面山石/树林壁纸），仅当 PNG <= 36KB（含叠加文字/图标）时保留；
    /// • 返回 2：典型文字/代码/菜单/Dock/UI 界面（既有锐利高对比边缘，又有平坦界面背景），全额走 4:4:4 无损补丁；
    /// • 返回 3：纯色/极平坦 UI 背景留白（如终端/IDE/文档空白区，flatPairs >= 85%），以极轻 8KB 上限填平避免窗口内挖洞方块。
    private func classifyTileForLosslessPatch(_ buf: UnsafePointer<UInt8>, stride: Int, x0: Int, y0: Int, tw: Int, th: Int) -> Int {
        guard tw >= 8, th >= 8 else { return 2 }
        var sharpEdges = 0
        var flatPairs = 0
        var totalSamples = 0
        let step = 4
        var y = 0
        while y < th {
            let rowPtr = buf.advanced(by: (y0 + y) * stride + x0 * 4)
            let hasNextRow = (y + 1 < th)
            let nextRowPtr = hasNextRow ? buf.advanced(by: (y0 + y + 1) * stride + x0 * 4) : rowPtr
            var x = 0
            while x + 1 < tw {
                let o0 = x * 4
                let b0 = Int(rowPtr[o0]), g0 = Int(rowPtr[o0 + 1]), r0 = Int(rowPtr[o0 + 2])
                let b1 = Int(rowPtr[o0 + 4]), g1 = Int(rowPtr[o0 + 5]), r1 = Int(rowPtr[o0 + 6])
                let dh = abs(b0 - b1) + abs(g0 - g1) + abs(r0 - r1)
                var dv = 0
                if hasNextRow {
                    let b2 = Int(nextRowPtr[o0]), g2 = Int(nextRowPtr[o0 + 1]), r2 = Int(nextRowPtr[o0 + 2])
                    dv = abs(b0 - b2) + abs(g0 - g2) + abs(r0 - r2)
                }
                if dh >= 48 || dv >= 48 {
                    sharpEdges += 1
                } else if dh <= 3 && (!hasNextRow || dv <= 3) {
                    flatPairs += 1
                }
                totalSamples += 1
                x += step
            }
            y += step
        }
        let samples = max(1, totalSamples)
        if sharpEdges * 160 < samples {
            // 纯色/极平坦 UI 留白（如深色终端、代码编辑区空白）走极轻 8KB 上限补齐，彻底杜绝周边文字瓦片围出的 256×256 方洞。
            return (flatPairs * 100 >= samples * 85) ? 3 : 0
        }
        // 既有清晰高对比边缘、又有平坦界面背景（>= 12%）：典型文字/菜单/代码/工具栏/图标，全额补丁。
        if flatPairs * 100 >= samples * 12 { return 2 }
        // 高噪点照片纹理（几乎无平坦底色）：仅当压缩体积极小时保留，避免壁纸刷屏。
        return 1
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
    case mediaMicAudioChunk = 0x54
}

final class MacP2pPacketCipher {
    let sessionId: UInt32
    private let key: SymmetricKey
    private let aadData: Data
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
        var sidBE = sessionId.bigEndian
        self.aadData = withUnsafeBytes(of: &sidBE) { Data($0) }
    }

    func encrypt(_ plaintext: Data) -> Data? {
        lock.lock()
        sendSeq &+= 1
        let seq = sendSeq
        lock.unlock()

        var nonceBytes = Data(capacity: 12)
        nonceBytes.append(contentsOf: sendPrefix)
        var seqBE = seq.bigEndian
        withUnsafeBytes(of: &seqBE) { nonceBytes.append(contentsOf: $0) }

        guard let nonce = try? AES.GCM.Nonce(data: nonceBytes),
              let sealed = try? AES.GCM.seal(plaintext, using: key, nonce: nonce, authenticating: aadData) else { return nil }

        var out = Data(capacity: 16 + sealed.ciphertext.count + 16)
        out.append(aadData)
        out.append(nonceBytes)
        out.append(sealed.ciphertext)
        out.append(sealed.tag)
        return out
    }

    func decrypt(_ datagram: Data) -> Data? {
        guard datagram.count >= 32 else { return nil }
        let s = datagram.startIndex
        let e = datagram.endIndex
        var sidBE: UInt32 = 0
        _ = withUnsafeMutableBytes(of: &sidBE) { datagram.copyBytes(to: $0, from: s..<(s + 4)) }
        guard UInt32(bigEndian: sidBE) == sessionId else { return nil }
        guard datagram[s + 4] == expectedRecvPrefix[0],
              datagram[s + 5] == expectedRecvPrefix[1],
              datagram[s + 6] == expectedRecvPrefix[2],
              datagram[s + 7] == expectedRecvPrefix[3] else { return nil }

        var seqBE: UInt64 = 0
        _ = withUnsafeMutableBytes(of: &seqBE) { datagram.copyBytes(to: $0, from: (s + 8)..<(s + 16)) }
        let seq = UInt64(bigEndian: seqBE)
        guard seq != 0, isReplayAcceptable(seq) else { return nil }

        // 使用零拷贝 Data 切片，消除每包 4 次 .subdata() 堆分配与拷贝。
        let aad = datagram[s..<(s + 4)]
        let nonceData = datagram[(s + 4)..<(s + 16)]
        let ct = datagram[(s + 16)..<(e - 16)]
        let tag = datagram[(e - 16)..<e]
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

    static func buildRelayHeader(sessionId: UInt32, relayToken: Data) -> Data {
        var macInput = Data([0x52, 0x46, 0x52, 0x31]) // "RFR1"
        var sidBE = sessionId.bigEndian
        withUnsafeBytes(of: &sidBE) { macInput.append(contentsOf: $0) }
        let mac = HMAC<SHA256>.authenticationCode(for: macInput, using: SymmetricKey(data: relayToken))
        var header = Data(capacity: 24)
        header.append(macInput)
        header.append(contentsOf: Data(mac).prefix(16))
        return header
    }

    static func wrapRelayWithHeader(_ relayHeader24: Data, encrypted: Data) -> Data {
        var out = Data(capacity: 24 + encrypted.count)
        out.append(relayHeader24)
        out.append(encrypted)
        return out
    }

    static func wrapRelay(sessionId: UInt32, relayToken: Data, encrypted: Data) -> Data {
        return wrapRelayWithHeader(buildRelayHeader(sessionId: sessionId, relayToken: relayToken), encrypted: encrypted)
    }

    static func unwrapRelay(_ packet: Data, expectedSessionId: UInt32) -> Data? {
        guard packet.count >= 24 + 32 else { return nil }
        let s = packet.startIndex
        guard packet[s] == 0x52, packet[s + 1] == 0x46, packet[s + 2] == 0x52, packet[s + 3] == 0x31 else { return nil }
        var sidBE: UInt32 = 0
        _ = withUnsafeMutableBytes(of: &sidBE) { packet.copyBytes(to: $0, from: (s + 4)..<(s + 8)) }
        guard UInt32(bigEndian: sidBE) == expectedSessionId else { return nil }
        return packet[(s + 24)..<packet.endIndex]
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
                    let srcPtr = base.advanced(by: offset)
                    xorBufs[g].withUnsafeMutableBytes { dstRaw in
                        guard let dstPtr = dstRaw.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return }
                        var b = 0
                        while b + 8 <= len {
                            var dv: UInt64 = 0
                            var sv: UInt64 = 0
                            memcpy(&dv, dstPtr.advanced(by: b), 8)
                            memcpy(&sv, srcPtr.advanced(by: b), 8)
                            var xv = dv ^ sv
                            memcpy(dstPtr.advanced(by: b), &xv, 8)
                            b += 8
                        }
                        while b < len {
                            dstPtr[b] ^= srcPtr[b]
                            b += 1
                        }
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

    func toSockAddr4() -> sockaddr_in? {
        guard !ip.contains(":") else { return nil }
        var sa = sockaddr_in()
        sa.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        sa.sin_family = sa_family_t(AF_INET)
        sa.sin_port = port.bigEndian
        if inet_pton(AF_INET, ip, &sa.sin_addr) == 1 { return sa }
        return nil
    }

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
    // Darwin XNU <netinet/in.h>: #define IP_BOUND_IF 25
    // Darwin XNU <netinet6/in6.h>: #define IPV6_BOUND_IF 125
    private static let kDarwinIpBoundIf: Int32 = 25
    private static let kDarwinIpv6BoundIf: Int32 = 125
    // Darwin XNU <sys/socket.h>: #define SO_NET_SERVICE_TYPE 0x1116, NET_SERVICE_TYPE_VI = 6 (Interactive Video WMM QoS)
    private static let kDarwinSoNetServiceType: Int32 = 0x1116
    private static let kDarwinNetServiceTypeVi: Int32 = 6

    private static func applyInteractiveVideoQos(_ fd: Int32, isIpv4: Bool) {
        var svcType: Int32 = kDarwinNetServiceTypeVi
        setsockopt(fd, SOL_SOCKET, kDarwinSoNetServiceType, &svcType, socklen_t(MemoryLayout<Int32>.size))
        if isIpv4 {
            var tos: Int32 = 0x80 // DSCP CS4 Interactive Video
            setsockopt(fd, IPPROTO_IP, IP_TOS, &tos, socklen_t(MemoryLayout<Int32>.size))
        }
    }

    static func createDualStackSocket() -> Int32 {
        let fd = socket(AF_INET6, SOCK_DGRAM, 0)
        guard fd >= 0 else { return -1 }
        var v6Only: Int32 = 0
        setsockopt(fd, IPPROTO_IPV6, IPV6_V6ONLY, &v6Only, socklen_t(MemoryLayout<Int32>.size))
        var sndBuf: Int32 = 4 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &sndBuf, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 4 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))
        applyInteractiveVideoQos(fd, isIpv4: false)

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

    /// 创建绑定到指定物理网卡（IPV6_BOUND_IF + IP_BOUND_IF）的 IPv4/IPv6 双栈 UDP 套接字：
    /// 既彻底绕开 macOS 上 Clash / Surge / VPN 的 utun 虚拟网关，又完整保留物理网卡 en* 的全球单播 IPv6 直连能力（对齐 Windows 双栈行为）！
    static func createBoundDualStackSocket(ifaceName: String) -> Int32 {
        let fd = socket(AF_INET6, SOCK_DGRAM, 0)
        guard fd >= 0 else { return -1 }
        var v6Only: Int32 = 0
        setsockopt(fd, IPPROTO_IPV6, IPV6_V6ONLY, &v6Only, socklen_t(MemoryLayout<Int32>.size))

        var ifIdx = if_nametoindex(ifaceName)
        if ifIdx == 0 || setsockopt(fd, IPPROTO_IPV6, kDarwinIpv6BoundIf, &ifIdx, socklen_t(MemoryLayout<UInt32>.size)) != 0 {
            close(fd)
            return -1
        }
        // XNU inpcb 共享 inp_boundifp，同时尽力设置 IP_BOUND_IF 保证 IPv4-mapped 出站同样严格锁定物理 en* 网卡。
        _ = setsockopt(fd, IPPROTO_IP, kDarwinIpBoundIf, &ifIdx, socklen_t(MemoryLayout<UInt32>.size))

        var sndBuf: Int32 = 4 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &sndBuf, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 4 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))
        applyInteractiveVideoQos(fd, isIpv4: false)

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

    /// 创建绑定到指定物理网卡（IP_BOUND_IF + 物理局域网 IP）的纯 IPv4 UDP 套接字（双栈绑定失败时的兜底）。
    static func createBoundIpv4Socket(ifaceName: String, localIp: String) -> Int32 {
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return -1 }

        var ifIdx = if_nametoindex(ifaceName)
        if ifIdx == 0 || setsockopt(fd, IPPROTO_IP, kDarwinIpBoundIf, &ifIdx, socklen_t(MemoryLayout<UInt32>.size)) != 0 {
            close(fd)
            return -1
        }
        var sndBuf: Int32 = 4 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &sndBuf, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 4 * 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))
        applyInteractiveVideoQos(fd, isIpv4: true)

        var bindAddr = sockaddr_in()
        bindAddr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        bindAddr.sin_family = sa_family_t(AF_INET)
        bindAddr.sin_port = 0
        guard inet_pton(AF_INET, localIp, &bindAddr.sin_addr) == 1 else {
            close(fd)
            return -1
        }
        let ok = withUnsafePointer(to: &bindAddr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if ok != 0 {
            close(fd)
            return -1
        }
        return fd
    }

    static func isIpv4Socket(_ fd: Int32) -> Bool {
        var st = sockaddr_storage()
        var len = socklen_t(MemoryLayout<sockaddr_storage>.size)
        let ok = withUnsafeMutablePointer(to: &st) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                getsockname(fd, $0, &len)
            }
        }
        return ok == 0 && st.ss_family == sa_family_t(AF_INET)
    }

    static func localPort(of fd: Int32) -> UInt16 {
        var st = sockaddr_storage()
        var len = socklen_t(MemoryLayout<sockaddr_storage>.size)
        let ok = withUnsafeMutablePointer(to: &st) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                getsockname(fd, $0, &len)
            }
        }
        guard ok == 0 else { return 0 }
        if st.ss_family == sa_family_t(AF_INET) {
            return withUnsafePointer(to: &st) {
                $0.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt16(bigEndian: $0.pointee.sin_port) }
            }
        }
        if st.ss_family == sa_family_t(AF_INET6) {
            return withUnsafePointer(to: &st) {
                $0.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { UInt16(bigEndian: $0.pointee.sin6_port) }
            }
        }
        return 0
    }

    @discardableResult
    static func sendToCachedAddr(_ fd: Int32, data: Data, sa4: sockaddr_in?, sa6: sockaddr_in6?) -> Bool {
        if var s4 = sa4 {
            return data.withUnsafeBytes { raw in
                withUnsafePointer(to: &s4) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { saPtr in
                        for attempt in 0..<4 {
                            let sent = sendto(fd, raw.baseAddress, data.count, 0, saPtr, socklen_t(MemoryLayout<sockaddr_in>.size))
                            if sent == data.count { return true }
                            if errno == ENOBUFS || errno == EAGAIN || errno == EWOULDBLOCK {
                                if attempt < 3 { usleep(UInt32(150 * (attempt + 1))) }
                                continue
                            }
                            return false
                        }
                        return false
                    }
                }
            }
        }
        if var s6 = sa6 {
            return data.withUnsafeBytes { raw in
                withUnsafePointer(to: &s6) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { saPtr in
                        for attempt in 0..<4 {
                            let sent = sendto(fd, raw.baseAddress, data.count, 0, saPtr, socklen_t(MemoryLayout<sockaddr_in6>.size))
                            if sent == data.count { return true }
                            if errno == ENOBUFS || errno == EAGAIN || errno == EWOULDBLOCK {
                                if attempt < 3 { usleep(UInt32(150 * (attempt + 1))) }
                                continue
                            }
                            return false
                        }
                        return false
                    }
                }
            }
        }
        return false
    }

    @discardableResult
    static func send(_ fd: Int32, data: Data, to endpoint: MacUdpEndpoint, ipv4Only: Bool? = nil) -> Bool {
        let useV4 = ipv4Only ?? isIpv4Socket(fd)
        if useV4 {
            guard var sa = endpoint.toSockAddr4() else { return false }
            return data.withUnsafeBytes { raw in
                withUnsafePointer(to: &sa) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { saPtr in
                        for attempt in 0..<4 {
                            let sent = sendto(fd, raw.baseAddress, data.count, 0, saPtr, socklen_t(MemoryLayout<sockaddr_in>.size))
                            if sent == data.count { return true }
                            if errno == ENOBUFS || errno == EAGAIN || errno == EWOULDBLOCK {
                                if attempt < 3 { usleep(UInt32(150 * (attempt + 1))) }
                                continue
                            }
                            return false
                        }
                        return false
                    }
                }
            }
        }
        guard var sa = endpoint.toSockAddr6() else { return false }
        return data.withUnsafeBytes { raw in
            withUnsafePointer(to: &sa) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { saPtr in
                    for attempt in 0..<4 {
                        let sent = sendto(fd, raw.baseAddress, data.count, 0, saPtr, socklen_t(MemoryLayout<sockaddr_in6>.size))
                        if sent == data.count { return true }
                        if errno == ENOBUFS || errno == EAGAIN || errno == EWOULDBLOCK {
                            if attempt < 3 { usleep(UInt32(150 * (attempt + 1))) }
                            continue
                        }
                        return false
                    }
                    return false
                }
            }
        }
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
                    let ip = String(cString: buf)
                    // 过滤 Clash/Surge 等虚拟 TUN 代理返回的 Fake-IP（198.18.0.0/15），
                    // 避免绑定物理口 en0 后把 STUN 发进黑洞白白干等 900ms 才进 UPnP/内网直连。
                    if !ip.hasPrefix("198.18.") && !ip.hasPrefix("198.19.") {
                        return ip
                    }
                }
            }
            cur = node.pointee.ai_next
        }
        return nil
    }
}

struct MacStunGatherResult {
    let natType: String
    let rawStunNatType: String
    let rawStunPort: Int
    let upnpMappedPort: Int?
    let mappedIp: String?
    let mappedPort: Int
    let alternatePort: Int?
    let portStride: Int?
    let hasGlobalIpv6: Bool
    let candidates: [MacP2pCandidate]
}

enum MacUpnpNatPmpMapper {
    static func isPrivateOrCgnatIpv4(_ ip: String) -> Bool {
        let parts = ip.split(separator: ".").compactMap { Int($0) }
        guard parts.count == 4 else { return true }
        let a = parts[0], b = parts[1]
        if a == 0 || a == 10 || a == 127 { return true }
        if a == 100 && b >= 64 && b <= 127 { return true } // RFC 6598 CGNAT
        if a == 169 && b == 254 { return true }
        if a == 172 && b >= 16 && b <= 31 { return true }
        if a == 192 && b == 168 { return true }
        return false
    }

    static func tryMapUdpPort(localPort: Int, leaseSeconds: Int = 3600) -> (ip: String, port: Int, proto: String)? {
        guard localPort >= 1 && localPort <= 65535 else { return nil }
        guard let net = findDefaultIpv4AndGateway() else { return nil }

        let lock = NSLock()
        var winner: (ip: String, port: Int, proto: String)? = nil
        let sema = DispatchSemaphore(value: 0)

        if let gw = net.gatewayIp {
            DispatchQueue.global(qos: .userInteractive).async {
                if let m = tryNatPmp(localIp: net.localIp, gatewayIp: gw, localPort: localPort, leaseSeconds: leaseSeconds) {
                    lock.lock()
                    let first = (winner == nil)
                    if first { winner = (m.ip, m.port, "NAT-PMP") }
                    lock.unlock()
                    if first { sema.signal() }
                }
            }
        }

        DispatchQueue.global(qos: .userInteractive).async {
            if let m = tryUpnpIgd(localIp: net.localIp, localPort: localPort, leaseSeconds: leaseSeconds) {
                lock.lock()
                let first = (winner == nil)
                if first { winner = (m.ip, m.port, "UPnP") }
                lock.unlock()
                if first { sema.signal() }
            }
        }

        _ = sema.wait(timeout: .now() + .milliseconds(750))
        lock.lock()
        let out = winner
        lock.unlock()
        return out
    }

    private static func isIpv4Literal(_ s: String) -> Bool {
        var addr = in_addr()
        return inet_pton(AF_INET, s, &addr) == 1
    }

    private static func findPhysicalGatewayViaNetstat() -> (gatewayIp: String, iface: String)? {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/sbin/netstat")
        proc.arguments = ["-rn", "-f", "inet"]
        let pipe = Pipe()
        proc.standardOutput = pipe
        proc.standardError = FileHandle.nullDevice
        guard (try? proc.run()) != nil else { return nil }
        // 必须先读空管道再 waitUntilExit，防止 utun/VPN 路由表超过 64 KB 管道缓冲导致永久死锁。
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        proc.waitUntilExit()
        guard let text = String(data: data, encoding: .utf8) else { return nil }
        for line in text.split(separator: "\n") {
            let cols = line.split(whereSeparator: { $0 == " " || $0 == "\t" }).map(String.init)
            guard cols.count >= 4, cols[0] == "default" else { continue }
            let gw = cols[1]
            let iface = cols[3]
            if iface.hasPrefix("en"), isIpv4Literal(gw) {
                return (gw, iface)
            }
        }
        return nil
    }

    static func findDefaultIpv4AndGateway() -> (localIp: String, gatewayIp: String?, iface: String?, defaultRouteIsVirtual: Bool)? {
        var gwIp: String? = nil
        var gwIface: String? = nil

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/sbin/route")
        proc.arguments = ["-n", "get", "default"]
        let pipe = Pipe()
        proc.standardOutput = pipe
        proc.standardError = FileHandle.nullDevice
        if (try? proc.run()) != nil {
            let data = pipe.fileHandleForReading.readDataToEndOfFile()
            proc.waitUntilExit()
            if let text = String(data: data, encoding: .utf8) {
                for line in text.split(separator: "\n") {
                    let t = line.trimmingCharacters(in: .whitespaces)
                    if t.hasPrefix("gateway:") {
                        gwIp = t.dropFirst("gateway:".count).trimmingCharacters(in: .whitespaces)
                    } else if t.hasPrefix("interface:") {
                        gwIface = t.dropFirst("interface:".count).trimmingCharacters(in: .whitespaces)
                    }
                }
            }
        }

        // 若本机开启了 Clash / Surge / VPN 的 utun 虚拟网关，default route 往往指向 link# 或 198.18.x.x；
        // 回退读取物理网卡 en* 的真实路由器网关，确保 NAT-PMP / UPnP 仍能直达物理路由器。
        let routeIsVirtual = (gwIface?.hasPrefix("utun") == true) || (gwIface?.hasPrefix("ppp") == true) || (gwIp.map { !isIpv4Literal($0) } ?? true)
        if routeIsVirtual, let phys = findPhysicalGatewayViaNetstat() {
            gwIp = phys.gatewayIp
            gwIface = phys.iface
        }

        var fallbackIp: String? = nil
        var fallbackIface: String? = nil
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        if getifaddrs(&ifaddr) == 0, let head = ifaddr {
            defer { freeifaddrs(head) }
            var ptr: UnsafeMutablePointer<ifaddrs>? = head
            while let ifa = ptr {
                let flags = Int32(ifa.pointee.ifa_flags)
                if (flags & IFF_UP) != 0 && (flags & IFF_LOOPBACK) == 0,
                   let sa = ifa.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) {
                    let name = String(cString: ifa.pointee.ifa_name)
                    var addr = UnsafeRawPointer(sa).assumingMemoryBound(to: sockaddr_in.self).pointee.sin_addr
                    var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                    if inet_ntop(AF_INET, &addr, &buf, socklen_t(buf.count)) != nil {
                        let ip = String(cString: buf)
                        if !ip.hasPrefix("169.254.") {
                            if let wantIf = gwIface, wantIf == name {
                                return (ip, gwIp, name, routeIsVirtual)
                            }
                            if fallbackIp == nil && name.hasPrefix("en") {
                                fallbackIp = ip
                                fallbackIface = name
                            }
                        }
                    }
                }
                ptr = ifa.pointee.ifa_next
            }
        }
        if let ip = fallbackIp { return (ip, gwIp, fallbackIface, routeIsVirtual) }
        return nil
    }

    private static func tryNatPmp(localIp: String, gatewayIp: String, localPort: Int, leaseSeconds: Int) -> (ip: String, port: Int)? {
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }
        var tv = timeval(tv_sec: 0, tv_usec: 200_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        // 显式绑定到物理局域网网卡 IP，防止开启 utun/VPN 时 NAT-PMP 包误入虚拟隧道。
        var bindAddr = sockaddr_in()
        bindAddr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        bindAddr.sin_family = sa_family_t(AF_INET)
        bindAddr.sin_port = 0
        if inet_pton(AF_INET, localIp, &bindAddr.sin_addr) == 1 {
            _ = withUnsafePointer(to: &bindAddr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }

        var gw = sockaddr_in()
        gw.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        gw.sin_family = sa_family_t(AF_INET)
        gw.sin_port = UInt16(5351).bigEndian
        guard inet_pton(AF_INET, gatewayIp, &gw.sin_addr) == 1 else { return nil }

        func sendAndRecv(_ payload: [UInt8]) -> [UInt8]? {
            for _ in 0..<2 {
                let sent = payload.withUnsafeBytes { raw in
                    withUnsafePointer(to: &gw) {
                        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                            sendto(fd, raw.baseAddress, payload.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                        }
                    }
                }
                guard sent == payload.count else { return nil }
                var buf = [UInt8](repeating: 0, count: 64)
                let n = recv(fd, &buf, buf.count, 0)
                if n > 0 { return Array(buf[0..<n]) }
            }
            return nil
        }

        // Opcode 0: query external IPv4
        guard let r1 = sendAndRecv([0, 0]), r1.count >= 12, r1[0] == 0, r1[1] == 128,
              r1[2] == 0, r1[3] == 0 else { return nil }
        let extIp = "\(r1[8]).\(r1[9]).\(r1[10]).\(r1[11])"
        guard !isPrivateOrCgnatIpv4(extIp) else { return nil }

        // Opcode 1: map UDP port
        let lease = UInt32(max(60, min(7200, leaseSeconds)))
        let p = UInt16(localPort)
        let req: [UInt8] = [
            0, 1, 0, 0,
            UInt8((p >> 8) & 0xFF), UInt8(p & 0xFF),
            UInt8((p >> 8) & 0xFF), UInt8(p & 0xFF),
            UInt8((lease >> 24) & 0xFF), UInt8((lease >> 16) & 0xFF),
            UInt8((lease >> 8) & 0xFF), UInt8(lease & 0xFF)
        ]
        guard let r2 = sendAndRecv(req), r2.count >= 16, r2[0] == 0, r2[1] == 129,
              r2[2] == 0, r2[3] == 0 else { return nil }
        let extPort = (Int(r2[10]) << 8) | Int(r2[11])
        guard extPort > 0 else { return nil }
        return (extIp, extPort)
    }

    private static func tryUpnpIgd(localIp: String, localPort: Int, leaseSeconds: Int) -> (ip: String, port: Int)? {
        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }
        var tv = timeval(tv_sec: 0, tv_usec: 180_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var bindAddr = sockaddr_in()
        bindAddr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        bindAddr.sin_family = sa_family_t(AF_INET)
        bindAddr.sin_port = 0
        guard inet_pton(AF_INET, localIp, &bindAddr.sin_addr) == 1 else { return nil }
        _ = withUnsafePointer(to: &bindAddr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        // macOS BSD 内核必须显式设置 IP_MULTICAST_IF，否则多网卡/Wi-Fi+以太网下 SSDP 组播可能走错接口。
        var mcastIf = bindAddr.sin_addr
        setsockopt(fd, IPPROTO_IP, IP_MULTICAST_IF, &mcastIf, socklen_t(MemoryLayout<in_addr>.size))

        var mcast = sockaddr_in()
        mcast.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        mcast.sin_family = sa_family_t(AF_INET)
        mcast.sin_port = UInt16(1900).bigEndian
        _ = inet_pton(AF_INET, "239.255.255.250", &mcast.sin_addr)

        let msearch = "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n"
        let reqData = Data(msearch.utf8)
        _ = reqData.withUnsafeBytes { raw in
            withUnsafePointer(to: &mcast) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    sendto(fd, raw.baseAddress, reqData.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }

        var locationStr: String? = nil
        var buf = [UInt8](repeating: 0, count: 2048)
        let ssdpDeadline = DispatchTime.now().uptimeNanoseconds + 320_000_000
        while DispatchTime.now().uptimeNanoseconds < ssdpDeadline && locationStr == nil {
            let n = recv(fd, &buf, buf.count, 0)
            if n <= 0 { break }
            guard let respText = String(bytes: buf[0..<n], encoding: .utf8) else { continue }
            for line in respText.components(separatedBy: "\r\n") {
                if line.lowercased().hasPrefix("location:") {
                    let candidate = line.dropFirst("location:".count).trimmingCharacters(in: .whitespacesAndNewlines)
                    if !candidate.isEmpty {
                        locationStr = candidate
                        break
                    }
                }
            }
        }
        guard let loc = locationStr, let descUrl = URL(string: loc),
              let xml = httpSyncDirect(url: descUrl, method: "GET", headers: [:], body: nil, timeoutSec: 0.35) else { return nil }

        guard let (serviceType, controlPath) = parseWanService(xml: xml),
              let controlUrl = URL(string: controlPath, relativeTo: descUrl) else { return nil }

        guard let extResp = soapCall(url: controlUrl, serviceType: serviceType, action: "GetExternalIPAddress", innerXml: "<u:GetExternalIPAddress xmlns:u=\"\(serviceType)\"/>"),
              let extIp = extractXmlTag(extResp, tag: "NewExternalIPAddress"),
              !isPrivateOrCgnatIpv4(extIp) else { return nil }

        let lease = max(60, min(7200, leaseSeconds))
        let addInner = "<u:AddPortMapping xmlns:u=\"\(serviceType)\"><NewRemoteHost></NewRemoteHost><NewExternalPort>\(localPort)</NewExternalPort><NewProtocol>UDP</NewProtocol><NewInternalPort>\(localPort)</NewInternalPort><NewInternalClient>\(localIp)</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>RemoteFlow P2P</NewPortMappingDescription><NewLeaseDuration>\(lease)</NewLeaseDuration></u:AddPortMapping>"
        guard soapCall(url: controlUrl, serviceType: serviceType, action: "AddPortMapping", innerXml: addInner) != nil else { return nil }
        return (extIp, localPort)
    }

    private static func parseWanService(xml: String) -> (String, String)? {
        var searchStart = xml.startIndex
        while let s = xml.range(of: "<service", options: .caseInsensitive, range: searchStart..<xml.endIndex),
              let e = xml.range(of: "</service>", options: .caseInsensitive, range: s.upperBound..<xml.endIndex) {
            let sub = String(xml[s.lowerBound..<e.upperBound])
            searchStart = e.upperBound
            guard let st = extractXmlTag(sub, tag: "serviceType"),
                  (st.range(of: "WANIPConnection", options: .caseInsensitive) != nil || st.range(of: "WANPPPConnection", options: .caseInsensitive) != nil),
                  let ctrl = extractXmlTag(sub, tag: "controlURL"), !ctrl.isEmpty else { continue }
            return (st, ctrl)
        }
        return nil
    }

    private static func extractXmlTag(_ xml: String, tag: String) -> String? {
        guard let s = xml.range(of: "<\(tag)>", options: .caseInsensitive),
              let e = xml.range(of: "</\(tag)>", options: .caseInsensitive, range: s.upperBound..<xml.endIndex) else { return nil }
        return String(xml[s.upperBound..<e.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func soapCall(url: URL, serviceType: String, action: String, innerXml: String) -> String? {
        let env = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>\(innerXml)</s:Body></s:Envelope>"
        return httpSyncDirect(url: url, method: "POST", headers: [
            "Content-Type": "text/xml; charset=\"utf-8\"",
            "SOAPACTION": "\"\(serviceType)#\(action)\""
        ], body: Data(env.utf8), timeoutSec: 0.35)
    }

    /// 直连本地路由器控制 URL（显式清空代理配置，避免 macOS 系统代理劫持局域网 UPnP SOAP 请求）。
    private static func httpSyncDirect(url: URL, method: String, headers: [String: String], body: Data?, timeoutSec: TimeInterval) -> String? {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.connectionProxyDictionary = [:]
        cfg.timeoutIntervalForRequest = timeoutSec
        cfg.timeoutIntervalForResource = timeoutSec
        let session = URLSession(configuration: cfg)
        defer { session.invalidateAndCancel() }

        var req = URLRequest(url: url, timeoutInterval: timeoutSec)
        req.httpMethod = method
        for (k, v) in headers { req.setValue(v, forHTTPHeaderField: k) }
        req.httpBody = body
        let sema = DispatchSemaphore(value: 0)
        var result: String? = nil
        session.dataTask(with: req) { data, resp, _ in
            if let http = resp as? HTTPURLResponse, http.statusCode >= 200 && http.statusCode < 300, let d = data {
                result = String(data: d, encoding: .utf8)
            }
            sema.signal()
        }.resume()
        _ = sema.wait(timeout: .now() + timeoutSec + 0.05)
        return result
    }
}

enum MacStunClient {
    // 与 Windows 端对齐：国内低延迟 STUN 节点优先，避免海外节点经代理分流导致同出口 IP 不一致被误判为 Symmetric NAT。
    private static let defaultServers: [(String, UInt16)] = [
        ("stun.miwifi.com", 3478),
        ("stun.qq.com", 3478),
        ("stun.chat.bilibili.com", 3478),
        ("stun.cloudflare.com", 3478),
        ("stun.syncthing.net", 3478),
        ("stun.hot-chilli.net", 3478),
        ("stun.l.google.com", 19302),
    ]

    static func gather(fd: Int32, customServers: String? = nil) -> MacStunGatherResult {
        let localPort = Int(MacUdpSocketHelper.localPort(of: fd))
        let ipv4Only = MacUdpSocketHelper.isIpv4Socket(fd)
        var candidates: [MacP2pCandidate] = []
        var seen = Set<String>()
        var hasGlobalV6 = false

        // 1. Enumerate local LAN IPv4 & global IPv6 addresses (physical en* prioritized over virtual/VPN utun/bridge)
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        if getifaddrs(&ifaddr) == 0, let head = ifaddr {
            defer { freeifaddrs(head) }
            var ptr: UnsafeMutablePointer<ifaddrs>? = head
            while let ifa = ptr {
                let flags = Int32(ifa.pointee.ifa_flags)
                if (flags & IFF_UP) != 0 && (flags & IFF_LOOPBACK) == 0, let sa = ifa.pointee.ifa_addr {
                    let ifName = String(cString: ifa.pointee.ifa_name)
                    let isVirt = ifName.hasPrefix("utun") || ifName.hasPrefix("awdl") || ifName.hasPrefix("llw") || ifName.hasPrefix("bridge") || ifName.hasPrefix("anpi")
                    if sa.pointee.sa_family == UInt8(AF_INET) {
                        var addr = UnsafeRawPointer(sa).assumingMemoryBound(to: sockaddr_in.self).pointee.sin_addr
                        var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                        if inet_ntop(AF_INET, &addr, &buf, socklen_t(buf.count)) != nil {
                            let ip = String(cString: buf)
                            if !ip.hasPrefix("169.254.") && seen.insert("\(ip):\(localPort)").inserted {
                                candidates.append(MacP2pCandidate(type: "Lan", ip: ip, port: localPort, priority: isVirt ? 400 : 1000))
                            }
                        }
                    } else if !ipv4Only && sa.pointee.sa_family == UInt8(AF_INET6) {
                        var addr = UnsafeRawPointer(sa).assumingMemoryBound(to: sockaddr_in6.self).pointee.sin6_addr
                        var buf = [CChar](repeating: 0, count: Int(INET6_ADDRSTRLEN))
                        if inet_ntop(AF_INET6, &addr, &buf, socklen_t(buf.count)) != nil {
                            let ip = String(cString: buf)
                            let low = ip.lowercased()
                            if !low.hasPrefix("fe80") && !low.hasPrefix("fc") && !low.hasPrefix("fd") && !low.hasPrefix("::ffff:") && ip != "::1" && !isVirt {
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

        // 2. Concurrent UPnP / NAT-PMP Port Mapping (runs in parallel with STUN within 450ms budget)
        let upnpLock = NSLock()
        var upnpResult: (ip: String, port: Int, proto: String)? = nil
        let upnpGroup = DispatchGroup()
        if localPort > 0 {
            upnpGroup.enter()
            DispatchQueue.global(qos: .userInteractive).async {
                let mapped = MacUpnpNatPmpMapper.tryMapUdpPort(localPort: localPort)
                upnpLock.lock()
                upnpResult = mapped
                upnpLock.unlock()
                upnpGroup.leave()
            }
        }

        // 3. Concurrent Multi-Server RFC 5389 STUN Binding Probes (same-external-IP grouping prevents split-proxy false Symmetric)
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

        let probeList = Array(servers.prefix(5))
        var resolvedEps = [MacUdpEndpoint?](repeating: nil, count: probeList.count)
        let dnsGroup = DispatchGroup()
        let dnsLock = NSLock()
        for (idx, item) in probeList.enumerated() {
            dnsGroup.enter()
            DispatchQueue.global(qos: .userInteractive).async {
                if let ip = MacUdpSocketHelper.resolveHost(item.0) {
                    dnsLock.lock()
                    resolvedEps[idx] = MacUdpEndpoint(ip: ip, port: item.1)
                    dnsLock.unlock()
                }
                dnsGroup.leave()
            }
        }
        _ = dnsGroup.wait(timeout: .now() + .milliseconds(700))
        dnsLock.lock()
        let resolvedSnap = resolvedEps
        dnsLock.unlock()

        var pending: [(idx: Int, ep: MacUdpEndpoint, txId: Data, req: Data)] = resolvedSnap.enumerated().compactMap { idx, epOpt in
            guard let ep = epOpt else { return nil }
            var txId = Data(count: 12)
            _ = txId.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, 12, $0.baseAddress!) }
            var req = Data([0x00, 0x01, 0x00, 0x00, 0x21, 0x12, 0xA4, 0x42])
            req.append(txId)
            return (idx, ep, txId, req)
        }
        // 当系统 DNS 被 Clash/Surge Fake-IP 全部劫持导致域名 STUN 为空时，启用公开任播 IPv4 STUN 兜底探测，
        // 确保物理网卡 en* 仍能拿到真实 ServerReflexive 公网映射端口与 NAT 类型！
        if pending.isEmpty {
            let fallbackLiterals: [(String, UInt16)] = [
                ("162.159.207.0", 3478),
                ("74.125.250.129", 19302),
                ("142.250.21.127", 19302),
            ]
            for (fIdx, item) in fallbackLiterals.enumerated() {
                var txId = Data(count: 12)
                _ = txId.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, 12, $0.baseAddress!) }
                var req = Data([0x00, 0x01, 0x00, 0x00, 0x21, 0x12, 0xA4, 0x42])
                req.append(txId)
                pending.append((100 + fIdx, MacUdpEndpoint(ip: item.0, port: item.1), txId, req))
            }
        }

        var responses: [(order: Int, serverIp: String, ip: String, port: Int)] = []
        if !pending.isEmpty {
            for p in pending { MacUdpSocketHelper.send(fd, data: p.req, to: p.ep) }

            var tv = timeval(tv_sec: 0, tv_usec: 180_000)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
            defer {
                var zeroTv = timeval(tv_sec: 0, tv_usec: 0)
                setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &zeroTv, socklen_t(MemoryLayout<timeval>.size))
            }

            let startNs = DispatchTime.now().uptimeNanoseconds
            let deadlineNs = startNs + 900_000_000
            var retried = false
            var seenOrders = Set<Int>()
            var buf = [UInt8](repeating: 0, count: 1024)

            func hasTwoSameIp() -> Bool {
                var counts: [String: Int] = [:]
                for r in responses {
                    counts[r.ip, default: 0] += 1
                    if counts[r.ip, default: 0] >= 2 { return true }
                }
                return false
            }

            while DispatchTime.now().uptimeNanoseconds < deadlineNs && !hasTwoSameIp() {
                let nowNs = DispatchTime.now().uptimeNanoseconds
                if !retried && (nowNs - startNs) >= 350_000_000 {
                    retried = true
                    for p in pending where !seenOrders.contains(p.idx) {
                        MacUdpSocketHelper.send(fd, data: p.req, to: p.ep)
                    }
                }
                var from = sockaddr_storage()
                var fromLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
                let n = withUnsafeMutablePointer(to: &from) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        recvfrom(fd, &buf, buf.count, 0, $0, &fromLen)
                    }
                }
                if n >= 20, buf[0] == 0x01, buf[1] == 0x01 {
                    let rxTx = Data(buf[8..<20])
                    if let matched = pending.first(where: { $0.txId == rxTx && !seenOrders.contains($0.idx) }),
                       let parsed = parseXorMapped(buf: buf, length: n) {
                        seenOrders.insert(matched.idx)
                        responses.append((matched.idx, matched.ep.ip, parsed.ip, parsed.port))
                    }
                }
            }
        }

        // 若并发 STUN 未拿到足够公网结果或耗时极短，务必给并发 UPnP/NAT-PMP 留足预算，避免截断物理路由器端口映射。
        let upnpWaitMs = responses.isEmpty ? 750 : 250
        _ = upnpGroup.wait(timeout: .now() + .milliseconds(upnpWaitMs))
        upnpLock.lock()
        let upnpSnap = upnpResult
        upnpLock.unlock()

        var natType = "Unknown"
        var mappedIp: String? = nil
        var mappedPort = 0
        var altPort: Int? = nil
        var strideVal: Int? = nil

        if !responses.isEmpty {
            responses.sort { $0.order < $1.order }
            // 按公网出口 IP 分组：优先选择命中最多的（同数时按国内优先次序取首个）外网 IP，避免海外 STUN 走代理导致误判 Symmetric。
            var grouped: [String: [(order: Int, serverIp: String, ip: String, port: Int)]] = [:]
            for r in responses { grouped[r.ip, default: []].append(r) }
            let primaryGroup = grouped.values.sorted { lhs, rhs in
                if lhs.count != rhs.count { return lhs.count > rhs.count }
                return (lhs.first?.order ?? 99) < (rhs.first?.order ?? 99)
            }.first!

            let first = primaryGroup[0]
            mappedIp = first.ip
            mappedPort = first.port
            if seen.insert("\(first.ip):\(first.port)").inserted {
                candidates.append(MacP2pCandidate(type: "ServerReflexive", ip: first.ip, port: first.port, priority: 500))
            }
            if primaryGroup.count >= 2 {
                let second = primaryGroup.dropFirst().first(where: { $0.serverIp != first.serverIp }) ?? primaryGroup[1]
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

        let rawStunNatType = natType
        let rawStunPort = mappedPort
        let upnpPort = upnpSnap?.port

        if let upnp = upnpSnap {
            // 优先将 UPnP / NAT-PMP 映射口保留为最高优先级 Upnp 候选（即使与 STUN 同 IP:Port 也要提升类型，不能被低优先级 ServerReflexive 吞掉！）
            let upnpKey = "\(upnp.ip):\(upnp.port)"
            if let existingIdx = candidates.firstIndex(where: { $0.ip == upnp.ip && $0.port == upnp.port }) {
                candidates[existingIdx] = MacP2pCandidate(type: "Upnp", ip: upnp.ip, port: upnp.port, priority: 950)
            } else {
                _ = seen.insert(upnpKey)
                candidates.append(MacP2pCandidate(type: "Upnp", ip: upnp.ip, port: upnp.port, priority: 950))
            }
            // 若路由器成功开放 UPnP / NAT-PMP 映射口，将 Symmetric 直接降维为可直入 Cone 口，实现 1-RTT 穿透！
            if natType == "Symmetric" || natType == "UdpBlocked" || natType == "Unknown" {
                natType = "PortRestrictedCone"
                mappedIp = upnp.ip
                mappedPort = upnp.port
                strideVal = 0
            }
        }

        candidates.sort { $0.priority > $1.priority }

        return MacStunGatherResult(
            natType: natType,
            rawStunNatType: rawStunNatType,
            rawStunPort: rawStunPort,
            upnpMappedPort: upnpPort,
            mappedIp: mappedIp,
            mappedPort: mappedPort,
            alternatePort: altPort,
            portStride: strideVal,
            hasGlobalIpv6: hasGlobalV6,
            candidates: candidates
        )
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
    let ipv4Only: Bool
    let cipher: MacP2pPacketCipher
    private let lock = NSLock()
    private var _remoteEndpoint: MacUdpEndpoint
    private var _cachedSa4: sockaddr_in?
    private var _cachedSa6: sockaddr_in6?
    let relayToken: Data?
    private let relayHeader24: Data?
    let modeLabel: String
    let rttMs: Int
    private var closed = false

    var isRelay: Bool { relayHeader24 != nil }

    var remoteEndpoint: MacUdpEndpoint {
        lock.lock(); defer { lock.unlock() }
        return _remoteEndpoint
    }

    init(fd: Int32, cipher: MacP2pPacketCipher, remoteEndpoint: MacUdpEndpoint, relayToken: Data?, modeLabel: String, rttMs: Int) {
        self.fd = fd
        self.ipv4Only = MacUdpSocketHelper.isIpv4Socket(fd)
        self.cipher = cipher
        self._remoteEndpoint = remoteEndpoint
        // 预解析 sockaddr（仅在初始化或对端漫游时刷新），消除热路径每秒 20,000 次 "::ffff:" 字符串拼接与 inet_pton。
        if self.ipv4Only {
            self._cachedSa4 = remoteEndpoint.toSockAddr4()
        } else {
            self._cachedSa6 = remoteEndpoint.toSockAddr6()
        }
        self.relayToken = relayToken
        // 预计算会话恒定的 24B RFR1+SID+HMAC 头，零逐包 SHA-256 开销。
        self.relayHeader24 = relayToken.map { MacP2pPacketCipher.buildRelayHeader(sessionId: cipher.sessionId, relayToken: $0) }
        self.modeLabel = modeLabel
        self.rttMs = rttMs
    }

    func updateRemoteEndpointIfNeeded(_ ep: MacUdpEndpoint) {
        guard relayHeader24 == nil, ep.port > 0 else { return }
        lock.lock()
        if _remoteEndpoint != ep {
            _remoteEndpoint = ep
            if ipv4Only {
                _cachedSa4 = ep.toSockAddr4()
            } else {
                _cachedSa6 = ep.toSockAddr6()
            }
        }
        lock.unlock()
    }

    @discardableResult
    func sendEncrypted(_ plaintext: Data) -> Bool {
        lock.lock()
        if closed { lock.unlock(); return false }
        let sa4 = _cachedSa4
        let sa6 = _cachedSa6
        lock.unlock()
        guard let enc = cipher.encrypt(plaintext) else { return false }
        let wire = relayHeader24 != nil ? MacP2pPacketCipher.wrapRelayWithHeader(relayHeader24!, encrypted: enc) : enc
        return MacUdpSocketHelper.sendToCachedAddr(fd, data: wire, sa4: sa4, sa6: sa6)
    }

    func decodeIncoming(_ raw: Data) -> Data? {
        if relayHeader24 != nil, let inner = MacP2pPacketCipher.unwrapRelay(raw, expectedSessionId: cipher.sessionId) {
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
        remotePortStride: Int?,
        boundInterface: (ifaceName: String, localIp: String)? = nil
    ) -> MacP2pPunchedLink? {
        let primaryIpv4Only = MacUdpSocketHelper.isIpv4Socket(primaryFd)
        func createExtraSocket() -> Int32 {
            if let bi = boundInterface {
                if !primaryIpv4Only {
                    let ds = MacUdpSocketHelper.createBoundDualStackSocket(ifaceName: bi.ifaceName)
                    if ds >= 0 { return ds }
                }
                let s = MacUdpSocketHelper.createBoundIpv4Socket(ifaceName: bi.ifaceName, localIp: bi.localIp)
                if s >= 0 { return s }
            }
            return MacUdpSocketHelper.createDualStackSocket()
        }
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
        let ctrlQueue = DispatchQueue(label: "cn.remoteflow.p2p.punch.ctrl")
        var winner: (fd: Int32, ep: MacUdpEndpoint, viaRelay: Bool, mode: String, rttMs: Int)? = nil
        var probeTimes: [UInt32: UInt64] = [:]
        var nextProbe: UInt32 = UInt32.random(in: 1...0x7FFF_FFFF)
        var extraFds: [Int32] = []
        var relayRecvCount = 0
        var done = false
        let sema = DispatchSemaphore(value: 0)
        let workerGroup = DispatchGroup()

        func spawnPunchThread(_ body: @escaping () -> Void) {
            workerGroup.enter()
            Thread.detachNewThread {
                defer { workerGroup.leave() }
                body()
            }
        }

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
            let fdIpv4Only: Bool? = (fd == primaryFd) ? primaryIpv4Only : nil
            MacUdpSocketHelper.send(fd, data: wire, to: ep, ipv4Only: fdIpv4Only)
        }

        func handleIncoming(fd: Int32, from: MacUdpEndpoint, raw: Data) {
            var viaRelay = false
            let plainOpt: Data?
            if let _ = relayToken, let inner = MacP2pPacketCipher.unwrapRelay(raw, expectedSessionId: cipher.sessionId) {
                lock.lock(); relayRecvCount += 1; lock.unlock()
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
                    let fdIpv4Only: Bool? = (fd == primaryFd) ? primaryIpv4Only : nil
                    MacUdpSocketHelper.send(fd, data: wire, to: from, ipv4Only: fdIpv4Only)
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
                    if firstWin {
                        // 无论直连还是中继，均在独立队列留出 140–220ms 双向确认窗口（绝不被 GCD 线程池占满阻塞），确保对端同步锁定同一链路。
                        let settleMs = viaRelay ? 140 : (anySym ? 220 : 120)
                        ctrlQueue.asyncAfter(deadline: .now() + .milliseconds(settleMs)) {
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

        func startPrimaryRecvLoop(fd: Int32) {
            spawnPunchThread {
                var tv = timeval(tv_sec: 0, tv_usec: 20_000)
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

        // 批量 POSIX poll() 监听生日悖论临时套接字（每批 64 个仅占 1 条线程，彻底杜绝 macOS GCD 64 线程上限导致的死锁与中继饥饿）。
        func startBatchedRecvLoop(fds: [Int32]) {
            guard !fds.isEmpty else { return }
            spawnPunchThread {
                var pfds = fds.map { pollfd(fd: $0, events: Int16(POLLIN), revents: 0) }
                var buf = [UInt8](repeating: 0, count: 2048)
                while DispatchTime.now().uptimeNanoseconds < deadlineNs {
                    lock.lock()
                    let isDone = done
                    lock.unlock()
                    if isDone { break }
                    for i in 0..<pfds.count { pfds[i].revents = 0 }
                    let ready = Darwin.poll(&pfds, nfds_t(pfds.count), 15)
                    if ready <= 0 { continue }
                    for i in 0..<pfds.count {
                        if (pfds[i].revents & Int16(POLLIN)) == 0 { continue }
                        var from = sockaddr_storage()
                        var fromLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
                        let n = withUnsafeMutablePointer(to: &from) {
                            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                                recvfrom(pfds[i].fd, &buf, buf.count, MSG_DONTWAIT, $0, &fromLen)
                            }
                        }
                        if n > 0, let ep = MacUdpEndpoint.fromSockAddr(from) {
                            handleIncoming(fd: pfds[i].fd, from: ep, raw: Data(buf[0..<n]))
                        }
                    }
                }
            }
        }

        startPrimaryRecvLoop(fd: primaryFd)

        // Send loop (direct + two-wave paced birthday paradox + relay fallback, aligned 1:1 with C# P2pHolePuncher)
        spawnPunchThread {
            var birthdayWave1Started = false
            var birthdayWave2Started = false
            var relayStarted = false
            let srflx = targets.first { $0.type.caseInsensitiveCompare("Upnp") == .orderedSame }?.ep
                ?? targets.first { $0.type.caseInsensitiveCompare("ServerReflexive") == .orderedSame }?.ep
                ?? targets.first { !isPrivateLanIp($0.ep.ip) && !$0.ep.ip.contains(":") }?.ep
            let isBothSym = (localNat == "Symmetric" && remoteNat == "Symmetric")
            let relayStartMs = isBothSym ? 2500 : (anySym ? 5000 : 2200)
            func registerExtraSocket(_ s: Int32) -> Bool {
                lock.lock()
                if done {
                    lock.unlock()
                    close(s)
                    return false
                }
                extraFds.append(s)
                lock.unlock()
                return true
            }

            let startNs = DispatchTime.now().uptimeNanoseconds
            var sprayedPorts = Set<Int>()

            func isDone() -> Bool {
                lock.lock(); let d = done; lock.unlock()
                return d || DispatchTime.now().uptimeNanoseconds >= deadlineNs
            }

            func isStopped() -> Bool {
                lock.lock(); let d = done || winner != nil; lock.unlock()
                return d || DispatchTime.now().uptimeNanoseconds >= deadlineNs
            }

            func sprayPaced(ip: String, ports: [Int], allowResend: Bool = false) {
                var sent = 0
                for p in ports {
                    if isStopped() { break }
                    guard p >= 1024 && p <= 65535 else { continue }
                    let shouldSend: Bool
                    if allowResend {
                        shouldSend = true
                    } else {
                        lock.lock()
                        shouldSend = sprayedPorts.insert(p).inserted
                        lock.unlock()
                    }
                    if shouldSend {
                        sendProbe(fd: primaryFd, ep: MacUdpEndpoint(ip: ip, port: UInt16(p)), viaRelay: false)
                        sent += 1
                        if (sent & 31) == 0 { usleep(2000) }
                    }
                }
            }

            while !isDone() {
                if isStopped() {
                    // 已产生胜出链路：留在确认窗口内等待 ctrlQueue 触发 done，不再发新探针。
                    usleep(25_000)
                    continue
                }

                for t in targets {
                    sendProbe(fd: primaryFd, ep: t.ep, viaRelay: false)
                }

                let elapsedMs = Int((DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000)
                if anySym && !birthdayWave1Started && elapsedMs >= (isBothSym ? 120 : 240), let srflxEp = srflx {
                    birthdayWave1Started = true
                    let base = (remoteBasePort != nil && remoteBasePort! >= 1024 && remoteBasePort! <= 65535) ? remoteBasePort! : Int(srflxEp.port)
                    let strideStep = (remotePortStride != nil && remotePortStride! != 0 && abs(remotePortStride!) <= 64) ? remotePortStride! : 1

                    if localNat == "Symmetric" && isBothSym {
                        // 双对称 NAT 两阶段穿透（与 C# P2pHolePuncher 1:1 对齐）：
                        // 阶段 1（120ms–850ms）：先开 64 口且每口只打 1 个精确步长预测口（无 320 随机噪声污染 NAT 计数器）；
                        // 阶段 2（850ms 起）：未命中再补开 160 口做高密度生日碰撞。
                        var phase1Socks: [Int32] = []
                        phase1Socks.reserveCapacity(64)
                        for _ in 0..<64 {
                            if isStopped() { break }
                            let s = createExtraSocket()
                            if s >= 0 {
                                if registerExtraSocket(s) { phase1Socks.append(s) } else { break }
                            } else {
                                break
                            }
                        }
                        let phase1Snap = phase1Socks
                        startBatchedRecvLoop(fds: phase1Snap)

                        spawnPunchThread {
                            var seqTargets: [Int] = []
                            seqTargets.reserveCapacity(phase1Snap.count)
                            for k in 1...max(1, phase1Snap.count) {
                                seqTargets.append(((base + k * strideStep - 1024) % 64511 + 64511) % 64511 + 1024)
                            }
                            for round in 0..<2 {
                                if isStopped() { break }
                                if round > 0 { usleep(260_000) }
                                for (idx, s) in phase1Snap.enumerated() {
                                    if isStopped() { break }
                                    sendProbe(fd: s, ep: MacUdpEndpoint(ip: srflxEp.ip, port: UInt16(seqTargets[idx])), viaRelay: false)
                                }
                            }

                            let phase2TargetNs = startNs + 850_000_000
                            while !isStopped() && DispatchTime.now().uptimeNanoseconds < phase2TargetNs {
                                usleep(20_000)
                            }
                            if isStopped() { return }

                            var phase2Socks: [Int32] = []
                            phase2Socks.reserveCapacity(160)
                            for _ in 0..<160 {
                                if isStopped() { break }
                                let s = createExtraSocket()
                                if s >= 0 {
                                    if registerExtraSocket(s) { phase2Socks.append(s) } else { break }
                                } else {
                                    break
                                }
                            }
                            var off = 0
                            while off < phase2Socks.count {
                                let end = min(off + 64, phase2Socks.count)
                                startBatchedRecvLoop(fds: Array(phase2Socks[off..<end]))
                                off = end
                            }

                            let allSocks = phase1Snap + phase2Socks
                            var predicted: [Int] = []
                            predicted.reserveCapacity(512)
                            for i in 1...64 { predicted.append(((base + i * strideStep - 1024) % 64511 + 64511) % 64511 + 1024) }
                            for d in 1...128 {
                                predicted.append(((base + d - 1024) % 64511 + 64511) % 64511 + 1024)
                                predicted.append(((base - d - 1024) % 64511 + 64511) % 64511 + 1024)
                            }
                            while predicted.count < 512 { predicted.append(Int.random(in: 1025...65534)) }

                            for wave in 0..<2 {
                                if isStopped() { break }
                                if wave > 0 {
                                    let wNs = startNs + 1_750_000_000
                                    while !isStopped() && DispatchTime.now().uptimeNanoseconds < wNs { usleep(20_000) }
                                }
                                let shift = wave * 97
                                for (idx, s) in allSocks.enumerated() {
                                    if isStopped() { break }
                                    sendProbe(fd: s, ep: MacUdpEndpoint(ip: srflxEp.ip, port: UInt16(predicted[(idx + shift) % predicted.count])), viaRelay: false)
                                    sendProbe(fd: s, ep: MacUdpEndpoint(ip: srflxEp.ip, port: UInt16(predicted[(idx * 3 + 31 + shift) % predicted.count])), viaRelay: false)
                                    if (idx & 31) == 31 { usleep(2000) }
                                }
                            }
                        }
                    } else if localNat == "Symmetric" {
                        // 单边 Symmetric（260 端口）× 对端 Cone：64 口一组 poll() 监听
                        var created: [Int32] = []
                        created.reserveCapacity(260)
                        for _ in 0..<260 {
                            if isStopped() { break }
                            let s = createExtraSocket()
                            if s >= 0 {
                                if registerExtraSocket(s) { created.append(s) } else { break }
                            } else {
                                break
                            }
                        }
                        let createdSnap = created
                        var offset = 0
                        while offset < createdSnap.count {
                            let end = min(offset + 64, createdSnap.count)
                            startBatchedRecvLoop(fds: Array(createdSnap[offset..<end]))
                            offset = end
                        }
                        spawnPunchThread {
                            for delayMs in [0, 1500] {
                                if delayMs > 0 {
                                    let targetNs = startNs + UInt64((240 + delayMs) * 1_000_000)
                                    while !isStopped() && DispatchTime.now().uptimeNanoseconds < targetNs { usleep(20_000) }
                                }
                                if isStopped() { break }
                                for (idx, s) in createdSnap.enumerated() {
                                    if isStopped() { break }
                                    sendProbe(fd: s, ep: srflxEp, viaRelay: false)
                                    if (idx & 31) == 31 { usleep(2000) }
                                }
                            }
                        }
                    }

                    if remoteNat == "Symmetric" && !isBothSym {
                        // Cone 端（768 端口）步长 + 邻域 + 随机喷射；
                        // Mac 作为被控应答端在发完 Answer 后立即开始计时，240ms 首轮可能略早于对端 Symmetric 开完 300 套接字，
                        // 因此 650ms 时对前 384 个步长+邻域高概率口补发一次二次命中，彻底消除双方开窗时间差！
                        var wave1: [Int] = []
                        wave1.reserveCapacity(768)
                        for i in 1...128 {
                            wave1.append(((base + i * strideStep - 1024) % 64511 + 64511) % 64511 + 1024)
                        }
                        for d in 1...128 {
                            wave1.append(((base + d - 1024) % 64511 + 64511) % 64511 + 1024)
                            wave1.append(((base - d - 1024) % 64511 + 64511) % 64511 + 1024)
                        }
                        while wave1.count < 768 {
                            wave1.append(Int.random(in: 1025...65534))
                        }
                        let wave1Snap = wave1
                        let hotPorts = Array(wave1Snap.prefix(384))
                        spawnPunchThread {
                            sprayPaced(ip: srflxEp.ip, ports: wave1Snap, allowResend: false)
                            let retryAtNs = startNs + 650_000_000
                            while !isStopped() && DispatchTime.now().uptimeNanoseconds < retryAtNs {
                                usleep(20_000)
                            }
                            if !isStopped() {
                                sprayPaced(ip: srflxEp.ip, ports: hotPorts, allowResend: true)
                            }
                        }
                    }
                }

                // Wave 2（双对称 900ms 起补主口随机喷射，单边对称 1.6s 起补第二波 640 随机口）
                if birthdayWave1Started && !birthdayWave2Started && elapsedMs >= (isBothSym ? 900 : 1600),
                   remoteNat == "Symmetric", let srflxEp = srflx {
                    birthdayWave2Started = true
                    let wave2Count = isBothSym ? 320 : 640
                    var wave2: [Int] = []
                    wave2.reserveCapacity(wave2Count)
                    for _ in 0..<wave2Count { wave2.append(Int.random(in: 1025...65534)) }
                    let wave2Snap = wave2
                    spawnPunchThread {
                        sprayPaced(ip: srflxEp.ip, ports: wave2Snap, allowResend: false)
                    }
                }

                if let rEp = relayEp, (relayStarted || elapsedMs >= relayStartMs) {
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
        let rRecv = relayRecvCount
        lock.unlock()

        // 等待所有打洞收发线程退出后再关闭落选 FD 并移交胜出 FD，杜绝 FD 复用冲突与偷读首个 Mux 握手包。
        _ = workerGroup.wait(timeout: .now() + .milliseconds(300))

        lock.lock()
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
            macP2pLog("punch timeout: localNat=\(localNat) remoteNat=\(remoteNat) relay=\(relayOffer?.host ?? "none"):\(relayOffer?.port ?? 0) resolvedRelay=\(relayEp?.ip ?? "nil") relayRecv=\(rRecv)")
            fflush(stderr)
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
    private static let maxInFlight = 192
    private static let maxReorderSegments = 512
    private static let maxRetransmitsPerTick = 32

    let streamId: UInt32
    private weak var mux: MacP2pReliableMux?
    private let windowCond = NSCondition()
    // 串行化整条应用层消息的发送（如 clip_file_chunk JSON 行）：
    // 防止后台文件发送线程与主控队列 stat/pong/cur 并发进入 send() 时在 1180B 分片间隙互相交织撕裂 JSON 字节流！
    // 锁顺序严格固定为 sendLock -> windowCond，接收/ACK/重传永不获取 sendLock，零死锁风险。
    private let sendLock = NSLock()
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
        sendLock.lock()
        defer { sendLock.unlock() }
        let chunkMax = 1180
        var offset = 0
        while offset < data.count {
            let end = min(offset + chunkMax, data.count)
            let slice = data.subdata(in: offset..<end)
            offset = end

            // 严格滑动窗口流控（上限 192 在途包 ≈ 226 KB）：
            // 使用 NSCondition 真实阻塞等待 ACK 释放窗口，绝不在超时后无视窗口硬冲打爆对端乱序缓冲导致断连！
            windowCond.lock()
            while !localClosed && unacked.count >= Self.maxInFlight {
                windowCond.wait()
            }
            if localClosed {
                windowCond.unlock()
                return
            }
            let seq = nextSendSeq
            nextSendSeq &+= 1
            unacked[seq] = (slice, DispatchTime.now().uptimeNanoseconds, 0)
            windowCond.unlock()

            mux?.sendDataFrame(streamId: streamId, seq: seq, payload: slice)
        }
    }

    func closeGracefully() {
        windowCond.lock()
        if localClosed { windowCond.unlock(); return }
        localClosed = true
        let finalSeq = nextSendSeq &- 1
        windowCond.broadcast()
        windowCond.unlock()
        mux?.sendCloseFrame(streamId: streamId, finalSeq: finalSeq)
        mux?.removeStream(streamId)
    }

    func handleIncomingData(seq: UInt32, payload: Data) {
        var delivered: [Data] = []
        var ackSeq: UInt32 = 1
        var sack: UInt64 = 0
        var finished = false

        windowCond.lock()
        if seq == nextExpectedRecvSeq {
            delivered.append(payload)
            nextExpectedRecvSeq &+= 1
            while let buffered = reorder.removeValue(forKey: nextExpectedRecvSeq) {
                delivered.append(buffered)
                nextExpectedRecvSeq &+= 1
            }
        } else if Int32(bitPattern: seq &- nextExpectedRecvSeq) > 0 && reorder.count < Self.maxReorderSegments {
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
        windowCond.unlock()

        mux?.sendAckFrame(streamId: streamId, nextExpectedSeq: ackSeq, sackMask: sack)
        for d in delivered { dataCb?(d) }
        if finished { closeCb?() }
    }

    func handleIncomingAck(nextExpected: UInt32, sackMask: UInt64) {
        var freed = false
        windowCond.lock()
        for seq in Array(unacked.keys) {
            if Int32(bitPattern: seq &- nextExpected) < 0 {
                unacked.removeValue(forKey: seq)
                freed = true
            } else {
                let diff = Int32(bitPattern: seq &- nextExpected)
                if diff >= 1 && diff <= 64 && (sackMask & (1 &<< UInt64(diff - 1))) != 0 {
                    unacked.removeValue(forKey: seq)
                    freed = true
                }
            }
        }
        if freed {
            windowCond.broadcast()
        }
        windowCond.unlock()
    }

    var inFlightCount: Int {
        windowCond.lock()
        let count = unacked.count
        windowCond.unlock()
        return count
    }

    func handleIncomingClose(finalSeq: UInt32) {
        var shouldClose = false
        windowCond.lock()
        remoteClosed = true
        remoteFinalSeq = finalSeq
        if nextExpectedRecvSeq > finalSeq { shouldClose = true }
        let cb = onClosed
        windowCond.broadcast()
        windowCond.unlock()
        if shouldClose {
            macP2pLog("mux stream \(streamId) closed by peer (finalSeq=\(finalSeq))")
            cb?()
        }
    }

    func retransmitExpired(nowNs: UInt64) -> Bool {
        var toResend: [(UInt32, Data)] = []
        var dead = false
        var deadSeq: UInt32 = 0
        var deadRetries = 0
        var deadInFlight = 0
        windowCond.lock()
        if unacked.isEmpty {
            windowCond.unlock()
            return true
        }
        // 快速扫描：若没有任何在途包达到 RTO，直接跳过 keys.sorted 分配，降低 15ms 定时器热路径开销。
        var hasExpired = false
        for (_, entry) in unacked {
            let rtoNs = UInt64(min(1500, 45 * (1 << min(entry.retries, 5)))) * 1_000_000
            if nowNs >= entry.sentNs && (nowNs - entry.sentNs) >= rtoNs {
                hasExpired = true
                break
            }
        }
        if !hasExpired {
            windowCond.unlock()
            return true
        }
        let orderedSeqs = unacked.keys.sorted { Int32(bitPattern: $0 &- $1) < 0 }
        for seq in orderedSeqs {
            guard let entry = unacked[seq] else { continue }
            // 对标 C# P2pReliableMux：初始 RTO 45ms 快速恢复单包丢包；上限 1500ms、最多 22 次重传（总生存期 ~27s），
            // 避免短暂 Wi-Fi/NAT 抖动在 ~10s 时过早误杀控制流。
            let rtoNs = UInt64(min(1500, 45 * (1 << min(entry.retries, 5)))) * 1_000_000
            if nowNs >= entry.sentNs && (nowNs - entry.sentNs) >= rtoNs {
                if entry.retries >= 22 {
                    dead = true
                    deadSeq = seq
                    deadRetries = entry.retries
                    deadInFlight = unacked.count
                    break
                }
                if toResend.count >= Self.maxRetransmitsPerTick {
                    break
                }
                unacked[seq] = (entry.data, nowNs, entry.retries + 1)
                toResend.append((seq, entry.data))
            }
        }
        windowCond.unlock()
        if dead {
            macP2pLog("mux stream \(streamId) retransmit exhausted: seq=\(deadSeq) retries=\(deadRetries) unacked=\(deadInFlight)")
            return false
        }
        for (seq, data) in toResend {
            mux?.sendDataFrame(streamId: streamId, seq: seq, payload: data)
        }
        return true
    }

    func abort() {
        windowCond.lock()
        localClosed = true
        let cb = onClosed
        onData = nil
        onClosed = nil
        unacked.removeAll()
        reorder.removeAll()
        windowCond.broadcast()
        windowCond.unlock()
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
    private var recvBuf = [UInt8](repeating: 0, count: 4096)

    var onIncomingStream: ((UInt32, String, MacP2pMuxStream) -> Void)?
    var onRawDatagram: ((UInt8, Data) -> Void)?
    var onClosed: (() -> Void)?

    init(link: MacP2pPunchedLink) {
        self.link = link
        let flags = fcntl(link.fd, F_GETFL, 0)
        _ = fcntl(link.fd, F_SETFL, flags | O_NONBLOCK)

        let src = DispatchSource.makeReadSource(fileDescriptor: link.fd, queue: ioQueue)
        src.setEventHandler { [weak self] in self?.drainSocket() }
        // 在 GCD cancel handler 内关闭 socket，彻底避免 readSource.cancel() 异步完成前 FD 被其他线程复用引发 use-after-close。
        src.setCancelHandler { [link] in link.closeSocket() }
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
        let now = DispatchTime.now().uptimeNanoseconds
        lock.lock()
        lastSendNs = now
        lock.unlock()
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
        var receivedAny = false
        while true {
            lock.lock()
            let isClosed = closed
            lock.unlock()
            if isClosed { break }
            var from = sockaddr_storage()
            var fromLen = socklen_t(MemoryLayout<sockaddr_storage>.size)
            let n = withUnsafeMutablePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(link.fd, &recvBuf, recvBuf.count, 0, $0, &fromLen)
                }
            }
            if n <= 0 {
                if n < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR {
                    macP2pLog("mux recvfrom error: errno=\(errno) mode=\(link.modeLabel)")
                }
                break
            }
            guard let plain = link.decodeIncoming(Data(bytes: recvBuf, count: n)), !plain.isEmpty else { continue }
            receivedAny = true
            let ptype = plain[0]
            if !link.isRelay,
               ptype != MacP2pPacketType.punchProbe.rawValue && ptype != MacP2pPacketType.punchAck.rawValue,
               let ep = MacUdpEndpoint.fromSockAddr(from) {
                link.updateRemoteEndpointIfNeeded(ep)
            }

            switch ptype {
            case MacP2pPacketType.keepAlive.rawValue:
                break
            case MacP2pPacketType.sessionClose.rawValue:
                macP2pLog("mux received peer sessionClose (mode=\(link.modeLabel))")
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
                 MacP2pPacketType.mediaControl.rawValue,
                 MacP2pPacketType.mediaMicAudioChunk.rawValue:
                onRawDatagram?(ptype, plain)
            default:
                break
            }
        }
        if receivedAny {
            let now = DispatchTime.now().uptimeNanoseconds
            lock.lock()
            lastPeerRecvNs = now
            lock.unlock()
        }
    }

    private func tick() {
        let now = DispatchTime.now().uptimeNanoseconds
        lock.lock()
        let peerRecvNs = lastPeerRecvNs
        let sendNs = lastSendNs
        let currentStreams = Array(streams.values)
        lock.unlock()
        if now > peerRecvNs && (now - peerRecvNs) > 60_000_000_000 {
            let ageMs = (now - peerRecvNs) / 1_000_000
            macP2pLog("mux peer keepalive timeout: ageMs=\(ageMs) mode=\(link.modeLabel)")
            closeMux(sendSessionClose: true)
            return
        }
        if now > sendNs && (now - sendNs) > 15_000_000_000 {
            sendRawDatagram(Data([MacP2pPacketType.keepAlive.rawValue]))
        }
        for st in currentStreams {
            if !st.retransmitExpired(nowNs: now) {
                let peerAgeMs = now > peerRecvNs ? (now - peerRecvNs) / 1_000_000 : 0
                macP2pLog("mux aborting stream \(st.streamId) after retransmit timeout (peerAgeMs=\(peerAgeMs) mode=\(link.modeLabel))")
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
        let src = readSource
        readSource = nil
        let t = timer
        timer = nil
        lock.unlock()

        if sendSessionClose {
            _ = link.sendEncrypted(Data([MacP2pPacketType.sessionClose.rawValue]))
        }
        t?.cancel()
        if let src = src {
            src.cancel()
        } else {
            link.closeSocket()
        }
        for s in all { s.abort() }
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

// MARK: - Remote Desktop Drag-and-Drop File Receiver (~/Desktop, max 2GB, atomic .rfpart)

final class MacHostFileReceiver {
    static let maxFileBytes: Int64 = 2 * 1024 * 1024 * 1024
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
            return (false, "文件超过 2 GB 上限或参数无效")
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
        let prev = active.updateValue(Pending(finalPath: target.path, tempPath: tempPath, handle: fh), forKey: id)
        lock.unlock()
        if let prev = prev {
            try? prev.handle.close()
            try? FileManager.default.removeItem(atPath: prev.tempPath)
        }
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
        do {
            try p.handle.write(contentsOf: chunk)
            p.written += Int64(chunk.count)
            lock.unlock()
            return true
        } catch {
            lock.unlock()
            cancel(id: id)
            return false
        }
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

func macIsIgnoredClipboardPlaceholderName(_ name: String, fileSize: Int64 = -1) -> Bool {
    let clean = (name.replacingOccurrences(of: "\\", with: "/") as NSString).lastPathComponent
        .trimmingCharacters(in: .whitespacesAndNewlines)
        .lowercased()
    if clean.isEmpty { return true }
    let prefixes = [".uuremote", ".todesk_clip", ".sunlogin_clip", ".rustdesk_clip", ".parsec_clip"]
    for p in prefixes {
        if clean.hasPrefix(p) { return true }
    }
    return false
}

func macIsIgnoredClipboardPlaceholderPath(_ path: String, fileSize: Int64 = -1) -> Bool {
    let norm = path.replacingOccurrences(of: "\\", with: "/")
    let name = (norm as NSString).lastPathComponent
    if macIsIgnoredClipboardPlaceholderName(name, fileSize: fileSize) { return true }
    let lower = norm.lowercased()
    if lower.contains("/clipboard/") {
        let markers = ["com.netease.uuremote", "/uuremote/", "/todesk/", "/sunlogin/", "/oray/", "/anydesk/", "/teamviewer/"]
        for m in markers {
            if lower.contains(m) { return true }
        }
        if fileSize == 0 && name.hasPrefix(".") { return true }
    }
    return false
}

func macPasteboardHasFileEntries() -> Bool {
    let pb = NSPasteboard.general
    if let items = pb.pasteboardItems {
        for item in items {
            if let s = item.string(forType: .fileURL), !s.isEmpty { return true }
        }
    }
    if let legacy = pb.propertyList(forType: NSPasteboard.PasteboardType("NSFilenamesPboardType")) as? [String], !legacy.isEmpty {
        return true
    }
    return false
}

func macPasteboardExtractFilePaths(maxFiles: Int = 50, maxTotalBytes: Int64 = 2 * 1024 * 1024 * 1024) -> [String] {
    let pb = NSPasteboard.general
    var rawPaths: [String] = []
    let opts: [NSPasteboard.ReadingOptionKey: Any] = [.urlReadingFileURLsOnly: true]
    if let objs = pb.readObjects(forClasses: [NSURL.self], options: opts) as? [URL], !objs.isEmpty {
        for url in objs where url.isFileURL {
            rawPaths.append(url.standardizedFileURL.path)
        }
    }
    if rawPaths.isEmpty,
       let legacy = pb.propertyList(forType: NSPasteboard.PasteboardType("NSFilenamesPboardType")) as? [String] {
        rawPaths.append(contentsOf: legacy)
    }
    guard !rawPaths.isEmpty else { return [] }
    let fm = FileManager.default
    var seen = Set<String>()
    var out: [String] = []
    var total: Int64 = 0
    for path in rawPaths {
        if out.count >= maxFiles { break }
        guard !path.isEmpty, seen.insert(path).inserted else { continue }
        var isDir: ObjCBool = false
        guard fm.fileExists(atPath: path, isDirectory: &isDir), !isDir.boolValue else { continue }
        guard let attrs = try? fm.attributesOfItem(atPath: path),
              let sz = (attrs[.size] as? NSNumber)?.int64Value,
              !macIsIgnoredClipboardPlaceholderPath(path, fileSize: sz),
              sz >= 0, total + sz <= maxTotalBytes else { continue }
        total += sz
        out.append(path)
    }
    return out
}

func macPasteboardWriteFiles(_ paths: [String]) -> Int? {
    let urls = paths.compactMap { p -> NSURL? in
        guard FileManager.default.fileExists(atPath: p) else { return nil }
        return NSURL(fileURLWithPath: p)
    }
    guard !urls.isEmpty else { return nil }
    let pb = NSPasteboard.general
    pb.clearContents()
    pb.writeObjects(urls)
    return pb.changeCount
}

/// macOS 通用 Unicode 文本/中文标点注入器（解决 Electron/ORCA/VS Code/Chrome 与 macOS 中文输入法忽略 CGEvent.keyboardSetUnicodeString 的系统级难题）：
/// • 纯 ASCII 走零剪贴板触碰的 `.cgSessionEventTap`（清零 flags）；
/// • 非 ASCII（中文标点 ，。！？；：“”‘’（）【】、《》 及中文词组）采用「原子快照原剪贴板 → 写入文本 → 发送 Cmd+V → 防抖还原原剪贴板」，
///   期间自动静默剪贴板回环监测，100% 兼容所有 macOS 原生与 Electron 应用且绝不破坏用户原有剪贴板内容。
enum MacUnicodeTextInjector {
    private static let queue = DispatchQueue(label: "cn.remoteflow.mac-agent.unicode-paste", qos: .userInteractive)
    private static let stateLock = NSLock()
    private static var suppressSyncUntilNs: UInt64 = 0
    private static var savedSnapshot: [[(NSPasteboard.PasteboardType, Data)]]?
    private static var restoreWorkItem: DispatchWorkItem?
    private static var lastChangeHandler: ((Int) -> Void)?

    static func isSuppressingClipboardSync() -> Bool {
        stateLock.lock()
        let until = suppressSyncUntilNs
        stateLock.unlock()
        return DispatchTime.now().uptimeNanoseconds < until
    }

    static func inject(_ text: String, eventSource: CGEventSource?, onPasteboardChange: @escaping (Int) -> Void) {
        guard !text.isEmpty else { return }
        let containsNonAscii = text.unicodeScalars.contains { $0.value > 0x7F }
        if !containsNonAscii {
            let utf16 = Array(text.utf16)
            if let down = CGEvent(keyboardEventSource: eventSource, virtualKey: 0, keyDown: true),
               let up = CGEvent(keyboardEventSource: eventSource, virtualKey: 0, keyDown: false) {
                down.flags = []
                up.flags = []
                down.keyboardSetUnicodeString(stringLength: utf16.count, unicodeString: utf16)
                up.keyboardSetUnicodeString(stringLength: utf16.count, unicodeString: utf16)
                down.post(tap: .cgSessionEventTap)
                up.post(tap: .cgSessionEventTap)
            }
            return
        }

        queue.async {
            let nowNs = DispatchTime.now().uptimeNanoseconds
            stateLock.lock()
            suppressSyncUntilNs = nowNs + 500_000_000
            lastChangeHandler = onPasteboardChange
            stateLock.unlock()

            let pb = NSPasteboard.general
            if savedSnapshot == nil {
                var snap: [[(NSPasteboard.PasteboardType, Data)]] = []
                if let items = pb.pasteboardItems {
                    for item in items {
                        var pairs: [(NSPasteboard.PasteboardType, Data)] = []
                        for t in item.types {
                            if let d = item.data(forType: t) {
                                pairs.append((t, d))
                            }
                        }
                        if !pairs.isEmpty { snap.append(pairs) }
                    }
                }
                savedSnapshot = snap
            }

            pb.clearContents()
            pb.setString(text, forType: .string)
            onPasteboardChange(pb.changeCount)

            // 模拟 Cmd+V（0x09 = kVK_ANSI_V），明确仅设 .maskCommand（清除残留 Shift/Option/Control），确保 Electron/终端/原生应用全兼容。
            if let vDown = CGEvent(keyboardEventSource: eventSource, virtualKey: 0x09, keyDown: true),
               let vUp = CGEvent(keyboardEventSource: eventSource, virtualKey: 0x09, keyDown: false) {
                vDown.flags = .maskCommand
                vUp.flags = .maskCommand
                vDown.post(tap: .cghidEventTap)
                vUp.post(tap: .cghidEventTap)
            }

            restoreWorkItem?.cancel()
            let item = DispatchWorkItem {
                let restoreNowNs = DispatchTime.now().uptimeNanoseconds
                stateLock.lock()
                suppressSyncUntilNs = restoreNowNs + 250_000_000
                let cb = lastChangeHandler
                stateLock.unlock()

                guard let snap = savedSnapshot else { return }
                savedSnapshot = nil
                let rpb = NSPasteboard.general
                rpb.clearContents()
                if !snap.isEmpty {
                    var restoredItems: [NSPasteboardItem] = []
                    for pairs in snap {
                        let pi = NSPasteboardItem()
                        for (t, d) in pairs { pi.setData(d, forType: t) }
                        restoredItems.append(pi)
                    }
                    rpb.writeObjects(restoredItems)
                }
                cb?(rpb.changeCount)
            }
            restoreWorkItem = item
            queue.asyncAfter(deadline: .now() + .milliseconds(180), execute: item)
        }
    }
}

final class MacClipboardFileSendCoordinator {
    private let serialQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.clip-file-tx", qos: .utility)
    private let genLock = NSLock()
    private var generation: UInt64 = 0

    func cancel() {
        genLock.lock()
        generation &+= 1
        genLock.unlock()
    }

    private func isActive(_ token: UInt64) -> Bool {
        genLock.lock()
        let ok = (generation == token)
        genLock.unlock()
        return ok
    }

    func send(
        _ paths: [String],
        sendJson: @escaping ([String: Any]) -> Void,
        sendRawChunk: ((String, Data) -> Void)? = nil
    ) {
        guard !paths.isEmpty else { return }
        genLock.lock()
        generation &+= 1
        let myGen = generation
        genLock.unlock()

        let pathsSnap = paths
        serialQueue.async { [weak self] in
            guard let self = self, self.isActive(myGen) else { return }
            let fm = FileManager.default
            let valid = pathsSnap.compactMap { p -> (path: String, name: String, size: Int64)? in
                var isDir: ObjCBool = false
                guard fm.fileExists(atPath: p, isDirectory: &isDir), !isDir.boolValue,
                      let attrs = try? fm.attributesOfItem(atPath: p),
                      let sz = (attrs[.size] as? NSNumber)?.int64Value else { return nil }
                return (p, (p as NSString).lastPathComponent, sz)
            }
            guard !valid.isEmpty else { return }
            let batchId = UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(12)
            let batchStr = String(batchId)
            for (idx, item) in valid.enumerated() {
                if !self.isActive(myGen) { return }
                let fileId = "\(batchStr)-\(idx)"
                let modeTag = sendRawChunk != nil ? "binary" : "ctl-json"
                macP2pLog("clip_file tx begin[\(modeTag)]: \(item.name) size=\(item.size) (\(idx + 1)/\(valid.count))")
                let txStartNs = DispatchTime.now().uptimeNanoseconds
                sendJson([
                    "t": "clip_file_begin",
                    "batch": batchStr,
                    "id": fileId,
                    "name": item.name,
                    "size": item.size,
                    "index": idx,
                    "count": valid.count,
                ])
                guard let fh = FileHandle(forReadingAtPath: item.path) else {
                    macP2pLog("clip_file tx open failed: \(item.name)")
                    return
                }
                defer { try? fh.close() }
                var txBytes: Int64 = 0
                while true {
                    if !self.isActive(myGen) {
                        macP2pLog("clip_file tx cancelled: \(item.name) sent=\(txBytes)/\(item.size)")
                        return
                    }
                    var eof = false
                    var readFailed = false
                    autoreleasepool {
                        do {
                            guard let chunk = try fh.read(upToCount: 64 * 1024), !chunk.isEmpty else {
                                eof = true
                                return
                            }
                            txBytes += Int64(chunk.count)
                            if let rawSend = sendRawChunk {
                                rawSend(fileId, chunk)
                            } else {
                                sendJson([
                                    "t": "clip_file_chunk",
                                    "id": fileId,
                                    "d": chunk.base64EncodedString(),
                                ])
                            }
                        } catch {
                            macP2pLog("clip_file tx read failed: \(item.name) err=\(error.localizedDescription)")
                            readFailed = true
                            eof = true
                        }
                    }
                    if readFailed { return }
                    if eof { break }
                }
                if !self.isActive(myGen) { return }
                sendJson([
                    "t": "clip_file_end",
                    "batch": batchStr,
                    "id": fileId,
                ])
                let elapsedMs = (DispatchTime.now().uptimeNanoseconds &- txStartNs) / 1_000_000
                macP2pLog("clip_file tx done[\(modeTag)]: \(item.name) bytes=\(txBytes) elapsed=\(elapsedMs)ms")
            }
        }
    }
}

func macSendClipboardFilesAsync(_ paths: [String], sendJson: @escaping ([String: Any]) -> Void) {
    let coordinator = MacClipboardFileSendCoordinator()
    coordinator.send(paths, sendJson: sendJson)
}

func macComputeFilesDigest(_ paths: [String]) -> String {
    let fm = FileManager.default
    var parts: [String] = []
    for p in paths {
        var isDir: ObjCBool = false
        guard fm.fileExists(atPath: p, isDirectory: &isDir), !isDir.boolValue,
              let attrs = try? fm.attributesOfItem(atPath: p),
              let sz = (attrs[.size] as? NSNumber)?.int64Value else { continue }
        parts.append("\((p as NSString).lastPathComponent)|\(sz)")
    }
    return "F:" + parts.joined(separator: "\n")
}

final class MacClipboardFileBatchReceiver {
    private static let maxFiles = 50
    private static let maxTotalBytes: Int64 = 2 * 1024 * 1024 * 1024
    private let lock = NSLock()
    private let rootDir: String
    private var batches: [String: (dir: String, expected: Int, total: Int64, done: [String], lastActivity: Date)] = [:]
    private var active: [String: (batchId: String, tempPath: String, finalPath: String, fh: FileHandle, expectedSize: Int64, written: Int64)] = [:]
    private var cleanedOnce = false

    init() {
        rootDir = (NSTemporaryDirectory() as NSString).appendingPathComponent("RemoteFlowClipboard")
    }

    private func evictStaleBatchesLocked(forceOneIfFull: Bool) {
        let cutoff = Date().addingTimeInterval(-60)
        var staleIds = batches.filter { $0.value.lastActivity < cutoff }.map { $0.key }
        if staleIds.isEmpty && forceOneIfFull && batches.count >= 4 {
            if let oldest = batches.min(by: { $0.value.lastActivity < $1.value.lastActivity })?.key {
                staleIds.append(oldest)
            }
        }
        for bid in staleIds {
            let fids = active.filter { $0.value.batchId == bid }.map { $0.key }
            for fid in fids {
                if let entry = active.removeValue(forKey: fid) {
                    try? entry.fh.close()
                    try? FileManager.default.removeItem(atPath: entry.tempPath)
                }
            }
            batches.removeValue(forKey: bid)
        }
    }

    func begin(batchId: String, fileId: String, rawName: String, expectedSize: Int64, count: Int) -> Bool {
        guard !batchId.isEmpty, batchId.count <= 64,
              !fileId.isEmpty, fileId.count <= 64,
              expectedSize >= 0, expectedSize <= Self.maxTotalBytes,
              count >= 1, count <= Self.maxFiles else { return false }

        let baseName = (rawName.replacingOccurrences(of: "\\", with: "/") as NSString).lastPathComponent
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !baseName.isEmpty, baseName != ".", baseName != "..",
              !macIsIgnoredClipboardPlaceholderName(baseName, fileSize: expectedSize) else { return false }
        let safeName = String(baseName.prefix(180))

        lock.lock()
        defer { lock.unlock() }
        let fm = FileManager.default
        if !cleanedOnce {
            cleanedOnce = true
            if let items = try? fm.contentsOfDirectory(atPath: rootDir) {
                let cutoff = Date().addingTimeInterval(-7200)
                for name in items {
                    let full = (rootDir as NSString).appendingPathComponent(name)
                    if let attrs = try? fm.attributesOfItem(atPath: full),
                       let mtime = attrs[.modificationDate] as? Date, mtime < cutoff {
                        try? fm.removeItem(atPath: full)
                    }
                }
            }
        }

        var batch = batches[batchId]
        if batch == nil {
            evictStaleBatchesLocked(forceOneIfFull: batches.count >= 4)
            guard batches.count < 4 else { return false }
            let cleanBatch = String(batchId.filter { $0.isLetter || $0.isNumber || $0 == "-" || $0 == "_" })
            let dir = (rootDir as NSString).appendingPathComponent(cleanBatch.isEmpty ? UUID().uuidString : cleanBatch)
            try? fm.createDirectory(atPath: dir, withIntermediateDirectories: true)
            batch = (dir: dir, expected: count, total: 0, done: [], lastActivity: Date())
        }
        guard var b = batch, b.done.count + 1 <= b.expected, b.total + expectedSize <= Self.maxTotalBytes else {
            return false
        }
        b.lastActivity = Date()

        let finalPath = uniquePath(dir: b.dir, fileName: safeName)
        let tempPath = finalPath + ".rfpart"
        guard fm.createFile(atPath: tempPath, contents: nil, attributes: [.posixPermissions: 0o600]),
              let fh = FileHandle(forWritingAtPath: tempPath) else { return false }
        b.total += expectedSize
        batches[batchId] = b
        if let old = active.removeValue(forKey: fileId) {
            try? old.fh.close()
            try? fm.removeItem(atPath: old.tempPath)
        }
        active[fileId] = (batchId: batchId, tempPath: tempPath, finalPath: finalPath, fh: fh, expectedSize: expectedSize, written: 0)
        return true
    }

    func appendChunk(fileId: String, base64: String) {
        autoreleasepool {
            guard let data = Data(base64Encoded: base64), !data.isEmpty else { return }
            appendRawChunk(fileId: fileId, data: data)
        }
    }

    func appendRawChunk(fileId: String, data: Data) {
        guard !data.isEmpty else { return }
        lock.lock()
        defer { lock.unlock() }
        guard var entry = active[fileId] else { return }
        if entry.written + Int64(data.count) > Self.maxTotalBytes {
            try? entry.fh.close()
            try? FileManager.default.removeItem(atPath: entry.tempPath)
            active.removeValue(forKey: fileId)
            return
        }
        do {
            try entry.fh.write(contentsOf: data)
        } catch {
            try? entry.fh.close()
            try? FileManager.default.removeItem(atPath: entry.tempPath)
            active.removeValue(forKey: fileId)
            return
        }
        entry.written += Int64(data.count)
        active[fileId] = entry
        if var b = batches[entry.batchId] {
            b.lastActivity = Date()
            batches[entry.batchId] = b
        }
    }

    func finish(batchId: String, fileId: String) -> [String]? {
        lock.lock()
        defer { lock.unlock() }
        guard let entry = active.removeValue(forKey: fileId) else { return nil }
        try? entry.fh.close()
        let fm = FileManager.default
        guard entry.written == entry.expectedSize else {
            macP2pLog("clip_file rx size mismatch: \((entry.finalPath as NSString).lastPathComponent) written=\(entry.written) expected=\(entry.expectedSize)")
            try? fm.removeItem(atPath: entry.tempPath)
            return nil
        }
        macP2pLog("clip_file rx done: \((entry.finalPath as NSString).lastPathComponent) bytes=\(entry.written)")
        try? fm.removeItem(atPath: entry.finalPath)
        do {
            try fm.moveItem(atPath: entry.tempPath, toPath: entry.finalPath)
        } catch {
            try? fm.removeItem(atPath: entry.tempPath)
            return nil
        }

        let bid = batchId.isEmpty ? entry.batchId : batchId
        guard var b = batches[bid] else { return nil }
        b.done.append(entry.finalPath)
        if b.done.count >= b.expected {
            batches.removeValue(forKey: bid)
            return b.done
        }
        batches[bid] = b
        return nil
    }

    func abortAll() {
        lock.lock()
        defer { lock.unlock() }
        for (_, entry) in active {
            try? entry.fh.close()
            try? FileManager.default.removeItem(atPath: entry.tempPath)
        }
        active.removeAll()
        batches.removeAll()
    }

    private func uniquePath(dir: String, fileName: String) -> String {
        let fm = FileManager.default
        let first = (dir as NSString).appendingPathComponent(fileName)
        if !fm.fileExists(atPath: first) { return first }
        let ext = (fileName as NSString).pathExtension
        let stem = (fileName as NSString).deletingPathExtension
        for i in 1...999 {
            let name = ext.isEmpty ? "\(stem) (\(i))" : "\(stem) (\(i)).\(ext)"
            let cand = (dir as NSString).appendingPathComponent(name)
            if !fm.fileExists(atPath: cand) { return cand }
        }
        return (dir as NSString).appendingPathComponent("\(UUID().uuidString)-\(fileName)")
    }
}

// MARK: - Native P2P MacStream Session (Raw Encrypted UDP Video + Interleaved XOR FEC + 256×256 Lossless Patch)

@available(macOS 13.0, *)
// MARK: - Mac 自适应分辨率引擎（Tier 1 物理显示模式切换 + Tier 2 原生 CGVirtualDisplay 镜像）

@objc private protocol RFVirtualDisplayDescriptorProto {
    var name: String? { get set }
    var vendorID: UInt32 { get set }
    var productID: UInt32 { get set }
    var serialNum: UInt32 { get set }
    var maxPixelsWide: UInt32 { get set }
    var maxPixelsHigh: UInt32 { get set }
    var sizeInMillimeters: CGSize { get set }
    var redPrimary: CGPoint { get set }
    var greenPrimary: CGPoint { get set }
    var bluePrimary: CGPoint { get set }
    var whitePoint: CGPoint { get set }
    var queue: DispatchQueue? { get set }
}

@objc private protocol RFVirtualDisplaySettingsProto {
    var hiDPI: UInt32 { get set }
    var modes: [AnyObject]? { get set }
}

@objc private protocol RFVirtualDisplayProto {
    var displayID: CGDirectDisplayID { get }
    func applySettings(_ settings: AnyObject) -> Bool
}

struct MacAdaptiveDisplayResult {
    let targetDisplayID: CGDirectDisplayID?
    let changed: Bool
    let summary: String?
}

/// 统一管理被控 Mac 的「适配本机分辨率」显示拓扑：
/// - Tier 1：优先匹配主物理显示器的原生显示模式（含 HiDPI / 低分模式），零额外显示器开销；
/// - Tier 2：若物理屏/欺骗器不支持目标分辨率，通过 macOS 原生 `CGVirtualDisplay` 动态创建精确分辨率虚拟屏，
///   并将物理主屏镜像至该虚拟屏（`.forSession` 策略确保异常退出也由系统自动还原），使现有窗口、Dock 与菜单栏原地呈现；
/// - 使用 `ownerToken` 隔离新旧会话，确保被接管会话延迟清理时不会误毁新会话的虚拟屏。
final class MacAdaptiveDisplayManager {
    static let shared = MacAdaptiveDisplayManager()

    private let lock = NSLock()
    private let vdispQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.vdisp", qos: .userInteractive)

    private var ownerToken: UUID?
    private var virtualDisplay: AnyObject?
    private var virtualDisplayID: CGDirectDisplayID = 0
    private var nextSerialNum: UInt32 = 1
    private var mirroredPhysicalID: CGDirectDisplayID = 0
    private var savedPhysicalDisplayID: CGDirectDisplayID = 0
    private var savedOriginalMode: CGDisplayMode?
    private var appliedLogW: Int = 0
    private var appliedLogH: Int = 0
    private var appliedHiDpi: Bool = false

    var activeDisplayID: CGDirectDisplayID? {
        lock.lock()
        defer { lock.unlock() }
        if virtualDisplayID != 0 { return virtualDisplayID }
        if savedPhysicalDisplayID != 0 { return savedPhysicalDisplayID }
        return nil
    }

    func apply(
        owner: UUID,
        targetWidth: Int,
        targetHeight: Int,
        scaleFactor: Double,
        targetHz: Int
    ) -> MacAdaptiveDisplayResult {
        lock.lock()
        defer { lock.unlock() }

        // 严格向下 2px 偶像素对齐（绝不向上 +1 超出窗口），确保 1:1 原始像素永远 <= 本地容器、零滚动条
        let reqW = max(800, min(3840, targetWidth & ~1))
        let reqH = max(480, min(2160, targetHeight & ~1))
        let clampedScale = max(1.0, min(3.0, scaleFactor))

        // 计算最优逻辑分辨率 + HiDPI 超采样（彻底解决 125% / 150% / 4K 屏下 1x 字体过小问题）：
        // - 当目标缩放 >= 1.15（覆盖 125% / 150% / 175% / 200% Retina 等高分屏）：
        //   逻辑尺寸设为 req / scale 并开启 2x HiDPI 渲染，再由 ScreenCaptureKit GPU 硬件一步下采样至 reqW×reqH 物理像素；
        //   既保持 1:1 物理像素锐利与零滚动条，又让字体/图标大小与本机缩放 100% 一致！
        // - 当目标缩放 < 1.15（100%）：直接使用 1x 原生像素（log = req）。
        var useHiDpi = false
        var logW = reqW
        var logH = reqH
        if clampedScale >= 1.15 && reqW >= 1120 && reqH >= 640 {
            // 等比限幅至 2560×1600 以内，避免 4K@125% (3072×1728) 独立截断成 16:10 (2560×1600) 引发黑边与鼠标偏移。
            var rawW = Double(reqW) / clampedScale
            var rawH = Double(reqH) / clampedScale
            if rawW > 2560.0 || rawH > 1600.0 {
                let down = min(2560.0 / rawW, 1600.0 / rawH)
                rawW *= down
                rawH *= down
            }
            let candW = max(800, min(2560, Int(rawW.rounded()) & ~1))
            let candH = max(480, min(1600, Int(rawH.rounded()) & ~1))
            useHiDpi = true
            logW = candW
            logH = candH
        }

        let desiredHz = Double(targetHz >= 105 ? 120 : (targetHz >= 75 ? 90 : 60))

        // 若已经适配到相同分辨率（误差 <= 8px）且目标显示器仍在线，直接复用
        let cachedActiveId = virtualDisplayID != 0 ? virtualDisplayID : savedPhysicalDisplayID
        if ownerToken == owner,
           cachedActiveId != 0,
           CGDisplayIsOnline(cachedActiveId) != 0,
           abs(appliedLogW - logW) <= 8,
           abs(appliedLogH - logH) <= 8,
           appliedHiDpi == useHiDpi {
            return MacAdaptiveDisplayResult(targetDisplayID: cachedActiveId, changed: false, summary: nil)
        }

        ownerToken = owner

        // 定位真实物理主显示器（排除我们自己创建的虚拟屏）
        let physMainID = resolvePhysicalMainDisplayLocked()

        // ── Tier 1：尝试物理主显示器的原生显示模式（仅当当前未激活虚拟屏时优先尝试，或物理屏本身精确支持）──
        if physMainID != 0, let matched = findMatchingPhysicalMode(displayID: physMainID, logW: logW, logH: logH, useHiDpi: useHiDpi, desiredHz: desiredHz) {
            // 若之前开过虚拟屏，先干净卸载虚拟屏再切换物理模式
            if virtualDisplay != nil {
                teardownVirtualDisplayLocked()
                Thread.sleep(forTimeInterval: 0.15)
            }
            if savedOriginalMode == nil {
                savedPhysicalDisplayID = physMainID
                savedOriginalMode = CGDisplayCopyDisplayMode(physMainID)
            }
            let curMode = CGDisplayCopyDisplayMode(physMainID)
            let curHiDpi = (curMode != nil) && (curMode!.pixelWidth >= curMode!.width * 2)
            let alreadyMatched = (curMode != nil)
                && abs(curMode!.width - matched.width) <= 16
                && abs(curMode!.height - matched.height) <= 16
                && curHiDpi == useHiDpi

            appliedLogW = matched.width
            appliedLogH = matched.height
            appliedHiDpi = useHiDpi

            let scalePct = Int((clampedScale * 100.0).rounded())
            if alreadyMatched {
                let detail = useHiDpi ? "\(reqW) × \(reqH)，缩放 \(scalePct)%（HiDPI）" : "\(matched.width) × \(matched.height)"
                macP2pLog("adaptive display: physical mode already matched \(matched.width)x\(matched.height)\(useHiDpi ? " HiDPI" : "") (display=\(physMainID))")
                return MacAdaptiveDisplayResult(targetDisplayID: physMainID, changed: false, summary: "远程显示分辨率已匹配：\(detail)")
            }

            let err = CGDisplaySetDisplayMode(physMainID, matched, nil)
            if err == .success {
                Thread.sleep(forTimeInterval: 0.18)
                let detail = useHiDpi ? "\(reqW) × \(reqH)，缩放 \(scalePct)%（HiDPI）" : "\(matched.width) × \(matched.height)"
                macP2pLog("adaptive display: switched physical display \(physMainID) -> \(matched.width)x\(matched.height)\(useHiDpi ? " HiDPI" : "") (px=\(matched.pixelWidth)x\(matched.pixelHeight))")
                return MacAdaptiveDisplayResult(targetDisplayID: physMainID, changed: true, summary: "远程显示分辨率已设为 \(detail)")
            }
            macP2pLog("adaptive display: CGDisplaySetDisplayMode failed (err=\(err.rawValue)), falling back to CGVirtualDisplay")
        }

        // ── Tier 2：满血原生 CGVirtualDisplay（支持任意分辨率 + 2x HiDPI + 物理屏镜像）──
        if savedOriginalMode != nil && savedPhysicalDisplayID != 0 {
            CGDisplaySetDisplayMode(savedPhysicalDisplayID, savedOriginalMode, nil)
            savedOriginalMode = nil
            savedPhysicalDisplayID = 0
        }

        if let vid = createOrUpdateVirtualDisplayLocked(logW: logW, logH: logH, useHiDpi: useHiDpi, refreshHz: desiredHz, physicalMainID: physMainID) {
            appliedLogW = logW
            appliedLogH = logH
            appliedHiDpi = useHiDpi
            let scalePct = Int((clampedScale * 100.0).rounded())
            let detail = useHiDpi ? "\(reqW) × \(reqH)，缩放 \(scalePct)%（HiDPI，虚拟显示器）" : "\(logW) × \(logH)（虚拟显示器）"
            macP2pLog("adaptive display: virtual display \(vid) active -> \(logW)x\(logH)\(useHiDpi ? " HiDPI" : "") req=\(reqW)x\(reqH) scale=\(scalePct)% (mirrorPhys=\(mirroredPhysicalID))")
            return MacAdaptiveDisplayResult(targetDisplayID: vid, changed: true, summary: "远程显示分辨率已设为 \(detail)")
        }

        macP2pLog("adaptive display: both physical and virtual display adaptation unavailable for \(logW)x\(logH)")
        return MacAdaptiveDisplayResult(targetDisplayID: nil, changed: false, summary: nil)
    }

    func restore(owner: UUID, force: Bool = false) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if !force && ownerToken != owner { return false }

        var didChange = false
        if virtualDisplay != nil || mirroredPhysicalID != 0 {
            teardownVirtualDisplayLocked()
            didChange = true
        }
        if let orig = savedOriginalMode, savedPhysicalDisplayID != 0 {
            let err = CGDisplaySetDisplayMode(savedPhysicalDisplayID, orig, nil)
            macP2pLog("adaptive display: restored physical display \(savedPhysicalDisplayID) original mode \(orig.width)x\(orig.height) (err=\(err.rawValue))")
            savedOriginalMode = nil
            savedPhysicalDisplayID = 0
            didChange = true
        }
        appliedLogW = 0
        appliedLogH = 0
        appliedHiDpi = false
        ownerToken = nil
        if didChange {
            Thread.sleep(forTimeInterval: 0.18)
        }
        return didChange
    }

    private func isHeadlessPlaceholderDisplay(_ id: CGDirectDisplayID) -> Bool {
        return CGDisplayVendorNumber(id) == 0x756e6b6e && CGDisplayModelNumber(id) == 0x76697274
    }

    private func resolvePhysicalMainDisplayLocked() -> CGDirectDisplayID {
        if mirroredPhysicalID != 0
            && CGDisplayIsOnline(mirroredPhysicalID) != 0
            && CGDisplayVendorNumber(mirroredPhysicalID) != 0x5246
            && !isHeadlessPlaceholderDisplay(mirroredPhysicalID) {
            return mirroredPhysicalID
        }
        var count: UInt32 = 0
        var ids = [CGDirectDisplayID](repeating: 0, count: 16)
        if CGGetOnlineDisplayList(16, &ids, &count) == .success {
            let active = Array(ids.prefix(Int(count))).filter {
                $0 != virtualDisplayID
                    && CGDisplayVendorNumber($0) != 0x5246
                    && !isHeadlessPlaceholderDisplay($0)
            }
            let main = CGMainDisplayID()
            if active.contains(main) {
                return main
            }
            if let firstPhys = active.first {
                return firstPhys
            }
        }
        let main = CGMainDisplayID()
        return (main == virtualDisplayID || CGDisplayVendorNumber(main) == 0x5246 || isHeadlessPlaceholderDisplay(main)) ? 0 : main
    }

    private func findMatchingPhysicalMode(displayID: CGDirectDisplayID, logW: Int, logH: Int, useHiDpi: Bool, desiredHz: Double) -> CGDisplayMode? {
        let opts = [kCGDisplayShowDuplicateLowResolutionModes as String: kCFBooleanTrue as Any] as CFDictionary
        guard let modes = CGDisplayCopyAllDisplayModes(displayID, opts) as? [CGDisplayMode], !modes.isEmpty else {
            return nil
        }
        let targetAspect = Double(logW) / Double(max(1, logH))
        var best: CGDisplayMode?
        var bestScore = Int.max

        for m in modes {
            guard m.isUsableForDesktopGUI() else { continue }
            let dw = abs(m.width - logW)
            let dh = abs(m.height - logH)
            if dw > 16 || dh > 16 { continue }
            let aspect = Double(m.width) / Double(max(1, m.height))
            if abs(aspect - targetAspect) / targetAspect > 0.02 { continue }

            let isHi = m.pixelWidth >= m.width * 2
            if useHiDpi && !isHi { continue }
            if !useHiDpi && isHi && m.pixelWidth != logW { continue }

            let hz = m.refreshRate > 0 ? m.refreshRate : 60.0
            let hzPenalty = Int(abs(hz - desiredHz))
            let score = (dw + dh) * 100 + hzPenalty
            if score < bestScore {
                bestScore = score
                best = m
            }
        }
        return best
    }

    private func createOrUpdateVirtualDisplayLocked(
        logW: Int,
        logH: Int,
        useHiDpi: Bool,
        refreshHz: Double,
        physicalMainID: CGDirectDisplayID
    ) -> CGDirectDisplayID? {
        guard let descCls: AnyClass = NSClassFromString("CGVirtualDisplayDescriptor"),
              let modeCls: AnyClass = NSClassFromString("CGVirtualDisplayMode"),
              let settingsCls: AnyClass = NSClassFromString("CGVirtualDisplaySettings"),
              let vdispCls: AnyClass = NSClassFromString("CGVirtualDisplay") else {
            macP2pLog("adaptive display: CGVirtualDisplay private classes unavailable on this macOS")
            return nil
        }

        typealias AllocFn = @convention(c) (AnyClass, Selector) -> Unmanaged<AnyObject>?
        typealias InitFn = @convention(c) (Unmanaged<AnyObject>, Selector) -> Unmanaged<AnyObject>?
        typealias ModeInitFn = @convention(c) (Unmanaged<AnyObject>, Selector, UInt32, UInt32, Double) -> Unmanaged<AnyObject>?
        typealias VdispInitFn = @convention(c) (Unmanaged<AnyObject>, Selector, AnyObject) -> Unmanaged<AnyObject>?

        let allocSel = NSSelectorFromString("alloc")
        let initSel = NSSelectorFromString("init")
        let modeInitSel = NSSelectorFromString("initWithWidth:height:refreshRate:")
        let vdispInitSel = NSSelectorFromString("initWithDescriptor:")

        // Obj-C alloc / init* 返回 +1 所有权：必须用 Unmanaged + takeRetainedValue() 严格配平引用计数，
        // 避免 Swift 自动额外 retain 成 +2 导致虚拟显示器无法释放泄漏。
        func allocRaw(_ cls: AnyClass) -> Unmanaged<AnyObject>? {
            guard let meta = object_getClass(cls),
                  let imp = class_getMethodImplementation(meta, allocSel) else { return nil }
            return unsafeBitCast(imp, to: AllocFn.self)(cls, allocSel)
        }

        func createDefault(_ cls: AnyClass) -> AnyObject? {
            guard let raw = allocRaw(cls),
                  let imp = class_getMethodImplementation(cls, initSel),
                  let res = unsafeBitCast(imp, to: InitFn.self)(raw, initSel) else { return nil }
            return res.takeRetainedValue()
        }

        // 只传唯一目标模式，确保 macOS 100% 精确激活该分辨率（不附带 1920×1080 兜底，防止小窗被拉大）
        guard let rawMode = allocRaw(modeCls),
              let modeImp = class_getMethodImplementation(modeCls, modeInitSel),
              let targetModeRef = unsafeBitCast(modeImp, to: ModeInitFn.self)(rawMode, modeInitSel, UInt32(logW), UInt32(logH), refreshHz) else {
            macP2pLog("adaptive display: failed to create CGVirtualDisplayMode \(logW)x\(logH)@\(refreshHz)")
            return nil
        }
        let targetMode = targetModeRef.takeRetainedValue()

        guard let settingsObj = createDefault(settingsCls) else {
            macP2pLog("adaptive display: failed to create CGVirtualDisplaySettings")
            return nil
        }
        let settings = unsafeBitCast(settingsObj, to: RFVirtualDisplaySettingsProto.self)
        settings.hiDPI = useHiDpi ? 1 : 0
        settings.modes = [targetMode]

        // macOS Apple Silicon 上对已有 CGVirtualDisplay 原地热调用 applySettings 会触发系统默认切回 1x 非 HiDPI
        // 或忽略后续新模式表（实测 1440×756 HiDPI 会静默掉成 2880×1512 @ 1x）。
        // 因此每次分辨率/缩放变更统一先卸载旧虚拟屏再新建，并用 CGDisplaySetDisplayMode 精确锁定目标 HiDPI/1x 模式。
        if virtualDisplay != nil {
            teardownVirtualDisplayLocked()
            Thread.sleep(forTimeInterval: 0.16)
        }

        guard let descObj = createDefault(descCls) else {
            macP2pLog("adaptive display: failed to create CGVirtualDisplayDescriptor")
            return nil
        }
        let desc = unsafeBitCast(descObj, to: RFVirtualDisplayDescriptorProto.self)
        let serial = nextSerialNum
        nextSerialNum = (nextSerialNum >= 9999) ? 1 : (nextSerialNum + 1)
        desc.name = "RemoteFlow Adaptive Display"
        desc.vendorID = 0x5246
        desc.productID = 0x0001
        desc.serialNum = serial
        // 预留 5120×3200 帧缓冲上限：覆盖 2880×1514 @ 125%（2304×1212 @ 2x = 4608×2424）与 4K @ 150%（2560×1440 @ 2x = 5120×2880）。
        desc.maxPixelsWide = 5120
        desc.maxPixelsHigh = 3200
        desc.sizeInMillimeters = CGSize(width: 597, height: 336)
        desc.redPrimary = CGPoint(x: 0.64, y: 0.33)
        desc.greenPrimary = CGPoint(x: 0.30, y: 0.60)
        desc.bluePrimary = CGPoint(x: 0.15, y: 0.06)
        desc.whitePoint = CGPoint(x: 0.3127, y: 0.3290)
        desc.queue = vdispQueue

        guard let rawVdisp = allocRaw(vdispCls),
              let vdImp = class_getMethodImplementation(vdispCls, vdispInitSel),
              let vdispRef = unsafeBitCast(vdImp, to: VdispInitFn.self)(rawVdisp, vdispInitSel, descObj) else {
            macP2pLog("adaptive display: CGVirtualDisplay initWithDescriptor returned nil (serial=\(serial))")
            return nil
        }
        let vdispObj = vdispRef.takeRetainedValue()

        let vd = unsafeBitCast(vdispObj, to: RFVirtualDisplayProto.self)
        guard vd.applySettings(settingsObj) else {
            macP2pLog("adaptive display: CGVirtualDisplay.applySettings returned false")
            return nil
        }

        let vid = vd.displayID
        guard vid != 0 else {
            macP2pLog("adaptive display: CGVirtualDisplay returned displayID=0")
            return nil
        }
        virtualDisplay = vdispObj
        virtualDisplayID = vid

        // 先等待 WindowServer 将虚拟屏激活为 Online + 有效 Mode，再显式锁定精确的 HiDPI / 1x 显示模式
        waitForVirtualDisplayReady(vid)
        selectExactVirtualDisplayMode(vid, logW: logW, logH: logH, useHiDpi: useHiDpi)

        // 仅当真实物理主屏仍在线时将其镜像至虚拟屏（无头 Mac 在虚拟屏上线后原占位屏已离线，直接跳过不报错）
        if physicalMainID != 0
            && physicalMainID != vid
            && CGDisplayVendorNumber(physicalMainID) != 0x5246
            && !isHeadlessPlaceholderDisplay(physicalMainID)
            && CGDisplayIsOnline(physicalMainID) != 0 {
            var cfg: CGDisplayConfigRef?
            if CGBeginDisplayConfiguration(&cfg) == .success, let cfgRef = cfg {
                let mirErr = CGConfigureDisplayMirrorOfDisplay(cfgRef, physicalMainID, vid)
                if mirErr == .success {
                    let compErr = CGCompleteDisplayConfiguration(cfgRef, .forSession)
                    if compErr == .success {
                        mirroredPhysicalID = physicalMainID
                        Thread.sleep(forTimeInterval: 0.15)
                    } else {
                        macP2pLog("adaptive display: CGCompleteDisplayConfiguration mirror failed (err=\(compErr.rawValue))")
                    }
                } else {
                    CGCancelDisplayConfiguration(cfgRef)
                    macP2pLog("adaptive display: CGConfigureDisplayMirrorOfDisplay skipped (err=\(mirErr.rawValue), phys=\(physicalMainID), vid=\(vid))")
                }
            }
        }

        return vid
    }

    private func selectExactVirtualDisplayMode(_ vid: CGDirectDisplayID, logW: Int, logH: Int, useHiDpi: Bool) {
        let opts = [kCGDisplayShowDuplicateLowResolutionModes as String: kCFBooleanTrue as Any] as CFDictionary
        guard let modes = CGDisplayCopyAllDisplayModes(vid, opts) as? [CGDisplayMode], !modes.isEmpty else { return }
        let wanted = modes.first(where: { m in
            abs(m.width - logW) <= 2
                && abs(m.height - logH) <= 2
                && (useHiDpi ? (m.pixelWidth >= m.width * 2) : (m.pixelWidth == m.width))
        }) ?? modes.first(where: { m in
            abs(m.width - logW) <= 2 && abs(m.height - logH) <= 2
        })
        if let target = wanted {
            let cur = CGDisplayCopyDisplayMode(vid)
            let alreadyExact = (cur != nil)
                && cur!.width == target.width
                && cur!.height == target.height
                && cur!.pixelWidth == target.pixelWidth
                && cur!.pixelHeight == target.pixelHeight
            if !alreadyExact {
                let err = CGDisplaySetDisplayMode(vid, target, nil)
                if err != .success {
                    macP2pLog("adaptive display: CGDisplaySetDisplayMode(\(vid) -> \(target.width)x\(target.height) px=\(target.pixelWidth)x\(target.pixelHeight)) err=\(err.rawValue)")
                }
            }
        }
        // 等待 WindowServer 提交新 bounds，避免随后 ScreenCaptureKit 与鼠标映射读到旧尺寸。
        for _ in 0..<8 {
            let b = CGDisplayBounds(vid)
            if abs(Int(b.width.rounded()) - logW) <= 2 && abs(Int(b.height.rounded()) - logH) <= 2 {
                Thread.sleep(forTimeInterval: 0.05)
                break
            }
            Thread.sleep(forTimeInterval: 0.04)
        }
        let finalBounds = CGDisplayBounds(vid)
        let finalMode = CGDisplayCopyDisplayMode(vid)
        macP2pLog("adaptive display: verified display \(vid) bounds=\(Int(finalBounds.origin.x)),\(Int(finalBounds.origin.y)) \(Int(finalBounds.width))x\(Int(finalBounds.height)) px=\(finalMode?.pixelWidth ?? 0)x\(finalMode?.pixelHeight ?? 0)")
    }

    private func waitForVirtualDisplayReady(_ vid: CGDirectDisplayID) {
        for _ in 0..<12 {
            if CGDisplayIsOnline(vid) != 0,
               let m = CGDisplayCopyDisplayMode(vid),
               m.width > 0 && m.height > 0 {
                Thread.sleep(forTimeInterval: 0.08)
                return
            }
            Thread.sleep(forTimeInterval: 0.05)
        }
    }

    private func teardownVirtualDisplayLocked() {
        if mirroredPhysicalID != 0 {
            var cfg: CGDisplayConfigRef?
            if CGBeginDisplayConfiguration(&cfg) == .success, let cfgRef = cfg {
                CGConfigureDisplayMirrorOfDisplay(cfgRef, mirroredPhysicalID, kCGNullDirectDisplay)
                CGCompleteDisplayConfiguration(cfgRef, .forSession)
            }
            macP2pLog("adaptive display: unmirrored physical display \(mirroredPhysicalID)")
            mirroredPhysicalID = 0
        }
        if virtualDisplay != nil {
            macP2pLog("adaptive display: releasing virtual display \(virtualDisplayID)")
            virtualDisplay = nil
            virtualDisplayID = 0
        }
    }
}

final class P2pMacStreamSession: NSObject, SCStreamOutput, SCStreamDelegate {
    private let mux: MacP2pReliableMux
    private let ctlStream: MacP2pMuxStream
    private let fileStreamLock = NSLock()
    private var fileStream: MacP2pMuxStream?
    private let fileQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.file", qos: .utility)
    private var fileBuffer = Data()
    private let queue = DispatchQueue(label: "cn.remoteflow.mac-p2p.session", qos: .userInteractive)
    private let videoQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.video", qos: .userInteractive)
    private let inputQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.input", qos: .userInteractive)
    private let sendQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.tx", qos: .userInteractive)
    private let patchQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.patch", qos: .utility)
    private let audioQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.audio", qos: .userInteractive)
    private let fileReceiver = MacHostFileReceiver()
    private let clipFileReceiver = MacClipboardFileBatchReceiver()
    private let clipFileSender = MacClipboardFileSendCoordinator()
    private let audioEncoder = MacImaAdpcmEncoder()
    private var audioEnabled = true

    private var lineBuffer = Data()
    private var closed = false
    var isActive: Bool { !closed }
    private var stream: SCStream?
    private var activeFilter: SCContentFilter?
    private var usingNativeNv12 = false
    private var encoder: H264Encoder?
    private var kickWorkItem: DispatchWorkItem?
    private var kickCount = 0
    private let patchEncoder = MacLosslessPatchEncoder()
    private var latestPixelBuffer: CVPixelBuffer?
    private var lastFrameNs: UInt64 = 0
    private var lastMotionFrameNs: UInt64 = 0
    private var lastMinorPatchNs: UInt64 = 0
    private var minorFrameDirty = false
    private var lastUserInputNs: UInt64 = 0
    private var recentDirtyStartNs: UInt64 = 0
    private var recentDirtyCount: Int = 0
    private var patchSentForStatic = false
    private var patchVisibleOnClient = false
    private var patchResetAll = true
    private var patchGen: UInt64 = 0
    private var patchContinuationWaves = 0
    private var patchBackoffUntilNs: UInt64 = 0
    private var lastPatchSentNs: UInt64 = 0
    private var videoMotionWindowStartNs: UInt64 = 0
    private var videoMotionFramesInWindow = 0
    private var patchTimer: DispatchSourceTimer?

    private var frameSeq: UInt32 = 1
    private var preferHevc = true
    private let displayBoundsLock = NSLock()
    private var activeDisplayID: CGDirectDisplayID = 0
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
    private var requestedTargetFps = 0
    private var singleLayerHighRefresh = false
    private var adaptResolution = false
    private var clientViewportW = 0
    private var clientViewportH = 0
    private var clientScaleFactor: Double = 1.0
    private var preferredDisplayID: CGDirectDisplayID?
    private var switchingDisplay = false
    private var captureStarting = false
    private var captureGen: UInt64 = 0
    private var lastIdrReqNs: UInt64 = 0
    private let adaptiveDisplayOwner = UUID()
    private var pendingViewportWork: DispatchWorkItem?
    private var dynamicFpsCap = 60
    private var lastEncodedFrameNs: UInt64 = 0
    private var baseBitrateKbps = 12000
    private var effectiveTargetBitrateKbps = 12000
    private var adaptiveBitrateKbps = 12000
    private var adaptiveFecGroupSize = 8
    private var goodNetStreak = 0

    // 12 帧有界分片环形缓存：毫秒级响应主控端选择性 NACK（0x53 "t":"nack"），仅重传 1~8 个丢包分片，避免整帧 IDR 风暴。
    private let nackSendQueue = DispatchQueue(label: "cn.remoteflow.mac-p2p.nack", qos: .userInteractive)
    private let fastJsonDecoder = JSONDecoder()
    private let nackLock = NSLock()
    private var nackRing: [(frameId: UInt32, packets: [Data])] = []
    private let nackMaxFrames = 12

    private let statLock = NSLock()
    private var initialHelloReplied = false
    private var pendingSendFrames = 0
    private var droppedWhileBacklogged = false
    private var sentFramesInWindow = 0
    private var sentBytesInWindow = 0
    private var droppedFramesInWindow = 0
    private var encodeUsSumInWindow: Int64 = 0

    private let eventSource: CGEventSource? = {
        let src = CGEventSource(stateID: .combinedSessionState)
        src?.localEventsSuppressionInterval = 0.0
        return src
    }()
    private let moveLock = NSLock()
    private var pendingMoveNorm: (nx: Double, ny: Double)?
    private var moveScheduled = false
    private var lastMovePostNs: UInt64 = 0
    private var lastCursorPoint: CGPoint?
    private let inputSeqLock = NSLock()
    private var seenInputSeqs = Set<UInt32>()
    private var seenInputSeqOrder: [UInt32] = []
    private var leftButtonDown = false
    private var rightButtonDown = false
    private var activeModKeys: Set<CGKeyCode> = []
    private let clipboardLock = NSLock()
    private var lastClipboardChangeCount = NSPasteboard.general.changeCount
    private var lastClipboardDigest = ""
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
    private let virtualMic = MacVirtualMicSink()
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
            } else if ptype == MacP2pPacketType.mediaMicAudioChunk.rawValue {
                self.virtualMic.enqueueAdpcmPacket(plain)
            }
        }
    }

    /// 原始 UDP 0x53 极速通道与可靠控制流双发去重：同一键鼠事件以先到者为准精确执行 1 次（0ms 无队头阻塞 + 100% 不丢包）。
    private func claimInputSeq(_ seq: UInt32?) -> Bool {
        guard let s = seq, s != 0 else { return true }
        inputSeqLock.lock()
        defer { inputSeqLock.unlock() }
        if seenInputSeqs.contains(s) { return false }
        seenInputSeqs.insert(s)
        seenInputSeqOrder.append(s)
        if seenInputSeqOrder.count > 256 {
            let old = seenInputSeqOrder.removeFirst()
            seenInputSeqs.remove(old)
        }
        return true
    }

    private func handleFastRawControl(_ data: Data) {
        guard let msg = try? fastJsonDecoder.decode(ClientControlMsg.self, from: data) else { return }
        switch msg.t {
        case "mouse":
            if msg.a == "down" || msg.a == "up" {
                guard claimInputSeq(msg._s) else { return }
                var clearRightClickPatch = false
                var clearWipe = false
                let nowClickNs = DispatchTime.now().uptimeNanoseconds
                statLock.lock()
                lastUserInputNs = nowClickNs
                patchGen &+= 1
                let inFlightOrRecent = (patchContinuationWaves > 0) || (lastPatchSentNs > 0 && nowClickNs >= lastPatchSentNs && (nowClickNs - lastPatchSentNs) < 2_500_000_000)
                if inFlightOrRecent {
                    patchResetAll = true
                    patchContinuationWaves = 0
                }
                if msg.a == "down" && (msg.b ?? 0) == 2 && (patchVisibleOnClient || inFlightOrRecent) {
                    patchVisibleOnClient = false
                    clearRightClickPatch = true
                    clearWipe = inFlightOrRecent
                }
                statLock.unlock()
                if clearRightClickPatch {
                    // 严格走有序可靠控制流，且必须异步切到 queue 发送（严禁在 mux.ioQueue 上同步调用 ctlStream.send，
                    // 否则窗口满时 windowCond.wait 会阻断 ACK 接收线程形成永久自锁）。
                    let seq = patchEncoder.nextSeq()
                    let wipeFlag = clearWipe
                    queue.async { [weak self] in
                        self?.sendCtlJson(["t": "patch_clear", "seq": seq, "wipe": wipeFlag])
                    }
                }
                moveLock.lock(); pendingMoveNorm = nil; moveLock.unlock()
                inputQueue.async { [weak self] in self?.handleMouse(msg) }
            } else if let nx = msg.x, let ny = msg.y {
                moveLock.lock()
                pendingMoveNorm = (nx, ny)
                let shouldDispatch = !moveScheduled
                if shouldDispatch { moveScheduled = true }
                moveLock.unlock()
                if shouldDispatch { inputQueue.async { [weak self] in self?.drainCoalescedMove() } }
            }
        case "key":
            // 键盘事件严格只在可靠有序控制流 ctlStream 上消费（旧客户端双发时同样会经 ctlStream 到达），
            // 彻底杜绝公网 UDP 乱序把 Shift 与标点键（？/?）颠倒导致百度等第三方输入法误切中英或吞标点。
            return
        case "wheel":
            statLock.lock(); lastUserInputNs = DispatchTime.now().uptimeNanoseconds; patchGen &+= 1; statLock.unlock()
            inputQueue.async { [weak self] in self?.handleWheel(msg) }
        case "idr":
            handleIdrRequest()
        case "nack":
            handleNackJson(data)
        case "net_fb":
            applyNetworkFeedback(jsonData: data)
        default:
            queue.async { [weak self] in self?.handleControlJson(data) }
        }
    }

    private func handleNackJson(_ data: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let fidNum = obj["f"] as? NSNumber,
              let indices = obj["c"] as? [Int], !indices.isEmpty else { return }
        let fid = fidNum.uint32Value
        nackLock.lock()
        let cached = nackRing.first(where: { $0.frameId == fid })?.packets
        nackLock.unlock()
        guard let pkts = cached else { return }
        let slice = Array(indices.prefix(8))
        // 使用独立高优先级 NACK 发送队列，彻底避免被视频帧 sendQueue 的 usleep() 节拍队头阻塞。
        nackSendQueue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            for idx in slice where idx >= 0 && idx < pkts.count {
                self.mux.sendRawDatagram(pkts[idx])
            }
        }
    }

    private func handleIdrRequest() {
        let now = DispatchTime.now().uptimeNanoseconds
        statLock.lock()
        if now >= lastIdrReqNs && (now - lastIdrReqNs) < 80_000_000 {
            statLock.unlock()
            return
        }
        lastIdrReqNs = now
        statLock.unlock()

        videoQueue.async { [weak self] in
            guard let self = self, !self.closed, let enc = self.encoder else { return }
            enc.requestKeyframe()
            self.statLock.lock()
            let pb = self.latestPixelBuffer
            self.statLock.unlock()
            // 仅当缓存帧尺寸与当前编码器一致时才立即重编，防止切分辨率后误喂旧尺寸像素缓冲。
            if let pb = pb,
               CVPixelBufferGetWidth(pb) == self.captureWidth,
               CVPixelBufferGetHeight(pb) == self.captureHeight {
                _ = enc.encode(pixelBuffer: pb, pts: CMTime(value: nowMicros(), timescale: 1_000_000))
            }
        }
    }

    func stop() {
        // 先关闭 ctlStream 唤醒可能阻塞在 send()/windowCond.wait() 上的 queue，避免 stop() 死锁至重传超时。
        ctlStream.closeGracefully()
        queue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            self.closed = true
            self.captureGen &+= 1
            self.captureStarting = false
            self.switchingDisplay = false
            macP2pLog("p2p stream session stopped (res=\(self.captureWidth)x\(self.captureHeight) mode=\(self.mux.link.modeLabel))")
            self.clipboardTimer?.cancel(); self.clipboardTimer = nil
            self.statsTimer?.cancel(); self.statsTimer = nil
            self.cursorTimer?.cancel(); self.cursorTimer = nil
            self.patchTimer?.cancel(); self.patchTimer = nil
            self.pendingViewportWork?.cancel(); self.pendingViewportWork = nil
            self.videoQueue.async { [weak self] in
                self?.kickWorkItem?.cancel()
                self?.kickWorkItem = nil
            }
            self.statLock.lock()
            self.latestPixelBuffer = nil
            self.statLock.unlock()
            self.activeFilter = nil
            self.nackLock.lock()
            self.nackRing.removeAll(keepingCapacity: false)
            self.nackLock.unlock()
            self.patchQueue.async { [weak self] in self?.patchEncoder.reset() }
            if let s = self.stream { s.stopCapture { _ in }; self.stream = nil }
            self.encoder?.invalidate(); self.encoder = nil
            self.virtualMic.stop()
            _ = MacAdaptiveDisplayManager.shared.restore(owner: self.adaptiveDisplayOwner)
            self.preferredDisplayID = nil
            self.fileReceiver.disposeAll()
            self.clipFileSender.cancel()
            self.clipFileReceiver.abortAll()
            if self.hasSleepAssertion {
                IOPMAssertionRelease(self.sleepAssertionID)
                self.hasSleepAssertion = false
            }
            self.inputQueue.async { [weak self] in self?.releaseAllModifiers(forceAll: false) }
            self.mux.onRawDatagram = nil
            self.fileStreamLock.lock()
            let fs = self.fileStream
            self.fileStream = nil
            self.fileStreamLock.unlock()
            fs?.closeGracefully()
            self.ctlStream.closeGracefully()
            self.onClosed?(self)
        }
    }

    func attachFileStream(_ stream: MacP2pMuxStream) {
        guard !closed else { stream.closeGracefully(); return }
        fileStreamLock.lock()
        let prev = fileStream
        fileStream = stream
        fileStreamLock.unlock()
        prev?.closeGracefully()
        macP2pLog("clip_file binary stream macstream-file attached")
        stream.onData = { [weak self] data in
            self?.fileQueue.async { self?.handleFileStreamBytes(data) }
        }
        stream.onClosed = { [weak self] in
            guard let self = self else { return }
            self.fileStreamLock.lock()
            if self.fileStream === stream { self.fileStream = nil }
            self.fileStreamLock.unlock()
        }
    }

    private func currentFileStream() -> MacP2pMuxStream? {
        fileStreamLock.lock()
        let fs = fileStream
        fileStreamLock.unlock()
        return fs
    }

    private func sendFileJsonFrame(_ dict: [String: Any], over stream: MacP2pMuxStream) {
        guard !closed, let json = try? JSONSerialization.data(withJSONObject: dict) else { return }
        var frame = Data(capacity: 5 + json.count)
        frame.append(0x01)
        var lenBE = UInt32(json.count).bigEndian
        withUnsafeBytes(of: &lenBE) { frame.append(contentsOf: $0) }
        frame.append(json)
        stream.send(frame)
    }

    private func sendFileRawChunkFrame(fileId: String, chunk: Data, over stream: MacP2pMuxStream) {
        guard !closed, let idData = fileId.data(using: .utf8), idData.count <= 128 else { return }
        let payloadLen = 2 + idData.count + chunk.count
        var frame = Data(capacity: 5 + payloadLen)
        frame.append(0x02)
        var lenBE = UInt32(payloadLen).bigEndian
        withUnsafeBytes(of: &lenBE) { frame.append(contentsOf: $0) }
        var idLenBE = UInt16(idData.count).bigEndian
        withUnsafeBytes(of: &idLenBE) { frame.append(contentsOf: $0) }
        frame.append(idData)
        frame.append(chunk)
        stream.send(frame)
    }

    private func handleFileStreamBytes(_ data: Data) {
        fileBuffer.append(data)
        while fileBuffer.count >= 5 {
            let ftype = fileBuffer[fileBuffer.startIndex]
            let b1 = UInt32(fileBuffer[fileBuffer.startIndex + 1])
            let b2 = UInt32(fileBuffer[fileBuffer.startIndex + 2])
            let b3 = UInt32(fileBuffer[fileBuffer.startIndex + 3])
            let b4 = UInt32(fileBuffer[fileBuffer.startIndex + 4])
            let payloadLen = Int((b1 << 24) | (b2 << 16) | (b3 << 8) | b4)
            if payloadLen < 0 || payloadLen > 1024 * 1024 {
                fileBuffer.removeAll()
                return
            }
            if fileBuffer.count < 5 + payloadLen { break }
            let payload = fileBuffer.subdata(in: 5..<(5 + payloadLen))
            fileBuffer.removeSubrange(0..<(5 + payloadLen))
            if ftype == 0x02 {
                if payload.count >= 3 {
                    let idLen = (Int(payload[0]) << 8) | Int(payload[1])
                    if idLen > 0, idLen <= 128, 2 + idLen < payload.count,
                       let fid = String(data: payload.subdata(in: 2..<(2 + idLen)), encoding: .utf8) {
                        let raw = payload.subdata(in: (2 + idLen)..<payload.count)
                        clipFileReceiver.appendRawChunk(fileId: fid, data: raw)
                    }
                }
            } else if ftype == 0x01 && !payload.isEmpty {
                // 严格在 fileQueue 串行执行 clip_file_begin / clip_file_end，确保与 0x02 原始分片 100% 有序不竞态！
                if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any],
                   let t = obj["t"] as? String {
                    switch t {
                    case "clip_file_begin":
                        let bid = (obj["batch"] as? String) ?? ""
                        let fid = (obj["id"] as? String) ?? ""
                        let name = (obj["name"] as? String) ?? ""
                        let size = (obj["size"] as? NSNumber)?.int64Value ?? 0
                        let cnt = (obj["count"] as? NSNumber)?.intValue ?? 1
                        _ = clipFileReceiver.begin(batchId: bid, fileId: fid, rawName: name, expectedSize: size, count: cnt)
                    case "clip_file_end":
                        if let fid = obj["id"] as? String {
                            let bid = (obj["batch"] as? String) ?? ""
                            if let completed = clipFileReceiver.finish(batchId: bid, fileId: fid) {
                                clipboardLock.lock()
                                lastClipboardDigest = macComputeFilesDigest(completed)
                                if let newCount = macPasteboardWriteFiles(completed) {
                                    lastClipboardChangeCount = newCount
                                }
                                clipboardLock.unlock()
                            }
                        }
                    default:
                        queue.async { [weak self] in self?.handleControlJson(payload) }
                    }
                }
            }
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
        if lineBuffer.count > 4 * 1024 * 1024 { lineBuffer.removeAll() }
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
            requestedTargetFps = max(0, (obj["fps"] as? Int) ?? 0)
            singleLayerHighRefresh = (obj["singleLayer"] as? Bool) ?? false
            adaptResolution = (obj["adaptRes"] as? Bool) ?? false
            if let vw = obj["vpW"] as? Int, let vh = obj["vpH"] as? Int, vw >= 640, vh >= 480 {
                clientViewportW = vw; clientViewportH = vh
            }
            if let sc = obj["scale"] as? Double, sc >= 0.5, sc <= 4.0 {
                clientScaleFactor = sc
            }
            applyQualityPreset(currentQuality)
            if adaptResolution && clientViewportW >= 640 && clientViewportH >= 480 {
                let res = MacAdaptiveDisplayManager.shared.apply(
                    owner: adaptiveDisplayOwner,
                    targetWidth: clientViewportW,
                    targetHeight: clientViewportH,
                    scaleFactor: clientScaleFactor,
                    targetHz: requestedTargetFps
                )
                preferredDisplayID = res.targetDisplayID
                if let summary = res.summary {
                    sendCtlJson(["t": "notice", "msg": summary])
                }
            }
            acquireNoSleepAssertion()
            startCaptureAndReplyHello()
        case "ping":
            if let ts = obj["ts"] { sendCtlJson(["t": "pong", "ts": ts]) }
        case "idr":
            handleIdrRequest()
        case "nack":
            handleNackJson(data)
        case "net_fb":
            applyNetworkFeedback(jsonData: data)
        case "mouse":
            if let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: data) {
                if msg.a == "down" || msg.a == "up" {
                    guard claimInputSeq(msg._s) else { return }
                    var clearRightClickPatch = false
                    var clearWipe = false
                    let nowClickNs = DispatchTime.now().uptimeNanoseconds
                    statLock.lock()
                    lastUserInputNs = nowClickNs
                    // 立即中止在途的静态壁纸无损补丁编码与推送波次，杜绝桌面右键被补丁流阻塞。
                    patchGen &+= 1
                    let inFlightOrRecent = (patchContinuationWaves > 0) || (lastPatchSentNs > 0 && nowClickNs >= lastPatchSentNs && (nowClickNs - lastPatchSentNs) < 2_500_000_000)
                    if inFlightOrRecent {
                        patchResetAll = true
                        patchContinuationWaves = 0
                    }
                    if msg.a == "down" && (msg.b ?? 0) == 2 && (patchVisibleOnClient || inFlightOrRecent) {
                        patchVisibleOnClient = false
                        clearRightClickPatch = true
                        clearWipe = inFlightOrRecent
                    }
                    statLock.unlock()
                    if clearRightClickPatch {
                        let seq = patchEncoder.nextSeq()
                        sendCtlJson(["t": "patch_clear", "seq": seq, "wipe": clearWipe])
                    }
                    moveLock.lock(); pendingMoveNorm = nil; moveLock.unlock()
                    inputQueue.async { [weak self] in self?.handleMouse(msg) }
                } else if let nx = msg.x, let ny = msg.y {
                    moveLock.lock()
                    pendingMoveNorm = (nx, ny)
                    let shouldDispatch = !moveScheduled
                    if shouldDispatch { moveScheduled = true }
                    moveLock.unlock()
                    if shouldDispatch { inputQueue.async { [weak self] in self?.drainCoalescedMove() } }
                }
            }
        case "wheel":
            if let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: data) {
                statLock.lock(); lastUserInputNs = DispatchTime.now().uptimeNanoseconds; patchGen &+= 1; statLock.unlock()
                inputQueue.async { [weak self] in self?.handleWheel(msg) }
            }
        case "key":
            if let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: data) {
                guard claimInputSeq(msg._s) else { return }
                statLock.lock(); lastUserInputNs = DispatchTime.now().uptimeNanoseconds; patchGen &+= 1; statLock.unlock()
                inputQueue.async { [weak self] in self?.handleKey(msg) }
            }
        case "mods_reset":
            inputQueue.async { [weak self] in self?.releaseAllModifiers(forceAll: true) }
        case "text":
            if let s = obj["s"] as? String, !s.isEmpty {
                statLock.lock(); lastUserInputNs = DispatchTime.now().uptimeNanoseconds; patchGen &+= 1; statLock.unlock()
                inputQueue.async { [weak self] in self?.injectUnicodeText(s) }
            }
        case "clip":
            if let s = obj["s"] as? String {
                clipboardLock.lock()
                lastClipboardDigest = "T:\(s)"
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setString(s, forType: .string)
                lastClipboardChangeCount = pb.changeCount
                clipboardLock.unlock()
            }
        case "clip_img":
            if let b64 = obj["d"] as? String, let png = Data(base64Encoded: b64), png.count <= 2 * 1024 * 1024 {
                clipboardLock.lock()
                lastClipboardDigest = "I:\(png.count):\(b64.prefix(32))"
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setData(png, forType: .png)
                lastClipboardChangeCount = pb.changeCount
                clipboardLock.unlock()
            }
        case "clip_file_begin":
            let bid = (obj["batch"] as? String) ?? ""
            let fid = (obj["id"] as? String) ?? ""
            let name = (obj["name"] as? String) ?? ""
            let size = (obj["size"] as? NSNumber)?.int64Value ?? 0
            let cnt = (obj["count"] as? NSNumber)?.intValue ?? 1
            _ = clipFileReceiver.begin(batchId: bid, fileId: fid, rawName: name, expectedSize: size, count: cnt)
        case "clip_file_chunk":
            if let fid = obj["id"] as? String, let b64 = obj["d"] as? String {
                clipFileReceiver.appendChunk(fileId: fid, base64: b64)
            }
        case "clip_file_end":
            if let fid = obj["id"] as? String {
                let bid = (obj["batch"] as? String) ?? ""
                if let completed = clipFileReceiver.finish(batchId: bid, fileId: fid) {
                    clipboardLock.lock()
                    lastClipboardDigest = macComputeFilesDigest(completed)
                    if let newCount = macPasteboardWriteFiles(completed) {
                        lastClipboardChangeCount = newCount
                    }
                    clipboardLock.unlock()
                }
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
        case "mic":
            let wantOn = (obj["on"] as? Bool) ?? false
            if wantOn {
                let (ok, devName, msg) = virtualMic.start()
                let canInstall = !ok && MacVirtualMicSink.installedVirtualDeviceName() == nil
                sendCtlJson(["t": "mic_status", "ready": ok, "canInstall": canInstall, "device": devName, "msg": msg])
            } else {
                virtualMic.stop()
            }
        case "mic_install":
            MacVirtualMicSink.installBlackHoleDriverAsync { [weak self] ok, devName, msg in
                self?.queue.async {
                    guard let self = self, !self.closed else { return }
                    self.sendCtlJson(["t": "mic_install_done", "ok": ok, "device": devName, "msg": msg])
                }
            }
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
            if let rf = obj["fps"] as? Int {
                let norm = max(0, rf)
                if norm != requestedTargetFps { requestedTargetFps = norm; needRestart = true }
            }
            if let sl = obj["singleLayer"] as? Bool, sl != singleLayerHighRefresh {
                singleLayerHighRefresh = sl
                needRestart = true
            }
            if let vw = obj["vpW"] as? Int, let vh = obj["vpH"] as? Int, vw >= 640, vh >= 480 {
                clientViewportW = vw; clientViewportH = vh
            }
            if let sc = obj["scale"] as? Double, sc >= 0.5, sc <= 4.0 {
                clientScaleFactor = sc
            }
            if let ar = obj["adaptRes"] as? Bool {
                let toggled = (ar != adaptResolution)
                adaptResolution = ar
                pendingViewportWork?.cancel(); pendingViewportWork = nil
                if ar {
                    if clientViewportW >= 640 && clientViewportH >= 480 {
                        switchingDisplay = true
                        let res = MacAdaptiveDisplayManager.shared.apply(
                            owner: adaptiveDisplayOwner,
                            targetWidth: clientViewportW,
                            targetHeight: clientViewportH,
                            scaleFactor: clientScaleFactor,
                            targetHz: requestedTargetFps
                        )
                        preferredDisplayID = res.targetDisplayID
                        if let summary = res.summary { sendCtlJson(["t": "notice", "msg": summary]) }
                        if res.changed || toggled { needRestart = true } else { switchingDisplay = false }
                    }
                } else {
                    switchingDisplay = true
                    let restored = MacAdaptiveDisplayManager.shared.restore(owner: adaptiveDisplayOwner)
                    preferredDisplayID = nil
                    if restored || toggled {
                        sendCtlJson(["t": "notice", "msg": "已恢复远程默认显示设置"])
                        needRestart = true
                    } else {
                        switchingDisplay = false
                    }
                }
            }
            applyQualityPreset(currentQuality)
            if needRestart { restartCapture() }
        case "vp":
            if let vw = obj["w"] as? Int, let vh = obj["h"] as? Int, vw >= 640, vh >= 480 {
                let prevW = clientViewportW
                let prevH = clientViewportH
                let prevScale = clientScaleFactor
                clientViewportW = vw
                clientViewportH = vh
                if let sc = obj["scale"] as? Double, sc >= 0.5, sc <= 4.0 { clientScaleFactor = sc }
                if let ar = obj["adaptRes"] as? Bool { adaptResolution = ar }
                let scaleChanged = abs(clientScaleFactor - prevScale) >= 0.05
                if adaptResolution && (abs(vw - prevW) >= 16 || abs(vh - prevH) >= 16 || scaleChanged || preferredDisplayID == nil) {
                    scheduleAdaptiveDisplayResize(delay: (prevW == 0 || preferredDisplayID == nil || scaleChanged) ? 0.08 : 0.45)
                }
            }
        case "restart":
            sendCtlJson(["t": "notice", "msg": "正在重启 Mac 轻代理…"])
            stop()
            performMacAgentSelfRestart()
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

    private func resolveTargetFps(displayHz: Double, capW: Int) -> Int {
        let req = requestedTargetFps
        #if arch(arm64)
        let screenCap = max(60, min(120, Int(displayHz.rounded())))
        if req > 0 {
            let norm = req >= 105 ? 120 : (req >= 75 ? 90 : 60)
            let capped = min(norm, screenCap)
            return currentQuality == "smooth" ? min(capped, 90) : capped
        }
        // 自动档：跟随 Mac 显示器原生高刷（ProMotion / 120Hz 外接屏自动跑满 120 FPS）。
        if displayHz >= 115.0 { return currentQuality == "smooth" ? 90 : 120 }
        if displayHz >= 85.0 { return 90 }
        return 60
        #else
        if req > 0 {
            let norm = req >= 75 ? 90 : 60
            return (currentQuality == "retina" && capW > 2560) ? min(norm, 60) : norm
        }
        return (currentQuality == "retina" && capW > 2560) ? 45 : 60
        #endif
    }

    private func computeScaledBitrate(baseKbps: Int, fps: Int) -> Int {
        let isLan = (mux.link.modeLabel == "内网 UDP")
        let capKbps = isLan ? 65000 : 45000
        // 按实际采集像素量自适应码率：1080p（~2.07M px）无需 45 Mbps 过度码率导致大帧分片拥塞，
        // 4K/Retina 高分屏再按面积比例上浮，兼顾极致清晰度与 60fps 零排队延迟。
        let pixels = max(1, captureWidth * captureHeight)
        let resScale: Double
        if pixels <= 2_200_000 {
            resScale = 0.62
        } else if pixels <= 4_000_000 {
            resScale = 0.85
        } else {
            resScale = 1.0
        }
        let fpsScale = fps <= 60 ? 1.0 : pow(Double(fps) / 60.0, 0.85)
        let singleBoost = singleLayerHighRefresh ? 1.25 : 1.0
        let minFloor = isLan ? 4000 : 2000
        return min(capKbps, max(minFloor, Int((Double(baseKbps) * resScale * fpsScale * singleBoost).rounded())))
    }

    private func applyQualityPreset(_ quality: String) {
        let isLan = (mux.link.modeLabel == "内网 UDP")
        #if arch(arm64)
        // Apple Silicon（M1–M6）：
        // • 超清原画（retina）：画质零妥协（内网 45 Mbps / 公网 P2P 28 Mbps，0.88 品质 + 完整 4:4:4 无损静屏补丁，绝不降帧率）；
        // • 高清均衡（balanced）：公网 12 Mbps / 内网 22 Mbps（0.80 品质 + 弱网动态帧率）；
        // • 流畅优先（smooth）：公网 3.5 Mbps / 内网 6 Mbps（0.72 品质 + 零静态补丁，极致弱网低延迟）。
        switch quality {
        case "smooth":
            currentFps = 60
            baseBitrateKbps = isLan ? 6000 : 3500
        case "retina":
            currentFps = 60
            baseBitrateKbps = isLan ? 45000 : 28000
        default:
            currentFps = 60
            baseBitrateKbps = isLan ? 22000 : 12000
        }
        #else
        switch quality {
        case "smooth":
            currentFps = 60
            baseBitrateKbps = isLan ? 5000 : 3000
        case "retina":
            currentFps = 60
            baseBitrateKbps = isLan ? 36000 : 22000
        default:
            currentFps = 60
            baseBitrateKbps = isLan ? 18000 : 10000
        }
        #endif
        dynamicFpsCap = currentFps
        adaptiveBitrateKbps = baseBitrateKbps
    }

    private func computeCaptureDimensions(logicalW: Int, logicalH: Int, scale: Double) -> (Int, Int) {
        let nativeW = Int(Double(logicalW) * scale)
        let nativeH = Int(Double(logicalH) * scale)
        // 当启用自适应分辨率/缩放且远端处于 2x HiDPI 超采样时（例如 2560×1340 @ 150% → 1706×894 @ 2x = 3412×1788），
        // 采集输出严格对齐客户端目标物理尺寸（clientViewportW×clientViewportH），由 ScreenCaptureKit GPU 硬件一步下采样，
        // 既获得 2x 超采样锐利字体与精确 150% 字号，又保持 1:1 物理像素零滚动条、零额外码率开销。
        if adaptResolution && clientViewportW >= 640 && clientViewportH >= 480 && logicalW > 0 && logicalH > 0 {
            let reqW = min(3840, clientViewportW & ~1)
            let reqH = min(2160, clientViewportH & ~1)
            let dispAspect = Double(logicalW) / Double(logicalH)
            let reqAspect = Double(reqW) / Double(max(1, reqH))
            if abs(dispAspect - reqAspect) / max(0.01, dispAspect) <= 0.025 {
                if currentQuality == "smooth" && reqW > 1440 {
                    let ratio = 1440.0 / Double(reqW)
                    return (1440, max(240, Int((Double(reqH) * ratio).rounded()) & ~1))
                }
                return (max(320, reqW), max(240, reqH))
            }
        }
        let qualityMaxW: Int
        #if arch(arm64)
        switch currentQuality {
        case "smooth": qualityMaxW = min(logicalW, 1440)
        case "retina": qualityMaxW = min(nativeW, 5120)
        default:
            let balancedCap = adaptResolution ? 3840 : (viewportMaxW >= 1920 ? min(viewportMaxW, 2880) : 2560)
            qualityMaxW = min(nativeW, balancedCap)
        }
        #else
        switch currentQuality {
        case "smooth": qualityMaxW = min(logicalW, 1440)
        case "retina": qualityMaxW = min(nativeW, 3840)
        default: qualityMaxW = min(nativeW, adaptResolution ? 3840 : 1920)
        }
        #endif
        var targetW = nativeW <= qualityMaxW ? nativeW : Int(Double(nativeW) * Double(qualityMaxW) / Double(max(1, nativeW)))
        var targetH = nativeW <= qualityMaxW ? nativeH : Int(Double(nativeH) * Double(qualityMaxW) / Double(max(1, nativeW)))

        if !adaptResolution && currentQuality != "retina" && viewportMaxW >= 960 && viewportMaxH >= 540 {
            let vpRatio = min(1.0, (Double(viewportMaxW) * 1.05) / Double(max(1, targetW)), (Double(viewportMaxH) * 1.05) / Double(max(1, targetH)))
            if vpRatio < 0.92 {
                targetW = Int(Double(targetW) * vpRatio)
                targetH = Int(Double(targetH) * vpRatio)
            }
        }
        let alignedW = adaptResolution ? max(320, targetW & ~1) : max(320, (targetW + 8) & ~15)
        let alignedH = adaptResolution ? max(240, targetH & ~1) : max(240, Int((Double(alignedW) * Double(nativeH) / Double(max(1, nativeW))).rounded()) & ~1)
        return (min(nativeW, alignedW) & ~1, min(nativeH, alignedH) & ~1)
    }

    private func scheduleAdaptiveDisplayResize(delay: Double = 0.45) {
        pendingViewportWork?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self = self, !self.closed, self.adaptResolution else { return }
            guard self.clientViewportW >= 640 && self.clientViewportH >= 480 else { return }
            self.switchingDisplay = true
            let res = MacAdaptiveDisplayManager.shared.apply(
                owner: self.adaptiveDisplayOwner,
                targetWidth: self.clientViewportW,
                targetHeight: self.clientViewportH,
                scaleFactor: self.clientScaleFactor,
                targetHz: self.requestedTargetFps
            )
            self.preferredDisplayID = res.targetDisplayID
            if res.changed {
                if let summary = res.summary { self.sendCtlJson(["t": "notice", "msg": summary]) }
                self.restartCapture()
            } else {
                // 逻辑尺寸不变但 DPI 缩放变化（如 150% → 200%）时，采集像素尺寸仍可能变化，需按需重启采集。
                self.displayBoundsLock.lock()
                let curBounds = self.displayBounds
                self.displayBoundsLock.unlock()
                let (nextW, nextH) = self.computeCaptureDimensions(logicalW: Int(curBounds.width), logicalH: Int(curBounds.height), scale: self.displayScale)
                if abs(nextW - self.captureWidth) >= 2 || abs(nextH - self.captureHeight) >= 2 {
                    self.restartCapture()
                } else {
                    self.switchingDisplay = false
                }
            }
        }
        pendingViewportWork = work
        queue.asyncAfter(deadline: .now() + delay, execute: work)
    }

    private func startCaptureAndReplyHello(retryCount: Int = 0) {
        if closed { return }
        if retryCount == 0 {
            if captureStarting { return }
            captureStarting = true
            captureGen &+= 1
        }
        let gen = captureGen
        let accessOk = AXIsProcessTrusted()
        SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { [weak self] content, error in
            guard let self = self else { return }
            self.queue.async { [weak self] in
                guard let self = self, !self.closed, self.captureGen == gen else { return }
                guard error == nil, let displays = content?.displays, !displays.isEmpty else {
                    self.captureStarting = false
                    self.switchingDisplay = false
                    let b = CGDisplayBounds(CGMainDisplayID())
                    self.sendCtlJson([
                        "t": "hello_ack", "ok": true, "agentVersion": kAgentVersion, "agentBuild": kAgentBuild,
                        "width": max(640, Int(b.width)), "height": max(480, Int(b.height)),
                        "pixelWidth": max(640, Int(b.width)), "pixelHeight": max(480, Int(b.height)),
                        "scaleFactor": 1.0, "screenRecording": false, "accessibility": accessOk,
                        "displayCount": 0, "activeDisplay": 0, "codec": "h264", "transport": self.mux.link.modeLabel
                    ])
                    self.statLock.lock()
                    self.initialHelloReplied = true
                    self.statLock.unlock()
                    self.startTimers()
                    return
                }

                self.totalDisplays = displays.count
                var idx = min(self.activeDisplayIndex, displays.count - 1)
                if let wantedID = self.preferredDisplayID {
                    if let matchedIdx = displays.firstIndex(where: { $0.displayID == wantedID }) {
                        idx = matchedIdx
                    } else if retryCount < 4 {
                        self.queue.asyncAfter(deadline: .now() + 0.2) { [weak self] in
                            guard let self = self, !self.closed, self.captureGen == gen else { return }
                            self.startCaptureAndReplyHello(retryCount: retryCount + 1)
                        }
                        return
                    }
                }
                self.activeDisplayIndex = idx
                let display = displays[idx]
                let liveBounds = CGDisplayBounds(display.displayID)
                self.displayBoundsLock.lock()
                self.activeDisplayID = display.displayID
                self.displayBounds = liveBounds
                self.displayBoundsLock.unlock()
                let mode = CGDisplayCopyDisplayMode(display.displayID)
                let scale = (mode != nil && liveBounds.width > 0) ? Double(mode!.pixelWidth) / Double(liveBounds.width) : 2.0
                self.displayScale = max(1.0, scale)
                let (capW, capH) = self.computeCaptureDimensions(logicalW: Int(liveBounds.width), logicalH: Int(liveBounds.height), scale: self.displayScale)
                self.captureWidth = capW
                self.captureHeight = capH
                let displayHz = mode?.refreshRate ?? 60.0
                let effectiveFps = self.resolveTargetFps(displayHz: displayHz, capW: capW)
                self.currentFps = effectiveFps
                self.dynamicFpsCap = effectiveFps
                let scaledKbps = self.computeScaledBitrate(baseKbps: self.baseBitrateKbps, fps: effectiveFps)
                self.effectiveTargetBitrateKbps = scaledKbps
                self.adaptiveBitrateKbps = scaledKbps
                self.patchQueue.async { [weak self] in self?.patchEncoder.reset() }

                let enc = H264Encoder { [weak self] isKey, isHevc, tsUs, encUs, annexB in
                    self?.sendVideoFrameOverP2p(isKey: isKey, isHevc: isHevc, tsUs: tsUs, encUs: encUs, annexB: annexB)
                }
                #if arch(arm64)
                let encQuality: Float = self.singleLayerHighRefresh ? 0.94 : ((self.currentQuality == "retina") ? 0.88 : (self.currentQuality == "smooth" ? 0.72 : 0.80))
                #else
                let encQuality: Float = self.singleLayerHighRefresh ? 0.90 : ((self.currentQuality == "retina") ? 0.82 : (self.currentQuality == "smooth" ? 0.68 : 0.76))
                #endif
                enc.configure(width: capW, height: capH, fps: effectiveFps, bitrateKbps: self.adaptiveBitrateKbps, preferHevc: self.preferHevc, quality: encQuality)
                self.encoder = enc

                let filter = SCContentFilter(display: display, excludingWindows: [])
                self.activeFilter = filter
                let scCfg = SCStreamConfiguration()
                scCfg.width = capW
                scCfg.height = capH
                scCfg.scalesToFit = true
                scCfg.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(effectiveFps))
                if #available(macOS 14.0, *) {
                    scCfg.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
                    scCfg.colorMatrix = kCVImageBufferYCbCrMatrix_ITU_R_709_2
                    self.usingNativeNv12 = true
                } else {
                    scCfg.pixelFormat = kCVPixelFormatType_32BGRA
                    self.usingNativeNv12 = false
                }
                scCfg.colorSpaceName = CGColorSpace.sRGB
                macP2pLog("stream started: build=\(kAgentBuild) codec=\(enc.isHevc ? "hevc" : "h264") hw=\(enc.isHardware) fmt=\(self.usingNativeNv12 ? "NV12-ZeroCopy" : "BGRA") res=\(capW)x\(capH) fps=\(effectiveFps) kbps=\(self.adaptiveBitrateKbps) singleLayer=\(self.singleLayerHighRefresh)")
                scCfg.showsCursor = false
                scCfg.queueDepth = 5
                scCfg.capturesAudio = true
                scCfg.excludesCurrentProcessAudio = true
                scCfg.sampleRate = 48000
                scCfg.channelCount = 2

                let scStream = SCStream(filter: filter, configuration: scCfg, delegate: self)
                do {
                    try scStream.addStreamOutput(self, type: .screen, sampleHandlerQueue: self.videoQueue)
                    try? scStream.addStreamOutput(self, type: .audio, sampleHandlerQueue: self.audioQueue)
                    self.stream = scStream
                    scStream.startCapture { [weak self] capErr in
                        guard let self = self else { return }
                        self.queue.async { [weak self] in
                            guard let self = self, !self.closed, self.captureGen == gen else {
                                if capErr == nil { scStream.stopCapture { _ in } }
                                return
                            }
                            self.captureStarting = false
                            self.switchingDisplay = false
                            if capErr != nil {
                                self.stream = nil
                            }
                            self.sendCtlJson([
                                "t": "hello_ack",
                                "ok": true,
                                "agentVersion": kAgentVersion,
                                "agentBuild": kAgentBuild,
                                "width": Int(liveBounds.width),
                                "height": Int(liveBounds.height),
                                "pixelWidth": capW,
                                "pixelHeight": capH,
                                "scaleFactor": self.displayScale,
                                "screenRecording": capErr == nil,
                                "accessibility": AXIsProcessTrusted(),
                                "displayCount": displays.count,
                                "activeDisplay": idx,
                                "codec": enc.isHevc ? "hevc" : "h264",
                                "transport": self.mux.link.modeLabel,
                                "maxFps": effectiveFps
                            ])
                            self.statLock.lock()
                            self.initialHelloReplied = true
                            self.statLock.unlock()
                            self.encoder?.requestKeyframe()
                            self.startTimers()
                        }
                    }
                } catch {
                    self.captureStarting = false
                    self.switchingDisplay = false
                    self.stream = nil
                    self.sendCtlJson(["t": "hello_ack", "ok": false, "error": "启动 ScreenCaptureKit 失败：\(error.localizedDescription)"])
                }
            }
        }
    }

    private func restartCapture() {
        switchingDisplay = true
        captureGen &+= 1
        captureStarting = false
        let gen = captureGen
        statLock.lock()
        latestPixelBuffer = nil
        patchGen &+= 1
        patchResetAll = true
        patchContinuationWaves = 0
        droppedWhileBacklogged = false
        let wasVisible = patchVisibleOnClient
        let wipeForSingleLayer = singleLayerHighRefresh
        patchVisibleOnClient = false
        statLock.unlock()
        if wasVisible || wipeForSingleLayer {
            sendCtlJson(["t": "patch_clear", "seq": patchEncoder.nextSeq(), "wipe": true])
        }
        // 切分辨率/切换显示器前先销毁旧编码器，杜绝旧分辨率尾部 P 帧混入新分辨率流触发客户端 HEVC Decoder failure。
        encoder?.invalidate()
        encoder = nil
        if let s = stream {
            stream = nil
            s.stopCapture { [weak self] _ in
                self?.queue.async { [weak self] in
                    guard let self = self, !self.closed, self.captureGen == gen else { return }
                    self.startCaptureAndReplyHello()
                }
            }
        } else {
            startCaptureAndReplyHello()
        }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        if type == .audio {
            guard !closed, audioEnabled else { return }
            statLock.lock()
            let ready = initialHelloReplied
            statLock.unlock()
            guard ready else { return }
            audioEncoder.ingestSampleBuffer(sampleBuffer) { [weak self] pkt in
                guard let self = self, !self.closed, self.audioEnabled else { return }
                self.mux.sendRawDatagram(pkt)
            }
            return
        }
        guard type == .screen, !closed, CMSampleBufferDataIsReady(sampleBuffer),
              isCompleteScreenSampleBuffer(sampleBuffer),
              let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }

        let nowNs = DispatchTime.now().uptimeNanoseconds
        statLock.lock()
        latestPixelBuffer = pixelBuffer
        lastFrameNs = nowNs
        if nowNs >= recentDirtyStartNs && (nowNs - recentDirtyStartNs) <= 200_000_000 {
            recentDirtyCount += 1
        } else {
            recentDirtyStartNs = nowNs
            recentDirtyCount = 1
        }
        // 关键修复：macOS ScreenCaptureKit 在静屏时仍可能因光标闪烁/窗口合成持续吐 40fps 极小帧（~270kbps，单帧 <1KB）。
        // 若每帧都重置 lastMotionFrameNs 与 patchGen，静屏 200ms 门槛永远无法满足，导致 0 块无损原图补丁！
        // 仅在近期有键鼠输入（550ms 内）或真正高码率运动帧（在 sendVideoFrameOverP2p 按编码字节量判定）时才判定为动态并清补丁；
        // 静屏微帧仅置 minorFrameDirty=true，由后台低频增量更新变化瓦片，绝不阻断或清空 4:4:4 无损原图层。
        let recentInput = (nowNs >= lastUserInputNs) && ((nowNs - lastUserInputNs) <= 550_000_000)
        var needClearPatch = false
        var clearWipe = false
        if recentInput {
            let inFlightOrRecent = (patchContinuationWaves > 0) || (lastPatchSentNs > 0 && nowNs >= lastPatchSentNs && (nowNs - lastPatchSentNs) < 2_500_000_000)
            lastMotionFrameNs = nowNs
            patchSentForStatic = false
            patchContinuationWaves = 0
            patchGen &+= 1
            if inFlightOrRecent {
                patchResetAll = true
            }
            if patchVisibleOnClient || inFlightOrRecent {
                patchVisibleOnClient = false
                needClearPatch = true
                clearWipe = inFlightOrRecent
            }
        } else {
            minorFrameDirty = true
        }
        statLock.unlock()

        if needClearPatch {
            // 严格走有序可靠控制流，杜绝 UDP 快通道抢跑杀死在途瓦片导致旧窗口残片钉死！
            let seq = patchEncoder.nextSeq()
            let dict: [String: Any] = ["t": "patch_clear", "seq": seq, "wipe": clearWipe]
            queue.async { [weak self] in self?.sendCtlJson(dict) }
        }

        statLock.lock()
        let sendBacklog = pendingSendFrames
        let maxPendingFrames = (currentFps >= 90) ? 3 : 2
        let fpsCap = (currentQuality == "retina") ? currentFps : dynamicFpsCap
        let minIntervalNs: UInt64 = fpsCap < currentFps ? (1_000_000_000 / UInt64(max(20, fpsCap))) : 0
        let tooSoonForDynFps = minIntervalNs > 0 && lastEncodedFrameNs > 0 && nowNs > lastEncodedFrameNs && (nowNs - lastEncodedFrameNs) < minIntervalNs
        if sendBacklog >= maxPendingFrames || tooSoonForDynFps {
            droppedFramesInWindow += 1
            droppedWhileBacklogged = true
            statLock.unlock()
            return
        }
        droppedWhileBacklogged = false
        lastEncodedFrameNs = nowNs
        statLock.unlock()

        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        if let enc = encoder, !enc.encode(pixelBuffer: pixelBuffer, pts: pts) {
            statLock.lock()
            droppedFramesInWindow += 1
            droppedWhileBacklogged = true
            statLock.unlock()
        } else {
            // 仅在画面真正停稳后（>= 3 帧间隔，最低 55ms）补发 1 帧 ~200B skip-P 帧推出 D3D11 DPB 尾帧：
            // 绝不再在 18ms 处打断 45–60fps 连续运动流（根治旧帧重编码抢占编码槽导致的 40fps 抖动/双闪）。
            kickCount = 0
            let kickDelayMs = max(55, (1000 / max(30, currentFps)) * 3)
            scheduleTrailingKickOnVideoQueue(delayMs: kickDelayMs)
        }
    }

    private func scheduleTrailingKickOnVideoQueue(delayMs: Int) {
        kickWorkItem?.cancel()
        let minQuietNs = UInt64(max(45, delayMs - 5)) * 1_000_000
        let item = DispatchWorkItem { [weak self] in
            guard let self = self, !self.closed else { return }
            self.statLock.lock()
            let pb = self.latestPixelBuffer
            let busy = self.pendingSendFrames > 0
            let nowNs = DispatchTime.now().uptimeNanoseconds
            let quietEnough = (nowNs >= self.lastFrameNs) && ((nowNs - self.lastFrameNs) >= minQuietNs)
            self.statLock.unlock()
            guard !busy, quietEnough, let frameBuf = pb, let enc = self.encoder else { return }
            self.kickCount += 1
            _ = enc.encode(pixelBuffer: frameBuf, pts: CMTime(value: nowMicros(), timescale: 1_000_000))
        }
        kickWorkItem = item
        videoQueue.asyncAfter(deadline: .now() + .milliseconds(delayMs), execute: item)
    }

    private func flushTailFrameIfNeeded() {
        guard !closed else { return }
        statLock.lock()
        guard pendingSendFrames == 0, droppedWhileBacklogged, let pb = latestPixelBuffer else {
            statLock.unlock()
            return
        }
        droppedWhileBacklogged = false
        lastEncodedFrameNs = DispatchTime.now().uptimeNanoseconds
        statLock.unlock()

        let pts = CMTime(value: nowMicros(), timescale: 1_000_000)
        if let enc = encoder, !enc.encode(pixelBuffer: pb, pts: pts) {
            statLock.lock(); droppedWhileBacklogged = true; statLock.unlock()
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        queue.async { [weak self] in
            guard let self = self, !self.closed, self.stream === stream else { return }
            self.stream = nil
            self.encoder?.invalidate()
            self.encoder = nil
            self.statLock.lock()
            self.latestPixelBuffer = nil
            self.statLock.unlock()
            macP2pLog("capture stopped with error (switching=\(self.switchingDisplay)): \(error.localizedDescription)")
            guard !self.switchingDisplay else { return }
            self.sendCtlJson(["t": "notice", "msg": "画面采集已中断（锁屏或显示变更），正在自动恢复…"])
            let gen = self.captureGen
            self.queue.asyncAfter(deadline: .now() + 1.0) { [weak self] in
                guard let self = self, !self.closed, self.stream == nil, !self.captureStarting, self.captureGen == gen else { return }
                self.startCaptureAndReplyHello()
            }
        }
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

        // 超清原画（retina）严格保护：保底 10 Mbps 且绝不降帧率；
        // 流畅/均衡档在丢包/抖动下启用平滑降码 + 阶梯帧率（120→90→60→45→30），弱网恢复后平滑回升至目标高刷帧率与高刷目标码率。
        let isRetina = (currentQuality == "retina")
        let floorKbps = currentQuality == "smooth" ? 1200 : (isRetina ? 10000 : 2500)
        let ceilKbps = max(baseBitrateKbps, effectiveTargetBitrateKbps)
        var nextKbps = adaptiveBitrateKbps
        var nextFps = dynamicFpsCap
        if loss >= 0.04 || jitter >= 45 {
            goodNetStreak = 0
            nextKbps = max(floorKbps, Int(Double(adaptiveBitrateKbps) * 0.82))
            if !isRetina {
                nextFps = nextFps > 90 ? 90 : (nextFps > 60 ? 60 : (nextFps > 45 ? 45 : 30))
            }
        } else if loss >= 0.015 || jitter >= 25 {
            goodNetStreak = 0
            nextKbps = max(floorKbps, Int(Double(adaptiveBitrateKbps) * 0.92))
            if currentQuality == "smooth" && nextFps > 45 { nextFps = 45 }
        } else if loss < 0.005 && jitter < 12 {
            goodNetStreak += 1
            if goodNetStreak >= 3 {
                goodNetStreak = 0
                nextKbps = min(ceilKbps, Int(Double(adaptiveBitrateKbps) * 1.15) + 500)
                if nextFps < currentFps {
                    nextFps = nextFps < 45 ? 45 : (nextFps < 60 ? 60 : (nextFps < 90 ? min(90, currentFps) : currentFps))
                }
            }
        }
        if isRetina { nextFps = currentFps }
        dynamicFpsCap = nextFps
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
        guard initialHelloReplied else {
            statLock.unlock()
            return
        }
        let fid = frameSeq
        frameSeq &+= 1
        sentFramesInWindow += 1
        sentBytesInWindow += annexB.count
        encodeUsSumInWindow += encUs
        let fecGroup = adaptiveFecGroupSize
        // 动静判定双保险（对齐 Windows DXGI 帧频判定）：
        // 1. 单帧体积 >= motionThresholdBytes（1080p 约 18.8KB）：拖拽/滚动/弹窗 0ms 秒退无损层；
        // 2. 滑动窗口帧频：250ms 内 >= 4 帧有效变化帧（>= 2.4KB，约 >=16fps 局部视频/终端日志滚动/进度动画），
        //    立刻软隐藏无损层露出实时视频，避免旧无损补丁盖住实时小窗动画长达 4 秒，同时杜绝局部动态触发无限 hasMore 补丁风暴。
        let nowNs = DispatchTime.now().uptimeNanoseconds
        let motionThresholdBytes = max(16_000, (captureWidth * captureHeight) / 110)
        var sustainedLocalMotion = false
        if !isKey && annexB.count >= 2_400 {
            if nowNs >= videoMotionWindowStartNs && (nowNs - videoMotionWindowStartNs) <= 250_000_000 {
                videoMotionFramesInWindow += 1
            } else {
                videoMotionWindowStartNs = nowNs
                videoMotionFramesInWindow = 1
            }
            if videoMotionFramesInWindow >= 4 {
                sustainedLocalMotion = true
            }
        }
        var clearPatchForMotion = false
        var clearMotionWipe = false
        if (!isKey && annexB.count >= motionThresholdBytes) || sustainedLocalMotion {
            let inFlightOrRecent = (patchContinuationWaves > 0) || (lastPatchSentNs > 0 && nowNs >= lastPatchSentNs && (nowNs - lastPatchSentNs) < 2_500_000_000)
            lastMotionFrameNs = nowNs
            patchSentForStatic = false
            patchContinuationWaves = 0
            patchGen &+= 1
            if inFlightOrRecent {
                patchResetAll = true
            }
            if patchVisibleOnClient || inFlightOrRecent {
                patchVisibleOnClient = false
                clearPatchForMotion = true
                clearMotionWipe = inFlightOrRecent
            }
        }
        statLock.unlock()

        if clearPatchForMotion {
            let seq = patchEncoder.nextSeq()
            let dict: [String: Any] = ["t": "patch_clear", "seq": seq, "wipe": clearMotionWipe]
            queue.async { [weak self] in self?.sendCtlJson(dict) }
        }

        let tsMs = UInt32(truncatingIfNeeded: max(0, tsUs / 1000))
        // 关键帧（尤其 M6/Retina 大帧）即使在低丢包内网也始终带交错 XOR FEC，杜绝 Wi-Fi 单包抖动导致整帧重传或花屏。
        let effectiveFecGroup = isKey ? min(6, max(3, fecGroup > 0 ? fecGroup : 6)) : max(3, fecGroup)
        let useFec = isKey || (fecGroup > 0 && (fecGroup <= 4 || annexB.count > 8_000))
        let packets = MacWinStreamWireCodec.fragmentVideoFrame(
            frameId: fid,
            encodedFrame: annexB,
            isKeyFrame: isKey,
            isHevc: isHevc,
            timestampMs: tsMs,
            addXorParity: useFec,
            fecGroupSize: effectiveFecGroup
        )
        nackLock.lock()
        nackRing.append((frameId: fid, packets: packets))
        if nackRing.count > nackMaxFrames { nackRing.removeFirst(nackRing.count - nackMaxFrames) }
        nackLock.unlock()

        statLock.lock()
        pendingSendFrames += 1
        let curBitrateKbps = adaptiveBitrateKbps
        let curFps = max(30, currentFps)
        statLock.unlock()
        let isLan = (mux.link.modeLabel == "内网 UDP")
        sendQueue.async { [weak self] in
            guard let self = self else { return }
            defer {
                self.statLock.lock()
                self.pendingSendFrames = max(0, self.pendingSendFrames - 1)
                let needTail = (self.pendingSendFrames == 0) && self.droppedWhileBacklogged
                self.statLock.unlock()
                if needTail {
                    self.videoQueue.async { [weak self] in self?.flushTailFrameIfNeeded() }
                }
            }
            guard !self.closed else { return }
            // 码率感知微突发平滑发包（对标 WebRTC GCC Pacer / UU 远程）：
            // • 1G 内网普通 P 帧（<120KB）零休眠直发拉满高刷；公网/大关键帧按 2.5x 码率平滑微突发，
            //   且单帧平滑上限随刷新率自适应（<= 0.45 帧间隔），绝不拖慢 90/120 FPS 帧节奏。
            let needPacing = (!isLan) || (annexB.count >= 120_000)
            let burstCount = packets.count / 8
            let paceRateBytesPerUs = max(isLan ? 8.0 : 1.5, Double(curBitrateKbps) * 0.125 * 2.5 / 1000.0)
            let estTotalUs = Double(annexB.count) / paceRateBytesPerUs
            let frameIntervalUs = 1_000_000.0 / Double(curFps)
            let maxPaceUs = min(isLan ? 1500.0 : 4000.0, frameIntervalUs * 0.45)
            let clampedTotalUs = min(maxPaceUs, estTotalUs)
            let gapUs: UInt32 = (needPacing && burstCount >= 3 && clampedTotalUs >= 300.0) ? UInt32(max(60.0, clampedTotalUs / Double(burstCount))) : 0
            for (idx, pkt) in packets.enumerated() {
                self.mux.sendRawDatagram(pkt)
                if gapUs > 0 && (idx & 7) == 7 && idx + 1 < packets.count {
                    usleep(gapUs)
                }
            }
        }
    }

    private func startTimers() {
        if statsTimer != nil { return }

        // 256×256 无损静态 RGB 补丁运行在独立低优先级 patchQueue（180ms 节奏），绝不与 60fps SCStream 和控制流抢占资源。
        let pt = DispatchSource.makeTimerSource(queue: patchQueue)
        pt.schedule(deadline: .now() + 0.18, repeating: 0.18)
        pt.setEventHandler { [weak self] in
            autoreleasepool {
                self?.tryEmitStaticLosslessPatch()
            }
        }
        pt.resume()
        patchTimer = pt

        let clip = DispatchSource.makeTimerSource(queue: queue)
        clip.schedule(deadline: .now() + 0.3, repeating: 0.25)
        clip.setEventHandler { [weak self] in
            guard let self = self, !self.closed else { return }
            if MacUnicodeTextInjector.isSuppressingClipboardSync() { return }
            let pb = NSPasteboard.general
            self.clipboardLock.lock()
            let curCount = pb.changeCount
            if curCount == self.lastClipboardChangeCount {
                self.clipboardLock.unlock()
                return
            }
            self.lastClipboardChangeCount = curCount
            let prevDigest = self.lastClipboardDigest
            self.clipboardLock.unlock()

            let hasFiles = macPasteboardHasFileEntries()
            let filePaths = hasFiles ? macPasteboardExtractFilePaths() : []
            if !filePaths.isEmpty {
                // 跳过 RemoteFlow 自身剪贴板接收暂存目录文件，防止重连后把远端刚同步来的文件反向传回控制端。
                let nonStaging = filePaths.filter { !$0.replacingOccurrences(of: "\\", with: "/").localizedCaseInsensitiveContains("/RemoteFlowClipboard/") }
                guard !nonStaging.isEmpty else { return }
                let dig = macComputeFilesDigest(nonStaging)
                if dig != prevDigest {
                    self.clipboardLock.lock(); self.lastClipboardDigest = dig; self.clipboardLock.unlock()
                    if let fStream = self.currentFileStream() {
                        self.clipFileSender.send(
                            nonStaging,
                            sendJson: { [weak self] obj in self?.sendFileJsonFrame(obj, over: fStream) },
                            sendRawChunk: { [weak self] fid, chunk in self?.sendFileRawChunkFrame(fileId: fid, chunk: chunk, over: fStream) }
                        )
                    } else {
                        self.clipFileSender.send(nonStaging) { [weak self] obj in
                            self?.sendCtlJson(obj)
                        }
                    }
                }
            } else if hasFiles {
                // 剪贴板仅包含被过滤的文件夹或第三方远控占位文件（如 .uuremote_*）：静默忽略，绝不回落读纯文本或打断在途文件传输。
                return
            } else if let str = pb.string(forType: .string), !str.isEmpty, str.utf8.count <= 256 * 1024 {
                let dig = "T:\(str)"
                if dig != prevDigest {
                    self.clipboardLock.lock(); self.lastClipboardDigest = dig; self.clipboardLock.unlock()
                    self.sendCtlJson(["t": "clip", "s": str])
                }
            } else if let png = macPasteboardExtractPng() {
                let b64 = png.base64EncodedString()
                let dig = "I:\(png.count):\(b64.prefix(32))"
                if dig != prevDigest {
                    self.clipboardLock.lock(); self.lastClipboardDigest = dig; self.clipboardLock.unlock()
                    self.sendCtlJson(["t": "clip_img", "d": b64])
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
            // 每 2 秒低频刷新一次缓存的显示器边界，避免在 1000Hz 鼠标热路径上调用 CGDisplayBounds。
            self.displayBoundsLock.lock()
            let did = self.activeDisplayID
            self.displayBoundsLock.unlock()
            if did != 0 {
                let live = CGDisplayBounds(did)
                if live.width >= 320 && live.height >= 240 {
                    self.displayBoundsLock.lock()
                    self.displayBounds = live
                    self.displayBoundsLock.unlock()
                }
            }
            if screenNow && self.stream == nil && !self.captureStarting { self.startCaptureAndReplyHello() }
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
                "height": self.captureHeight,
                "maxFps": self.currentFps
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
        // 流畅优先档（smooth）与单层高刷真彩模式（singleLayerHighRefresh）关闭静态无损 PNG 补丁层，
        // 前者全力压低弱网延迟，后者以高码率低 QP 单层流实现动静零切换；
        // 标准超清原画（retina）始终保持满血 4:4:4 无损静态补丁，清晰度零折损！
        if currentQuality == "smooth" || singleLayerHighRefresh { return }
        let isUltra = (currentQuality == "retina")
        let isWan = (mux.link.modeLabel != "内网 UDP")
        let isBalancedWan = isWan && !isUltra
        // 打字或鼠标连续操作停顿常在 300~700ms，静屏门槛提升至 1.0s（公网均衡 1.1s），
        // 彻底杜绝输入文字过程中在视频层与无损补丁层之间反复切换引发的呼吸感与文字抖动。
        let minIdleNs: UInt64 = isBalancedWan ? 1_100_000_000 : 1_000_000_000

        let nowNs = DispatchTime.now().uptimeNanoseconds
        statLock.lock()
        let pb = latestPixelBuffer
        let motionRefNs = max(lastMotionFrameNs, lastUserInputNs)
        let quietNs = nowNs >= motionRefNs ? (nowNs - motionRefNs) : minIdleNs
        let inBackoff = nowNs < patchBackoffUntilNs
        // 仅在真正有细微静屏变化且间隔 >= 12s 时补充小块补丁，避免菜单栏时钟/图标每 4s 周期刷屏占用控制流与日志。
        let minorDue = patchSentForStatic && minorFrameDirty && !inBackoff && quietNs >= 1_500_000_000 && (nowNs >= lastMinorPatchNs) && ((nowNs - lastMinorPatchNs) >= 12_000_000_000) && pendingSendFrames == 0
        if pb == nil || pendingSendFrames > 0 || inBackoff || quietNs < minIdleNs || (patchSentForStatic && !minorDue) {
            statLock.unlock()
            return
        }
        let forceAll = patchResetAll
        let myGen = patchGen
        patchResetAll = false
        patchSentForStatic = true
        minorFrameDirty = false
        lastMinorPatchNs = nowNs
        statLock.unlock()

        func isStale() -> Bool {
            if closed { return true }
            statLock.lock()
            let changed = (patchGen != myGen)
            statLock.unlock()
            return changed
        }

        guard let pixelBuf = pb else { return }
        let tileCap = isUltra ? MacLosslessPatchEncoder.ultraMaxTilePngBytes : (isBalancedWan ? 56_000 : MacLosslessPatchEncoder.maxTilePngBytes)
        // 内网给足预算（480KB/波，1~2 波极速收敛），公网克制（220KB/波，防止阻塞控制流交互）。
        let waveCap = isUltra
            ? (isWan ? MacLosslessPatchEncoder.wanUltraMaxWaveTotalBytes : MacLosslessPatchEncoder.ultraMaxWaveTotalBytes)
            : (isWan ? MacLosslessPatchEncoder.wanMaxWaveTotalBytes : MacLosslessPatchEncoder.maxWaveTotalBytes)
        let fw: Int
        let fh: Int
        let batch: MacLosslessBatch
        if usingNativeNv12, #available(macOS 14.0, *), let filter = activeFilter {
            guard let cgImg = captureStaticRgbScreenshot(filter: filter, width: captureWidth, height: captureHeight),
                  !isStale() else {
                statLock.lock()
                if forceAll { patchResetAll = true }
                patchSentForStatic = false
                statLock.unlock()
                return
            }
            fw = cgImg.width
            fh = cgImg.height
            batch = patchEncoder.encodeChangedBatchFromCgImage(
                cgImg,
                forceAll: forceAll,
                maxTilePngBytes: tileCap,
                maxWaveTotalBytes: waveCap,
                ultraMode: isUltra,
                shouldAbort: isStale
            )
        } else {
            fw = CVPixelBufferGetWidth(pixelBuf)
            fh = CVPixelBufferGetHeight(pixelBuf)
            batch = patchEncoder.encodeChangedBatch(
                pixelBuffer: pixelBuf,
                forceAll: forceAll,
                maxTilePngBytes: tileCap,
                maxWaveTotalBytes: waveCap,
                ultraMode: isUltra,
                shouldAbort: isStale
            )
        }
        if isStale() {
            if forceAll { statLock.lock(); patchResetAll = true; patchSentForStatic = false; statLock.unlock() }
            return
        }
        if batch.tiles.isEmpty && batch.eraseRects.isEmpty {
            if batch.didResetAll {
                // 全量重建发现当前整屏均无需无损补丁（如纯渐变桌面）：必须先发 wipe:true 清空客户端旧缓存，绝不可发 patch_show 露出旧窗口残片！
                let clearSeq = patchEncoder.nextSeq()
                sendCtlJson(["t": "patch_clear", "seq": clearSeq, "wipe": true])
                patchEncoder.commitBatch(batch)
                statLock.lock()
                patchVisibleOnClient = false
                if batch.hasMore { patchSentForStatic = false }
                statLock.unlock()
                return
            }
            patchEncoder.commitBatch(batch)
            if batch.hasMore {
                statLock.lock(); patchSentForStatic = false; statLock.unlock()
            } else if !isStale() {
                statLock.lock()
                let needRestore = !patchVisibleOnClient
                if needRestore { patchVisibleOnClient = true }
                statLock.unlock()
                if needRestore {
                    sendCtlJson(["t": "patch_show", "seq": patchEncoder.nextSeq()])
                }
            }
            return
        }

        // 全量重建波次必先发 wipe:true 彻底清空客户端 patchSourceCanvas（使用严格更小的 clearSeq，确保紧随其后的 seq 瓦片不被前端 seq 守卫丢弃），
        // 彻底杜绝旧桌面壁纸/照片弹窗/旧放大 Dock 残片贴在新窗口（如纯色侧边栏）上的串图！
        if batch.didResetAll {
            let clearSeq = patchEncoder.nextSeq()
            sendCtlJson(["t": "patch_clear", "seq": clearSeq, "wipe": true])
            statLock.lock(); patchVisibleOnClient = false; statLock.unlock()
        } else if batch.hasMore || batch.tiles.count > 2 {
            // 兼容旧版客户端防误杀：当客户端 patchOverlay 处于可见态时，若直接送多块瓦片且解码途中飘来视频帧，
            // 旧版 hidePatchOverlayForLiveVideo() 会把 supersededPatchSeq 推至当前 seq 误杀后续瓦片导致幽灵残片；
            // 先顺着有序流软隐藏（patchVisible=false）再送瓦片，收齐最后一波后再原子显现，彻底免疫该竞态！
            statLock.lock()
            let wasVisible = patchVisibleOnClient
            if wasVisible { patchVisibleOnClient = false }
            statLock.unlock()
            if wasVisible {
                let hideSeq = patchEncoder.nextSeq()
                sendCtlJson(["t": "patch_clear", "seq": hideSeq, "wipe": false])
            }
        }

        let seq = patchEncoder.nextSeq()
        if !batch.eraseRects.isEmpty {
            sendCtlJson(["t": "patch_erase", "seq": seq, "rects": batch.eraseRects])
        }
        let totalTiles = batch.tiles.count
        var sentBytes = 0
        var pacedBytes = 0
        for (idx, tile) in batch.tiles.enumerated() {
            let estSegs = (tile.pngBase64.count + 1200) / 1180
            if isStale() || ctlStream.inFlightCount + estSegs > 160 {
                // 半波中断或本块将接近控制流窗口上限（192）：提前让出避免 patchQueue 持 sendLock 阻塞 pong/stat。
                statLock.lock(); patchResetAll = true; patchContinuationWaves = 0; statLock.unlock()
                return
            }
            sendCtlJson([
                "t": "patch", "seq": seq, "n": totalTiles, "m": batch.hasMore ? 1 : 0, "fw": fw, "fh": fh,
                "x": tile.x, "y": tile.y, "w": tile.w, "h": tile.h, "d": tile.pngBase64
            ])
            sentBytes += tile.pngBytes
            pacedBytes += tile.pngBytes
            // 累计发送 >= 64KB 才轻微让出 1.5ms，小瓦片连续直发减少尾延迟且不堵控制流。
            if idx + 1 < batch.tiles.count && pacedBytes >= 64_000 {
                pacedBytes = 0
                usleep(1500)
            }
        }
        if isStale() {
            statLock.lock(); patchResetAll = true; patchContinuationWaves = 0; statLock.unlock()
            return
        }
        patchEncoder.commitBatch(batch)
        let sentAtNs = DispatchTime.now().uptimeNanoseconds
        statLock.lock()
        lastPatchSentNs = sentAtNs
        if !batch.tiles.isEmpty && !batch.hasMore {
            patchVisibleOnClient = true
            patchContinuationWaves = 0
        }
        statLock.unlock()
        if !batch.tiles.isEmpty && (forceAll || totalTiles >= 4) {
            macP2pLog("lossless patch sent: seq=\(seq) tiles=\(totalTiles) bytes=\(sentBytes) hasMore=\(batch.hasMore) res=\(fw)x\(fh) ultra=\(isUltra)")
        }
        if batch.hasMore {
            statLock.lock()
            patchContinuationWaves += 1
            let exceeded = patchContinuationWaves >= 6
            if exceeded {
                // 熔断保护：连续 6 波仍未收敛说明屏幕存在持续局部刷新（日志/动画），退避 2.5s 交给 60fps 实时视频；
                // 同时标记下次全量重建并清空半成品缓存，绝不留下残缺旧贴图。
                patchContinuationWaves = 0
                patchSentForStatic = true
                patchVisibleOnClient = false
                patchResetAll = true
                patchBackoffUntilNs = DispatchTime.now().uptimeNanoseconds + 2_500_000_000
            } else {
                patchSentForStatic = false
            }
            statLock.unlock()
            if exceeded {
                sendCtlJson(["t": "patch_clear", "seq": patchEncoder.nextSeq(), "wipe": true])
                macP2pLog("lossless patch backoff 2.5s after 6 consecutive hasMore waves (res=\(fw)x\(fh))")
            }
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
            let rawCur = NSCursor.currentSystem ?? NSCursor.arrow
            let cur = (rawCur.image.size.width >= 4 && rawCur.image.size.height >= 4) ? rawCur : NSCursor.arrow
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
            // 防止后台 LSUIElement 进程偶发采集到全透明空光标图像导致客户端指针隐身消失。
            var hasVisiblePixel = false
            if let dataPtr = rep.bitmapData {
                let rowBytes = rep.bytesPerRow
                outer: for y in 0..<lh {
                    let row = dataPtr.advanced(by: y * rowBytes)
                    for x in 0..<lw {
                        if row[x * 4 + 3] >= 16 {
                            hasVisiblePixel = true
                            break outer
                        }
                    }
                }
            }
            guard hasVisiblePixel, let png = rep.representation(using: .png, properties: [:]), png != self.lastCursorPng else { return }
            self.lastCursorPng = png
            let hx = max(0, min(lw - 1, Int((Double(cur.hotSpot.x) * Double(lw) / srcW).rounded())))
            let hy = max(0, min(lh - 1, Int((Double(cur.hotSpot.y) * Double(lh) / srcH).rounded())))
            let b64 = png.base64EncodedString()
            self.queue.async { [weak self] in self?.sendCtlJson(["t": "cur", "b64": b64, "hx": hx, "hy": hy, "w": lw, "h": lh]) }
        }
    }

    private func mapPoint(nx: Double, ny: Double) -> CGPoint {
        displayBoundsLock.lock()
        let b = displayBounds
        displayBoundsLock.unlock()
        return CGPoint(
            x: b.origin.x + max(0.0, min(1.0, nx)) * b.width,
            y: b.origin.y + max(0.0, min(1.0, ny)) * b.height
        )
    }

    private func drainCoalescedMove() {
        let nowNs = DispatchTime.now().uptimeNanoseconds
        // 高刷模式（>=90 FPS）把拖拽合并提升至 ~166Hz（6ms）、悬停 ~250Hz（4ms），对齐 120Hz 丝滑拖拽手感；
        // 60 FPS 模式保持 90Hz（11ms）拖拽 / 166Hz（6ms）悬停，避免淹没 WindowServer。
        let highRefresh = (currentFps >= 90)
        let minGapNs: UInt64 = (leftButtonDown || rightButtonDown)
            ? (highRefresh ? 6_000_000 : 11_000_000)
            : (highRefresh ? 4_000_000 : 6_000_000)
        if lastMovePostNs > 0 && nowNs > lastMovePostNs && (nowNs - lastMovePostNs) < minGapNs {
            let waitNs = Int(minGapNs - (nowNs - lastMovePostNs))
            inputQueue.asyncAfter(deadline: .now() + .nanoseconds(waitNs)) { [weak self] in
                self?.drainCoalescedMove()
            }
            return
        }
        moveLock.lock()
        let norm = pendingMoveNorm
        pendingMoveNorm = nil
        moveScheduled = false
        moveLock.unlock()
        guard let n = norm else { return }
        let target = mapPoint(nx: n.nx, ny: n.ny)
        let evType: CGEventType = leftButtonDown ? .leftMouseDragged : (rightButtonDown ? .rightMouseDragged : .mouseMoved)
        let cgBtn: CGMouseButton = rightButtonDown ? .right : .left
        if let ev = CGEvent(mouseEventSource: eventSource, mouseType: evType, mouseCursorPosition: target, mouseButton: cgBtn) {
            ev.post(tap: .cghidEventTap)
        }
        lastMovePostNs = DispatchTime.now().uptimeNanoseconds
        lastCursorPoint = target
    }

    private func syncCursorBeforeAction(_ pt: CGPoint) {
        let needSync = lastCursorPoint == nil || hypot(pt.x - lastCursorPoint!.x, pt.y - lastCursorPoint!.y) > 1.5
        guard needSync else { return }
        // 直接使用 zero-suppression CGEvent(.mouseMoved) 对齐光标，避免 CGWarpMouseCursorPosition 触发 250ms 事件抑制导致右键延迟。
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
            syncCursorBeforeAction(pt)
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
        if let nx = msg.x, let ny = msg.y { syncCursorBeforeAction(mapPoint(nx: nx, ny: ny)) }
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
        for (vk, bit, _) in Self.allModifierKeys where (mask & bit) == 0 && activeModKeys.contains(vk) {
            activeModKeys.remove(vk)
            if let ev = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: false) {
                ev.type = .flagsChanged
                ev.flags = MacKeyMap.deviceFlags(for: activeModKeys, fallbackMask: mask)
                ev.post(tap: .cghidEventTap)
            }
        }
    }

    private func releaseAllModifiers(forceAll: Bool) {
        let sysFlags = forceAll ? CGEventSource.flagsState(.combinedSessionState) : []
        var releasedBits: Int = 0
        for (vk, bit, flag) in Self.allModifierKeys {
            let tracked = activeModKeys.contains(vk)
            let stuckInSys = forceAll && sysFlags.contains(flag) && (releasedBits & bit) == 0
            if tracked || stuckInSys {
                activeModKeys.remove(vk)
                releasedBits |= bit
                if let ev = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: false) {
                    ev.type = .flagsChanged
                    ev.flags = MacKeyMap.deviceFlags(for: activeModKeys, fallbackMask: 0)
                    ev.post(tap: .cghidEventTap)
                }
            }
        }
    }

    private func handleKey(_ msg: ClientControlMsg) {
        guard let code = msg.code, let vk = MacKeyMap.codeMap[code] else { return }
        let isDown = (msg.a == "down")
        if Self.allModifierKeys.contains(where: { $0.0 == vk }) {
            // 去重：忽略重复同态修饰键事件，避免给百度/搜狗输入法注入多余 flagsChanged 边界
            if isDown {
                if !activeModKeys.insert(vk).inserted { return }
            } else {
                if activeModKeys.remove(vk) == nil { return }
            }
            // macOS 修饰键（Shift/Ctrl/Option/Cmd）必须以 .flagsChanged + NX_NONCOALESCEDMASK + 左/右设备位发送，
            // 否则百度输入法/搜狗等第三方 IME 状态机不同步导致 Shift+标点（？/！）偶发失效！
            if let ev = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: isDown) {
                ev.type = .flagsChanged
                ev.flags = MacKeyMap.deviceFlags(for: activeModKeys, fallbackMask: msg.mods)
                ev.post(tap: .cghidEventTap)
            }
            return
        }
        if let m = msg.mods {
            reconcileModifiers(mask: m)
            if isDown && (m & 1) != 0 && !activeModKeys.contains(0x38) && !activeModKeys.contains(0x3C) {
                activeModKeys.insert(0x38)
                if let sev = CGEvent(keyboardEventSource: eventSource, virtualKey: 0x38, keyDown: true) {
                    sev.type = .flagsChanged
                    sev.flags = MacKeyMap.deviceFlags(for: activeModKeys, fallbackMask: m)
                    sev.post(tap: .cghidEventTap)
                }
            }
        }
        if let ev = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: isDown) {
            ev.flags = MacKeyMap.deviceFlags(for: activeModKeys, fallbackMask: msg.mods)
            ev.post(tap: .cghidEventTap)
        }
    }

    private func injectUnicodeText(_ text: String) {
        releaseAllModifiers(forceAll: false)
        MacUnicodeTextInjector.inject(text, eventSource: eventSource) { [weak self] newCount in
            self?.queue.async {
                guard let self = self else { return }
                self.clipboardLock.lock()
                self.lastClipboardChangeCount = newCount
                self.clipboardLock.unlock()
            }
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
        if authRevoked { return "对等直连 (P2P)：凭据已过期，请重新登录" }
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
        macP2pLog("starting host coordinator: configCode=\(code) baseUrl=\(config.baseUrl) caps=\(allowedCapabilities().joined(separator: ","))")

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
        macP2pLog("detected re-provisioned config.json; resuming cloud signaling")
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
            macP2pLog("auth refresh rejected (401); pausing cloud signaling until config.json is re-provisioned")
            fflush(stderr)
            return nil
        }
        if statusCode == 429 {
            let waitSec = parseRetryAfterSeconds(httpResp)
            lock.lock()
            rateLimitedUntil = Date().addingTimeInterval(waitSec)
            lock.unlock()
            macP2pLog("auth refresh rate-limited (429); backing off for \(Int(waitSec))s")
            fflush(stderr)
            return nil
        }

        guard statusCode == 200, let data = respData,
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let newAccess = json["accessToken"] as? String,
              let newRefresh = json["refreshToken"] as? String else {
            macP2pLog("auth refresh failed: httpStatus=\(statusCode)")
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
        // 独立 P2P 加密文件传输通道默认随被控端开放（与 Windows 端 AllowFileTransfer 对齐，免 SSH/免开画面）。
        caps.append("p2p-file")
        return caps
    }

    private func sendPresenceOnce() {
        lock.lock()
        let isRunning = running
        let natUnknown = (lastNatType == "Unknown")
        lock.unlock()
        guard isRunning else { return }

        if natUnknown {
            if let opened = openOptimalPunchSocketAndGather() {
                close(opened.fd)
                lock.lock()
                lastNatType = opened.gather.natType
                lastHasIpv6 = opened.gather.hasGlobalIpv6
                lock.unlock()
            }
        }

        guard let token = ensureAccessToken(), let url = apiUrl("api/v1/p2p/presence") else { return }
        lock.lock()
        let nat = lastNatType
        let hasV6 = lastHasIpv6
        lock.unlock()

        let hostName = macAccurateComputerName()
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
            macP2pLog("presence rate-limited (429); backing off 60s")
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
                macP2pLog("presence online: deviceId=\(devId) code=\(MacHardwareIdentity.formatDeviceCode(deviceId: devId)) nat=\(nat) ipv6=\(hasV6)")
            }
        } else if status != 200 {
            macP2pLog("presence update failed: httpStatus=\(status)")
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

    /// 智能创建并探测最优 P2P UDP 套接字：
    /// 1) 若默认路由被 Clash / Surge / VPN 的 utun 虚拟口劫持，优先用 IP_BOUND_IF 绑定真实物理网卡 en* 直达路由器（绕开代理对称 NAT 与非对称回包黑洞）；
    /// 2) 若普通双栈套接字出现“UPnP/NAT-PMP 在物理口映射成功但 STUN 回报端口不同/Symmetric”（典型透明代理或多网卡分流），自动切换 IP_BOUND_IF 物理口自愈；
    /// 3) 若物理口无直连外网（纯企业 VPN 环境），无缝回落普通双栈套接字。
    private func openOptimalPunchSocketAndGather() -> (fd: Int32, gather: MacStunGatherResult, boundInterface: (ifaceName: String, localIp: String)?)? {
        let net = MacUpnpNatPmpMapper.findDefaultIpv4AndGateway()

        func openPhysicalSocket(iface: String, localIp: String) -> Int32 {
            // 优先绑定物理网卡的双栈（IPv4+IPv6）套接字：既绕开 utun 代理，又保留全球单播 IPv6 直连能力（对齐 Windows）。
            let ds = MacUdpSocketHelper.createBoundDualStackSocket(ifaceName: iface)
            if ds >= 0 { return ds }
            return MacUdpSocketHelper.createBoundIpv4Socket(ifaceName: iface, localIp: localIp)
        }

        if let n = net, n.defaultRouteIsVirtual, let iface = n.iface {
            let physFd = openPhysicalSocket(iface: iface, localIp: n.localIp)
            if physFd >= 0 {
                let g = MacStunClient.gather(fd: physFd, customServers: config.customStunServers)
                if g.natType != "UdpBlocked" || g.hasGlobalIpv6 {
                    return (physFd, g, (iface, n.localIp))
                }
                close(physFd)
            }
        }

        let udpFd = MacUdpSocketHelper.createDualStackSocket()
        guard udpFd >= 0 else { return nil }
        let localGather = MacStunClient.gather(fd: udpFd, customServers: config.customStunServers)

        // 自愈检测：UPnP/NAT-PMP 在物理路由器映射了端口 P，但未绑定物理口的 STUN 走了代理/副路由导致返回不同随机端口（Symmetric）
        let splitPathDetected = (localGather.rawStunNatType == "Symmetric")
            || (localGather.upnpMappedPort != nil && localGather.rawStunPort > 0 && localGather.upnpMappedPort != localGather.rawStunPort)
        if splitPathDetected, let n = net, let iface = n.iface {
            let physFd = openPhysicalSocket(iface: iface, localIp: n.localIp)
            if physFd >= 0 {
                let physGather = MacStunClient.gather(fd: physFd, customServers: config.customStunServers)
                let physHealthy = (physGather.natType != "UdpBlocked" || physGather.hasGlobalIpv6)
                    && (physGather.rawStunNatType != "Symmetric" || (physGather.upnpMappedPort != nil && physGather.upnpMappedPort == physGather.rawStunPort))
                if physHealthy {
                    close(udpFd)
                    return (physFd, physGather, (iface, n.localIp))
                }
                close(physFd)
            }
        }

        return (udpFd, localGather, nil)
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
            macP2pLog("failed to decrypt incoming offer \(offerSig.sessionId)")
            fflush(stderr)
            return
        }
        let reqService = offer.service.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        macP2pLog("incoming offer \(offerSig.sessionId): service=\(reqService) from=\(offerSig.fromDeviceId) remoteNat=\(offer.natType) cands=\(offer.candidates.count)")
        fflush(stderr)
        guard allowedCapabilities().contains(reqService),
              let sessionKey = Data(base64Encoded: offer.sessionKeyBase64),
              sessionKey.count == 32 else { return }

        guard let opened = openOptimalPunchSocketAndGather() else { return }
        let udpFd = opened.fd
        let localGather = opened.gather
        let boundIface = opened.boundInterface
        let hasUpnp = localGather.candidates.contains { $0.type == "Upnp" }
        macP2pLog("local gather \(offerSig.sessionId): nat=\(localGather.natType) rawStun=\(localGather.rawStunNatType):\(localGather.rawStunPort) upnp=\(hasUpnp)(\(localGather.upnpMappedPort ?? 0)) ipv6=\(localGather.hasGlobalIpv6) boundIf=\(boundIface?.ifaceName ?? "any") mapped=\(localGather.mappedIp ?? "nil"):\(localGather.mappedPort) cands=\(localGather.candidates.count)")
        fflush(stderr)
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
            remotePortStride: offer.portStride,
            boundInterface: boundIface
        ) else {
            macP2pLog("hole punch failed for session \(offerSig.sessionId) (localNat=\(localGather.natType) remoteNat=\(offer.natType))")
            fflush(stderr)
            return
        }
        macP2pLog("hole punch succeeded for session \(offerSig.sessionId): mode=\(link.modeLabel) rtt=\(link.rttMs)ms remote=\(link.remoteEndpoint.ip):\(link.remoteEndpoint.port)")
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
            } else if normalized == "macstream-file" && reqService == "macstream" {
                if #available(macOS 13.0, *) {
                    self.lock.lock()
                    let session = self.activeP2pStreamSession as? P2pMacStreamSession
                    self.lock.unlock()
                    if let active = session, active.isActive {
                        active.attachFileStream(stream)
                    } else {
                        stream.closeGracefully()
                    }
                } else {
                    stream.closeGracefully()
                }
            } else if normalized == "p2p-file" && (reqService == "p2p-file" || reqService == "macstream") {
                MacP2pFileStreamHandler.attach(stream: stream)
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

// MARK: - Standalone P2P File Transfer Handler (p2p-file, Matches C# P2pFileProtocol.cs)

final class MacP2pFileStreamHandler {
    private static let frameJson: UInt8 = 0x01
    private static let frameRawChunk: UInt8 = 0x02
    private static let frameEof: UInt8 = 0x03
    private static let chunkBytes = 64 * 1024
    private static let maxFrameBytes = 4 * 1024 * 1024

    private static let activeLock = NSLock()
    private static var activeHandlers: [ObjectIdentifier: MacP2pFileStreamHandler] = [:]

    private let stream: MacP2pMuxStream
    private let queue = DispatchQueue(label: "cn.remoteflow.mac-p2p.file-rpc", qos: .utility)
    private var buffer = Data()
    private var closed = false
    private var uploadHandle: FileHandle?
    private var uploadMode = false

    static func attach(stream: MacP2pMuxStream) {
        let handler = MacP2pFileStreamHandler(stream: stream)
        let key = ObjectIdentifier(handler)
        activeLock.lock()
        activeHandlers[key] = handler
        activeLock.unlock()
        handler.start(key: key)
    }

    private init(stream: MacP2pMuxStream) {
        self.stream = stream
    }

    private func start(key: ObjectIdentifier) {
        stream.onData = { [weak self] data in
            self?.queue.async { self?.handleBytes(data) }
        }
        stream.onClosed = { [weak self] in
            self?.queue.async {
                self?.cleanup()
                Self.activeLock.lock()
                Self.activeHandlers.removeValue(forKey: key)
                Self.activeLock.unlock()
            }
        }
    }

    private func cleanup() {
        closed = true
        if let fh = uploadHandle {
            try? fh.close()
            uploadHandle = nil
        }
        uploadMode = false
    }

    private func sendFrame(type: UInt8, payload: Data) {
        guard !closed else { return }
        var frame = Data(capacity: 5 + payload.count)
        frame.append(type)
        var lenBE = UInt32(payload.count).bigEndian
        withUnsafeBytes(of: &lenBE) { frame.append(contentsOf: $0) }
        frame.append(payload)
        stream.send(frame)
    }

    private func sendJson(_ dict: [String: Any]) {
        guard let data = try? JSONSerialization.data(withJSONObject: dict) else { return }
        sendFrame(type: Self.frameJson, payload: data)
    }

    private func sendEof(ok: Bool, error: String? = nil) {
        var payload = Data([ok ? 1 : 0])
        if let err = error, let ed = err.data(using: .utf8) { payload.append(ed) }
        sendFrame(type: Self.frameEof, payload: payload)
    }

    private func handleBytes(_ data: Data) {
        guard !closed else { return }
        buffer.append(data)
        while buffer.count >= 5 {
            let ftype = buffer[buffer.startIndex]
            let b1 = UInt32(buffer[buffer.startIndex + 1])
            let b2 = UInt32(buffer[buffer.startIndex + 2])
            let b3 = UInt32(buffer[buffer.startIndex + 3])
            let b4 = UInt32(buffer[buffer.startIndex + 4])
            let len = Int((b1 << 24) | (b2 << 16) | (b3 << 8) | b4)
            if len < 0 || len > Self.maxFrameBytes {
                buffer.removeAll()
                stream.closeGracefully()
                return
            }
            if buffer.count < 5 + len { break }
            let payload = len > 0 ? buffer.subdata(in: 5..<(5 + len)) : Data()
            buffer.removeSubrange(0..<(5 + len))

            if uploadMode {
                handleUploadFrame(type: ftype, payload: payload)
            } else if ftype == Self.frameJson {
                handleRpc(payload)
            }
        }
    }

    private func handleUploadFrame(type: UInt8, payload: Data) {
        if type == Self.frameRawChunk {
            if let fh = uploadHandle, !payload.isEmpty {
                do {
                    try fh.write(contentsOf: payload)
                } catch {
                    try? fh.close()
                    uploadHandle = nil
                    uploadMode = false
                    sendEof(ok: false, error: error.localizedDescription)
                    stream.closeGracefully()
                }
            }
        } else if type == Self.frameEof {
            let ok = payload.first.map { $0 != 0 } ?? false
            if let fh = uploadHandle {
                try? fh.synchronize()
                try? fh.close()
                uploadHandle = nil
            }
            uploadMode = false
            sendEof(ok: ok, error: ok ? nil : "客户端中止上传。")
            stream.closeGracefully()
        }
    }

    private func normalizePosix(_ raw: String?) -> String {
        let s = (raw ?? "/").replacingOccurrences(of: "\\", with: "/")
        let standardized = (s as NSString).standardizingPath
        return standardized.hasPrefix("/") ? standardized : ("/" + standardized)
    }

    private func errorResp(_ id: Int, code: String, msg: String) -> [String: Any] {
        ["id": id, "ok": false, "errorCode": code, "error": msg]
    }

    private func classifyError(_ err: Error) -> String {
        let ns = err as NSError
        if ns.domain == NSCocoaErrorDomain {
            switch ns.code {
            case NSFileNoSuchFileError, NSFileReadNoSuchFileError: return "NotFound"
            case NSFileReadNoPermissionError, NSFileWriteNoPermissionError: return "AccessDenied"
            case NSFileWriteFileExistsError: return "AlreadyExists"
            case NSFileWriteOutOfSpaceError: return "DiskFull"
            default: break
            }
        }
        return "Unknown"
    }

    private func handleRpc(_ payload: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any],
              let op = obj["op"] as? String else { return }
        let id = (obj["id"] as? NSNumber)?.intValue ?? 0
        let path = normalizePosix(obj["path"] as? String)
        let fm = FileManager.default

        switch op {
        case "hello":
            let home = NSHomeDirectory()
            sendJson([
                "id": id,
                "ok": true,
                "initialPath": fm.fileExists(atPath: home) ? home : "/",
                "platform": "macos",
            ])

        case "list":
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: path, isDirectory: &isDir), isDir.boolValue else {
                sendJson(errorResp(id, code: "NotFound", msg: "远端目录不存在。"))
                return
            }
            do {
                let names = try fm.contentsOfDirectory(atPath: path)
                var entries: [[String: Any]] = []
                entries.reserveCapacity(names.count)
                for name in names {
                    let full = path == "/" ? "/\(name)" : "\(path)/\(name)"
                    guard let attrs = try? fm.attributesOfItem(atPath: full) else { continue }
                    let fileType = attrs[.type] as? FileAttributeType
                    let isLink = (fileType == .typeSymbolicLink)
                    var entryIsDir = (fileType == .typeDirectory)
                    if isLink {
                        var targetDir: ObjCBool = false
                        if fm.fileExists(atPath: full, isDirectory: &targetDir) {
                            entryIsDir = targetDir.boolValue
                        }
                    }
                    let size = entryIsDir ? 0 : ((attrs[.size] as? NSNumber)?.int64Value ?? 0)
                    let mtimeMs = Int64(((attrs[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0) * 1000.0)
                    entries.append([
                        "name": name,
                        "fullPath": full,
                        "isDir": entryIsDir,
                        "isLink": isLink,
                        "size": size,
                        "modifiedUnixMs": mtimeMs,
                    ])
                }
                sendJson(["id": id, "ok": true, "entries": entries])
            } catch {
                sendJson(errorResp(id, code: classifyError(error), msg: error.localizedDescription))
            }

        case "stat":
            if let attrs = try? fm.attributesOfItem(atPath: path) {
                let fileType = attrs[.type] as? FileAttributeType
                let isLink = (fileType == .typeSymbolicLink)
                var entryIsDir = (fileType == .typeDirectory)
                if isLink {
                    var targetDir: ObjCBool = false
                    if fm.fileExists(atPath: path, isDirectory: &targetDir) {
                        entryIsDir = targetDir.boolValue
                    }
                }
                let size = entryIsDir ? 0 : ((attrs[.size] as? NSNumber)?.int64Value ?? 0)
                let mtimeMs = Int64(((attrs[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0) * 1000.0)
                let name = path == "/" ? "/" : (path as NSString).lastPathComponent
                sendJson([
                    "id": id,
                    "ok": true,
                    "entry": [
                        "name": name,
                        "fullPath": path,
                        "isDir": entryIsDir,
                        "isLink": isLink,
                        "size": size,
                        "modifiedUnixMs": mtimeMs,
                    ],
                ])
            } else {
                sendJson(["id": id, "ok": true])
            }

        case "mkdir":
            do {
                try fm.createDirectory(atPath: path, withIntermediateDirectories: true)
                sendJson(["id": id, "ok": true])
            } catch {
                sendJson(errorResp(id, code: classifyError(error), msg: error.localizedDescription))
            }

        case "rename":
            let newPath = normalizePosix(obj["newPath"] as? String)
            let overwrite = (obj["overwrite"] as? Bool) ?? false
            guard fm.fileExists(atPath: path) else {
                sendJson(errorResp(id, code: "NotFound", msg: "源路径不存在。"))
                return
            }
            if fm.fileExists(atPath: newPath) {
                if !overwrite {
                    sendJson(errorResp(id, code: "AlreadyExists", msg: "目标文件已存在。"))
                    return
                }
                try? fm.removeItem(atPath: newPath)
            }
            do {
                try fm.moveItem(atPath: path, toPath: newPath)
                sendJson(["id": id, "ok": true])
            } catch {
                sendJson(errorResp(id, code: classifyError(error), msg: error.localizedDescription))
            }

        case "delete":
            let isDir = (obj["isDir"] as? Bool) ?? false
            guard fm.fileExists(atPath: path) else {
                sendJson(["id": id, "ok": true])
                return
            }
            if isDir {
                if let items = try? fm.contentsOfDirectory(atPath: path), !items.isEmpty {
                    sendJson(errorResp(id, code: "Unknown", msg: "目录非空，无法删除。"))
                    return
                }
            }
            do {
                try fm.removeItem(atPath: path)
                sendJson(["id": id, "ok": true])
            } catch {
                sendJson(errorResp(id, code: classifyError(error), msg: error.localizedDescription))
            }

        case "probe_partial":
            guard let attrs = try? fm.attributesOfItem(atPath: path),
                  let len = (attrs[.size] as? NSNumber)?.int64Value,
                  let fh = FileHandle(forReadingAtPath: path) else {
                sendJson(["id": id, "ok": true, "length": -1])
                return
            }
            defer { try? fh.close() }
            var tailHex = ""
            if len > 0 {
                let win = min(Int64(4096), len)
                do {
                    try fh.seek(toOffset: UInt64(len - win))
                    if let tailData = try fh.read(upToCount: Int(win)), !tailData.isEmpty {
                        let digest = SHA256.hash(data: tailData)
                        tailHex = digest.map { String(format: "%02X", $0) }.joined()
                    }
                } catch {
                    tailHex = ""
                }
            }
            sendJson(["id": id, "ok": true, "length": len, "tailSha256": tailHex])

        case "download":
            let reqOffset = max(Int64(0), (obj["offset"] as? NSNumber)?.int64Value ?? 0)
            guard let attrs = try? fm.attributesOfItem(atPath: path),
                  let totalLen = (attrs[.size] as? NSNumber)?.int64Value,
                  let fh = FileHandle(forReadingAtPath: path) else {
                sendJson(errorResp(id, code: "NotFound", msg: "远端文件不存在。"))
                stream.closeGracefully()
                return
            }
            let offset = min(reqOffset, totalLen)
            sendJson(["id": id, "ok": true, "length": totalLen])
            DispatchQueue.global(qos: .utility).async { [weak self] in
                defer { try? fh.close() }
                if offset > 0 {
                    do {
                        try fh.seek(toOffset: UInt64(offset))
                    } catch {
                        self?.sendEof(ok: false, error: "文件定位失败：\(error.localizedDescription)")
                        self?.stream.closeGracefully()
                        return
                    }
                }
                while let self = self, !self.closed {
                    var eof = false
                    var readErr: String? = nil
                    autoreleasepool {
                        do {
                            guard let chunk = try fh.read(upToCount: Self.chunkBytes), !chunk.isEmpty else {
                                eof = true
                                return
                            }
                            self.sendFrame(type: Self.frameRawChunk, payload: chunk)
                        } catch {
                            readErr = error.localizedDescription
                            eof = true
                        }
                    }
                    if let err = readErr {
                        self.sendEof(ok: false, error: "读取文件失败：\(err)")
                        self.stream.closeGracefully()
                        return
                    }
                    if eof { break }
                }
                self?.sendEof(ok: true)
                self?.stream.closeGracefully()
            }

        case "upload":
            if let oldHandle = uploadHandle {
                try? oldHandle.close()
                uploadHandle = nil
            }
            let reqOffset = max(Int64(0), (obj["offset"] as? NSNumber)?.int64Value ?? 0)
            let parent = (path as NSString).deletingLastPathComponent
            if !parent.isEmpty && !fm.fileExists(atPath: parent) {
                try? fm.createDirectory(atPath: parent, withIntermediateDirectories: true)
            }
            var actualOffset: Int64 = 0
            if reqOffset > 0, fm.fileExists(atPath: path),
               let fh = FileHandle(forWritingAtPath: path) {
                let existingLen = (try? fh.seekToEnd()) ?? 0
                actualOffset = min(reqOffset, Int64(existingLen))
                try? fh.truncate(atOffset: UInt64(actualOffset))
                try? fh.seek(toOffset: UInt64(actualOffset))
                uploadHandle = fh
            } else {
                guard fm.createFile(atPath: path, contents: nil),
                      let fh = FileHandle(forWritingAtPath: path) else {
                    sendJson(errorResp(id, code: "AccessDenied", msg: "无法创建目标文件。"))
                    stream.closeGracefully()
                    return
                }
                uploadHandle = fh
            }
            uploadMode = true
            sendJson(["id": id, "ok": true, "length": actualOffset])

        default:
            sendJson(errorResp(id, code: "Unsupported", msg: "不支持的文件操作：\(op)"))
        }
    }
}

// MARK: - Virtual Microphone Sink (CoreAudio HALOutput → BlackHole 2ch / Virtual Loopback Driver)

/// 将主控端传来的 48 kHz 单声道 IMA-ADPCM 麦克风音频（491 B/包）实时解码并注入 macOS 虚拟音频回环设备
/// （优先 BlackHole 2ch，亦兼容 BlackHole 16ch / VB-Cable / Loopback / Soundflower），
/// 期间自动将系统默认输入设备切换至该虚拟设备，并在关闭麦克风、断开会话或退出代理时自动还原原默认输入设备。
/// 全程仅写入虚拟设备输出端（不触碰系统默认扬声器），配合 ScreenCaptureKit 的 excludesCurrentProcessAudio=true 实现零回声。
final class MacVirtualMicSink {
    private static let frameSamples = 960 // 20ms @ 48 kHz mono
    private static let micHeaderBytes = 11
    private static let micPacketBytes = 491
    private static let ringCapacity = 16384 // ~341ms mono Float32
    private static let maxBufferedSamples = 4800 // 超过 100ms 丢弃最旧样本，保持低延迟
    private static let trimTargetSamples = 1920  // 回落至 40ms

    private static let indexTable: [Int] = [
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8,
    ]
    private static let stepTable: [Int] = [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
    ]

    private static let globalLock = NSLock()
    private static var globalSavedDefaultInput: AudioDeviceID = 0
    private static var globalActiveOwners: Int = 0
    private static var globalInstallingDriver: Bool = false

    static let blackHolePkgUrl = "https://existential.audio/downloads/BlackHole2ch-0.7.1.pkg"
    static let blackHolePkgSha256 = "57b540f27a3e29c37e310e01bee0fdfab76733087e47f997ef9dccf851400dcf"

    static var isInstallingDriver: Bool {
        globalLock.lock()
        let v = globalInstallingDriver
        globalLock.unlock()
        return v
    }

    static func installedVirtualDeviceName() -> String? {
        findVirtualLoopbackDevice()?.name
    }

    /// 后台下载官方签名开源驱动 BlackHole 2ch 并执行 SHA-256 完整性校验，随后通过 macOS 原生管理员身份验证安装并重载音频服务。
    static func installBlackHoleDriverAsync(completion: @escaping (_ ok: Bool, _ deviceName: String, _ message: String) -> Void) {
        if let existing = installedVirtualDeviceName() {
            completion(true, existing, "虚拟音频驱动程序“\(existing)”已就绪。")
            return
        }
        globalLock.lock()
        if globalInstallingDriver {
            globalLock.unlock()
            completion(false, "", "正在安装虚拟音频驱动程序，请在远程画面中完成管理员身份验证。")
            return
        }
        globalInstallingDriver = true
        globalLock.unlock()

        DispatchQueue.global(qos: .userInitiated).async {
            defer {
                globalLock.lock()
                globalInstallingDriver = false
                globalLock.unlock()
            }

            let privateTmpDir = (NSTemporaryDirectory() as NSString).appendingPathComponent("RemoteFlowInstall-\(UUID().uuidString)")
            try? FileManager.default.createDirectory(atPath: privateTmpDir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            let tmpPkg = (privateTmpDir as NSString).appendingPathComponent("BlackHole2ch-0.7.1.pkg")
            defer { try? FileManager.default.removeItem(atPath: privateTmpDir) }

            let alreadyOnDisk = FileManager.default.fileExists(atPath: "/Library/Audio/Plug-Ins/HAL/BlackHole2ch.driver")
            let shellCmd: String
            if alreadyOnDisk {
                shellCmd = "(/usr/bin/killall coreaudiod 2>/dev/null || /usr/bin/killall -9 coreaudiod 2>/dev/null || true)"
            } else {
                // 1. 下载官方签名安装包
                let curlProc = Process()
                curlProc.executableURL = URL(fileURLWithPath: "/usr/bin/curl")
                curlProc.arguments = ["-fsSL", "--connect-timeout", "15", "--max-time", "60", blackHolePkgUrl, "-o", tmpPkg]
                let curlErrPipe = Pipe()
                curlProc.standardError = curlErrPipe
                let curlErrData: Data
                do {
                    try curlProc.run()
                    curlErrData = curlErrPipe.fileHandleForReading.readDataToEndOfFile()
                    curlProc.waitUntilExit()
                } catch {
                    completion(false, "", "无法启动驱动程序下载：\(error.localizedDescription)")
                    return
                }
                guard curlProc.terminationStatus == 0,
                      let pkgData = try? Data(contentsOf: URL(fileURLWithPath: tmpPkg)),
                      !pkgData.isEmpty else {
                    let errTxt = String(data: curlErrData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                    completion(false, "", "无法下载虚拟音频驱动程序（\(errTxt.isEmpty ? "请检查网络连接" : errTxt)）。")
                    return
                }

                // 2. 执行 SHA-256 完整性校验
                let digestHex = SHA256.hash(data: pkgData).map { String(format: "%02x", $0) }.joined()
                guard digestHex == blackHolePkgSha256 else {
                    macP2pLog("virtual mic pkg sha256 mismatch: actual=\(digestHex)")
                    completion(false, "", "驱动程序安装包的 SHA-256 完整性校验未通过，安装已中止。")
                    return
                }

                // macOS 14.4+ SIP 禁止 launchctl kickstart system/com.apple.audio.coreaudiod（错误 150），
                // 改用 killall coreaudiod 由 launchd 自动重新拉起音频服务。
                shellCmd = "/usr/sbin/installer -pkg '\(tmpPkg)' -target / && (/usr/bin/killall coreaudiod 2>/dev/null || /usr/bin/killall -9 coreaudiod 2>/dev/null || true)"
            }

            // 3. 弹出 macOS 原生管理员身份验证对话框
            let appleScript = "do shell script \"\(shellCmd)\" with administrator privileges with prompt \"RemoteFlow 需要安装虚拟音频驱动程序（BlackHole 2ch），以支持远程麦克风重定向。\""
            let osaProc = Process()
            osaProc.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
            osaProc.arguments = ["-e", appleScript]
            let osaErrPipe = Pipe()
            osaProc.standardError = osaErrPipe
            let osaErrData: Data
            do {
                try osaProc.run()
                osaErrData = osaErrPipe.fileHandleForReading.readDataToEndOfFile()
                osaProc.waitUntilExit()
            } catch {
                completion(false, "", "无法请求系统管理员身份验证：\(error.localizedDescription)")
                return
            }

            if osaProc.terminationStatus != 0 {
                let errTxt = String(data: osaErrData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                if errTxt.contains("-128") || errTxt.localizedCaseInsensitiveContains("canceled") || errTxt.contains("已取消") {
                    completion(false, "", "已取消安装虚拟音频驱动程序。")
                } else {
                    completion(false, "", "安装虚拟音频驱动程序失败：\(errTxt.isEmpty ? "退出代码 \(osaProc.terminationStatus)" : errTxt)")
                }
                return
            }

            // 4. 等待 coreaudiod 重新加载 HAL 插件
            var detected: String? = nil
            for _ in 0..<12 {
                usleep(500_000)
                if let name = installedVirtualDeviceName() {
                    detected = name
                    break
                }
            }
            let devName = detected ?? "BlackHole 2ch"
            macP2pLog("virtual mic driver installed: detected=\(detected ?? "pending")")
            if detected != nil {
                completion(true, devName, "虚拟音频驱动程序“\(devName)”已安装并就绪，现在可以启用远程麦克风重定向。")
            } else {
                completion(true, devName, "虚拟音频驱动程序已安装完成。如“系统设置 → 声音 → 输入”尚未显示该设备，请稍候片刻或重新启动 Mac。")
            }
        }
    }

    private let stateLock = NSLock()
    private var audioUnit: AudioComponentInstance?
    private var activeDeviceId: AudioDeviceID = 0
    private var activeDeviceName: String = ""
    private var activeOutputChannels: Int = 2
    private var ownsGlobalInputSwitch: Bool = false

    private let ringLock = NSLock()
    private var ringBuffer = [Float](repeating: 0, count: MacVirtualMicSink.ringCapacity)
    private var ringHead: Int = 0
    private var ringTail: Int = 0
    private var ringCount: Int = 0

    deinit {
        stop()
    }

    static func restoreDefaultInputOnExit() {
        globalLock.lock()
        let saved = globalSavedDefaultInput
        globalSavedDefaultInput = 0
        globalActiveOwners = 0
        globalLock.unlock()
        if saved != 0 {
            setDefaultInputDevice(saved)
            macP2pLog("virtual mic restored default input device \(saved) on exit")
        }
    }

    func start() -> (ok: Bool, deviceName: String, message: String) {
        stateLock.lock()
        defer { stateLock.unlock() }

        if audioUnit != nil {
            return (true, activeDeviceName, "")
        }

        guard let found = Self.findVirtualLoopbackDevice() else {
            return (
                false,
                "",
                "远程 macOS 设备尚未安装虚拟音频驱动程序（BlackHole 2ch）。请单击上方“安装虚拟音频驱动”，或在 Mac 顶部菜单栏选择“安装虚拟音频驱动（BlackHole 2ch）…”。"
            )
        }

        // 尽力将虚拟设备标称采样率切到 48 kHz（失败亦无妨，CoreAudio AUHAL 会自动重采样）。
        Self.trySetNominalSampleRate(found.id, rate: 48000.0)

        var desc = AudioComponentDescription(
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0
        )
        guard let comp = AudioComponentFindNext(nil, &desc) else {
            return (false, "", "无法初始化 macOS HALOutput 音频组件。")
        }
        var unitOpt: AudioComponentInstance?
        guard AudioComponentInstanceNew(comp, &unitOpt) == noErr, let au = unitOpt else {
            return (false, "", "无法创建虚拟音频输出实例。")
        }

        var devId = found.id
        var st = AudioUnitSetProperty(
            au,
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            0,
            &devId,
            UInt32(MemoryLayout<AudioDeviceID>.size)
        )
        if st != noErr {
            AudioComponentInstanceDispose(au)
            return (false, "", "无法绑定虚拟音频设备“\(found.name)”（状态代码 \(st)）。")
        }

        let chCount = found.outputChannels >= 2 ? 2 : 1
        var asbd = AudioStreamBasicDescription(
            mSampleRate: 48000.0,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
            mBytesPerPacket: UInt32(chCount * MemoryLayout<Float>.size),
            mFramesPerPacket: 1,
            mBytesPerFrame: UInt32(chCount * MemoryLayout<Float>.size),
            mChannelsPerFrame: UInt32(chCount),
            mBitsPerChannel: 32,
            mReserved: 0
        )
        st = AudioUnitSetProperty(
            au,
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Input,
            0,
            &asbd,
            UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        )
        if st != noErr {
            AudioComponentInstanceDispose(au)
            return (false, "", "无法配置虚拟音频流格式（状态代码 \(st)）。")
        }

        activeOutputChannels = chCount
        resetRing()

        var cb = AURenderCallbackStruct(
            inputProc: Self.renderCallback,
            inputProcRefCon: Unmanaged.passUnretained(self).toOpaque()
        )
        st = AudioUnitSetProperty(
            au,
            kAudioUnitProperty_SetRenderCallback,
            kAudioUnitScope_Input,
            0,
            &cb,
            UInt32(MemoryLayout<AURenderCallbackStruct>.size)
        )
        if st != noErr {
            AudioComponentInstanceDispose(au)
            return (false, "", "无法注册虚拟音频渲染回调（状态代码 \(st)）。")
        }

        st = AudioUnitInitialize(au)
        if st != noErr {
            AudioComponentInstanceDispose(au)
            return (false, "", "无法初始化虚拟音频输出组件（状态代码 \(st)）。")
        }

        st = AudioOutputUnitStart(au)
        if st != noErr {
            AudioUnitUninitialize(au)
            AudioComponentInstanceDispose(au)
            return (false, "", "无法启动虚拟音频输出（状态代码 \(st)）。")
        }

        audioUnit = au
        activeDeviceId = found.id
        activeDeviceName = found.name
        acquireGlobalDefaultInputSwitch(to: found.id)
        ownsGlobalInputSwitch = true
        macP2pLog("virtual mic started: device=\(found.name) id=\(found.id) ch=\(chCount)")
        return (true, found.name, "")
    }

    func stop() {
        stateLock.lock()
        let au = audioUnit
        audioUnit = nil
        let devName = activeDeviceName
        activeDeviceId = 0
        activeDeviceName = ""
        let shouldRestore = ownsGlobalInputSwitch
        ownsGlobalInputSwitch = false
        stateLock.unlock()

        if let unit = au {
            AudioOutputUnitStop(unit)
            AudioUnitUninitialize(unit)
            AudioComponentInstanceDispose(unit)
        }
        resetRing()
        if shouldRestore {
            releaseGlobalDefaultInputSwitch()
            macP2pLog("virtual mic stopped: device=\(devName)")
        }
    }

    func enqueueAdpcmPacket(_ packet: Data) {
        guard packet.count >= Self.micPacketBytes, packet.first == MacP2pPacketType.mediaMicAudioChunk.rawValue else {
            return
        }
        var decoded = [Float](repeating: 0, count: Self.frameSamples)
        packet.withUnsafeBytes { rawBuf in
            guard let ptr = rawBuf.bindMemory(to: UInt8.self).baseAddress else { return }
            let lo = UInt16(ptr[8])
            let hi = UInt16(ptr[9]) << 8
            var pred = Int(Int16(bitPattern: lo | hi))
            var idx = max(0, min(88, Int(ptr[10])))
            decoded[0] = Float(pred) / 32768.0

            var outPos = 1
            for b in Self.micHeaderBytes..<Self.micPacketBytes where outPos < Self.frameSamples {
                let packed = Int(ptr[b])
                decoded[outPos] = Float(Self.decodeSample(packed & 0x0F, pred: &pred, idx: &idx)) / 32768.0
                outPos += 1
                if outPos < Self.frameSamples {
                    decoded[outPos] = Float(Self.decodeSample((packed >> 4) & 0x0F, pred: &pred, idx: &idx)) / 32768.0
                    outPos += 1
                }
            }
        }

        ringLock.lock()
        // 堆积超过 100ms 时丢弃最旧样本，保持实时对话低延迟
        if ringCount + Self.frameSamples > Self.maxBufferedSamples {
            let target = max(0, Self.trimTargetSamples - Self.frameSamples)
            let drop = max(0, ringCount - target)
            if drop > 0 {
                ringHead = (ringHead + drop) % Self.ringCapacity
                ringCount -= drop
            }
        }
        for i in 0..<Self.frameSamples {
            if ringCount < Self.ringCapacity {
                ringBuffer[ringTail] = decoded[i]
                ringTail = (ringTail + 1) % Self.ringCapacity
                ringCount += 1
            } else {
                ringHead = (ringHead + 1) % Self.ringCapacity
                ringBuffer[ringTail] = decoded[i]
                ringTail = (ringTail + 1) % Self.ringCapacity
            }
        }
        ringLock.unlock()
    }

    private func resetRing() {
        ringLock.lock()
        ringHead = 0
        ringTail = 0
        ringCount = 0
        ringLock.unlock()
    }

    private func fillRenderBuffer(frameCount: Int, ioData: UnsafeMutablePointer<AudioBufferList>) {
        let abl = UnsafeMutableAudioBufferListPointer(ioData)
        guard !abl.isEmpty, frameCount > 0 else { return }

        // 实时 CoreAudio 渲染回调严禁阻塞等待锁：使用 try()，偶发争用直接填静音，避免优先级反转爆音。
        let locked = ringLock.try()
        if abl.count == 1, let mData = abl[0].mData {
            let ch = max(1, activeOutputChannels)
            let maxFrames = Int(abl[0].mDataByteSize) / (ch * MemoryLayout<Float>.size)
            let safeFrames = min(frameCount, maxFrames)
            let outPtr = mData.assumingMemoryBound(to: Float.self)
            for i in 0..<safeFrames {
                let sample: Float
                if locked && ringCount > 0 {
                    sample = ringBuffer[ringHead]
                    ringHead = (ringHead + 1) % Self.ringCapacity
                    ringCount -= 1
                } else {
                    sample = 0.0
                }
                let base = i * ch
                for c in 0..<ch {
                    outPtr[base + c] = sample
                }
            }
        } else {
            // 防御性兼容非交错布局
            for i in 0..<frameCount {
                let sample: Float
                if locked && ringCount > 0 {
                    sample = ringBuffer[ringHead]
                    ringHead = (ringHead + 1) % Self.ringCapacity
                    ringCount -= 1
                } else {
                    sample = 0.0
                }
                for buf in abl {
                    if let mData = buf.mData, i < Int(buf.mDataByteSize) / MemoryLayout<Float>.size {
                        mData.assumingMemoryBound(to: Float.self)[i] = sample
                    }
                }
            }
        }
        if locked { ringLock.unlock() }
    }

    private static let renderCallback: AURenderCallback = { (inRefCon, _, _, _, inNumberFrames, ioData) -> OSStatus in
        guard let ioData = ioData else { return noErr }
        let sink = Unmanaged<MacVirtualMicSink>.fromOpaque(inRefCon).takeUnretainedValue()
        sink.fillRenderBuffer(frameCount: Int(inNumberFrames), ioData: ioData)
        return noErr
    }

    private static func decodeSample(_ nibble: Int, pred: inout Int, idx: inout Int) -> Int {
        let step = stepTable[idx]
        var delta = step >> 3
        if (nibble & 4) != 0 { delta += step }
        if (nibble & 2) != 0 { delta += step >> 1 }
        if (nibble & 1) != 0 { delta += step >> 2 }

        pred += (nibble & 8) != 0 ? -delta : delta
        if pred > 32767 { pred = 32767 } else if pred < -32768 { pred = -32768 }

        idx += indexTable[nibble & 0x0F]
        if idx < 0 { idx = 0 } else if idx > 88 { idx = 88 }
        return pred
    }

    private func acquireGlobalDefaultInputSwitch(to virtualDevId: AudioDeviceID) {
        Self.globalLock.lock()
        if Self.globalActiveOwners == 0 {
            let cur = Self.getDefaultInputDevice()
            if cur != 0 && cur != virtualDevId {
                Self.globalSavedDefaultInput = cur
            }
        }
        Self.globalActiveOwners += 1
        Self.globalLock.unlock()
        Self.setDefaultInputDevice(virtualDevId)
    }

    private func releaseGlobalDefaultInputSwitch() {
        Self.globalLock.lock()
        Self.globalActiveOwners = max(0, Self.globalActiveOwners - 1)
        var toRestore: AudioDeviceID = 0
        if Self.globalActiveOwners == 0 && Self.globalSavedDefaultInput != 0 {
            toRestore = Self.globalSavedDefaultInput
            Self.globalSavedDefaultInput = 0
        }
        Self.globalLock.unlock()
        if toRestore != 0 {
            Self.setDefaultInputDevice(toRestore)
        }
    }

    private static func findVirtualLoopbackDevice() -> (id: AudioDeviceID, name: String, outputChannels: Int)? {
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size) == noErr,
              size > 0 else { return nil }
        let count = Int(size) / MemoryLayout<AudioDeviceID>.size
        var devices = [AudioDeviceID](repeating: 0, count: count)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size, &devices) == noErr else {
            return nil
        }

        let patterns: [(String, Int)] = [
            ("blackhole 2ch", 100),
            ("blackhole", 90),
            ("vb-cable", 80),
            ("vbcable", 75),
            ("loopback", 70),
            ("soundflower", 60),
        ]

        var best: (id: AudioDeviceID, name: String, outCh: Int, score: Int)?
        for dev in devices {
            guard let name = getDeviceName(dev) else { continue }
            let lower = name.lowercased()
            var matchedScore = 0
            for (pat, score) in patterns {
                if lower.contains(pat) {
                    matchedScore = score
                    break
                }
            }
            guard matchedScore > 0 else { continue }
            let outCh = channelCount(dev, scope: kAudioDevicePropertyScopeOutput)
            let inCh = channelCount(dev, scope: kAudioDevicePropertyScopeInput)
            guard outCh >= 1 && inCh >= 1 else { continue }
            if best == nil || matchedScore > best!.score {
                best = (dev, name, outCh, matchedScore)
            }
        }
        if let b = best {
            return (b.id, b.name, b.outCh)
        }
        return nil
    }

    private static func getDeviceName(_ deviceId: AudioDeviceID) -> String? {
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceNameCFString,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var cfName: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let st = AudioObjectGetPropertyData(deviceId, &addr, 0, nil, &size, &cfName)
        guard st == noErr, let unm = cfName else { return nil }
        return unm.takeRetainedValue() as String
    }

    private static func channelCount(_ deviceId: AudioDeviceID, scope: AudioObjectPropertyScope) -> Int {
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyStreamConfiguration,
            mScope: scope,
            mElement: kAudioObjectPropertyElementMain
        )
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(deviceId, &addr, 0, nil, &size) == noErr, size > 0 else { return 0 }
        let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
        defer { raw.deallocate() }
        guard AudioObjectGetPropertyData(deviceId, &addr, 0, nil, &size, raw) == noErr else { return 0 }
        let listPtr = raw.assumingMemoryBound(to: AudioBufferList.self)
        let buffers = UnsafeMutableAudioBufferListPointer(listPtr)
        var total = 0
        for buf in buffers { total += Int(buf.mNumberChannels) }
        return total
    }

    private static func trySetNominalSampleRate(_ deviceId: AudioDeviceID, rate: Float64) {
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyNominalSampleRate,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var r = rate
        _ = AudioObjectSetPropertyData(deviceId, &addr, 0, nil, UInt32(MemoryLayout<Float64>.size), &r)
    }

    private static func getDefaultInputDevice() -> AudioDeviceID {
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultInputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var devId: AudioDeviceID = 0
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        let st = AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size, &devId)
        return st == noErr ? devId : 0
    }

    private static func setDefaultInputDevice(_ devId: AudioDeviceID) {
        guard devId != 0 else { return }
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultInputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var id = devId
        _ = AudioObjectSetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, UInt32(MemoryLayout<AudioDeviceID>.size), &id)
    }
}
