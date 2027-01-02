import Foundation
import Darwin
import Accelerate
import AppKit
import ApplicationServices
import CoreGraphics
import CoreVideo
import CoreMedia
import CoreAudio
import VideoToolbox
import ScreenCaptureKit
import Network
import Security
import CryptoKit
import CommonCrypto
import IOKit.pwr_mgt

// RemoteFlow Mac High-Speed Stream Agent (Pure Swift, Zero Third-Party Dependencies)
// Capture: ScreenCaptureKit | Encode: VideoToolbox Hardware H.264 (Zero B-frames, Annex-B)
// Control: CoreGraphics CGEvent + NSPasteboard | Transport: TLS 1.3 + 13B binary framing

enum FrameType: UInt8 {
    case authHello = 0x01
    case videoKey = 0x02
    case videoDelta = 0x03
    case clientControl = 0x04
    case serverEvent = 0x05
    case ping = 0x06
    case pong = 0x07
    case audioFrame = 0x08
    case micAudioFrame = 0x09
}

struct AgentConfig: Codable {
    var listenPort: UInt16
    var authToken: String
    var pkcs12Path: String
    var pkcs12Password: String
}

let kAgentVersion = "0.2.12"
let kAgentBuild = "0.2.12"

struct ClientHello: Codable {
    var token: String
    var quality: String?
    var fps: Int?
    var maxWidth: Int?
    var maxHeight: Int?
    var bitrateKbps: Int?
    var displayIndex: Int?
    var codec: String?
    var lanUdp: Bool?
    var singleLayer: Bool?
    var adaptRes: Bool?
    var vpW: Int?
    var vpH: Int?
    var scale: Double?
}

struct ServerHello: Codable {
    var ok: Bool
    var error: String?
    var agentVersion: String
    var agentBuild: String?
    var width: Int
    var height: Int
    var pixelWidth: Int
    var pixelHeight: Int
    var scaleFactor: Double
    var screenRecording: Bool
    var accessibility: Bool
    var displayCount: Int
    var activeDisplay: Int
    var codec: String?
    var udpPort: Int?
    var udpSessionId: UInt32?
    var udpKey: String?
}

struct ClientControlMsg: Codable {
    var t: String
    var a: String?
    var x: Double?
    var y: Double?
    var b: Int?
    var clicks: Int?
    var dx: Double?
    var dy: Double?
    var code: String?
    var key: String?
    var mods: Int?
    var s: String?
    var quality: String?
    var fps: Int?
    var maxW: Int?
    var maxH: Int?
    var display: Int?
    var kind: String?
    var codec: String?
    var singleLayer: Bool?
    var adaptRes: Bool?
    var vpW: Int?
    var vpH: Int?
    var w: Int?
    var h: Int?
    var scale: Double?
    var _s: UInt32?
}

// MARK: - Constant-Time Token Compare

func constantTimeEquals(_ a: String, _ b: String) -> Bool {
    let ba = Array(a.utf8)
    let bb = Array(b.utf8)
    guard ba.count == bb.count, !ba.isEmpty else { return false }
    var diff: UInt8 = 0
    for i in 0..<ba.count { diff |= ba[i] ^ bb[i] }
    return diff == 0
}

// MARK: - Binary Framing Helper

func makePacket(type: FrameType, timestampUs: Int64, payload: Data) -> Data {
    var header = Data(capacity: 13 + payload.count)
    header.append(type.rawValue)
    var lenBE = UInt32(payload.count).bigEndian
    withUnsafeBytes(of: &lenBE) { header.append(contentsOf: $0) }
    var tsBE = timestampUs.bigEndian
    withUnsafeBytes(of: &tsBE) { header.append(contentsOf: $0) }
    header.append(payload)
    return header
}

func nowMicros() -> Int64 {
    Int64(DispatchTime.now().uptimeNanoseconds / 1000)
}

private let cachedMacComputerName: String = {
    let proc = Process()
    proc.executableURL = URL(fileURLWithPath: "/usr/sbin/scutil")
    proc.arguments = ["--get", "ComputerName"]
    let pipe = Pipe()
    proc.standardOutput = pipe
    proc.standardError = FileHandle.nullDevice
    if (try? proc.run()) != nil {
        proc.waitUntilExit()
        if proc.terminationStatus == 0 {
            let data = pipe.fileHandleForReading.readDataToEndOfFile()
            if let s = String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines),
               !s.isEmpty {
                return s
            }
        }
    }
    if let local = Host.current().localizedName?.trimmingCharacters(in: .whitespacesAndNewlines), !local.isEmpty {
        return local
    }
    return ProcessInfo.processInfo.hostName
}()

func macAccurateComputerName() -> String {
    cachedMacComputerName
}

/// 校验 ScreenCaptureKit 回调样本状态是否为完整新画面（过滤 .idle/.blank/.suspended 空帧避免编码器抖动）。
func isCompleteScreenSampleBuffer(_ sampleBuffer: CMSampleBuffer) -> Bool {
    guard let attachmentsArray = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
          let attachments = attachmentsArray.first,
          let rawStatus = attachments[.status] as? Int,
          let status = SCFrameStatus(rawValue: rawStatus) else {
        return true
    }
    return status == .complete
}

// MARK: - LAN Encrypted UDP Video Transport (AES-256-GCM + XOR Parity FEC)

final class LanUdpVideoTransport {
    private let fd: Int32
    let port: UInt16
    private let recvQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.udp.rx", qos: .userInteractive)
    private let sendQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.udp.tx", qos: .userInteractive)
    private let stateLock = NSLock()
    private var readSource: DispatchSourceRead?

    private var activeSessionId: UInt32 = 0
    private var activeKey: SymmetricKey?
    private var onControlPacket: ((Data) -> Void)?
    private var clientAddr: sockaddr_in?
    private var lastClientProbeNs: UInt64 = 0
    private var sendSeq: UInt64 = 1
    private var frameSeq: UInt32 = 1
    private var pendingFrames: Int = 0
    private var recvBuf = [UInt8](repeating: 0, count: 2048)

    init?(port: UInt16) {
        let s = socket(AF_INET, SOCK_DGRAM, 0)
        guard s >= 0 else { return nil }
        var reuse: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &reuse, socklen_t(MemoryLayout<Int32>.size))
        var sndBuf: Int32 = 4 * 1024 * 1024
        setsockopt(s, SOL_SOCKET, SO_SNDBUF, &sndBuf, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 512 * 1024
        setsockopt(s, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr = in_addr(s_addr: INADDR_ANY)
        let bindRes = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bindRes == 0 else {
            close(s)
            return nil
        }

        let flags = fcntl(s, F_GETFL, 0)
        _ = fcntl(s, F_SETFL, flags | O_NONBLOCK)

        self.fd = s
        self.port = port

        let src = DispatchSource.makeReadSource(fileDescriptor: s, queue: recvQueue)
        src.setEventHandler { [weak self] in self?.drainIncoming() }
        src.setCancelHandler { close(s) }
        src.resume()
        self.readSource = src
    }

    deinit {
        readSource?.cancel()
    }

    func registerSession(onControl: @escaping (Data) -> Void) -> (sessionId: UInt32, keyBase64: String) {
        var rawKey = Data(count: 32)
        _ = rawKey.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, 32, $0.baseAddress!) }
        var sid: UInt32 = 0
        withUnsafeMutableBytes(of: &sid) { _ = SecRandomCopyBytes(kSecRandomDefault, 4, $0.baseAddress!) }
        if sid == 0 { sid = 1 }

        stateLock.lock()
        activeSessionId = sid
        activeKey = SymmetricKey(data: rawKey)
        onControlPacket = onControl
        clientAddr = nil
        lastClientProbeNs = 0
        sendSeq = 1
        frameSeq = 1
        stateLock.unlock()
        return (sid, rawKey.base64EncodedString())
    }

    func clearSession(sessionId: UInt32) {
        stateLock.lock()
        if activeSessionId == sessionId {
            activeSessionId = 0
            activeKey = nil
            onControlPacket = nil
            clientAddr = nil
            lastClientProbeNs = 0
        }
        stateLock.unlock()
    }

    func isPeerActive(sessionId: UInt32) -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        guard activeSessionId == sessionId, clientAddr != nil, activeKey != nil else { return false }
        let now = DispatchTime.now().uptimeNanoseconds
        return now >= lastClientProbeNs && (now - lastClientProbeNs) < 12_000_000_000
    }

    private func drainIncoming() {
        while true {
            var from = sockaddr_in()
            var fromLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(fd, &recvBuf, recvBuf.count, 0, $0, &fromLen)
                }
            }
            if n <= 0 { break }
            guard n >= 33 else { continue } // 4 sid + 12 nonce + >=1 ct + 16 tag
            let pkt = Data(bytes: recvBuf, count: n)
            var sidBE: UInt32 = 0
            _ = withUnsafeMutableBytes(of: &sidBE) { pkt.copyBytes(to: $0, from: 0..<4) }
            let sid = UInt32(bigEndian: sidBE)

            stateLock.lock()
            let expectedSid = activeSessionId
            let keyOpt = activeKey
            let ctrlCb = onControlPacket
            stateLock.unlock()

            guard sid == expectedSid, let key = keyOpt else { continue }
            let aad = pkt[0..<4]
            let nonceData = pkt[4..<16]
            let ct = pkt[16..<(n - 16)]
            let tag = pkt[(n - 16)..<n]
            guard let nonce = try? AES.GCM.Nonce(data: nonceData),
                  let box = try? AES.GCM.SealedBox(nonce: nonce, ciphertext: ct, tag: tag),
                  let plain = try? AES.GCM.open(box, using: key, authenticating: aad),
                  !plain.isEmpty else { continue }

            let pktType = plain[0]
            if pktType == 0x10 {
                stateLock.lock()
                if activeSessionId == sid {
                    clientAddr = from
                    lastClientProbeNs = DispatchTime.now().uptimeNanoseconds
                }
                stateLock.unlock()

                // 回发 0x11 ACK 让客户端立即确认内网 UDP 通道就绪
                sendEncrypted(sessionId: sid, key: key, to: from, plaintext: Data([0x11]))
            } else if pktType == 0x30, plain.count > 1 {
                // 内网加密 UDP 极速控制面（用于高频 mouse move，零 TCP 队头阻塞）
                stateLock.lock()
                if activeSessionId == sid {
                    clientAddr = from
                    lastClientProbeNs = DispatchTime.now().uptimeNanoseconds
                }
                stateLock.unlock()
                ctrlCb?(plain.subdata(in: 1..<plain.count))
            }
        }
    }

    func sendVideoFrame(sessionId: UInt32, isKey: Bool, isHevc: Bool, timestampUs: Int64, payload: Data) -> Bool {
        let maxShard = 1360
        let count = (payload.count + maxShard - 1) / maxShard
        guard count >= 1, count <= 1024 else { return false }

        stateLock.lock()
        guard activeSessionId == sessionId, let key = activeKey, let peer = clientAddr else {
            stateLock.unlock()
            return false
        }
        let now = DispatchTime.now().uptimeNanoseconds
        guard now >= lastClientProbeNs && (now - lastClientProbeNs) < 12_000_000_000 else {
            stateLock.unlock()
            return false
        }
        if !isKey && pendingFrames >= 3 {
            // 防止 Wi-Fi 突发拥塞或 4K 大帧期间 sendQueue 无限堆积导致多帧延迟膨胀与内存飙升。
            stateLock.unlock()
            return true
        }
        let fid = frameSeq
        frameSeq &+= 1
        pendingFrames += 1
        stateLock.unlock()

        // 投递到独立高优先级 UDP 发送队列，立刻释放 VideoToolbox 硬件编码回调线程。
        sendQueue.async { [weak self] in
            guard let self = self else { return }
            defer {
                self.stateLock.lock()
                self.pendingFrames = max(0, self.pendingFrames - 1)
                self.stateLock.unlock()
            }
            let flags: UInt8 = (isKey ? 1 : 0) | (isHevc ? 2 : 0)
            // 大帧（如 Retina 关键帧 / 12 片以上）使用交错分组 XOR FEC（0x22），单帧可抗突发多包丢失 0ms 瞬时恢复；
            // 小帧（<=12 片）沿用单校验片（0x21）保持极致轻量与向后兼容。
            let useInterleaved = count > 12
            let groupSize = isKey ? 6 : 8
            let parityCount = useInterleaved ? min(64, max(2, (count + groupSize - 1) / groupSize)) : 1
            var maxGroupLens = [Int](repeating: 0, count: parityCount)
            var groupXorLens = [UInt16](repeating: 0, count: parityCount)
            var parities = Array(repeating: [UInt8](repeating: 0, count: maxShard), count: parityCount)

            for idx in 0..<count {
                let start = idx * maxShard
                let end = min(start + maxShard, payload.count)
                let len = end - start
                let g = useInterleaved ? (idx % parityCount) : 0
                if len > maxGroupLens[g] { maxGroupLens[g] = len }
                groupXorLens[g] ^= UInt16(len)

                var plain = Data(capacity: 20 + len)
                plain.append(0x20)
                plain.append(flags)
                var fidBE = fid.bigEndian
                withUnsafeBytes(of: &fidBE) { plain.append(contentsOf: $0) }
                var idxBE = UInt16(idx).bigEndian
                withUnsafeBytes(of: &idxBE) { plain.append(contentsOf: $0) }
                var cntBE = UInt16(count).bigEndian
                withUnsafeBytes(of: &cntBE) { plain.append(contentsOf: $0) }
                var tsBE = timestampUs.bigEndian
                withUnsafeBytes(of: &tsBE) { plain.append(contentsOf: $0) }
                var lenBE = UInt16(len).bigEndian
                withUnsafeBytes(of: &lenBE) { plain.append(contentsOf: $0) }
                payload.withUnsafeBytes { raw in
                    let ptr = raw.bindMemory(to: UInt8.self).baseAddress!.advanced(by: start)
                    plain.append(ptr, count: len)
                    parities[g].withUnsafeMutableBytes { dstRaw in
                        guard let dstPtr = dstRaw.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return }
                        var i = 0
                        while i + 8 <= len {
                            var dv: UInt64 = 0
                            var sv: UInt64 = 0
                            memcpy(&dv, dstPtr.advanced(by: i), 8)
                            memcpy(&sv, ptr.advanced(by: i), 8)
                            var xv = dv ^ sv
                            memcpy(dstPtr.advanced(by: i), &xv, 8)
                            i += 8
                        }
                        while i < len {
                            dstPtr[i] ^= ptr[i]
                            i += 1
                        }
                    }
                }
                self.sendEncrypted(sessionId: sessionId, key: key, to: peer, plaintext: plain)
                // 大帧（如 M6/Retina 4K 关键帧）每 8 包微节拍 80us，防止 Wi-Fi 路由器瞬时尾丢包。
                if count > 16 && (idx % 8) == 7 {
                    usleep(80)
                }
            }

            if useInterleaved {
                for g in 0..<parityCount {
                    let plen = maxGroupLens[g]
                    guard plen > 0 else { continue }
                    var fec = Data(capacity: 20 + plen)
                    fec.append(0x22)
                    fec.append(flags)
                    var fidBE = fid.bigEndian
                    withUnsafeBytes(of: &fidBE) { fec.append(contentsOf: $0) }
                    fec.append(UInt8(g))
                    fec.append(UInt8(parityCount))
                    var cntBE = UInt16(count).bigEndian
                    withUnsafeBytes(of: &cntBE) { fec.append(contentsOf: $0) }
                    var tsBE = timestampUs.bigEndian
                    withUnsafeBytes(of: &tsBE) { fec.append(contentsOf: $0) }
                    var xlenBE = groupXorLens[g].bigEndian
                    withUnsafeBytes(of: &xlenBE) { fec.append(contentsOf: $0) }
                    fec.append(contentsOf: parities[g][0..<plen])
                    self.sendEncrypted(sessionId: sessionId, key: key, to: peer, plaintext: fec)
                    if (g % 8) == 7 { usleep(80) }
                }
            } else {
                // 追加 1 个 XOR 奇偶校验 FEC 分片：Wi-Fi 偶发单包丢失可直接 0 重传恢复！
                let plen = maxGroupLens[0]
                var fec = Data(capacity: 20 + plen)
                fec.append(0x21)
                fec.append(flags)
                var fidBE = fid.bigEndian
                withUnsafeBytes(of: &fidBE) { fec.append(contentsOf: $0) }
                var idxBE = UInt16(count).bigEndian
                withUnsafeBytes(of: &idxBE) { fec.append(contentsOf: $0) }
                var cntBE = UInt16(count).bigEndian
                withUnsafeBytes(of: &cntBE) { fec.append(contentsOf: $0) }
                var tsBE = timestampUs.bigEndian
                withUnsafeBytes(of: &tsBE) { fec.append(contentsOf: $0) }
                var xlenBE = groupXorLens[0].bigEndian
                withUnsafeBytes(of: &xlenBE) { fec.append(contentsOf: $0) }
                fec.append(contentsOf: parities[0][0..<plen])
                self.sendEncrypted(sessionId: sessionId, key: key, to: peer, plaintext: fec)
            }
        }
        return true
    }

    private func sendEncrypted(sessionId: UInt32, key: SymmetricKey, to peer: sockaddr_in, plaintext: Data) {
        stateLock.lock()
        let seq = sendSeq
        sendSeq &+= 1
        stateLock.unlock()

        var aad = Data(capacity: 4)
        var sidBE = sessionId.bigEndian
        withUnsafeBytes(of: &sidBE) { aad.append(contentsOf: $0) }

        var nonceBytes = Data(capacity: 12)
        nonceBytes.append(contentsOf: [0x53, 0x44, 0x56, 0x31]) // "SDV1"
        var seqBE = seq.bigEndian
        withUnsafeBytes(of: &seqBE) { nonceBytes.append(contentsOf: $0) }

        guard let nonce = try? AES.GCM.Nonce(data: nonceBytes),
              let sealed = try? AES.GCM.seal(plaintext, using: key, nonce: nonce, authenticating: aad) else { return }

        var datagram = Data(capacity: 16 + sealed.ciphertext.count + 16)
        datagram.append(aad)
        datagram.append(nonceBytes)
        datagram.append(sealed.ciphertext)
        datagram.append(sealed.tag)

        var addr = peer
        datagram.withUnsafeBytes { raw in
            withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    _ = sendto(fd, raw.baseAddress, datagram.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
    }
}

// MARK: - Hardware H.264 / HEVC Encoder (VideoToolbox, Annex-B, Zero B-Frames, LowLatencyRateControl)

final class H264Encoder {
    private var session: VTCompressionSession?
    private var nv12Pool: CVPixelBufferPool?
    private var yuvConvInfo = vImage_ARGBToYpCbCr()
    private var yuvConvReady = false
    private var width: Int32 = 0
    private var height: Int32 = 0
    private var fps: Int32 = 60
    private var bitrateBps: Int32 = 10_000_000
    private var activeHevc = false
    private var usingHardwareEncoder = false
    private var usingLowLatencyRateControl = false
    private var forceNextKeyframe = true
    private var needsIdleFlush = false
    private let encodeLock = NSLock()
    private let vtLifecycleLock = NSLock()
    private let flushQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.vtflush", qos: .userInteractive)
    private var flushWorkItem: DispatchWorkItem?
    private var encodingInFlight = 0
    private var lastEncodeStartNs: UInt64 = 0
    private var lastPtsUs: Int64 = 0
    private let onEncoded: (Bool, Bool, Int64, Int64, Data) -> Void

    var isHevc: Bool { activeHevc }
    var isHardware: Bool { usingHardwareEncoder }
    var inFlightEncodeCount: Int {
        encodeLock.lock()
        let v = encodingInFlight
        encodeLock.unlock()
        return v
    }

    init(onEncoded: @escaping (Bool, Bool, Int64, Int64, Data) -> Void) {
        self.onEncoded = onEncoded
    }

    deinit { invalidate() }

    func configure(width: Int, height: Int, fps: Int, bitrateKbps: Int, preferHevc: Bool = false, quality: Float? = nil) {
        let evenW = Int32(max(320, width & ~1))
        let evenH = Int32(max(240, height & ~1))
        #if arch(arm64)
        let clampedFps = Int32(max(10, min(120, fps)))
        let maxBps: Int = 90_000_000
        let targetQuality: Float = quality ?? 0.88
        #else
        let clampedFps = Int32(max(10, min(90, fps)))
        let maxBps: Int = 60_000_000
        let targetQuality: Float = quality ?? 0.82
        #endif
        let targetBps = Int32(max(800_000, min(maxBps, bitrateKbps * 1000)))

        if session != nil && self.width == evenW && self.height == evenH && self.activeHevc == preferHevc {
            self.fps = clampedFps
            self.bitrateBps = targetBps
            if let s = session, !self.usingLowLatencyRateControl {
                VTSessionSetProperty(s, key: kVTCompressionPropertyKey_Quality, value: targetQuality as CFNumber)
            }
            applyBitrate(targetBps, fps: clampedFps)
            requestKeyframe()
            return
        }

        invalidate()
        self.width = evenW
        self.height = evenH
        self.fps = clampedFps
        self.bitrateBps = targetBps

        // 严格优先要求真实硬件编码器（RequireHardwareAcceleratedVideoEncoder），绝不让 HEVC 静默落回 CPU 软编！
        // Intel Mac 上 HEVC 极易静默回退到 CPU 软编（实测 850~1100ms/帧），仅在 Apple Silicon (arm64) 启用 HEVC，Intel 强制走 QuickSync 硬件 H.264。
        // 元组末位标记是否启用了 EnableLowLatencyRateControl（启用时不可叠加 Quality 属性，否则会削弱低延迟码控）。
        var attempts: [(CMVideoCodecType, Bool, [CFString: Any], Bool, Bool)] = []
        #if arch(arm64)
        if preferHevc {
            attempts.append((kCMVideoCodecType_HEVC, true, [
                kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true,
                kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true
            ], true, true))
            attempts.append((kCMVideoCodecType_HEVC, true, [
                kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true
            ], true, false))
        }
        #endif
        attempts.append((kCMVideoCodecType_H264, false, [
            kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true,
            kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true
        ], true, true))
        attempts.append((kCMVideoCodecType_H264, false, [
            kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true
        ], true, false))
        // 仅在无硬件编码器的虚拟机等极端环境下兜底软编 H.264（永不软编 HEVC）。
        attempts.append((kCMVideoCodecType_H264, false, [
            kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder: true
        ], false, false))

        var createdSession: VTCompressionSession?
        var chosenHevc = false
        var chosenHw = false
        var chosenLowLatencyRc = false

        for (codecType, isHevcCandidate, spec, requireHw, isLowLatencyRc) in attempts {
            var s: VTCompressionSession?
            let st = VTCompressionSessionCreate(
                allocator: kCFAllocatorDefault,
                width: evenW,
                height: evenH,
                codecType: codecType,
                encoderSpecification: spec as CFDictionary,
                imageBufferAttributes: nil,
                compressedDataAllocator: nil,
                outputCallback: { outputCallbackRefCon, sourceFrameRefCon, status, _, sampleBuffer in
                    guard let refCon = outputCallbackRefCon else { return }
                    let encoder = Unmanaged<H264Encoder>.fromOpaque(refCon).takeUnretainedValue()
                    encoder.decrementInFlight()
                    guard status == noErr, let sample = sampleBuffer else { return }
                    let startUs = sourceFrameRefCon.map { Int64(UInt(bitPattern: $0)) } ?? 0
                    encoder.handleEncodedSample(sample, startUs: startUs)
                },
                refcon: Unmanaged.passUnretained(self).toOpaque(),
                compressionSessionOut: &s
            )
            if st == noErr, let valid = s {
                let hwOut = UnsafeMutablePointer<CFTypeRef?>.allocate(capacity: 1)
                hwOut.initialize(to: nil)
                let copySt = VTSessionCopyProperty(valid, key: kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder, allocator: kCFAllocatorDefault, valueOut: UnsafeMutableRawPointer(hwOut))
                let hwVal = hwOut.pointee
                hwOut.deinitialize(count: 1)
                hwOut.deallocate()
                let isActuallyHw = (copySt == noErr) && ((hwVal as? Bool) == true)
                if requireHw && !isActuallyHw {
                    VTCompressionSessionInvalidate(valid)
                    continue
                }
                createdSession = valid
                chosenHevc = isHevcCandidate
                chosenHw = isActuallyHw
                chosenLowLatencyRc = isLowLatencyRc
                break
            }
        }

        guard let s = createdSession else { return }
        self.activeHevc = chosenHevc
        self.usingHardwareEncoder = chosenHw
        self.usingLowLatencyRateControl = chosenLowLatencyRc

        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanTrue)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
        // 强制 Closed GOP（禁止 HEVC Open-GOP CRA/RASL 跨组参考），根治 Apple Silicon M 系列丢帧恢复时偶发绿块/花屏！
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AllowOpenGOP, value: kCFBooleanFalse)
        // 开启编码速度优先（macOS 11+）：让 Intel QuickSync / Apple Media Engine 切入最低延迟实时档（2~4ms/帧，大幅低于默认高延迟档）。
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_PrioritizeEncodingSpeedOverQuality, value: kCFBooleanTrue)
        // 关闭激进省电降频，确保 Apple Silicon Media Engine 以最低延迟全速硬件编码。
        VTSessionSetProperty(s, key: "MaximizePowerEfficiency" as CFString, value: kCFBooleanFalse)
        // 先尝试 MaxFrameDelayCount = 0（零缓冲立即吐帧）；若硬件编码器不支持 0，显式回退为 1 并启用静屏冲刷兜底。
        if VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxFrameDelayCount, value: 0 as CFNumber) == noErr {
            self.needsIdleFlush = false
        } else {
            VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxFrameDelayCount, value: 1 as CFNumber)
            self.needsIdleFlush = true
        }
        if chosenHevc {
            VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_HEVC_Main_AutoLevel)
        } else {
            if VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_High_AutoLevel) != noErr {
                VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_Main_AutoLevel)
            }
            VTSessionSetProperty(s, key: kVTCompressionPropertyKey_H264EntropyMode, value: kVTH264EntropyMode_CABAC)
        }
        // Apple 官方 WWDC 低延迟指南：EnableLowLatencyRateControl 模式下仅由高码率 AverageBitRate 控画质，不叠加 Quality 避免回退到高延迟 VBR 缓冲。
        if !chosenLowLatencyRc {
            VTSessionSetProperty(s, key: kVTCompressionPropertyKey_Quality, value: targetQuality as CFNumber)
        }
        // 纯代数 vImage BGRA→NV12 (BT.709 16..235) + 纯 BT.709 元数据，与 Windows MediaFoundation 完全一致，
        // 彻底绕开 Apple ColorSync sRGB↔BT.709 伽马提亮（消除局部无损 PNG 补丁与视频背景的明度框色差）。
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ColorPrimaries, value: kCVImageBufferColorPrimaries_ITU_R_709_2)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_TransferFunction, value: kCVImageBufferTransferFunction_ITU_R_709_2)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_YCbCrMatrix, value: kCVImageBufferYCbCrMatrix_ITU_R_709_2)
        // 长 GOP（30 秒）+ 丢包即时 NACK/IDR：消除原先每 6 秒强插整屏 300~500KB 关键帧造成的周期性公网尖峰抖动！
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameInterval, value: (clampedFps * 30) as CFNumber)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, value: 30.0 as CFNumber)
        vtLifecycleLock.lock()
        self.session = s
        vtLifecycleLock.unlock()
        setupNv12Converter(width: Int(evenW), height: Int(evenH))
        applyBitrate(targetBps, fps: clampedFps)
        VTCompressionSessionPrepareToEncodeFrames(s)
        requestKeyframe()
    }

    private func setupNv12Converter(width: Int, height: Int) {
        nv12Pool = nil
        yuvConvReady = false
        var pixelRange = vImage_YpCbCrPixelRange(
            Yp_bias: 16,
            CbCr_bias: 128,
            YpRangeMax: 235,
            CbCrRangeMax: 240,
            YpMax: 235,
            YpMin: 16,
            CbCrMax: 240,
            CbCrMin: 16
        )
        var info = vImage_ARGBToYpCbCr()
        let err = vImageConvert_ARGBToYpCbCr_GenerateConversion(
            kvImage_ARGBToYpCbCrMatrix_ITU_R_709_2,
            &pixelRange,
            &info,
            kvImageARGB8888,
            kvImage420Yp8_CbCr8,
            vImage_Flags(kvImageNoFlags)
        )
        guard err == kvImageNoError else { return }

        let attrs: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
            kCVPixelBufferWidthKey: width,
            kCVPixelBufferHeightKey: height,
            kCVPixelBufferIOSurfacePropertiesKey: [:] as [CFString: Any]
        ]
        var pool: CVPixelBufferPool?
        if CVPixelBufferPoolCreate(kCFAllocatorDefault, nil, attrs as CFDictionary, &pool) == kCVReturnSuccess, let validPool = pool {
            self.yuvConvInfo = info
            self.nv12Pool = validPool
            self.yuvConvReady = true
        }
    }

    /// 使用 Accelerate SIMD 将 32BGRA 直接按 BT.709 Limited Range (16..235) 转为 NV12，不经过 ColorSync 伽马重映射。
    private func convertBgraToNv12Bt709(_ src: CVPixelBuffer) -> CVPixelBuffer? {
        guard yuvConvReady, let pool = nv12Pool,
              CVPixelBufferGetPixelFormatType(src) == kCVPixelFormatType_32BGRA else { return nil }
        let w = min(Int(width), CVPixelBufferGetWidth(src)) & ~1
        let h = min(Int(height), CVPixelBufferGetHeight(src)) & ~1
        guard w >= 2, h >= 2 else { return nil }

        var dstOpt: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(kCFAllocatorDefault, pool, &dstOpt) == kCVReturnSuccess,
              let dst = dstOpt else { return nil }

        CVPixelBufferLockBaseAddress(src, .readOnly)
        CVPixelBufferLockBaseAddress(dst, [])
        defer {
            CVPixelBufferUnlockBaseAddress(dst, [])
            CVPixelBufferUnlockBaseAddress(src, .readOnly)
        }

        guard let srcBase = CVPixelBufferGetBaseAddress(src),
              let yBase = CVPixelBufferGetBaseAddressOfPlane(dst, 0),
              let uvBase = CVPixelBufferGetBaseAddressOfPlane(dst, 1) else { return nil }

        var srcBuf = vImage_Buffer(
            data: srcBase,
            height: vImagePixelCount(h),
            width: vImagePixelCount(w),
            rowBytes: CVPixelBufferGetBytesPerRow(src)
        )
        var dstY = vImage_Buffer(
            data: yBase,
            height: vImagePixelCount(h),
            width: vImagePixelCount(w),
            rowBytes: CVPixelBufferGetBytesPerRowOfPlane(dst, 0)
        )
        var dstCbCr = vImage_Buffer(
            data: uvBase,
            height: vImagePixelCount(h / 2),
            width: vImagePixelCount(w / 2),
            rowBytes: CVPixelBufferGetBytesPerRowOfPlane(dst, 1)
        )
        var info = yuvConvInfo
        var permuteMap = Self.bgraToArgbPermuteMap
        let st = vImageConvert_ARGB8888To420Yp8_CbCr8(
            &srcBuf,
            &dstY,
            &dstCbCr,
            &info,
            &permuteMap,
            vImage_Flags(kvImageNoFlags)
        )
        guard st == kvImageNoError else { return nil }

        CVBufferSetAttachment(dst, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(dst, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(dst, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, .shouldPropagate)
        return dst
    }

    func requestKeyframe() {
        encodeLock.lock()
        forceNextKeyframe = true
        encodeLock.unlock()
    }

    func updateBitrate(bitrateKbps: Int) {
        #if arch(arm64)
        let maxBps: Int = 90_000_000
        #else
        let maxBps: Int = 60_000_000
        #endif
        let bps = Int32(max(800_000, min(maxBps, bitrateKbps * 1000)))
        vtLifecycleLock.lock()
        let shouldUpdate = abs(bps - bitrateBps) >= 300_000
        if shouldUpdate { bitrateBps = bps }
        let curFps = fps
        vtLifecycleLock.unlock()
        if shouldUpdate {
            applyBitrate(bps, fps: curFps)
        }
    }

    private func applyBitrate(_ bps: Int32, fps: Int32) {
        vtLifecycleLock.lock()
        let s = session
        vtLifecycleLock.unlock()
        guard let s = s else { return }
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: fps as CFNumber)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AverageBitRate, value: bps as CFNumber)
        // 不再设置严苛的 DataRateLimits，避免 Intel QuickSync 硬件编码器在画面突变时被卡喉掉帧。
    }

    private func decrementInFlight() {
        encodeLock.lock()
        encodingInFlight = max(0, encodingInFlight - 1)
        encodeLock.unlock()
    }

    private func scheduleIdleFlushIfNeeded() {
        // 关键修复：原先 12/16ms 定时比 60Hz 单帧周期（16.67ms）还短，导致连续运动中每帧前都误触
        // VTCompressionSessionCompleteFrames 并同步锁死 vtLifecycleLock，引发 Mac 端严重刷新抖动与掉帧（60→40fps）！
        // Apple Silicon 已支持 MaxFrameDelayCount=0（无需帧内冲刷），仅在真正停帧 >=3 帧间隔（>=50ms）兜底；
        // 需冲刷的旧硬件也至少等满 2 帧间隔（>=38ms），绝不打断实时视频流。
        let frameMs = 1000 / max(30, Int(fps))
        let delayMs = needsIdleFlush ? max(38, frameMs * 2 + 4) : max(50, frameMs * 3)
        flushQueue.async { [weak self] in
            guard let self = self else { return }
            self.flushWorkItem?.cancel()
            let item = DispatchWorkItem { [weak self] in
                guard let self = self else { return }
                self.encodeLock.lock()
                let pending = self.encodingInFlight
                self.encodeLock.unlock()
                guard pending > 0 else { return }
                self.vtLifecycleLock.lock()
                let s = self.session
                if let valid = s {
                    VTCompressionSessionCompleteFrames(valid, untilPresentationTimeStamp: .invalid)
                }
                self.vtLifecycleLock.unlock()
            }
            self.flushWorkItem = item
            self.flushQueue.asyncAfter(deadline: .now() + .milliseconds(delayMs), execute: item)
        }
    }

    func encode(pixelBuffer: CVPixelBuffer, pts: CMTime) -> Bool {
        let nowNs = DispatchTime.now().uptimeNanoseconds
        encodeLock.lock()
        // 对标 Windows 零排队编码：最多允许 2 帧在途（默认 1 帧流水线），杜绝 VideoToolbox 内部积压 3~4 帧带来 +50~100ms 延迟；
        // 250ms 超时自愈防止驱动极端卡顿锁死计数。
        if encodingInFlight >= 2 {
            if nowNs > lastEncodeStartNs && (nowNs - lastEncodeStartNs) > 250_000_000 {
                encodingInFlight = 0
            } else {
                encodeLock.unlock()
                return false
            }
        }
        let wantKey = forceNextKeyframe
        if wantKey { forceNextKeyframe = false }
        let captureUs = nowMicros()
        // 统一所有实时帧与尾帧冲刷的 PTS 到同一严格单调微秒时间轴（避免 SCStream 帧与尾帧时钟源偏移导致 VideoToolbox 节拍抖动）。
        let monoPtsUs = max(captureUs, lastPtsUs + 1000)
        lastPtsUs = monoPtsUs
        encodingInFlight += 1
        lastEncodeStartNs = nowNs
        encodeLock.unlock()

        var props: CFDictionary? = nil
        if wantKey {
            props = [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary
        }
        let startRef = UnsafeMutableRawPointer(bitPattern: UInt(truncatingIfNeeded: captureUs))
        // 原生 GPU 零拷贝 NV12 直通（ScreenCaptureKit 直接在 WindowServer Metal GPU 输出 BT.709 NV12 IOSurface）：
        // 彻底跳过每帧 8.3MB GPU→CPU 显存回读与 CPU vImage 软转，大幅降低核显/Intel Mac 编码延迟并拉满 60fps！
        let encodeBuffer: CVPixelBuffer
        if CVPixelBufferGetPixelFormatType(pixelBuffer) == kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange {
            // 关键防“呼吸感”修复：SCStream(colorSpaceName=.sRGB) 产出的 NV12 附带 sRGB TransferFunction，
            // 若直接送入 TransferFunction=ITU_R_709_2 的 VTCompressionSession，VideoToolbox 会触发
            // ColorSync sRGB→BT.709 伽马提亮，导致视频层比无损 PNG 补丁层偏亮，动静切换整窗“呼吸”。
            // 统一覆盖为 BT.709 附件（与下方 vImage 路径一致），1:1 直编零色差。
            CVBufferSetAttachment(pixelBuffer, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2, .shouldPropagate)
            CVBufferSetAttachment(pixelBuffer, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_709_2, .shouldPropagate)
            CVBufferSetAttachment(pixelBuffer, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, .shouldPropagate)
            encodeBuffer = pixelBuffer
        } else {
            encodeBuffer = convertBgraToNv12Bt709(pixelBuffer) ?? pixelBuffer
        }
        vtLifecycleLock.lock()
        guard let s = session else {
            vtLifecycleLock.unlock()
            if wantKey { requestKeyframe() }
            decrementInFlight()
            return false
        }
        let monoPts = CMTime(value: monoPtsUs, timescale: 1_000_000)
        let st = VTCompressionSessionEncodeFrame(s, imageBuffer: encodeBuffer, presentationTimeStamp: monoPts, duration: .invalid, frameProperties: props, sourceFrameRefcon: startRef, infoFlagsOut: nil)
        vtLifecycleLock.unlock()
        if st != noErr {
            if wantKey { requestKeyframe() }
            decrementInFlight()
            return false
        }
        scheduleIdleFlushIfNeeded()
        return true
    }

    func invalidate() {
        flushQueue.async { [weak self] in
            self?.flushWorkItem?.cancel()
            self?.flushWorkItem = nil
        }
        vtLifecycleLock.lock()
        if let s = session {
            // 先排空在途帧回调再失效，避免异步 VideoToolbox 回调在 self 释放后触发 passUnretained UAF。
            VTCompressionSessionCompleteFrames(s, untilPresentationTimeStamp: .invalid)
            VTCompressionSessionInvalidate(s)
            session = nil
        }
        nv12Pool = nil
        yuvConvReady = false
        vtLifecycleLock.unlock()
        encodeLock.lock()
        encodingInFlight = 0
        lastPtsUs = 0
        encodeLock.unlock()
    }

    private static let annexBStartCode: [UInt8] = [0x00, 0x00, 0x00, 0x01]
    private static let bgraToArgbPermuteMap: [UInt8] = [3, 2, 1, 0]

    private func handleEncodedSample(_ sampleBuffer: CMSampleBuffer, startUs: Int64) {
        guard CMSampleBufferDataIsReady(sampleBuffer),
              let dataBuffer = CMSampleBufferGetDataBuffer(sampleBuffer) else { return }

        var vtMarkedSync = true
        var dependsOnOthers = false
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[CFString: Any]],
           let first = attachments.first {
            let notSync = (first[kCMSampleAttachmentKey_NotSync] as? Bool) ?? false
            dependsOnOthers = (first[kCMSampleAttachmentKey_DependsOnOthers] as? Bool) ?? false
            vtMarkedSync = !notSync && !dependsOnOthers
        }

        var totalLen: Int = 0
        var rawPtr: UnsafeMutablePointer<Int8>?
        guard CMBlockBufferGetDataPointer(dataBuffer, atOffset: 0, lengthAtOffsetOut: nil, totalLengthOut: &totalLen, dataPointerOut: &rawPtr) == noErr,
              let basePtr = rawPtr else { return }

        // 单遍扫描 NALU 头判定是否含 IDR，直接分配单份最终 annexB 缓冲（消除每帧双份分配与全帧二次拷贝）。
        var hasIdrNalu = false
        var hasAnyNalu = false
        var scanOffset = 0
        while scanOffset + 4 <= totalLen {
            var naluLenBE: UInt32 = 0
            memcpy(&naluLenBE, basePtr.advanced(by: scanOffset), 4)
            let naluLen = Int(UInt32(bigEndian: naluLenBE))
            scanOffset += 4
            guard naluLen > 0, scanOffset + naluLen <= totalLen else { break }
            hasAnyNalu = true
            let firstByte = UInt8(bitPattern: basePtr[scanOffset])
            if activeHevc {
                let nalType = (firstByte >> 1) & 0x3F
                if nalType == 19 || nalType == 20 { hasIdrNalu = true } // IDR_W_RADL / IDR_N_LP
            } else {
                let nalType = firstByte & 0x1F
                if nalType == 5 { hasIdrNalu = true } // H.264 IDR
            }
            scanOffset += naluLen
        }

        guard hasAnyNalu else { return }

        // 以真实码流 IDR NAL 为准（且无跨组依赖），彻底杜绝 Open-GOP CRA/非 IDR 帧被误当关键帧导致花屏。
        let isKey = hasIdrNalu && !dependsOnOthers
        if vtMarkedSync && !isKey {
            requestKeyframe()
        }

        var annexB = Data(capacity: totalLen + (isKey ? 256 : 64))
        if isKey, let formatDesc = CMSampleBufferGetFormatDescription(sampleBuffer) {
            var paramCount: Int = 0
            if activeHevc {
                CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(formatDesc, parameterSetIndex: 0, parameterSetPointerOut: nil, parameterSetSizeOut: nil, parameterSetCountOut: &paramCount, nalUnitHeaderLengthOut: nil)
                for idx in 0..<paramCount {
                    var ptr: UnsafePointer<UInt8>?
                    var size: Int = 0
                    if CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(formatDesc, parameterSetIndex: idx, parameterSetPointerOut: &ptr, parameterSetSizeOut: &size, parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr,
                       let p = ptr, size > 0 {
                        annexB.append(contentsOf: Self.annexBStartCode)
                        annexB.append(p, count: size)
                    }
                }
            } else {
                CMVideoFormatDescriptionGetH264ParameterSetAtIndex(formatDesc, parameterSetIndex: 0, parameterSetPointerOut: nil, parameterSetSizeOut: nil, parameterSetCountOut: &paramCount, nalUnitHeaderLengthOut: nil)
                for idx in 0..<paramCount {
                    var ptr: UnsafePointer<UInt8>?
                    var size: Int = 0
                    if CMVideoFormatDescriptionGetH264ParameterSetAtIndex(formatDesc, parameterSetIndex: idx, parameterSetPointerOut: &ptr, parameterSetSizeOut: &size, parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr,
                       let p = ptr, size > 0 {
                        annexB.append(contentsOf: Self.annexBStartCode)
                        annexB.append(p, count: size)
                    }
                }
            }
        }

        var offset = 0
        while offset + 4 <= totalLen {
            var naluLenBE: UInt32 = 0
            memcpy(&naluLenBE, basePtr.advanced(by: offset), 4)
            let naluLen = Int(UInt32(bigEndian: naluLenBE))
            offset += 4
            guard naluLen > 0, offset + naluLen <= totalLen else { break }
            annexB.append(contentsOf: Self.annexBStartCode)
            basePtr.advanced(by: offset).withMemoryRebound(to: UInt8.self, capacity: naluLen) { u8 in
                annexB.append(u8, count: naluLen)
            }
            offset += naluLen
        }

        let nowUs = nowMicros()
        let encUs = (startUs > 0 && nowUs >= startUs && (nowUs - startUs) < 5_000_000) ? (nowUs - startUs) : 0
        // 回传真实采集时间戳（而非编码完成时刻），让主控端自适应 VSync 平滑队列按真实采集节拍稳帧。
        let wireTsUs = (startUs > 0 && nowUs >= startUs && (nowUs - startUs) < 5_000_000) ? startUs : nowUs
        onEncoded(isKey, activeHevc, wireTsUs, encUs, annexB)
    }
}

// MARK: - Keyboard Mapping (Web KeyboardEvent.code -> macOS Virtual KeyCode)

enum MacKeyMap {
    static let codeMap: [String: CGKeyCode] = [
        "KeyA": 0x00, "KeyS": 0x01, "KeyD": 0x02, "KeyF": 0x03, "KeyH": 0x04, "KeyG": 0x05, "KeyZ": 0x06,
        "KeyX": 0x07, "KeyC": 0x08, "KeyV": 0x09, "KeyB": 0x0B, "KeyQ": 0x0C, "KeyW": 0x0D, "KeyE": 0x0E,
        "KeyR": 0x0F, "KeyY": 0x10, "KeyT": 0x11, "Digit1": 0x12, "Digit2": 0x13, "Digit3": 0x14, "Digit4": 0x15,
        "Digit6": 0x16, "Digit5": 0x17, "Equal": 0x18, "Digit9": 0x19, "Digit7": 0x1A, "Minus": 0x1B, "Digit8": 0x1C,
        "Digit0": 0x1D, "BracketRight": 0x1E, "KeyO": 0x1F, "KeyU": 0x20, "BracketLeft": 0x21, "KeyI": 0x22,
        "KeyP": 0x23, "Enter": 0x24, "KeyL": 0x25, "KeyJ": 0x26, "Quote": 0x27, "KeyK": 0x28, "Semicolon": 0x29,
        "Backslash": 0x2A, "Comma": 0x2B, "Slash": 0x2C, "KeyN": 0x2D, "KeyM": 0x2E, "Period": 0x2F, "Tab": 0x30,
        "Space": 0x31, "Backquote": 0x32, "Backspace": 0x33, "Escape": 0x35,
        "IntlBackslash": 0x0A, "NumpadEqual": 0x51,
        "MetaRight": 0x36, "MetaLeft": 0x37, "ShiftLeft": 0x38, "CapsLock": 0x39, "AltLeft": 0x3A,
        "ControlLeft": 0x3B, "ShiftRight": 0x3C, "AltRight": 0x3D, "ControlRight": 0x3E,
        "F1": 0x7A, "F2": 0x78, "F3": 0x63, "F4": 0x76, "F5": 0x60, "F6": 0x61,
        "F7": 0x62, "F8": 0x64, "F9": 0x65, "F10": 0x6D, "F11": 0x67, "F12": 0x6F,
        "Home": 0x73, "PageUp": 0x74, "Delete": 0x75, "End": 0x77, "PageDown": 0x79,
        "ArrowLeft": 0x7B, "ArrowRight": 0x7C, "ArrowDown": 0x7D, "ArrowUp": 0x7E,
        "Numpad0": 0x52, "Numpad1": 0x53, "Numpad2": 0x54, "Numpad3": 0x55, "Numpad4": 0x56,
        "Numpad5": 0x57, "Numpad6": 0x58, "Numpad7": 0x59, "Numpad8": 0x5B, "Numpad9": 0x5C,
        "NumpadEnter": 0x4C, "NumpadDecimal": 0x41, "NumpadMultiply": 0x43, "NumpadAdd": 0x45,
        "NumpadDivide": 0x4B, "NumpadSubtract": 0x4E
    ]

    static func flags(from mask: Int) -> CGEventFlags {
        var f: CGEventFlags = []
        if (mask & 1) != 0 { f.insert(.maskShift) }
        if (mask & 2) != 0 { f.insert(.maskControl) }
        if (mask & 4) != 0 { f.insert(.maskAlternate) }
        if (mask & 8) != 0 { f.insert(.maskCommand) }
        return f
    }

    /// 构造与真实苹果硬件键盘一致的 CGEventFlags（包含 NX_NONCOALESCEDMASK + 左/右 Shift/Control/Option/Command 设备位），
    /// 供 macOS 百度输入法 / 搜狗 / 鼠须管等第三方输入法正确识别 Shift 组合键（？/！/（/：）与中英切换。
    static func deviceFlags(for activeModKeys: Set<CGKeyCode>, fallbackMask: Int?) -> CGEventFlags {
        var raw: UInt64 = CGEventFlags.maskNonCoalesced.rawValue
        let m = fallbackMask ?? 0
        let hasLShift = activeModKeys.contains(0x38)
        let hasRShift = activeModKeys.contains(0x3C)
        if hasLShift || hasRShift || (m & 1) != 0 {
            raw |= CGEventFlags.maskShift.rawValue
            if hasLShift || (!hasRShift && (m & 1) != 0) { raw |= 0x0000_0002 }
            if hasRShift { raw |= 0x0000_0004 }
        }
        let hasLCtrl = activeModKeys.contains(0x3B)
        let hasRCtrl = activeModKeys.contains(0x3E)
        if hasLCtrl || hasRCtrl || (m & 2) != 0 {
            raw |= CGEventFlags.maskControl.rawValue
            if hasLCtrl || (!hasRCtrl && (m & 2) != 0) { raw |= 0x0000_0001 }
            if hasRCtrl { raw |= 0x0000_2000 }
        }
        let hasLAlt = activeModKeys.contains(0x3A)
        let hasRAlt = activeModKeys.contains(0x3D)
        if hasLAlt || hasRAlt || (m & 4) != 0 {
            raw |= CGEventFlags.maskAlternate.rawValue
            if hasLAlt || (!hasRAlt && (m & 4) != 0) { raw |= 0x0000_0020 }
            if hasRAlt { raw |= 0x0000_0040 }
        }
        let hasLCmd = activeModKeys.contains(0x37)
        let hasRCmd = activeModKeys.contains(0x36)
        if hasLCmd || hasRCmd || (m & 8) != 0 {
            raw |= CGEventFlags.maskCommand.rawValue
            if hasLCmd || (!hasRCmd && (m & 8) != 0) { raw |= 0x0000_0008 }
            if hasRCmd { raw |= 0x0000_0010 }
        }
        return CGEventFlags(rawValue: raw)
    }
}

// MARK: - Stream Client Session

@available(macOS 13.0, *)
final class StreamClientSession: NSObject, SCStreamOutput, SCStreamDelegate {
    private let connection: NWConnection
    private let config: AgentConfig
    private let udpTransport: LanUdpVideoTransport?
    private let queue = DispatchQueue(label: "cn.remoteflow.mac-agent.session", qos: .userInteractive)
    private let videoQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.video", qos: .userInteractive)
    private let inputQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.input", qos: .userInteractive)
    private let patchQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.patch", qos: .utility)

    private var recvBuffer = Data()
    private var authenticated = false
    private var closed = false
    var isActive: Bool { !closed }
    private var stream: SCStream?
    private var activeFilter: SCContentFilter?
    private var usingNativeNv12 = false
    private var encoder: H264Encoder?
    private var kickWorkItem: DispatchWorkItem?
    private var kickCount = 0
    private var preferHevc = false
    private var udpSessionId: UInt32 = 0
    private var udpKeyBase64: String?
    private let displayBoundsLock = NSLock()
    private var activeDisplayID: CGDirectDisplayID = 0
    private var displayBounds = CGRect(x: 0, y: 0, width: 1440, height: 900)
    private var displayScale: Double = 2.0
    private var captureWidth: Int = 1440
    private var captureHeight: Int = 900
    private var viewportMaxW: Int = 0
    private var viewportMaxH: Int = 0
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
    private let adaptiveDisplayOwner = UUID()
    private var pendingViewportWork: DispatchWorkItem?
    private var baseBitrateKbps = 10000
    private var adaptiveBitrateKbps = 10000

    var liveStatusSummary: String {
        let codecLabel = (encoder?.isHevc == true) ? "HEVC" : "H.264"
        let hwLabel = (encoder?.isHardware == true) ? "硬编" : "软编"
        let udpActive = (udpSessionId != 0 && (udpTransport?.isPeerActive(sessionId: udpSessionId) == true))
        let transportLabel = udpActive ? "内网 UDP" : "TLS TCP"
        return "\(codecLabel) \(hwLabel) · \(captureWidth)×\(captureHeight) · \(transportLabel)"
    }

    private var inFlightLock = NSLock()
    private var initialHelloReplied = false
    private var inFlightFrames = 0
    private var inFlightPatchPackets = 0
    private var droppedWhileBacklogged = false
    private var needRecoveryIdr = false
    private var dropUntilKeyframe = false
    private var sentFramesInWindow = 0
    private var sentBytesInWindow = 0
    private var droppedFramesInWindow = 0
    private var encodeUsSumInWindow: Int64 = 0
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
    private var patchTimer: DispatchSourceTimer?

    // 统一 CGEventSource（.combinedSessionState 保持物理与合成修饰键同步 + 零本地抑制延迟）+ 鼠标移动最新坐标合并
    private let eventSource: CGEventSource? = {
        let src = CGEventSource(stateID: .combinedSessionState)
        src?.localEventsSuppressionInterval = 0.0
        return src
    }()
    private let moveLock = NSLock()
    private var pendingMovePoint: CGPoint?
    private var moveScheduled = false
    private var lastMovePostNs: UInt64 = 0
    private var lastCursorPoint: CGPoint?

    private var leftButtonDown = false
    private var rightButtonDown = false
    private let audioQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.audio", qos: .userInteractive)
    private let fileReceiver = MacHostFileReceiver()
    private let clipFileReceiver = MacClipboardFileBatchReceiver()
    private let clipFileSender = MacClipboardFileSendCoordinator()
    private let clipboardLock = NSLock()
    private var lastClipboardDigest = ""
    private let fileTxPermits = DispatchSemaphore(value: 4)
    private let audioEncoder = MacImaAdpcmEncoder()
    private var audioEnabled = true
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
    private let virtualMic = MacVirtualMicSink()
    private var activeModKeys: Set<CGKeyCode> = []
    private let onAuthenticated: ((StreamClientSession) -> Void)?
    private let onClosed: ((StreamClientSession) -> Void)?
    private var authTimeoutTimer: DispatchSourceTimer?

    init(
        connection: NWConnection,
        config: AgentConfig,
        udpTransport: LanUdpVideoTransport?,
        onAuthenticated: ((StreamClientSession) -> Void)? = nil,
        onClosed: ((StreamClientSession) -> Void)? = nil
    ) {
        self.connection = connection
        self.config = config
        self.udpTransport = udpTransport
        self.onAuthenticated = onAuthenticated
        self.onClosed = onClosed
        super.init()
    }

    func start() {
        connection.stateUpdateHandler = { [weak self] state in
            switch state {
            case .failed, .cancelled:
                self?.stop()
            default:
                break
            }
        }
        // 未完成认证的半开连接 10 秒超时清理，避免泄漏或干扰已认证会话。
        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now() + 10.0)
        t.setEventHandler { [weak self] in
            guard let self = self, !self.authenticated, !self.closed else { return }
            self.stop()
        }
        t.resume()
        authTimeoutTimer = t
        connection.start(queue: queue)
        receiveNext()
    }

    func notifyTakenOverAndStop(_ message: String) {
        queue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            let dict: [String: Any] = ["t": "taken_over", "msg": message]
            guard let data = try? JSONSerialization.data(withJSONObject: dict) else {
                self.stop()
                return
            }
            let packet = makePacket(type: .serverEvent, timestampUs: nowMicros(), payload: data)
            self.connection.send(content: packet, completion: .contentProcessed { [weak self] _ in
                self?.stop()
            })
            self.queue.asyncAfter(deadline: .now() + 0.15) { [weak self] in
                self?.stop()
            }
        }
    }

    func stop() {
        queue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            self.closed = true
            self.authTimeoutTimer?.cancel()
            self.authTimeoutTimer = nil
            self.clipboardTimer?.cancel()
            self.clipboardTimer = nil
            self.statsTimer?.cancel()
            self.statsTimer = nil
            self.cursorTimer?.cancel()
            self.cursorTimer = nil
            self.patchTimer?.cancel()
            self.patchTimer = nil
            self.pendingViewportWork?.cancel()
            self.pendingViewportWork = nil
            self.videoQueue.async { [weak self] in
                self?.kickWorkItem?.cancel()
                self?.kickWorkItem = nil
            }
            self.inFlightLock.lock()
            self.latestPixelBuffer = nil
            self.inFlightLock.unlock()
            self.activeFilter = nil
            if let s = self.stream {
                s.stopCapture { _ in }
                self.stream = nil
            }
            self.encoder?.invalidate()
            self.encoder = nil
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
            if self.udpSessionId != 0 {
                self.udpTransport?.clearSession(sessionId: self.udpSessionId)
                self.udpSessionId = 0
            }
            self.inputQueue.async { [weak self] in
                self?.releaseAllModifiers(forceAll: false)
            }
            self.connection.cancel()
            self.onClosed?(self)
        }
    }

    private func receiveNext() {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] data, _, isComplete, error in
            guard let self = self, !self.closed else { return }
            if let d = data, !d.isEmpty {
                self.recvBuffer.append(d)
                self.processBufferedFrames()
            }
            if isComplete || error != nil {
                self.stop()
                return
            }
            self.receiveNext()
        }
    }

    private func processBufferedFrames() {
        while recvBuffer.count >= 13 {
            let typeRaw = recvBuffer[0]
            var lenBE: UInt32 = 0
            _ = withUnsafeMutableBytes(of: &lenBE) { recvBuffer.copyBytes(to: $0, from: 1..<5) }
            let payloadLen = Int(UInt32(bigEndian: lenBE))
            if payloadLen > 4 * 1024 * 1024 {
                stop()
                return
            }
            if recvBuffer.count < 13 + payloadLen { break }

            var tsBE: Int64 = 0
            _ = withUnsafeMutableBytes(of: &tsBE) { recvBuffer.copyBytes(to: $0, from: 5..<13) }
            let tsUs = Int64(bigEndian: tsBE)
            let payload = recvBuffer.subdata(in: 13..<(13 + payloadLen))
            recvBuffer.removeSubrange(0..<(13 + payloadLen))

            guard let fType = FrameType(rawValue: typeRaw) else { continue }
            handlePacket(type: fType, timestampUs: tsUs, payload: payload)
        }
    }

    private func handlePacket(type: FrameType, timestampUs: Int64, payload: Data) {
        switch type {
        case .authHello:
            handleAuthHello(payload)
        case .clientControl:
            guard authenticated else { return }
            handleControl(payload)
        case .ping:
            guard authenticated else { return }
            sendRaw(makePacket(type: .pong, timestampUs: timestampUs, payload: payload))
        case .micAudioFrame:
            guard authenticated else { return }
            virtualMic.enqueueAdpcmPacket(payload)
        default:
            break
        }
    }

    private func handleAuthHello(_ payload: Data) {
        guard let hello = try? JSONDecoder().decode(ClientHello.self, from: payload) else {
            sendErrorHello("认证报文格式无效", closeAfter: true)
            return
        }
        guard constantTimeEquals(hello.token, config.authToken) else {
            sendErrorHello("认证令牌无效", closeAfter: true)
            return
        }
        authenticated = true
        authTimeoutTimer?.cancel()
        authTimeoutTimer = nil
        onAuthenticated?(self)
        currentQuality = hello.quality ?? "balanced"
        activeDisplayIndex = max(0, hello.displayIndex ?? 0)
        viewportMaxW = max(0, hello.maxWidth ?? 0)
        viewportMaxH = max(0, hello.maxHeight ?? 0)
        preferHevc = (hello.codec == "hevc")
        requestedTargetFps = max(0, hello.fps ?? 0)
        singleLayerHighRefresh = (hello.singleLayer == true)
        adaptResolution = (hello.adaptRes == true)
        if let vw = hello.vpW, let vh = hello.vpH, vw >= 640, vh >= 480 {
            clientViewportW = vw
            clientViewportH = vh
        }
        if let sc = hello.scale, sc >= 0.5, sc <= 4.0 {
            clientScaleFactor = sc
        }
        if hello.lanUdp == true, let udp = udpTransport {
            let reg = udp.registerSession { [weak self] ctrlPayload in
                // 切回会话串行 queue，避免与 TCP 控制包在并发线程上竞争状态与重启采集。
                self?.queue.async { [weak self] in
                    guard let self = self, !self.closed else { return }
                    self.handleControl(ctrlPayload)
                }
            }
            udpSessionId = reg.sessionId
            udpKeyBase64 = reg.keyBase64
        }
        applyQualityPreset(currentQuality, requestedFps: hello.fps, requestedBitrate: hello.bitrateKbps)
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
                sendEvent(["t": "notice", "msg": summary])
            }
        }
        acquireNoSleepAssertion()
        startCaptureAndReplyHello()
    }

    private func sendErrorHello(_ message: String, closeAfter: Bool = false) {
        let resp = ServerHello(ok: false, error: message, agentVersion: kAgentVersion, agentBuild: kAgentBuild, width: 0, height: 0, pixelWidth: 0, pixelHeight: 0, scaleFactor: 1.0, screenRecording: false, accessibility: false, displayCount: 0, activeDisplay: 0, codec: "h264", udpPort: nil, udpSessionId: nil, udpKey: nil)
        guard let data = try? JSONEncoder().encode(resp) else {
            if closeAfter { stop() }
            return
        }
        let packet = makePacket(type: .authHello, timestampUs: nowMicros(), payload: data)
        if closeAfter {
            // 等待错误帧刷出到 TLS 传输层后再关闭连接，避免客户端只收到 EOF。
            connection.send(content: packet, completion: .contentProcessed { [weak self] _ in
                self?.stop()
            })
            queue.asyncAfter(deadline: .now() + 0.25) { [weak self] in
                self?.stop()
            }
        } else {
            sendRaw(packet)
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

    private func computeScaledBitrate(baseKbps: Int, fps: Int, capKbps: Int) -> Int {
        let fpsScale = fps <= 60 ? 1.0 : pow(Double(fps) / 60.0, 0.85)
        let singleBoost = singleLayerHighRefresh ? 1.25 : 1.0
        return min(capKbps, max(baseKbps, Int((Double(baseKbps) * fpsScale * singleBoost).rounded())))
    }

    private func applyQualityPreset(_ quality: String, requestedFps: Int? = nil, requestedBitrate: Int? = nil) {
        let isLan = (udpSessionId != 0)
        if let rf = requestedFps { requestedTargetFps = max(0, rf) }
        #if arch(arm64)
        // Apple Silicon（M1–M6）：内网 UDP 释放高刷真彩码率（最高 85 Mbps）；纯 TLS/SSH 隧道收紧码率避免 TCP-over-TCP 缓冲膨胀。
        switch quality {
        case "smooth":
            currentFps = 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 10000 : 3500)
        case "retina":
            currentFps = 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 45000 : 12000)
        default:
            currentFps = 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 24000 : 7000)
        }
        #else
        switch quality {
        case "smooth":
            currentFps = 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 8000 : 3000)
        case "retina":
            currentFps = 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 28000 : 9000)
        default:
            currentFps = 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 16000 : 6000)
        }
        #endif
        adaptiveBitrateKbps = baseBitrateKbps
    }

    private func computeCaptureDimensions(logicalW: Int, logicalH: Int, scale: Double) -> (Int, Int) {
        let nativeW = Int(Double(logicalW) * scale)
        let nativeH = Int(Double(logicalH) * scale)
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
        var targetW: Int
        var targetH: Int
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

        if nativeW <= qualityMaxW {
            targetW = nativeW
            targetH = nativeH
        } else {
            let ratio = Double(qualityMaxW) / Double(nativeW)
            targetW = Int(Double(nativeW) * ratio)
            targetH = Int(Double(nativeH) * ratio)
        }

        // 仅在非“超清原画”档位且客户端窗口明显偏小时才按视口缩编；“超清原画”和“适配本机分辨率”始终保持原生锐度。
        if !adaptResolution && currentQuality != "retina" && viewportMaxW >= 960 && viewportMaxH >= 540 {
            let capW = Double(viewportMaxW) * 1.05
            let capH = Double(viewportMaxH) * 1.05
            let vpRatio = min(1.0, capW / Double(max(1, targetW)), capH / Double(max(1, targetH)))
            if vpRatio < 0.92 {
                targetW = Int(Double(targetW) * vpRatio)
                targetH = Int(Double(targetH) * vpRatio)
            }
        }

        // 匹配本地显示分辨率时严格 2px 偶像素对齐，避免 16px 凑整在 1:1 模式下引入 6~14px 残差缩放。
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
                if let summary = res.summary { self.sendEvent(["t": "notice", "msg": summary]) }
                self.restartCapture()
            } else {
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

        // macOS 15 Sequoia 下 CGPreflightScreenCaptureAccess() 已被标记为废弃，后台代理常误报 false；
        // 直接以 ScreenCaptureKit 的 SCShareableContent + startCapture 实际结果为准。
        SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { [weak self] content, error in
            guard let self = self else { return }
            self.queue.async { [weak self] in
                guard let self = self, !self.closed, self.captureGen == gen else { return }
                guard error == nil, let displays = content?.displays, !displays.isEmpty else {
                    self.captureStarting = false
                    self.switchingDisplay = false
                    let mainId = CGMainDisplayID()
                    let bounds = CGDisplayBounds(mainId)
                    let resp = ServerHello(
                        ok: true, error: nil, agentVersion: kAgentVersion, agentBuild: kAgentBuild,
                        width: max(640, Int(bounds.width)), height: max(480, Int(bounds.height)),
                        pixelWidth: max(640, Int(bounds.width)), pixelHeight: max(480, Int(bounds.height)),
                        scaleFactor: 1.0, screenRecording: false, accessibility: accessOk,
                        displayCount: 0, activeDisplay: 0,
                        codec: "h264",
                        udpPort: self.udpSessionId != 0 ? Int(self.config.listenPort) : nil,
                        udpSessionId: self.udpSessionId != 0 ? self.udpSessionId : nil,
                        udpKey: self.udpKeyBase64
                    )
                    if let data = try? JSONEncoder().encode(resp) {
                        self.sendRaw(makePacket(type: .authHello, timestampUs: nowMicros(), payload: data))
                        self.inFlightLock.lock()
                        self.initialHelloReplied = true
                        self.inFlightLock.unlock()
                    }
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
                let maxCapKbps = (self.udpSessionId != 0) ? 85000 : 20000
                self.adaptiveBitrateKbps = self.computeScaledBitrate(baseKbps: self.baseBitrateKbps, fps: effectiveFps, capKbps: maxCapKbps)
                self.patchQueue.async { [weak self] in self?.patchEncoder.reset() }

                let enc = H264Encoder { [weak self] isKey, isHevc, tsUs, encUs, annexB in
                    self?.sendVideoFrame(isKey: isKey, isHevc: isHevc, tsUs: tsUs, encUs: encUs, annexB: annexB)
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
                            let resp = ServerHello(
                                ok: true,
                                error: capErr?.localizedDescription,
                                agentVersion: kAgentVersion,
                                agentBuild: kAgentBuild,
                                width: Int(liveBounds.width),
                                height: Int(liveBounds.height),
                                pixelWidth: capW,
                                pixelHeight: capH,
                                scaleFactor: self.displayScale,
                                screenRecording: capErr == nil,
                                accessibility: AXIsProcessTrusted(),
                                displayCount: displays.count,
                                activeDisplay: idx,
                                codec: enc.isHevc ? "hevc" : "h264",
                                udpPort: self.udpSessionId != 0 ? Int(self.config.listenPort) : nil,
                                udpSessionId: self.udpSessionId != 0 ? self.udpSessionId : nil,
                                udpKey: self.udpKeyBase64
                            )
                            if let data = try? JSONEncoder().encode(resp) {
                                self.sendRaw(makePacket(type: .authHello, timestampUs: nowMicros(), payload: data))
                                self.inFlightLock.lock()
                                self.initialHelloReplied = true
                                self.inFlightLock.unlock()
                                self.encoder?.requestKeyframe()
                            }
                            self.startTimers()
                        }
                    }
                } catch {
                    self.captureStarting = false
                    self.switchingDisplay = false
                    self.stream = nil
                    self.sendErrorHello("启动 ScreenCaptureKit 失败：\(error.localizedDescription)")
                }
            }
        }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        if type == .audio {
            guard !closed, audioEnabled else { return }
            inFlightLock.lock()
            let ready = initialHelloReplied
            inFlightLock.unlock()
            guard ready else { return }
            audioEncoder.ingestSampleBuffer(sampleBuffer) { [weak self] pkt in
                guard let self = self, !self.closed, self.audioEnabled else { return }
                self.sendRaw(makePacket(type: .audioFrame, timestampUs: nowMicros(), payload: pkt))
            }
            return
        }
        guard type == .screen, !closed, CMSampleBufferDataIsReady(sampleBuffer),
              isCompleteScreenSampleBuffer(sampleBuffer),
              let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }

        let nowNs = DispatchTime.now().uptimeNanoseconds
        inFlightLock.lock()
        latestPixelBuffer = pixelBuffer
        lastFrameNs = nowNs
        if nowNs >= recentDirtyStartNs && (nowNs - recentDirtyStartNs) <= 200_000_000 {
            recentDirtyCount += 1
        } else {
            recentDirtyStartNs = nowNs
            recentDirtyCount = 1
        }
        // 同 P2P 会话：仅近期有键鼠输入（550ms 内）或真正大体积运动帧（sendVideoFrame 判定）才触发 patch_clear 与重置静屏计时，
        // 避免 SCK 静屏 40fps 极小保活帧无限重置 patchGen 导致 0 块无损原图补丁。
        let recentInput = (nowNs >= lastUserInputNs) && ((nowNs - lastUserInputNs) <= 550_000_000)
        var needClearPatch = false
        if recentInput {
            lastMotionFrameNs = nowNs
            patchSentForStatic = false
            patchGen &+= 1
            if patchVisibleOnClient {
                patchVisibleOnClient = false
                needClearPatch = true
            }
        } else {
            minorFrameDirty = true
        }
        let backlog = inFlightFrames
        // SSH / TLS 单路 TCP 下严格限制在途帧数 <= 2（对标 P2P 反缓冲膨胀），防止最小化全屏动画在 TCP 发送缓冲积压；
        // 且编码前跳帧不破坏参考帧依赖链，绝不设置 dropUntilKeyframe / needRecoveryIdr，避免随后的桌面右键单帧被误丢或被迫编出超大 IDR！
        let maxInFlight = (udpSessionId == 0) ? 2 : 8
        let wantIdr = needRecoveryIdr
        if backlog >= maxInFlight {
            droppedFramesInWindow += 1
            droppedWhileBacklogged = true
            inFlightLock.unlock()
            if needClearPatch {
                let seq = patchEncoder.nextSeq()
                queue.async { [weak self] in self?.sendEvent(["t": "patch_clear", "seq": seq, "wipe": false]) }
            }
            let lowered = max(2000, adaptiveBitrateKbps * 4 / 5)
            if lowered < adaptiveBitrateKbps {
                adaptiveBitrateKbps = lowered
                encoder?.updateBitrate(bitrateKbps: lowered)
            }
            return
        }
        droppedWhileBacklogged = false
        if wantIdr && backlog <= 1 {
            needRecoveryIdr = false
            encoder?.requestKeyframe()
        }
        inFlightLock.unlock()

        if needClearPatch {
            let seq = patchEncoder.nextSeq()
            queue.async { [weak self] in self?.sendEvent(["t": "patch_clear", "seq": seq, "wipe": false]) }
        }

        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        if let enc = encoder, !enc.encode(pixelBuffer: pixelBuffer, pts: pts) {
            // 编码器已有 2 帧在途：主动丢弃多余采集帧，并标记尾帧待补发，彻底避免最小化或右键最后一帧丢失。
            inFlightLock.lock()
            droppedFramesInWindow += 1
            droppedWhileBacklogged = true
            inFlightLock.unlock()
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
            self.inFlightLock.lock()
            let pb = self.latestPixelBuffer
            let busy = self.inFlightFrames > 0
            let nowNs = DispatchTime.now().uptimeNanoseconds
            let quietEnough = (nowNs >= self.lastFrameNs) && ((nowNs - self.lastFrameNs) >= minQuietNs)
            self.inFlightLock.unlock()
            guard !busy, quietEnough, let frameBuf = pb, let enc = self.encoder else { return }
            self.kickCount += 1
            _ = enc.encode(pixelBuffer: frameBuf, pts: CMTime(value: nowMicros(), timescale: 1_000_000))
        }
        kickWorkItem = item
        videoQueue.asyncAfter(deadline: .now() + .milliseconds(delayMs), execute: item)
    }

    private func flushTailFrameIfNeeded() {
        guard !closed else { return }
        inFlightLock.lock()
        guard inFlightFrames == 0,
              (droppedWhileBacklogged || needRecoveryIdr),
              let pb = latestPixelBuffer else {
            inFlightLock.unlock()
            return
        }
        let forceKey = needRecoveryIdr
        droppedWhileBacklogged = false
        if forceKey { needRecoveryIdr = false }
        inFlightLock.unlock()

        if forceKey {
            encoder?.requestKeyframe()
        }
        let pts = CMTime(value: nowMicros(), timescale: 1_000_000)
        if let enc = encoder, !enc.encode(pixelBuffer: pb, pts: pts) {
            inFlightLock.lock()
            droppedWhileBacklogged = true
            if forceKey { needRecoveryIdr = true }
            inFlightLock.unlock()
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        queue.async { [weak self] in
            guard let self = self, !self.closed, self.stream === stream else { return }
            self.stream = nil
            self.encoder?.invalidate()
            self.encoder = nil
            self.inFlightLock.lock()
            self.latestPixelBuffer = nil
            self.inFlightLock.unlock()
            guard !self.switchingDisplay else { return }
            self.sendEvent(["t": "notice", "msg": "画面采集已中断（锁屏或显示变更），正在自动恢复…"])
            let gen = self.captureGen
            self.queue.asyncAfter(deadline: .now() + 1.0) { [weak self] in
                guard let self = self, !self.closed, self.stream == nil, !self.captureStarting, self.captureGen == gen else { return }
                self.startCaptureAndReplyHello()
            }
        }
    }

    private func sendVideoFrame(isKey: Bool, isHevc: Bool, tsUs: Int64, encUs: Int64, annexB: Data) {
        guard !closed else { return }
        // 提高静态层清除门槛（1080p ~18.8KB）：避免光标闪烁、输入单字、状态栏微动误触发整屏 patch_clear 导致“呼吸感”；
        // 真实拖拽/滚动/弹窗帧体积通常 25~200KB，仍保持 0ms 瞬时退出无损层。
        let motionThresholdBytes = max(16_000, (captureWidth * captureHeight) / 110)
        var clearPatchForMotion = false
        inFlightLock.lock()
        let ready = initialHelloReplied
        if ready && !isKey && annexB.count >= motionThresholdBytes {
            lastMotionFrameNs = DispatchTime.now().uptimeNanoseconds
            patchSentForStatic = false
            patchGen &+= 1
            if patchVisibleOnClient {
                patchVisibleOnClient = false
                clearPatchForMotion = true
            }
        }
        inFlightLock.unlock()
        guard ready else { return }
        if clearPatchForMotion {
            let seq = patchEncoder.nextSeq()
            queue.async { [weak self] in self?.sendEvent(["t": "patch_clear", "seq": seq, "wipe": false]) }
        }

        // 内网 UDP 通道就绪时优先走加密 UDP + XOR FEC（零队头阻塞）；未就绪或超大帧无缝回落 TLS TCP。
        if udpSessionId != 0, let udp = udpTransport,
           udp.sendVideoFrame(sessionId: udpSessionId, isKey: isKey, isHevc: isHevc, timestampUs: tsUs, payload: annexB) {
            inFlightLock.lock()
            dropUntilKeyframe = false
            sentFramesInWindow += 1
            sentBytesInWindow += annexB.count
            encodeUsSumInWindow += encUs
            inFlightLock.unlock()
            return
        }

        inFlightLock.lock()
        if isKey {
            dropUntilKeyframe = false
        } else if dropUntilKeyframe || inFlightFrames >= ((udpSessionId == 0) ? 4 : 8) {
            // 绝不发送断链后的孤立 P 帧，避免客户端解码器报错并退化为软件解码。
            droppedFramesInWindow += 1
            dropUntilKeyframe = true
            needRecoveryIdr = true
            inFlightLock.unlock()
            return
        }
        inFlightFrames += 1
        sentFramesInWindow += 1
        sentBytesInWindow += annexB.count
        encodeUsSumInWindow += encUs
        inFlightLock.unlock()

        // TCP 载荷在 isHevc 时加 1 字节标志头不兼容旧客户端，改用高比特或由 Hello 约定当前会话 codec。
        let packet = makePacket(type: isKey ? .videoKey : .videoDelta, timestampUs: tsUs, payload: annexB)
        connection.send(content: packet, completion: .contentProcessed { [weak self] err in
            guard let self = self else { return }
            self.inFlightLock.lock()
            self.inFlightFrames = max(0, self.inFlightFrames - 1)
            let needTail = (self.inFlightFrames == 0) && (self.droppedWhileBacklogged || self.needRecoveryIdr)
            self.inFlightLock.unlock()
            if err != nil {
                self.stop()
                return
            }
            if needTail {
                self.videoQueue.async { [weak self] in self?.flushTailFrameIfNeeded() }
            }
        })
    }

    private func sendPatchPacket(_ packet: Data) {
        guard !closed else { return }
        inFlightLock.lock()
        inFlightPatchPackets += 1
        inFlightLock.unlock()
        connection.send(content: packet, completion: .contentProcessed { [weak self] err in
            guard let self = self else { return }
            self.inFlightLock.lock()
            self.inFlightPatchPackets = max(0, self.inFlightPatchPackets - 1)
            self.inFlightLock.unlock()
            if err != nil { self.stop() }
        })
    }

    private func sendRaw(_ packet: Data) {
        guard !closed else { return }
        connection.send(content: packet, completion: .contentProcessed { [weak self] err in
            if err != nil { self?.stop() }
        })
    }

    private func sendEvent(_ dict: [String: Any]) {
        guard let data = try? JSONSerialization.data(withJSONObject: dict) else { return }
        sendRaw(makePacket(type: .serverEvent, timestampUs: nowMicros(), payload: data))
    }

    /// 带轻量在途背压的事件发送（供大文件分块同步专用，防止数百 MB 分块一次性涌入 NWConnection 内存）。
    private func sendEventThrottled(_ dict: [String: Any]) {
        guard !closed, let data = try? JSONSerialization.data(withJSONObject: dict) else { return }
        _ = fileTxPermits.wait(timeout: .now() + 5.0)
        if closed {
            fileTxPermits.signal()
            return
        }
        let packet = makePacket(type: .serverEvent, timestampUs: nowMicros(), payload: data)
        connection.send(content: packet, completion: .contentProcessed { [weak self] err in
            self?.fileTxPermits.signal()
            if err != nil { self?.stop() }
        })
    }

    private func startTimers() {
        if statsTimer != nil { return }
        // 256×256 无损静态 RGB 补丁定时器运行在独立低优先级 patchQueue（对标 Windows 后台补丁任务），绝不阻塞鼠标/键盘控制队列。
        let pt = DispatchSource.makeTimerSource(queue: patchQueue)
        pt.schedule(deadline: .now() + 0.12, repeating: 0.12)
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
                let dig = macComputeFilesDigest(filePaths)
                if dig != prevDigest {
                    self.clipboardLock.lock(); self.lastClipboardDigest = dig; self.clipboardLock.unlock()
                    self.clipFileSender.send(filePaths) { [weak self] obj in
                        self?.sendEventThrottled(obj)
                    }
                }
            } else if hasFiles {
                // 剪贴板仅包含被过滤的文件夹或第三方远控占位文件（如 .uuremote_*）：静默忽略，绝不回落读纯文本。
                return
            } else if let str = pb.string(forType: .string), !str.isEmpty, str.utf8.count <= 256 * 1024 {
                let dig = "T:\(str)"
                if dig != prevDigest {
                    self.clipboardLock.lock(); self.lastClipboardDigest = dig; self.clipboardLock.unlock()
                    self.sendEvent(["t": "clip", "s": str])
                }
            } else if let png = macPasteboardExtractPng() {
                let b64 = png.base64EncodedString()
                let dig = "I:\(png.count):\(b64.prefix(32))"
                if dig != prevDigest {
                    self.clipboardLock.lock(); self.lastClipboardDigest = dig; self.clipboardLock.unlock()
                    self.sendEvent(["t": "clip_img", "d": b64])
                }
            }
        }
        clip.resume()
        clipboardTimer = clip

        let st = DispatchSource.makeTimerSource(queue: queue)
        st.schedule(deadline: .now() + 2.0, repeating: 2.0)
        st.setEventHandler { [weak self] in
            guard let self = self, !self.closed else { return }
            self.inFlightLock.lock()
            let frames = self.sentFramesInWindow
            let bytes = self.sentBytesInWindow
            let dropped = self.droppedFramesInWindow
            let encSum = self.encodeUsSumInWindow
            self.sentFramesInWindow = 0
            self.sentBytesInWindow = 0
            self.droppedFramesInWindow = 0
            self.encodeUsSumInWindow = 0
            self.inFlightLock.unlock()

            if dropped == 0 && self.adaptiveBitrateKbps < self.baseBitrateKbps {
                self.adaptiveBitrateKbps = min(self.baseBitrateKbps, self.adaptiveBitrateKbps + 1000)
                self.encoder?.updateBitrate(bitrateKbps: self.adaptiveBitrateKbps)
            }

            let screenNow = (self.stream != nil) || CGPreflightScreenCaptureAccess()
            let accessNow = AXIsProcessTrusted()
            // 每 2 秒低频刷新缓存的显示器边界，避免高频鼠标事件在热路径调用 CGDisplayBounds。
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
            if screenNow && self.stream == nil && !self.captureStarting {
                self.startCaptureAndReplyHello()
            }

            let avgEncMs = frames > 0 ? (Double(encSum) / Double(frames) / 1000.0) : 0.0
            self.sendEvent([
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

        // 光标形状同步定时器（仅当系统光标 Seed 变化时在主线程采样并推送 PNG + 热点）
        let ct = DispatchSource.makeTimerSource(queue: queue)
        ct.schedule(deadline: .now() + 0.1, repeating: 0.04)
        ct.setEventHandler { [weak self] in
            self?.checkAndSendCursorShape()
        }
        ct.resume()
        cursorTimer = ct
    }

    private func tryEmitStaticLosslessPatch() {
        guard !closed else { return }
        if currentQuality == "smooth" || singleLayerHighRefresh { return }
        let isUltra = (currentQuality == "retina")
        let nowNs = DispatchTime.now().uptimeNanoseconds
        let isSingleTcpTunnel = (udpSessionId == 0)
        // 打字或鼠标连续操作停顿常在 300~700ms，静屏门槛提升至 1.0s（单路 TCP 1.1s），
        // 彻底杜绝输入文字过程中在视频层与无损补丁层之间反复切来切去引发的抖动与呼吸感。
        let minIdleNs: UInt64 = isSingleTcpTunnel ? 1_100_000_000 : 1_000_000_000
        let minInputQuietNs: UInt64 = isSingleTcpTunnel ? 1_100_000_000 : 1_000_000_000

        inFlightLock.lock()
        let pb = latestPixelBuffer
        let motionRefNs = max(lastMotionFrameNs, lastUserInputNs)
        let quietNs = nowNs >= motionRefNs ? (nowNs - motionRefNs) : minIdleNs
        let inputQuietNs = nowNs >= lastUserInputNs ? (nowNs - lastUserInputNs) : minInputQuietNs
        let minorDue = patchSentForStatic && minorFrameDirty && quietNs >= 1_500_000_000 && (nowNs >= lastMinorPatchNs) && ((nowNs - lastMinorPatchNs) >= 4_000_000_000) && inFlightFrames == 0
        let tcpBusy = isSingleTcpTunnel && (inFlightFrames > 0 || inFlightPatchPackets > 0)
        if pb == nil || (patchSentForStatic && !minorDue) || quietNs < minIdleNs || inputQuietNs < minInputQuietNs || tcpBusy {
            inFlightLock.unlock()
            return
        }
        let forceAll = patchResetAll
        let myGen = patchGen
        patchResetAll = false
        patchSentForStatic = true
        minorFrameDirty = false
        lastMinorPatchNs = nowNs
        inFlightLock.unlock()

        func isStale() -> Bool {
            if closed { return true }
            inFlightLock.lock()
            let changed = (patchGen != myGen) || (isSingleTcpTunnel && inFlightFrames > 0)
            inFlightLock.unlock()
            return changed
        }

        guard let pixelBuf = pb else { return }
        let tileCap = isSingleTcpTunnel ? (isUltra ? 64_000 : 32_000) : (isUltra ? MacLosslessPatchEncoder.ultraMaxTilePngBytes : MacLosslessPatchEncoder.maxTilePngBytes)
        let waveCap = isSingleTcpTunnel ? (isUltra ? 120_000 : 64_000) : (isUltra ? MacLosslessPatchEncoder.ultraMaxWaveTotalBytes : MacLosslessPatchEncoder.maxWaveTotalBytes)
        let attemptCap = isSingleTcpTunnel ? 16 : Int.max
        let fw: Int
        let fh: Int
        let batch: MacLosslessBatch
        if usingNativeNv12, #available(macOS 14.0, *), let filter = activeFilter {
            guard let cgImg = captureStaticRgbScreenshot(filter: filter, width: captureWidth, height: captureHeight),
                  !isStale() else {
                inFlightLock.lock()
                if forceAll { patchResetAll = true }
                patchSentForStatic = false
                inFlightLock.unlock()
                return
            }
            fw = cgImg.width
            fh = cgImg.height
            batch = patchEncoder.encodeChangedBatchFromCgImage(
                cgImg,
                forceAll: forceAll,
                maxTilePngBytes: tileCap,
                maxWaveTotalBytes: waveCap,
                maxEncodeAttempts: attemptCap,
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
                maxEncodeAttempts: attemptCap,
                ultraMode: isUltra,
                shouldAbort: isStale
            )
        }
        if isStale() {
            if forceAll {
                inFlightLock.lock(); patchResetAll = true; patchSentForStatic = false; inFlightLock.unlock()
            }
            return
        }
        if batch.tiles.isEmpty && batch.eraseRects.isEmpty {
            if batch.didResetAll {
                let clearSeq = patchEncoder.nextSeq()
                queue.async { [weak self] in self?.sendEvent(["t": "patch_clear", "seq": clearSeq, "wipe": true]) }
                patchEncoder.commitBatch(batch)
                inFlightLock.lock()
                patchVisibleOnClient = false
                if batch.hasMore { patchSentForStatic = false }
                inFlightLock.unlock()
                return
            }
            patchEncoder.commitBatch(batch)
            if batch.hasMore {
                // 本波 12 块均因壁纸纹理超限跳过但还有剩余区域（如菜单栏/桌面图标）：下一拍继续渐进扫描，不重置 forceAll！
                inFlightLock.lock(); patchSentForStatic = false; inFlightLock.unlock()
            } else if !isStale() {
                inFlightLock.lock()
                let needRestore = !patchVisibleOnClient
                if needRestore { patchVisibleOnClient = true }
                inFlightLock.unlock()
                if needRestore {
                    let showSeq = patchEncoder.nextSeq()
                    queue.async { [weak self] in self?.sendEvent(["t": "patch_show", "seq": showSeq]) }
                }
            }
            return
        }

        if batch.didResetAll {
            let clearSeq = patchEncoder.nextSeq()
            if let clearData = try? JSONSerialization.data(withJSONObject: ["t": "patch_clear", "seq": clearSeq, "wipe": true]) {
                let clearPkt = makePacket(type: .serverEvent, timestampUs: nowMicros(), payload: clearData)
                queue.async { [weak self] in
                    guard let self = self, !self.closed else { return }
                    self.inFlightLock.lock()
                    let ok = (self.patchGen == myGen) && (!isSingleTcpTunnel || self.inFlightFrames == 0)
                    self.inFlightLock.unlock()
                    guard ok else { return }
                    self.sendPatchPacket(clearPkt)
                }
            }
        }

        let seq = patchEncoder.nextSeq()
        if !batch.eraseRects.isEmpty {
            if let data = try? JSONSerialization.data(withJSONObject: ["t": "patch_erase", "seq": seq, "rects": batch.eraseRects]) {
                let pkt = makePacket(type: .serverEvent, timestampUs: nowMicros(), payload: data)
                queue.async { [weak self] in
                    guard let self = self, !self.closed else { return }
                    self.inFlightLock.lock()
                    let ok = (self.patchGen == myGen) && (!isSingleTcpTunnel || self.inFlightFrames == 0)
                    self.inFlightLock.unlock()
                    guard ok else { return }
                    self.sendPatchPacket(pkt)
                }
            }
        }
        var sentAny = false
        var abortedByBackpressure = false
        let totalTiles = batch.tiles.count
        for (idx, tile) in batch.tiles.enumerated() {
            if isStale() {
                abortedByBackpressure = true
                break
            }
            if isSingleTcpTunnel {
                inFlightLock.lock()
                let patchBacklog = inFlightPatchPackets
                inFlightLock.unlock()
                if patchBacklog >= 2 {
                    abortedByBackpressure = true
                    break
                }
            }
            // 在后台 patchQueue 完成 JSON 序列化与封包，绝不占用 NWConnection 接收/控制主队列 queue！
            let msg: [String: Any] = [
                "t": "patch", "seq": seq, "n": totalTiles, "m": batch.hasMore ? 1 : 0, "fw": fw, "fh": fh,
                "x": tile.x, "y": tile.y, "w": tile.w, "h": tile.h, "d": tile.pngBase64
            ]
            guard let data = try? JSONSerialization.data(withJSONObject: msg) else { continue }
            let pkt = makePacket(type: .serverEvent, timestampUs: nowMicros(), payload: data)
            sentAny = true
            queue.async { [weak self] in
                guard let self = self, !self.closed else { return }
                self.inFlightLock.lock()
                let ok = (self.patchGen == myGen) && (!isSingleTcpTunnel || self.inFlightFrames == 0)
                self.inFlightLock.unlock()
                guard ok else { return }
                self.sendPatchPacket(pkt)
            }
            if idx + 1 < batch.tiles.count { usleep(isSingleTcpTunnel ? 2500 : 1000) }
        }
        if abortedByBackpressure || isStale() {
            inFlightLock.lock()
            patchResetAll = true
            if abortedByBackpressure && !isStale() { patchSentForStatic = false }
            inFlightLock.unlock()
            return
        }
        patchEncoder.commitBatch(batch)
        if sentAny && !batch.hasMore {
            inFlightLock.lock(); patchVisibleOnClient = true; inFlightLock.unlock()
        }
        if batch.hasMore {
            // 还有剩余瓦片未发完：等下一拍（且 TCP 背压解除后）继续渐进补齐，不打爆单路 SSH 通道。
            inFlightLock.lock()
            patchSentForStatic = false
            inFlightLock.unlock()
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
            let logicalW = max(8, min(32, Int((srcW * scale).rounded())))
            let logicalH = max(8, min(32, Int((srcH * scale).rounded())))
            guard let rep = NSBitmapImageRep(
                bitmapDataPlanes: nil,
                pixelsWide: logicalW,
                pixelsHigh: logicalH,
                bitsPerSample: 8,
                samplesPerPixel: 4,
                hasAlpha: true,
                isPlanar: false,
                colorSpaceName: .deviceRGB,
                bytesPerRow: 0,
                bitsPerPixel: 0
            ) else { return }
            NSGraphicsContext.saveGraphicsState()
            if let gctx = NSGraphicsContext(bitmapImageRep: rep) {
                NSGraphicsContext.current = gctx
                gctx.imageInterpolation = .high
                img.draw(
                    in: NSRect(x: 0, y: 0, width: logicalW, height: logicalH),
                    from: NSRect(origin: .zero, size: img.size),
                    operation: .copy,
                    fraction: 1.0,
                    respectFlipped: true,
                    hints: nil
                )
            }
            NSGraphicsContext.restoreGraphicsState()
            guard let png = rep.representation(using: .png, properties: [:]) else { return }
            if png == self.lastCursorPng { return }
            self.lastCursorPng = png

            let scaleX = Double(logicalW) / srcW
            let scaleY = Double(logicalH) / srcH
            let hx = max(0, min(logicalW - 1, Int((Double(cur.hotSpot.x) * scaleX).rounded())))
            let hy = max(0, min(logicalH - 1, Int((Double(cur.hotSpot.y) * scaleY).rounded())))
            let b64 = png.base64EncodedString()
            self.queue.async { [weak self] in
                self?.sendEvent(["t": "cur", "b64": b64, "hx": hx, "hy": hy])
            }
        }
    }

    private func handleControl(_ payload: Data) {
        guard let msg = try? JSONDecoder().decode(ClientControlMsg.self, from: payload) else { return }
        switch msg.t {
        case "mouse":
            if msg.a == "down" || msg.a == "up" {
                var clearRightClickPatch = false
                inFlightLock.lock()
                lastUserInputNs = DispatchTime.now().uptimeNanoseconds
                // 收到鼠标按下/抬起立即递增 patchGen 中止在途壁纸无损补丁编码与排队发送，保证右键菜单零排队直出。
                patchGen &+= 1
                if msg.a == "down" && (msg.b ?? 0) == 2 && patchVisibleOnClient {
                    patchVisibleOnClient = false
                    clearRightClickPatch = true
                }
                inFlightLock.unlock()
                if clearRightClickPatch {
                    sendEvent(["t": "patch_clear", "seq": patchEncoder.nextSeq(), "wipe": false])
                }
                moveLock.lock()
                pendingMovePoint = nil
                moveLock.unlock()
                inputQueue.async { [weak self] in self?.handleMouse(msg) }
            } else if let nx = msg.x, let ny = msg.y {
                let pt = mapPoint(nx: nx, ny: ny)
                moveLock.lock()
                pendingMovePoint = pt
                let shouldDispatch = !moveScheduled
                if shouldDispatch { moveScheduled = true }
                moveLock.unlock()
                if shouldDispatch {
                    inputQueue.async { [weak self] in self?.drainCoalescedMove() }
                }
            }
        case "wheel":
            inFlightLock.lock()
            lastUserInputNs = DispatchTime.now().uptimeNanoseconds
            patchGen &+= 1
            inFlightLock.unlock()
            inputQueue.async { [weak self] in self?.handleWheel(msg) }
        case "key":
            inFlightLock.lock()
            lastUserInputNs = DispatchTime.now().uptimeNanoseconds
            patchGen &+= 1
            inFlightLock.unlock()
            inputQueue.async { [weak self] in self?.handleKey(msg) }
        case "mods_reset":
            inputQueue.async { [weak self] in self?.releaseAllModifiers(forceAll: true) }
        case "text":
            if let s = msg.s, !s.isEmpty {
                inFlightLock.lock()
                lastUserInputNs = DispatchTime.now().uptimeNanoseconds
                patchGen &+= 1
                inFlightLock.unlock()
                inputQueue.async { [weak self] in self?.injectUnicodeText(s) }
            }
        case "clip":
            if let s = msg.s {
                clipboardLock.lock()
                lastClipboardDigest = "T:\(s)"
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setString(s, forType: .string)
                lastClipboardChangeCount = pb.changeCount
                clipboardLock.unlock()
            }
        case "clip_img":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any],
               let b64 = obj["d"] as? String,
               let png = Data(base64Encoded: b64),
               png.count <= 2 * 1024 * 1024 {
                clipboardLock.lock()
                lastClipboardDigest = "I:\(png.count):\(b64.prefix(32))"
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setData(png, forType: .png)
                lastClipboardChangeCount = pb.changeCount
                clipboardLock.unlock()
            }
        case "clip_file_begin":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any] {
                let bid = (obj["batch"] as? String) ?? ""
                let fid = (obj["id"] as? String) ?? ""
                let name = (obj["name"] as? String) ?? ""
                let size = (obj["size"] as? NSNumber)?.int64Value ?? 0
                let cnt = (obj["count"] as? NSNumber)?.intValue ?? 1
                _ = clipFileReceiver.begin(batchId: bid, fileId: fid, rawName: name, expectedSize: size, count: cnt)
            }
        case "clip_file_chunk":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any],
               let fid = obj["id"] as? String, let b64 = obj["d"] as? String {
                clipFileReceiver.appendChunk(fileId: fid, base64: b64)
            }
        case "clip_file_end":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any],
               let fid = obj["id"] as? String {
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
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any] {
                let id = (obj["id"] as? String) ?? ""
                let name = (obj["name"] as? String) ?? ""
                let size = (obj["size"] as? NSNumber)?.int64Value ?? 0
                let (ok, err) = fileReceiver.begin(id: id, fileName: name, expectedSize: size)
                if !ok { sendEvent(["t": "file_done", "id": id, "ok": false, "name": name, "msg": err]) }
            }
        case "file_chunk":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any],
               let id = obj["id"] as? String, let b64 = obj["d"] as? String {
                _ = fileReceiver.appendChunk(id: id, base64: b64)
            }
        case "file_end":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any] {
                let id = (obj["id"] as? String) ?? ""
                let (ok, savedName, msgText) = fileReceiver.finish(id: id)
                sendEvent(["t": "file_done", "id": id, "ok": ok, "name": savedName, "msg": msgText])
            }
        case "audio":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any] {
                audioEnabled = (obj["on"] as? Bool) ?? true
            }
        case "mic":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any] {
                let wantOn = (obj["on"] as? Bool) ?? false
                if wantOn {
                    let (ok, devName, msg) = virtualMic.start()
                    let canInstall = !ok && MacVirtualMicSink.installedVirtualDeviceName() == nil
                    sendEvent(["t": "mic_status", "ready": ok, "canInstall": canInstall, "device": devName, "msg": msg])
                } else {
                    virtualMic.stop()
                }
            }
        case "mic_install":
            MacVirtualMicSink.installBlackHoleDriverAsync { [weak self] ok, devName, msg in
                self?.queue.async {
                    guard let self = self, !self.closed else { return }
                    self.sendEvent(["t": "mic_install_done", "ok": ok, "device": devName, "msg": msg])
                }
            }
        case "idr":
            encoder?.requestKeyframe()
        case "cfg":
            var needRestart = false
            if let q = msg.quality, q != currentQuality {
                currentQuality = q
                needRestart = true
            }
            if let d = msg.display, max(0, d) != activeDisplayIndex {
                activeDisplayIndex = max(0, d)
                needRestart = true
            }
            if let c = msg.codec {
                let wantHevc = (c == "hevc")
                if wantHevc != preferHevc {
                    preferHevc = wantHevc
                    sendEvent(["t": "codec", "codec": wantHevc ? "hevc" : "h264"])
                    needRestart = true
                }
            }
            if let mw = msg.maxW, let mh = msg.maxH {
                viewportMaxW = max(0, mw)
                viewportMaxH = max(0, mh)
                let (nextW, nextH) = computeCaptureDimensions(logicalW: Int(displayBounds.width), logicalH: Int(displayBounds.height), scale: displayScale)
                if abs(nextW - captureWidth) >= 64 || abs(nextH - captureHeight) >= 48 {
                    needRestart = true
                }
            }
            if let rf = msg.fps {
                let norm = max(0, rf)
                if norm != requestedTargetFps { requestedTargetFps = norm; needRestart = true }
            }
            if let sl = msg.singleLayer, sl != singleLayerHighRefresh {
                singleLayerHighRefresh = sl
                needRestart = true
            }
            if let vw = msg.vpW, let vh = msg.vpH, vw >= 640, vh >= 480 {
                clientViewportW = vw
                clientViewportH = vh
            }
            if let sc = msg.scale, sc >= 0.5, sc <= 4.0 {
                clientScaleFactor = sc
            }
            if let ar = msg.adaptRes {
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
                        if let summary = res.summary { sendEvent(["t": "notice", "msg": summary]) }
                        if res.changed || toggled { needRestart = true } else { switchingDisplay = false }
                    }
                } else {
                    switchingDisplay = true
                    let restored = MacAdaptiveDisplayManager.shared.restore(owner: adaptiveDisplayOwner)
                    preferredDisplayID = nil
                    if restored || toggled {
                        sendEvent(["t": "notice", "msg": "已恢复远程默认显示设置"])
                        needRestart = true
                    } else {
                        switchingDisplay = false
                    }
                }
            }
            applyQualityPreset(currentQuality, requestedFps: msg.fps)
            if needRestart {
                restartCapture()
            }
        case "vp":
            if let vw = msg.w, let vh = msg.h, vw >= 640, vh >= 480 {
                let prevW = clientViewportW
                let prevH = clientViewportH
                let prevScale = clientScaleFactor
                clientViewportW = vw
                clientViewportH = vh
                if let sc = msg.scale, sc >= 0.5, sc <= 4.0 { clientScaleFactor = sc }
                if let ar = msg.adaptRes { adaptResolution = ar }
                let scaleChanged = abs(clientScaleFactor - prevScale) >= 0.05
                if adaptResolution && (abs(vw - prevW) >= 16 || abs(vh - prevH) >= 16 || scaleChanged || preferredDisplayID == nil) {
                    scheduleAdaptiveDisplayResize(delay: (prevW == 0 || preferredDisplayID == nil || scaleChanged) ? 0.08 : 0.45)
                }
            }
        case "restart":
            sendEvent(["t": "notice", "msg": "正在重启 Mac 轻代理…"])
            stop()
            performMacAgentSelfRestart()
        case "open_perm":
            let kind = msg.kind ?? "screen"
            DispatchQueue.main.async {
                if kind == "reveal" {
                    NSWorkspace.shared.activateFileViewerSelecting([Bundle.main.bundleURL])
                    return
                }
                // 通过 LaunchServices (/usr/bin/open -n) 启动 .app 自身执行 --request-perm，
                // 让 macOS 14/15 TCC 把权限请求归属到 RemoteFlowAgent.app 本身而非 launchd。
                let bundlePath = Bundle.main.bundlePath
                if bundlePath.hasSuffix(".app") {
                    let proc = Process()
                    proc.executableURL = URL(fileURLWithPath: "/usr/bin/open")
                    proc.arguments = ["-n", bundlePath, "--args", "--request-perm", kind]
                    if (try? proc.run()) != nil {
                        return
                    }
                }
                if !CGPreflightScreenCaptureAccess() {
                    _ = CGRequestScreenCaptureAccess()
                }
                if !AXIsProcessTrusted() {
                    let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
                    _ = AXIsProcessTrustedWithOptions(opts)
                }
                let urlStr = kind == "access"
                    ? "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"
                    : "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"
                if let url = URL(string: urlStr) {
                    NSWorkspace.shared.open(url)
                }
            }
        default:
            break
        }
    }

    private func restartCapture() {
        switchingDisplay = true
        captureGen &+= 1
        captureStarting = false
        let gen = captureGen
        inFlightLock.lock()
        latestPixelBuffer = nil
        patchGen &+= 1
        patchResetAll = true
        droppedWhileBacklogged = false
        let wasVisible = patchVisibleOnClient
        let wipeForSingleLayer = singleLayerHighRefresh
        patchVisibleOnClient = false
        inFlightLock.unlock()
        if wasVisible || wipeForSingleLayer {
            sendEvent(["t": "patch_clear", "seq": patchEncoder.nextSeq(), "wipe": true])
        }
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

    private func mapPoint(nx: Double, ny: Double) -> CGPoint {
        displayBoundsLock.lock()
        let b = displayBounds
        displayBoundsLock.unlock()
        let cx = max(0.0, min(1.0, nx))
        let cy = max(0.0, min(1.0, ny))
        return CGPoint(
            x: b.origin.x + cx * b.width,
            y: b.origin.y + cy * b.height
        )
    }

    private func drainCoalescedMove() {
        let nowNs = DispatchTime.now().uptimeNanoseconds
        // 拖动窗口时按 ~90Hz（11ms）合并合成拖拽事件，防止 250Hz 合成 CGEvent 淹没 macOS WindowServer 拖垮 60fps 采集；
        // 普通悬停移动保持 ~166Hz（6ms）极速响应。
        let minGapNs: UInt64 = (leftButtonDown || rightButtonDown) ? 11_000_000 : 6_000_000
        if lastMovePostNs > 0 && nowNs > lastMovePostNs && (nowNs - lastMovePostNs) < minGapNs {
            let waitNs = Int(minGapNs - (nowNs - lastMovePostNs))
            inputQueue.asyncAfter(deadline: .now() + .nanoseconds(waitNs)) { [weak self] in
                self?.drainCoalescedMove()
            }
            return
        }
        moveLock.lock()
        let pt = pendingMovePoint
        pendingMovePoint = nil
        moveScheduled = false
        moveLock.unlock()
        guard let target = pt else { return }

        let evType: CGEventType
        let cgBtn: CGMouseButton
        if leftButtonDown {
            evType = .leftMouseDragged; cgBtn = .left
        } else if rightButtonDown {
            evType = .rightMouseDragged; cgBtn = .right
        } else {
            evType = .mouseMoved; cgBtn = .left
        }
        if let ev = CGEvent(mouseEventSource: eventSource, mouseType: evType, mouseCursorPosition: target, mouseButton: cgBtn) {
            ev.post(tap: .cghidEventTap)
        }
        lastMovePostNs = DispatchTime.now().uptimeNanoseconds
        lastCursorPoint = target
    }

    private func syncCursorBeforeAction(_ pt: CGPoint) {
        let needSync: Bool
        if let prev = lastCursorPoint {
            needSync = hypot(pt.x - prev.x, pt.y - prev.y) > 1.5
        } else {
            needSync = true
        }
        guard needSync else { return }
        // 直接使用 zero-suppression CGEvent(.mouseMoved) 对齐光标，绝不调用 CGWarpMouseCursorPosition
        // （后者会触发 macOS WindowServer 250ms 本地事件抑制，导致桌面右键菜单明显延迟）。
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
            if btn == 2 {
                rightButtonDown = true; evType = .rightMouseDown; cgBtn = .right
            } else if btn == 1 {
                evType = .otherMouseDown; cgBtn = .center
            } else {
                leftButtonDown = true; evType = .leftMouseDown; cgBtn = .left
            }
        case "up":
            if btn == 2 {
                rightButtonDown = false; evType = .rightMouseUp; cgBtn = .right
            } else if btn == 1 {
                evType = .otherMouseUp; cgBtn = .center
            } else {
                leftButtonDown = false; evType = .leftMouseUp; cgBtn = .left
            }
        default:
            if leftButtonDown {
                evType = .leftMouseDragged; cgBtn = .left
            } else if rightButtonDown {
                evType = .rightMouseDragged; cgBtn = .right
            } else {
                evType = .mouseMoved; cgBtn = .left
            }
        }

        if let m = msg.mods {
            reconcileModifiers(mask: m)
        }
        if let ev = CGEvent(mouseEventSource: eventSource, mouseType: evType, mouseCursorPosition: pt, mouseButton: cgBtn) {
            if let m = msg.mods {
                ev.flags = MacKeyMap.flags(from: m)
            }
            if msg.a == "down" || msg.a == "up" {
                ev.setIntegerValueField(.mouseEventClickState, value: clicks)
            }
            ev.post(tap: .cghidEventTap)
        }
        lastCursorPoint = pt
    }

    private func handleWheel(_ msg: ClientControlMsg) {
        if let nx = msg.x, let ny = msg.y {
            syncCursorBeforeAction(mapPoint(nx: nx, ny: ny))
        }
        let dy = Int32(msg.dy ?? 0)
        let dx = Int32(msg.dx ?? 0)
        if let ev = CGEvent(scrollWheelEvent2Source: eventSource, units: .pixel, wheelCount: 2, wheel1: dy, wheel2: dx, wheel3: 0) {
            ev.post(tap: .cghidEventTap)
        }
    }

    private static let allModifierKeys: [(CGKeyCode, Int, CGEventFlags)] = [
        (0x38, 1, .maskShift), (0x3C, 1, .maskShift),
        (0x3B, 2, .maskControl), (0x3E, 2, .maskControl),
        (0x3A, 4, .maskAlternate), (0x3D, 4, .maskAlternate),
        (0x37, 8, .maskCommand), (0x36, 8, .maskCommand),
    ]

    /// 按客户端上报的实时修饰键掩码校验并释放已按下的卡死修饰键：
    /// 仅针对 activeModKeys 中实际记录的按键补发 .flagsChanged 释放，绝不读滞后的 sysFlags 误发左右双份幽灵 Shift 事件干扰百度输入法。
    private func reconcileModifiers(mask: Int) {
        for (vk, bit, _) in Self.allModifierKeys {
            if (mask & bit) == 0 && activeModKeys.contains(vk) {
                activeModKeys.remove(vk)
                if let ev = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: false) {
                    ev.type = .flagsChanged
                    ev.flags = MacKeyMap.deviceFlags(for: activeModKeys, fallbackMask: mask)
                    ev.post(tap: .cghidEventTap)
                }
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
        let isModKey = Self.allModifierKeys.contains { $0.0 == vk }
        if isModKey {
            // 去重：忽略重复的同态修饰键事件，避免给百度/搜狗输入法注入多余 flagsChanged 边界
            if isDown {
                if !activeModKeys.insert(vk).inserted { return }
            } else {
                if activeModKeys.remove(vk) == nil { return }
            }
            if let ev = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: isDown) {
                ev.type = .flagsChanged
                ev.flags = MacKeyMap.deviceFlags(for: activeModKeys, fallbackMask: msg.mods)
                ev.post(tap: .cghidEventTap)
            }
            return
        }
        if let m = msg.mods {
            reconcileModifiers(mask: m)
            // 若客户端声明 Shift 已按下但本端尚未记录（如失焦后直接按 Shift+标点），先补齐 Left Shift flagsChanged 闭环。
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
        let reason = "RemoteFlow Mac Stream active session" as CFString
        let res = IOPMAssertionCreateWithName(kIOPMAssertionTypeNoDisplaySleep as CFString, IOPMAssertionLevel(kIOPMAssertionLevelOn), reason, &sleepAssertionID)
        hasSleepAssertion = (res == kIOReturnSuccess)
    }
}

// MARK: - macOS Menu Bar Status Item

final class StatusBarController: NSObject, NSMenuDelegate {
    private let listenPort: UInt16
    private let logPath: String
    private let getLiveSummary: () -> String?
    private let getP2pStatus: () -> String?
    private let onRestart: () -> Void
    private let onStop: () -> Void
    private var statusItem: NSStatusItem?
    private let menu = NSMenu()

    init(
        listenPort: UInt16,
        logPath: String,
        getLiveSummary: @escaping () -> String?,
        getP2pStatus: @escaping () -> String?,
        onRestart: @escaping () -> Void,
        onStop: @escaping () -> Void
    ) {
        self.listenPort = listenPort
        self.logPath = logPath
        self.getLiveSummary = getLiveSummary
        self.getP2pStatus = getP2pStatus
        self.onRestart = onRestart
        self.onStop = onStop
        super.init()
        setup()
    }

    private func setup() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let btn = item.button {
            if let sym = sfSymbol("display.and.arrow.down") ?? sfSymbol("display") {
                btn.image = sym
            } else {
                btn.image = makeFallbackTemplateIcon()
            }
            btn.toolTip = "RemoteFlow Mac 轻代理 v\(kAgentBuild)（TCP/UDP \(listenPort)）"
        }
        menu.delegate = self
        item.menu = menu
        statusItem = item
    }

    private func sfSymbol(_ name: String) -> NSImage? {
        guard let sym = NSImage(systemSymbolName: name, accessibilityDescription: "RemoteFlow 轻代理") else { return nil }
        sym.isTemplate = true
        return sym
    }

    private func makeMenuItem(title: String, symbol: String? = nil, action: Selector? = nil, keyEquivalent: String = "", enabled: Bool = true) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: keyEquivalent)
        item.target = (action != nil) ? self : nil
        item.isEnabled = enabled
        if let symName = symbol, let img = sfSymbol(symName) {
            item.image = img
        }
        return item
    }

    private func makeFallbackTemplateIcon() -> NSImage {
        let img = NSImage(size: NSSize(width: 18, height: 18), flipped: false) { _ in
            NSColor.labelColor.setStroke()
            let screen = NSBezierPath(roundedRect: NSRect(x: 2, y: 5, width: 14, height: 10), xRadius: 2, yRadius: 2)
            screen.lineWidth = 1.6
            screen.stroke()
            let stand = NSBezierPath()
            stand.lineWidth = 1.6
            stand.move(to: NSPoint(x: 6, y: 2.5))
            stand.line(to: NSPoint(x: 12, y: 2.5))
            stand.move(to: NSPoint(x: 9, y: 2.5))
            stand.line(to: NSPoint(x: 9, y: 5))
            stand.stroke()
            return true
        }
        img.isTemplate = true
        return img
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let liveSummary = getLiveSummary()
        let connected = (liveSummary != nil)

        // 头部：产品标识与完整构建版本号（含修订号）及监听端口
        menu.addItem(makeMenuItem(
            title: "RemoteFlow 轻代理 v\(kAgentBuild)（端口 \(listenPort)）",
            symbol: "bolt.horizontal.circle",
            enabled: false
        ))

        // 连接与实时编码摘要
        if let summary = liveSummary {
            menu.addItem(makeMenuItem(title: "状态：远程会话已连接", symbol: "dot.radiowaves.left.and.right", enabled: false))
            menu.addItem(makeMenuItem(title: "通道：\(summary)", symbol: "gauge.with.needle", enabled: false))
        } else {
            menu.addItem(makeMenuItem(title: "状态：待机就绪，等待连接", symbol: "checkmark.circle", enabled: false))
        }
        let p2pStatus = getP2pStatus()
        if let p2pStatus = p2pStatus {
            menu.addItem(makeMenuItem(title: p2pStatus, symbol: "antenna.radiowaves.left.and.right", enabled: false))
        } else {
            menu.addItem(makeMenuItem(title: "对等直连 (P2P)：未登录", symbol: "antenna.radiowaves.left.and.right", enabled: false))
        }
        let loginTitle: String
        let loginSymbol: String
        if let st = p2pStatus, st.contains("已过期") || st.contains("已失效") {
            loginTitle = "重新登录 AppsCloud…"
            loginSymbol = "person.crop.circle.badge.exclamationmark"
        } else if p2pStatus == nil {
            loginTitle = "登录 AppsCloud…"
            loginSymbol = "person.crop.circle.badge.plus"
        } else {
            loginTitle = "重新登录 AppsCloud…"
            loginSymbol = "person.crop.circle"
        }
        menu.addItem(makeMenuItem(title: loginTitle, symbol: loginSymbol, action: #selector(signInCloudP2p)))

        // macOS TCC 权限明晰状态
        let screenOk = connected || CGPreflightScreenCaptureAccess()
        let accessOk = AXIsProcessTrusted()
        menu.addItem(NSMenuItem.separator())
        menu.addItem(makeMenuItem(
            title: "屏幕录制权限：\(screenOk ? "已授权" : "待授权")",
            symbol: screenOk ? "checkmark.shield" : "exclamationmark.triangle",
            action: #selector(openScreenPerm),
            enabled: true
        ))
        menu.addItem(makeMenuItem(
            title: "辅助功能权限：\(accessOk ? "已授权" : "待授权")",
            symbol: accessOk ? "checkmark.shield" : "exclamationmark.triangle",
            action: #selector(openAccessPerm),
            enabled: true
        ))
        if MacVirtualMicSink.isInstallingDriver {
            menu.addItem(makeMenuItem(
                title: "虚拟音频驱动：正在安装…",
                symbol: "mic.circle",
                enabled: false
            ))
        } else if let micDev = MacVirtualMicSink.installedVirtualDeviceName() {
            menu.addItem(makeMenuItem(
                title: "虚拟音频驱动：已就绪（\(micDev)）",
                symbol: "mic.circle",
                enabled: false
            ))
        } else {
            menu.addItem(makeMenuItem(
                title: "安装虚拟音频驱动（BlackHole 2ch）…",
                symbol: "mic.badge.plus",
                action: #selector(installVirtualMicDriver),
                enabled: true
            ))
        }

        // 诊断与定位工具
        menu.addItem(NSMenuItem.separator())
        menu.addItem(makeMenuItem(title: "在访达中显示轻代理应用…", symbol: "folder", action: #selector(revealBundle)))
        menu.addItem(makeMenuItem(title: "查看运行日志…", symbol: "doc.text", action: #selector(openLog)))

        // 生命周期与在线更新管理
        menu.addItem(NSMenuItem.separator())
        menu.addItem(makeMenuItem(title: "检查更新…", symbol: "arrow.down.circle", action: #selector(checkForUpdates)))
        menu.addItem(makeMenuItem(title: "重启轻代理", symbol: "arrow.clockwise", action: #selector(restartAgent), keyEquivalent: "r"))
        menu.addItem(makeMenuItem(title: "停止并退出轻代理", symbol: "power", action: #selector(stopAgent)))
    }

    @objc private func checkForUpdates() {
        MacAgentSelfUpdater.checkAndPromptUpdate()
    }

    @objc private func signInCloudP2p() {
        MacP2pCloudLoginManager.promptAndSignIn(onRestart: onRestart)
    }

    @objc private func openScreenPerm() {
        launchPermissionHelper(kind: "screen")
    }

    @objc private func openAccessPerm() {
        launchPermissionHelper(kind: "access")
    }

    @objc private func installVirtualMicDriver() {
        NSApp.activate(ignoringOtherApps: true)
        let confirm = NSAlert()
        confirm.alertStyle = .informational
        confirm.messageText = "安装远程虚拟音频驱动"
        confirm.informativeText = """
        当前 macOS 设备尚未安装虚拟音频驱动程序（BlackHole 2ch），安装后即可支持远程麦克风重定向。

        • 安装包来自官方签名发行源，安装前将执行 SHA-256 完整性校验；
        • 接下来将弹出系统管理员身份验证窗口，完成验证后无需重启即可生效。

        是否立即下载并安装？
        """
        confirm.addButton(withTitle: "立即安装")
        confirm.addButton(withTitle: "取消")
        guard confirm.runModal() == .alertFirstButtonReturn else { return }

        MacVirtualMicSink.installBlackHoleDriverAsync { ok, _, msg in
            DispatchQueue.main.async {
                NSApp.activate(ignoringOtherApps: true)
                let alert = NSAlert()
                alert.alertStyle = ok ? .informational : .warning
                alert.messageText = ok ? "虚拟音频驱动安装完成" : "无法安装虚拟音频驱动"
                alert.informativeText = msg
                alert.addButton(withTitle: "确定")
                alert.runModal()
            }
        }
    }

    @objc private func revealBundle() {
        NSWorkspace.shared.activateFileViewerSelecting([Bundle.main.bundleURL])
    }

    @objc private func openLog() {
        let url = URL(fileURLWithPath: logPath)
        if FileManager.default.fileExists(atPath: logPath) {
            NSWorkspace.shared.open(url)
        } else {
            NSWorkspace.shared.activateFileViewerSelecting([url.deletingLastPathComponent()])
        }
    }

    @objc private func restartAgent() {
        onRestart()
    }

    @objc private func stopAgent() {
        onStop()
    }

    private func launchPermissionHelper(kind: String) {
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
}

// MARK: - Mac Agent Online Self-Updater (AppsCloud Manifest -> GitHub Releases Fallback)

enum MacAgentSelfUpdater {
    private static let lock = NSLock()
    private static var checking = false

    private struct ReleaseInfo {
        let build: String
        let scriptUrl: URL
        let sha256: String?
        let sourceName: String
    }

    static func parseBuildRevision(_ text: String) -> Int {
        guard let range = text.range(of: "-r", options: [.backwards, .caseInsensitive]) else { return 0 }
        let suffix = text[range.upperBound...]
        var digits = ""
        for ch in suffix {
            if ch.isNumber { digits.append(ch) } else { break }
        }
        return Int(digits) ?? 0
    }

    static func parseSemVer(_ text: String) -> (Int, Int, Int)? {
        var s = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if s.hasPrefix("v") || s.hasPrefix("V") { s.removeFirst() }
        if let dash = s.firstIndex(of: "-") { s = String(s[..<dash]) }
        let parts = s.split(separator: ".").compactMap { Int($0) }
        guard parts.count >= 2 else { return nil }
        return (parts[0], parts[1], parts.count >= 3 ? parts[2] : 0)
    }

    /// 比较两个轻代理版本：>0 表示 lhs 更新，0 表示相同，<0 表示 lhs 更旧。
    static func compareAgentVersions(_ lhs: String, _ rhs: String) -> Int {
        if let lv = parseSemVer(lhs), let rv = parseSemVer(rhs) {
            if lv.0 != rv.0 { return lv.0 > rv.0 ? 1 : -1 }
            if lv.1 != rv.1 { return lv.1 > rv.1 ? 1 : -1 }
            if lv.2 != rv.2 { return lv.2 > rv.2 ? 1 : -1 }
            let lRev = parseBuildRevision(lhs)
            let rRev = parseBuildRevision(rhs)
            if lRev != rRev {
                // 同主次补丁号下：纯正式版（rev == 0）高于旧式 -rN 修订版
                if lRev == 0 && rRev > 0 { return 1 }
                if lRev > 0 && rRev == 0 { return -1 }
                return lRev > rRev ? 1 : -1
            }
            return 0
        }
        let lRev = parseBuildRevision(lhs)
        let rRev = parseBuildRevision(rhs)
        if lRev > 0 && rRev > 0 && lRev != rRev { return lRev > rRev ? 1 : -1 }
        return lhs == rhs ? 0 : 1
    }

    static func checkAndPromptUpdate() {
        lock.lock()
        if checking { lock.unlock(); return }
        checking = true
        lock.unlock()

        DispatchQueue.global(qos: .userInitiated).async {
            defer {
                lock.lock(); checking = false; lock.unlock()
            }
            guard let latest = fetchLatestRelease() else {
                showAlert(
                    title: "无可用更新",
                    message: "当前版本：v\(kAgentBuild)。\n\n未能从更新服务获取版本清单。如需同步测试版本，请在 Windows 版 RemoteFlow 中导出 Mac 轻代理脱机安装脚本，复制到此 Mac 运行以完成就地升级。",
                    style: .informational
                )
                return
            }

            let cmp = compareAgentVersions(latest.build, kAgentBuild)
            if cmp == 0 {
                showAlert(
                    title: "已是最新版本",
                    message: "RemoteFlow Mac 轻代理当前已是最新版本（v\(kAgentBuild)）。",
                    style: .informational
                )
                return
            }
            if cmp < 0 {
                showAlert(
                    title: "已是最新版本",
                    message: "当前版本 v\(kAgentBuild) 已高于最新联机版本 v\(latest.build)。",
                    style: .informational
                )
                return
            }

            let confirmed = confirmUpdate(remoteBuild: latest.build, sourceName: latest.sourceName)
            guard confirmed else { return }

            guard let scriptData = downloadData(url: latest.scriptUrl, timeoutSec: 30), !scriptData.isEmpty else {
                showAlert(
                    title: "下载更新失败",
                    message: "未能从 \(latest.sourceName) 下载 v\(latest.build) 更新脚本。请稍后重试，或使用脱机安装脚本升级。",
                    style: .warning
                )
                return
            }

            if let expectedSha = latest.sha256?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
               !expectedSha.isEmpty {
                let actualSha = SHA256.hash(data: scriptData).map { String(format: "%02x", $0) }.joined()
                if actualSha != expectedSha {
                    showAlert(
                        title: "文件完整性验证失败",
                        message: "已下载文件的 SHA-256 哈希值与发布清单不匹配，更新已取消。",
                        style: .warning
                    )
                    return
                }
            }

            let tmpPath = "/tmp/rf-mac-agent-update-\(Int(Date().timeIntervalSince1970)).command"
            guard FileManager.default.createFile(atPath: tmpPath, contents: scriptData, attributes: [.posixPermissions: 0o700]) else {
                showAlert(title: "无法写入临时文件", message: "未能在 /tmp 目录创建更新脚本。", style: .warning)
                return
            }

            // 以独立后台进程执行原地编译、固定证书重签与 launchctl 热重启；屏蔽 SIGTERM 避免 bootout 中断自身 bootstrap。
            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: "/bin/sh")
            proc.arguments = ["-c", "trap '' TERM HUP; /bin/sh \"\(tmpPath)\" --non-interactive >> \"$HOME/Library/Application Support/RemoteFlow/mac-stream-update.log\" 2>&1; rm -f \"\(tmpPath)\""]
            do {
                try proc.run()
                showAlert(
                    title: "正在更新至 v\(latest.build)",
                    message: "轻代理将在后台完成就地编译并重新启动，现有的系统权限与对等直连 (P2P) 配置将被保留。",
                    style: .informational
                )
            } catch {
                try? FileManager.default.removeItem(atPath: tmpPath)
                showAlert(title: "无法启动更新程序", message: error.localizedDescription, style: .warning)
            }
        }
    }

    private static func resolveBaseUrl() -> String {
        let p2pCfgPath = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/RemoteFlow/mac-p2p.json").path
        if let raw = try? Data(contentsOf: URL(fileURLWithPath: p2pCfgPath)),
           let obj = try? JSONSerialization.jsonObject(with: raw) as? [String: Any],
           let base = obj["baseUrl"] as? String,
           !base.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return base.hasSuffix("/") ? base : (base + "/")
        }
        return "https://sync.appscloud.cn/"
    }

    private static func fetchLatestRelease() -> ReleaseInfo? {
        // 1. 优先查询 AppsCloud / 自建云端更新清单
        let baseUrl = resolveBaseUrl()
        if let manifestUrl = URL(string: baseUrl + "downloads/mac-agent/latest.json"),
           let data = downloadData(url: manifestUrl, timeoutSec: 8),
           let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let build = obj["build"] as? String, !build.isEmpty,
           let urlStr = obj["scriptUrl"] as? String, let scriptUrl = URL(string: urlStr) {
            return ReleaseInfo(build: build, scriptUrl: scriptUrl, sha256: obj["sha256"] as? String, sourceName: "AppsCloud")
        }

        // 2. 自动回落 GitHub Releases 最新正式版资产（RemoteFlow-MacAgent-*.command）
        if let ghUrl = URL(string: "https://api.github.com/repos/enpiaohj/remoteflow/releases/latest"),
           let data = downloadData(url: ghUrl, timeoutSec: 10, headers: ["Accept": "application/vnd.github+json", "User-Agent": "RemoteFlowAgent/\(kAgentBuild)"]),
           let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let assets = obj["assets"] as? [[String: Any]] {
            for asset in assets {
                guard let name = asset["name"] as? String,
                      name.hasPrefix("RemoteFlow-MacAgent"),
                      name.hasSuffix(".command"),
                      let dlStr = asset["browser_download_url"] as? String,
                      let dlUrl = URL(string: dlStr) else { continue }
                let stem = name.replacingOccurrences(of: "RemoteFlow-MacAgent-v", with: "")
                    .replacingOccurrences(of: "RemoteFlow-MacAgent-", with: "")
                    .replacingOccurrences(of: ".command", with: "")
                let buildLabel = stem.isEmpty ? ((obj["tag_name"] as? String) ?? "latest") : stem
                return ReleaseInfo(build: buildLabel, scriptUrl: dlUrl, sha256: nil, sourceName: "GitHub Releases")
            }
        }
        return nil
    }

    private static func downloadData(url: URL, timeoutSec: TimeInterval, headers: [String: String] = [:]) -> Data? {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = timeoutSec
        cfg.timeoutIntervalForResource = timeoutSec
        let session = URLSession(configuration: cfg)
        defer { session.invalidateAndCancel() }
        var req = URLRequest(url: url, timeoutInterval: timeoutSec)
        for (k, v) in headers { req.setValue(v, forHTTPHeaderField: k) }
        let sema = DispatchSemaphore(value: 0)
        var out: Data? = nil
        session.dataTask(with: req) { data, resp, _ in
            if let http = resp as? HTTPURLResponse, (200...299).contains(http.statusCode), let d = data {
                out = d
            }
            sema.signal()
        }.resume()
        _ = sema.wait(timeout: .now() + timeoutSec + 1.0)
        return out
    }

    private static func showAlert(title: String, message: String, style: NSAlert.Style) {
        DispatchQueue.main.async {
            NSApp.activate(ignoringOtherApps: true)
            let alert = NSAlert()
            alert.alertStyle = style
            alert.messageText = title
            alert.informativeText = message
            alert.addButton(withTitle: "确定")
            alert.runModal()
        }
    }

    private static func confirmUpdate(remoteBuild: String, sourceName: String) -> Bool {
        var accepted = false
        let sema = DispatchSemaphore(value: 0)
        DispatchQueue.main.async {
            NSApp.activate(ignoringOtherApps: true)
            let alert = NSAlert()
            alert.alertStyle = .informational
            alert.messageText = "有可用更新 (v\(remoteBuild))"
            alert.informativeText = "当前版本：v\(kAgentBuild)（来源：\(sourceName)）。\n\n就地更新将自动保留现有的“屏幕录制”与“辅助功能”权限及对等直连 (P2P) 配置。是否立即更新？"
            alert.addButton(withTitle: "立即更新")
            alert.addButton(withTitle: "取消")
            accepted = (alert.runModal() == .alertFirstButtonReturn)
            sema.signal()
        }
        sema.wait()
        return accepted
    }
}

// MARK: - Mac Agent Native Cloud Sign-In (Zero-SSH P2P Provisioning & Recovery)

enum MacP2pCloudLoginManager {
    private static let lock = NSLock()
    private static var busy = false
    private static let defaultBaseUrl = "https://sync.appscloud.cn/"
    private static let defaultAppId = "com.appscloud.remoteflow"

    static func promptAndSignIn(onRestart: @escaping () -> Void) {
        lock.lock()
        if busy { lock.unlock(); return }
        busy = true
        lock.unlock()

        DispatchQueue.main.async {
            let p2pCfgPath = NSHomeDirectory() + "/Library/Application Support/RemoteFlow/mac-p2p.json"
            let existingCfg: MacP2pConfig? = {
                guard let raw = try? Data(contentsOf: URL(fileURLWithPath: p2pCfgPath)) else { return nil }
                return try? JSONDecoder().decode(MacP2pConfig.self, from: raw)
            }()

            NSApp.activate(ignoringOtherApps: true)
            let alert = NSAlert()
            alert.alertStyle = .informational
            alert.messageText = existingCfg != nil ? "重新登录 AppsCloud" : "登录 AppsCloud"
            alert.informativeText = "请输入与控制端一致的 AppsCloud 电子邮件和密码，以启用对等直连 (P2P)。密码仅在本地用于密钥派生与凭据解密，不会以明文形式传输。"
            alert.addButton(withTitle: "登录")
            alert.addButton(withTitle: "取消")

            let accessory = NSView(frame: NSRect(x: 0, y: 0, width: 340, height: 64))
            let emailLabel = NSTextField(labelWithString: "电子邮件")
            emailLabel.frame = NSRect(x: 0, y: 38, width: 64, height: 20)
            let emailField = NSTextField(frame: NSRect(x: 68, y: 36, width: 272, height: 24))
            emailField.placeholderString = "name@example.com"
            if let savedEmail = UserDefaults.standard.string(forKey: "rf.mac.cloudEmail"), !savedEmail.isEmpty {
                emailField.stringValue = savedEmail
            }
            let passLabel = NSTextField(labelWithString: "密码")
            passLabel.frame = NSRect(x: 0, y: 8, width: 64, height: 20)
            let passField = NSSecureTextField(frame: NSRect(x: 68, y: 6, width: 272, height: 24))
            passField.placeholderString = "输入密码"

            accessory.addSubview(emailLabel)
            accessory.addSubview(emailField)
            accessory.addSubview(passLabel)
            accessory.addSubview(passField)
            alert.accessoryView = accessory
            alert.layout()
            alert.window.initialFirstResponder = emailField.stringValue.isEmpty ? emailField : passField

            let resp = alert.runModal()
            let email = emailField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            let password = passField.stringValue

            guard resp == .alertFirstButtonReturn else {
                lock.lock(); busy = false; lock.unlock()
                return
            }
            guard !email.isEmpty, !password.isEmpty else {
                lock.lock(); busy = false; lock.unlock()
                showSimpleAlert(title: "需要填写凭据", message: "请输入电子邮件和密码。", style: .warning)
                return
            }

            UserDefaults.standard.set(email, forKey: "rf.mac.cloudEmail")
            DispatchQueue.global(qos: .userInitiated).async {
                defer {
                    lock.lock(); busy = false; lock.unlock()
                }
                let result = performLoginAndSave(email: email, password: password, existing: existingCfg, configPath: p2pCfgPath)
                switch result {
                case .success(let summary):
                    DispatchQueue.main.async {
                        NSApp.activate(ignoringOtherApps: true)
                        let okAlert = NSAlert()
                        okAlert.alertStyle = .informational
                        okAlert.messageText = "已登录 AppsCloud"
                        okAlert.informativeText = summary
                        okAlert.addButton(withTitle: "确定")
                        okAlert.runModal()
                        onRestart()
                    }
                case .failure(let err):
                    showSimpleAlert(title: "无法登录", message: err.message, style: .warning)
                }
            }
        }
    }

    private struct LoginError: Error {
        let message: String
    }

    private static func performLoginAndSave(
        email: String,
        password: String,
        existing: MacP2pConfig?,
        configPath: String
    ) -> Result<String, LoginError> {
        let rawBase = existing?.baseUrl.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let baseUrl = rawBase.isEmpty ? defaultBaseUrl : (rawBase.hasSuffix("/") ? rawBase : rawBase + "/")
        let appId = (existing?.appId.isEmpty == false) ? existing!.appId : defaultAppId

        let normalizedEmail = email.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard let authKey = deriveAuthKey(password: password, saltPrefix: "appscloud.auth.v1:", normalizedEmail: normalizedEmail),
              let legacyKey = deriveAuthKey(password: password, saltPrefix: "RemoteFlow/auth/v1:", normalizedEmail: normalizedEmail) else {
            return .failure(LoginError(message: "本机密钥派生失败。"))
        }

        let clientDeviceId: String
        if let exId = existing?.clientDeviceId, !exId.isEmpty {
            clientDeviceId = exId
        } else if let hw = MacHardwareIdentity.readPlatformUUID(), !hw.isEmpty {
            clientDeviceId = MacHardwareIdentity.deriveStableUuid(rawHardwareId: hw)
        } else {
            clientDeviceId = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
        }
        let hostName = macAccurateComputerName()

        guard let loginUrl = URL(string: baseUrl + "api/v1/auth/login") else {
            return .failure(LoginError(message: "云端服务地址无效：\(baseUrl)"))
        }
        let loginPayload: [String: Any] = [
            "email": email,
            "password": authKey,
            "legacyPassword": legacyKey,
            "appId": appId,
            "clientDeviceId": clientDeviceId,
            "deviceName": hostName,
            "platform": "macos",
        ]
        guard let loginBody = try? JSONSerialization.data(withJSONObject: loginPayload) else {
            return .failure(LoginError(message: "无法构造登录请求。"))
        }

        let (loginStatus, loginData) = syncHttpRequest(url: loginUrl, method: "POST", body: loginBody, bearerToken: nil, timeoutSec: 20)
        guard loginStatus == 200, let lData = loginData,
              let lJson = try? JSONSerialization.jsonObject(with: lData) as? [String: Any],
              let accessToken = lJson["accessToken"] as? String, !accessToken.isEmpty,
              let refreshToken = lJson["refreshToken"] as? String, !refreshToken.isEmpty else {
            let detail = extractApiError(loginData) ?? "HTTP \(loginStatus)"
            return .failure(LoginError(message: "身份验证失败或网络不可用（\(detail)）。请检查电子邮件和密码，然后重试。"))
        }

        guard let userId = extractJwtSubject(accessToken) ?? existing?.userId, !userId.isEmpty else {
            return .failure(LoginError(message: "未能解析账户标识。"))
        }

        // 优先直接用口令解开云端密码信封获取 32B VMK（全新未配过 SSH 的 Mac 也能直接上线！）；
        // 若用户曾改过登录口令导致信封与本地旧 VMK 不一致，但本机 mac-p2p.json 已有同一账号的有效 32B VMK，则无缝沿用。
        var resolvedVmkBase64: String? = nil
        var resolvedKeyVersion: Int = existing?.keyVersion ?? 1

        if let envUrl = URL(string: baseUrl + "api/v1/vault/envelope/password") {
            let (envStatus, envData) = syncHttpRequest(url: envUrl, method: "GET", body: nil, bearerToken: accessToken, timeoutSec: 15)
            if envStatus == 200, let eData = envData,
               let envJson = try? JSONSerialization.jsonObject(with: eData) as? [String: Any],
               let wrappedStr = envJson["wrappedKey"] as? String, let wrapped = Data(base64Encoded: wrappedStr),
               let nonceStr = envJson["nonce"] as? String, let nonce = Data(base64Encoded: nonceStr),
               let saltStr = envJson["salt"] as? String, let salt = Data(base64Encoded: saltStr) {
                let iters = (envJson["iterations"] as? Int) ?? 600_000
                let kv = (envJson["keyVersion"] as? Int) ?? 1
                if let vmk = unwrapVaultEnvelope(password: password, wrappedKey: wrapped, nonce: nonce, salt: salt, iterations: iters) {
                    resolvedVmkBase64 = vmk.base64EncodedString()
                    resolvedKeyVersion = kv
                }
            }
        }

        if resolvedVmkBase64 == nil,
           let ex = existing,
           ex.userId.caseInsensitiveCompare(userId) == .orderedSame,
           let exVmk = Data(base64Encoded: ex.vmkBase64),
           exVmk.count == 32 {
            resolvedVmkBase64 = ex.vmkBase64
            resolvedKeyVersion = ex.keyVersion
        }

        guard let finalVmk = resolvedVmkBase64 else {
            return .failure(LoginError(message: "账户身份已验证，但未能解密加密保管库密钥。请确认已在控制端初始化云同步，或使用正确的保管库主密码。"))
        }

        let newCfg = MacP2pConfig(
            enabled: true,
            baseUrl: baseUrl,
            userId: userId,
            appId: appId,
            keyVersion: resolvedKeyVersion,
            clientDeviceId: clientDeviceId,
            refreshToken: refreshToken,
            vmkBase64: finalVmk,
            allowMacStream: existing?.allowMacStream ?? true,
            allowVnc: existing?.allowVnc ?? true,
            allowSsh: existing?.allowSsh ?? true,
            customStunServers: existing?.customStunServers
        )
        guard let encoded = try? JSONEncoder().encode(newCfg) else {
            return .failure(LoginError(message: "序列化 P2P 配置失败。"))
        }
        let tmpPath = configPath + ".tmp"
        guard FileManager.default.createFile(atPath: tmpPath, contents: encoded, attributes: [.posixPermissions: 0o600]),
              rename(tmpPath, configPath) == 0 else {
            try? FileManager.default.removeItem(atPath: tmpPath)
            return .failure(LoginError(message: "写入 \(configPath) 失败。"))
        }

        let code = MacHardwareIdentity.formatDeviceCode(deviceId: clientDeviceId)
        return .success("设备“\(hostName)”（设备识别码：\(code)）的凭据已更新。轻代理将在重新启动后自动连接协调服务。")
    }

    private static func pbkdf2Sha256(password: String, salt: Data, iterations: Int, keyLength: Int = 32) -> Data? {
        let passData = Data(password.utf8)
        guard !passData.isEmpty, !salt.isEmpty else { return nil }
        var derived = Data(count: keyLength)
        let status = derived.withUnsafeMutableBytes { derivedBuf -> Int32 in
            guard let derivedPtr = derivedBuf.baseAddress?.assumingMemoryBound(to: UInt8.self) else {
                return Int32(kCCParamError)
            }
            return salt.withUnsafeBytes { saltBuf -> Int32 in
                let saltPtr = saltBuf.baseAddress?.assumingMemoryBound(to: UInt8.self)
                return passData.withUnsafeBytes { passBuf -> Int32 in
                    let passPtr = passBuf.baseAddress?.assumingMemoryBound(to: Int8.self)
                    return CCKeyDerivationPBKDF(
                        CCPBKDFAlgorithm(kCCPBKDF2),
                        passPtr, passData.count,
                        saltPtr, salt.count,
                        CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256),
                        UInt32(max(1, iterations)),
                        derivedPtr, keyLength
                    )
                }
            }
        }
        return status == Int32(kCCSuccess) ? derived : nil
    }

    private static func deriveAuthKey(password: String, saltPrefix: String, normalizedEmail: String) -> String? {
        let salt = Data((saltPrefix + normalizedEmail).utf8)
        return pbkdf2Sha256(password: password, salt: salt, iterations: 600_000, keyLength: 32)?.base64EncodedString()
    }

    private static func unwrapVaultEnvelope(password: String, wrappedKey: Data, nonce: Data, salt: Data, iterations: Int) -> Data? {
        guard wrappedKey.count > 16, nonce.count == 12,
              let kek = pbkdf2Sha256(password: password, salt: salt, iterations: iterations > 0 ? iterations : 600_000, keyLength: 32) else {
            return nil
        }
        let ct = wrappedKey.prefix(wrappedKey.count - 16)
        let tag = wrappedKey.suffix(16)
        guard let gcmNonce = try? AES.GCM.Nonce(data: nonce),
              let box = try? AES.GCM.SealedBox(nonce: gcmNonce, ciphertext: ct, tag: tag),
              let plain = try? AES.GCM.open(box, using: SymmetricKey(data: kek)),
              plain.count == 32 else {
            return nil
        }
        return plain
    }

    private static func extractJwtSubject(_ jwt: String) -> String? {
        let parts = jwt.split(separator: ".")
        guard parts.count >= 2 else { return nil }
        var b64 = String(parts[1])
            .replacingOccurrences(of: "-", with: "+")
            .replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64.append("=") }
        guard let data = Data(base64Encoded: b64),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let sub = obj["sub"] as? String, !sub.isEmpty else { return nil }
        return sub
    }

    private static func extractApiError(_ data: Data?) -> String? {
        guard let d = data, let obj = try? JSONSerialization.jsonObject(with: d) as? [String: Any] else { return nil }
        if let detail = obj["detail"] as? String, !detail.isEmpty { return detail }
        if let title = obj["title"] as? String, !title.isEmpty { return title }
        if let msg = obj["message"] as? String, !msg.isEmpty { return msg }
        return nil
    }

    private static func syncHttpRequest(url: URL, method: String, body: Data?, bearerToken: String?, timeoutSec: TimeInterval) -> (Int, Data?) {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = timeoutSec
        cfg.timeoutIntervalForResource = timeoutSec
        let session = URLSession(configuration: cfg)
        defer { session.invalidateAndCancel() }

        var req = URLRequest(url: url, timeoutInterval: timeoutSec)
        req.httpMethod = method
        if let body = body {
            req.httpBody = body
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        if let tok = bearerToken {
            req.setValue("Bearer \(tok)", forHTTPHeaderField: "Authorization")
        }

        let sema = DispatchSemaphore(value: 0)
        var status = 0
        var respData: Data? = nil
        session.dataTask(with: req) { data, resp, _ in
            status = (resp as? HTTPURLResponse)?.statusCode ?? 0
            respData = data
            sema.signal()
        }.resume()
        _ = sema.wait(timeout: .now() + timeoutSec + 1.0)
        return (status, respData)
    }

    private static func showSimpleAlert(title: String, message: String, style: NSAlert.Style) {
        DispatchQueue.main.async {
            NSApp.activate(ignoringOtherApps: true)
            let alert = NSAlert()
            alert.alertStyle = style
            alert.messageText = title
            alert.informativeText = message
            alert.addButton(withTitle: "确定")
            alert.runModal()
        }
    }
}

// MARK: - TLS Server Bootstrap

func loadTlsIdentity(p12Path: String, password: String) -> sec_identity_t? {
    guard let p12Data = try? Data(contentsOf: URL(fileURLWithPath: p12Path)) else { return nil }
    let options: [String: Any] = [kSecImportExportPassphrase as String: password]
    var items: CFArray?
    let status = SecPKCS12Import(p12Data as CFData, options as CFDictionary, &items)
    guard status == errSecSuccess,
          let list = items as? [[String: Any]],
          let first = list.first,
          let secIdentity = first[kSecImportItemIdentity as String] else { return nil }
    return sec_identity_create(secIdentity as! SecIdentity)
}

func runMain() {
    // 提升 macOS LaunchAgent 默认 256 的文件描述符软上限至 8192，避免双对称 NAT 并发打洞时触达 EMFILE 影响信令/SSE。
    var rl = rlimit()
    if getrlimit(RLIMIT_NOFILE, &rl) == 0 {
        let target: rlim_t = 8192
        let nextCur = min(rl.rlim_max, target)
        if rl.rlim_cur < nextCur {
            rl.rlim_cur = nextCur
            _ = setrlimit(RLIMIT_NOFILE, &rl)
        }
    }

    let args = CommandLine.arguments
    if args.contains("--status") {
        let screenOk = CGPreflightScreenCaptureAccess() ? 1 : 0
        let accessOk = AXIsProcessTrusted() ? 1 : 0
        let p2pCfgPath = NSHomeDirectory() + "/Library/Application Support/RemoteFlow/mac-p2p.json"
        let p2pConfigured = FileManager.default.fileExists(atPath: p2pCfgPath) ? 1 : 0
        let rawUuid = MacHardwareIdentity.readPlatformUUID() ?? ""
        let derivedId = rawUuid.isEmpty ? "" : MacHardwareIdentity.deriveStableUuid(rawHardwareId: rawUuid)
        let code = derivedId.isEmpty ? "" : MacHardwareIdentity.formatDeviceCode(deviceId: derivedId)
        let hostName = macAccurateComputerName()
        print("screen=\(screenOk)")
        print("access=\(accessOk)")
        print("p2p=\(p2pConfigured)")
        print("agentBuild=\(kAgentBuild)")
        print("deviceId=\(derivedId)")
        print("deviceCode=\(code)")
        print("hostName=\(hostName)")
        exit(0)
    }

    if args.contains("--p2p-device-id") {
        let rawUuid = MacHardwareIdentity.readPlatformUUID() ?? ""
        let derivedId = rawUuid.isEmpty ? "" : MacHardwareIdentity.deriveStableUuid(rawHardwareId: rawUuid)
        let code = derivedId.isEmpty ? "" : MacHardwareIdentity.formatDeviceCode(deviceId: derivedId)
        let hostName = macAccurateComputerName()
        print("deviceId=\(derivedId)")
        print("deviceCode=\(code)")
        print("hostName=\(hostName)")
        exit(0)
    }

    if let idx = args.firstIndex(of: "--request-perm") {
        let kind = (idx + 1 < args.count) ? args[idx + 1] : "screen"
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        app.activate(ignoringOtherApps: true)
        DispatchQueue.main.async {
            if !CGPreflightScreenCaptureAccess() {
                _ = CGRequestScreenCaptureAccess()
                if #available(macOS 13.0, *) {
                    SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { _, _ in }
                }
            }
            if !AXIsProcessTrusted() {
                let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
                _ = AXIsProcessTrustedWithOptions(opts)
            }
            let urlStr = kind == "access"
                ? "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"
                : "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"
            if let url = URL(string: urlStr) {
                NSWorkspace.shared.open(url)
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + 3.0) {
                exit(0)
            }
        }
        app.run()
        exit(0)
    }

    let configPath = args.count >= 3 && args[1] == "--config"
        ? args[2]
        : (NSHomeDirectory() + "/Library/Application Support/RemoteFlow/mac-stream.json")

    guard let raw = try? Data(contentsOf: URL(fileURLWithPath: configPath)),
          let cfg = try? JSONDecoder().decode(AgentConfig.self, from: raw) else {
        fputs("Failed to read config: \(configPath)\n", stderr)
        exit(2)
    }

    guard let identity = loadTlsIdentity(p12Path: cfg.pkcs12Path, password: cfg.pkcs12Password) else {
        fputs("Failed to load TLS PKCS12 identity\n", stderr)
        exit(3)
    }

    let tlsOptions = NWProtocolTLS.Options()
    sec_protocol_options_set_local_identity(tlsOptions.securityProtocolOptions, identity)
    sec_protocol_options_set_min_tls_protocol_version(tlsOptions.securityProtocolOptions, .TLSv12)

    let tcpOptions = NWProtocolTCP.Options()
    tcpOptions.noDelay = true
    tcpOptions.enableKeepalive = true
    tcpOptions.keepaliveIdle = 15

    let params = NWParameters(tls: tlsOptions, tcp: tcpOptions)
    guard let port = NWEndpoint.Port(rawValue: cfg.listenPort),
          let listener = try? NWListener(using: params, on: port) else {
        fputs("Failed to bind TLS listener on port \(cfg.listenPort)\n", stderr)
        exit(4)
    }

    let udpTransport = LanUdpVideoTransport(port: cfg.listenPort)
    var activeSession: StreamClientSession?
    var pendingSessions: [ObjectIdentifier: StreamClientSession] = [:]
    let serverQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.server")

    listener.newConnectionHandler = { conn in
        if #available(macOS 13.0, *) {
            let session = StreamClientSession(
                connection: conn,
                config: cfg,
                udpTransport: udpTransport,
                onAuthenticated: { authed in
                    serverQueue.async {
                        pendingSessions.removeValue(forKey: ObjectIdentifier(authed))
                        if let prev = activeSession, prev !== authed {
                            prev.notifyTakenOverAndStop("另一台设备已接管此 Mac 高速画面会话，当前会话已断开。")
                        }
                        activeSession = authed
                    }
                },
                onClosed: { closedSession in
                    serverQueue.async {
                        pendingSessions.removeValue(forKey: ObjectIdentifier(closedSession))
                        if activeSession === closedSession {
                            activeSession = nil
                        }
                    }
                }
            )
            pendingSessions[ObjectIdentifier(session)] = session
            session.start()
        } else {
            conn.cancel()
        }
    }

    listener.stateUpdateHandler = { state in
        if case .failed(let err) = state {
            fputs("Listener failed: \(err)\n", stderr)
            exit(5)
        }
    }

    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    let logPath = NSHomeDirectory() + "/Library/Application Support/RemoteFlow/mac-stream.log"
    let p2pConfigPath = NSHomeDirectory() + "/Library/Application Support/RemoteFlow/mac-p2p.json"
    let p2pCoordinator = MacP2pHostCoordinator(configPath: p2pConfigPath, listenPort: cfg.listenPort)
    p2pCoordinator?.start()

    // 响应 launchctl bootout / SIGTERM，确保退出前向协调服发下线通知（不留假在线）。
    signal(SIGTERM, SIG_IGN)
    let sigTermSrc = DispatchSource.makeSignalSource(signal: SIGTERM, queue: DispatchQueue.global())
    sigTermSrc.setEventHandler {
        activeSession?.stop()
        p2pCoordinator?.stop()
        _ = MacAdaptiveDisplayManager.shared.restore(owner: UUID(), force: true)
        MacVirtualMicSink.restoreDefaultInputOnExit()
        exit(0)
    }
    sigTermSrc.resume()

    let statusBar = StatusBarController(
        listenPort: cfg.listenPort,
        logPath: logPath,
        getLiveSummary: {
            if let p2pSum = p2pCoordinator?.activeSessionSummary {
                return p2pSum
            }
            if #available(macOS 13.0, *), let s = activeSession, s.isActive {
                return s.liveStatusSummary
            }
            return nil
        },
        getP2pStatus: {
            p2pCoordinator?.statusText
        },
        onRestart: {
            activeSession?.stop()
            p2pCoordinator?.stop()
            _ = MacAdaptiveDisplayManager.shared.restore(owner: UUID(), force: true)
            MacVirtualMicSink.restoreDefaultInputOnExit()
            performMacAgentSelfRestart()
        },
        onStop: {
            activeSession?.stop()
            p2pCoordinator?.stop()
            _ = MacAdaptiveDisplayManager.shared.restore(owner: UUID(), force: true)
            MacVirtualMicSink.restoreDefaultInputOnExit()
            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: "/bin/launchctl")
            proc.arguments = ["bootout", "gui/\(getuid())/cn.remoteflow.mac-agent"]
            _ = try? proc.run()
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.25) { exit(0) }
        }
    )
    _ = statusBar
    _ = sigTermSrc
    listener.start(queue: serverQueue)
    app.run()
}

/// 无论轻代理是由 launchd 拉起还是由用户手动双击启动，执行自重启时均保证先等待旧进程退出，
/// 再检测 launchd KeepAlive 是否已自动拉起（用 pgrep -x 精确匹配二进制名，绝不误匹配 /bin/sh 自身），
/// 未拉起时依次尝试 launchctl 与 `/usr/bin/open -n -g` 兜底，彻底杜绝「点重启后消失」。
func performMacAgentSelfRestart() {
    let pid = getpid()
    let uid = getuid()
    let plistPath = NSHomeDirectory() + "/Library/LaunchAgents/cn.remoteflow.mac-agent.plist"
    let bundlePath = Bundle.main.bundlePath
    let privateDir = (NSTemporaryDirectory() as NSString).appendingPathComponent("RemoteFlowRestart")
    try? FileManager.default.createDirectory(atPath: privateDir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
    let helperPath = (privateDir as NSString).appendingPathComponent("rf-mac-agent-restart-\(UUID().uuidString).sh")
    let script = """
    #!/bin/sh
    trap '' HUP
    old_pid="$1"; uid="$2"; plist="$3"; app="$4"
    for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15; do
      kill -0 "$old_pid" 2>/dev/null || break
      sleep 0.1
    done
    sleep 0.5
    if ! pgrep -x RemoteFlowAgent >/dev/null 2>&1; then
      launchctl enable "gui/$uid/cn.remoteflow.mac-agent" >/dev/null 2>&1 || true
      if launchctl print "gui/$uid/cn.remoteflow.mac-agent" >/dev/null 2>&1; then
        launchctl kickstart -k "gui/$uid/cn.remoteflow.mac-agent" >/dev/null 2>&1 || true
      elif [ -f "$plist" ]; then
        launchctl bootstrap "gui/$uid" "$plist" >/dev/null 2>&1 || launchctl load -w "$plist" >/dev/null 2>&1 || true
        launchctl kickstart -k "gui/$uid/cn.remoteflow.mac-agent" >/dev/null 2>&1 || true
      fi
      sleep 0.8
    fi
    if ! pgrep -x RemoteFlowAgent >/dev/null 2>&1; then
      if [ -d "$app" ]; then
        /usr/bin/open -n -g "$app" >/dev/null 2>&1 || true
      fi
    fi
    rm -f "$0"
    """
    try? script.write(toFile: helperPath, atomically: true, encoding: .utf8)
    chmod(helperPath, 0o700)
    let proc = Process()
    proc.executableURL = URL(fileURLWithPath: "/bin/sh")
    proc.arguments = [helperPath, "\(pid)", "\(uid)", plistPath, bundlePath]
    proc.standardInput = FileHandle.nullDevice
    proc.standardOutput = FileHandle.nullDevice
    proc.standardError = FileHandle.nullDevice
    _ = try? proc.run()
    DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) {
        exit(0)
    }
}

runMain()
