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
}

struct AgentConfig: Codable {
    var listenPort: UInt16
    var authToken: String
    var pkcs12Path: String
    var pkcs12Password: String
}

let kAgentVersion = "0.2.0"
let kAgentBuild = "0.2.0-r15"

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

    init?(port: UInt16) {
        let s = socket(AF_INET, SOCK_DGRAM, 0)
        guard s >= 0 else { return nil }
        var reuse: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &reuse, socklen_t(MemoryLayout<Int32>.size))
        var sndBuf: Int32 = 2 * 1024 * 1024
        setsockopt(s, SOL_SOCKET, SO_SNDBUF, &sndBuf, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 256 * 1024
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
        src.resume()
        self.readSource = src
    }

    deinit {
        readSource?.cancel()
        close(fd)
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
        var buf = [UInt8](repeating: 0, count: 2048)
        while true {
            var from = sockaddr_in()
            var fromLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(fd, &buf, buf.count, 0, $0, &fromLen)
                }
            }
            if n <= 0 { break }
            guard n >= 33 else { continue } // 4 sid + 12 nonce + >=1 ct + 16 tag
            let pkt = Data(buf[0..<n])
            var sidBE: UInt32 = 0
            _ = withUnsafeMutableBytes(of: &sidBE) { pkt.copyBytes(to: $0, from: 0..<4) }
            let sid = UInt32(bigEndian: sidBE)

            stateLock.lock()
            let expectedSid = activeSessionId
            let keyOpt = activeKey
            let ctrlCb = onControlPacket
            stateLock.unlock()

            guard sid == expectedSid, let key = keyOpt else { continue }
            let aad = pkt.subdata(in: 0..<4)
            let nonceData = pkt.subdata(in: 4..<16)
            let ct = pkt.subdata(in: 16..<(n - 16))
            let tag = pkt.subdata(in: (n - 16)..<n)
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
        let fid = frameSeq
        frameSeq &+= 1
        stateLock.unlock()

        // 投递到独立高优先级 UDP 发送队列，立刻释放 VideoToolbox 硬件编码回调线程。
        sendQueue.async { [weak self] in
            guard let self = self else { return }
            let flags: UInt8 = (isKey ? 1 : 0) | (isHevc ? 2 : 0)
            var maxActualLen = 0
            var xorLen: UInt16 = 0
            var parity = [UInt8](repeating: 0, count: maxShard)

            for idx in 0..<count {
                let start = idx * maxShard
                let end = min(start + maxShard, payload.count)
                let len = end - start
                if len > maxActualLen { maxActualLen = len }
                xorLen ^= UInt16(len)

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
                    for i in 0..<len { parity[i] ^= ptr[i] }
                }
                self.sendEncrypted(sessionId: sessionId, key: key, to: peer, plaintext: plain)
                // 大帧（如 Retina 关键帧）每 12 包微节拍 120us，防止 Wi-Fi 路由器瞬时队列尾丢包。
                if count > 20 && (idx % 12) == 11 {
                    usleep(120)
                }
            }

            // 追加 1 个 XOR 奇偶校验 FEC 分片：Wi-Fi 偶发单包丢失可直接 0 重传恢复！
            var fec = Data(capacity: 20 + maxActualLen)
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
            var xlenBE = xorLen.bigEndian
            withUnsafeBytes(of: &xlenBE) { fec.append(contentsOf: $0) }
            fec.append(contentsOf: parity[0..<maxActualLen])
            self.sendEncrypted(sessionId: sessionId, key: key, to: peer, plaintext: fec)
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
    private var forceNextKeyframe = true
    private let encodeLock = NSLock()
    private var encodingInFlight = 0
    private var lastEncodeStartNs: UInt64 = 0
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

    func configure(width: Int, height: Int, fps: Int, bitrateKbps: Int, preferHevc: Bool = false) {
        let evenW = Int32(max(320, width & ~1))
        let evenH = Int32(max(240, height & ~1))
        let clampedFps = Int32(max(10, min(60, fps)))
        let targetBps = Int32(max(800_000, min(40_000_000, bitrateKbps * 1000)))

        if session != nil && self.width == evenW && self.height == evenH && self.activeHevc == preferHevc {
            self.fps = clampedFps
            self.bitrateBps = targetBps
            applyBitrate(targetBps, fps: clampedFps)
            forceNextKeyframe = true
            return
        }

        invalidate()
        self.width = evenW
        self.height = evenH
        self.fps = clampedFps
        self.bitrateBps = targetBps

        #if arch(arm64)
        let allowHevc = preferHevc
        #else
        // Intel Mac 上 HEVC 极易静默回退到 CPU 软编（实测 850~1100ms/帧），强制走 Intel QuickSync 硬件 H.264（3~10ms/帧）。
        let allowHevc = false
        #endif

        // 严格优先要求真实硬件编码器（RequireHardwareAcceleratedVideoEncoder），绝不让 HEVC 静默落回 CPU 软编！
        var attempts: [(CMVideoCodecType, Bool, [CFString: Any], Bool)] = []
        if allowHevc {
            attempts.append((kCMVideoCodecType_HEVC, true, [
                kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true,
                kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true
            ], true))
            attempts.append((kCMVideoCodecType_HEVC, true, [
                kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true
            ], true))
        }
        attempts.append((kCMVideoCodecType_H264, false, [
            kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true,
            kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true
        ], true))
        attempts.append((kCMVideoCodecType_H264, false, [
            kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true
        ], true))
        // 仅在无硬件编码器的虚拟机等极端环境下兜底软编 H.264（永不软编 HEVC）。
        attempts.append((kCMVideoCodecType_H264, false, [
            kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder: true
        ], false))

        var createdSession: VTCompressionSession?
        var chosenHevc = false
        var chosenHw = false

        for (codecType, isHevcCandidate, spec, requireHw) in attempts {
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
                var hwFlag: CFTypeRef?
                let isActuallyHw = (VTSessionCopyProperty(valid, key: kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder, allocator: kCFAllocatorDefault, valueOut: &hwFlag) == noErr)
                    && ((hwFlag as? Bool) == true)
                if requireHw && !isActuallyHw {
                    VTCompressionSessionInvalidate(valid)
                    continue
                }
                createdSession = valid
                chosenHevc = isHevcCandidate
                chosenHw = isActuallyHw
                break
            }
        }

        guard let s = createdSession else { return }
        self.activeHevc = chosenHevc
        self.usingHardwareEncoder = chosenHw

        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanTrue)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
        // 先尝试 MaxFrameDelayCount = 0（零缓冲立即吐帧）；若硬件编码器不支持 0，显式回退为 1（防止退回默认无限缓冲）。
        if VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxFrameDelayCount, value: 0 as CFNumber) != noErr {
            VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxFrameDelayCount, value: 1 as CFNumber)
        }
        // 使用 High Profile + CABAC 与高质量底线（0.82），彻底消除画面突变时先糊几帧再变清的码控呼吸感。
        if chosenHevc {
            VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_HEVC_Main_AutoLevel)
        } else {
            if VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_High_AutoLevel) != noErr {
                VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_Main_AutoLevel)
            }
            VTSessionSetProperty(s, key: kVTCompressionPropertyKey_H264EntropyMode, value: kVTH264EntropyMode_CABAC)
        }
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_Quality, value: 0.78 as CFNumber)
        // 纯代数 vImage BGRA→NV12 (BT.709 16..235) + 纯 BT.709 元数据，与 Windows MediaFoundation 完全一致，
        // 彻底绕开 Apple ColorSync sRGB↔BT.709 伽马提亮（消除局部无损 PNG 补丁与视频背景的明度框色差）。
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ColorPrimaries, value: kCVImageBufferColorPrimaries_ITU_R_709_2)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_TransferFunction, value: kCVImageBufferTransferFunction_ITU_R_709_2)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_YCbCrMatrix, value: kCVImageBufferYCbCrMatrix_ITU_R_709_2)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameInterval, value: (clampedFps * 10) as CFNumber)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, value: 10.0 as CFNumber)
        self.session = s
        setupNv12Converter(width: Int(evenW), height: Int(evenH))
        applyBitrate(targetBps, fps: clampedFps)
        VTCompressionSessionPrepareToEncodeFrames(s)
        forceNextKeyframe = true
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
        var permuteMap: [UInt8] = [3, 2, 1, 0] // BGRA [B,G,R,A] -> ARGB [A,R,G,B]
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
        forceNextKeyframe = true
    }

    func updateBitrate(bitrateKbps: Int) {
        let bps = Int32(max(800_000, min(40_000_000, bitrateKbps * 1000)))
        if abs(bps - bitrateBps) >= 300_000 {
            bitrateBps = bps
            applyBitrate(bps, fps: fps)
        }
    }

    private func applyBitrate(_ bps: Int32, fps: Int32) {
        guard let s = session else { return }
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: fps as CFNumber)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AverageBitRate, value: bps as CFNumber)
        // 不再设置严苛的 DataRateLimits，避免 Intel QuickSync 硬件编码器在画面突变时被卡喉掉帧。
    }

    private func decrementInFlight() {
        encodeLock.lock()
        encodingInFlight = max(0, encodingInFlight - 1)
        encodeLock.unlock()
    }

    func encode(pixelBuffer: CVPixelBuffer, pts: CMTime) -> Bool {
        guard let s = session else { return false }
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
        encodingInFlight += 1
        lastEncodeStartNs = nowNs
        encodeLock.unlock()

        var props: CFDictionary? = nil
        if forceNextKeyframe {
            forceNextKeyframe = false
            props = [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary
        }
        let startRef = UnsafeMutableRawPointer(bitPattern: UInt(truncatingIfNeeded: nowMicros()))
        let encodeBuffer = convertBgraToNv12Bt709(pixelBuffer) ?? pixelBuffer
        let st = VTCompressionSessionEncodeFrame(s, imageBuffer: encodeBuffer, presentationTimeStamp: pts, duration: .invalid, frameProperties: props, sourceFrameRefcon: startRef, infoFlagsOut: nil)
        if st != noErr {
            decrementInFlight()
            return false
        }
        return true
    }

    func invalidate() {
        if let s = session {
            VTCompressionSessionInvalidate(s)
            session = nil
        }
        nv12Pool = nil
        yuvConvReady = false
        encodeLock.lock()
        encodingInFlight = 0
        encodeLock.unlock()
    }

    private func handleEncodedSample(_ sampleBuffer: CMSampleBuffer, startUs: Int64) {
        guard CMSampleBufferDataIsReady(sampleBuffer),
              let dataBuffer = CMSampleBufferGetDataBuffer(sampleBuffer) else { return }

        var isKey = false
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[CFString: Any]],
           let first = attachments.first {
            let notSync = (first[kCMSampleAttachmentKey_NotSync] as? Bool) ?? false
            isKey = !notSync
        }

        var annexB = Data()
        let startCode: [UInt8] = [0x00, 0x00, 0x00, 0x01]

        if isKey, let formatDesc = CMSampleBufferGetFormatDescription(sampleBuffer) {
            var paramCount: Int = 0
            if activeHevc {
                CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(formatDesc, parameterSetIndex: 0, parameterSetPointerOut: nil, parameterSetSizeOut: nil, parameterSetCountOut: &paramCount, nalUnitHeaderLengthOut: nil)
                for idx in 0..<paramCount {
                    var ptr: UnsafePointer<UInt8>?
                    var size: Int = 0
                    if CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(formatDesc, parameterSetIndex: idx, parameterSetPointerOut: &ptr, parameterSetSizeOut: &size, parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr,
                       let p = ptr, size > 0 {
                        annexB.append(contentsOf: startCode)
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
                        annexB.append(contentsOf: startCode)
                        annexB.append(p, count: size)
                    }
                }
            }
        }

        var totalLen: Int = 0
        var rawPtr: UnsafeMutablePointer<Int8>?
        guard CMBlockBufferGetDataPointer(dataBuffer, atOffset: 0, lengthAtOffsetOut: nil, totalLengthOut: &totalLen, dataPointerOut: &rawPtr) == noErr,
              let basePtr = rawPtr else { return }

        var offset = 0
        while offset + 4 <= totalLen {
            var naluLenBE: UInt32 = 0
            memcpy(&naluLenBE, basePtr.advanced(by: offset), 4)
            let naluLen = Int(UInt32(bigEndian: naluLenBE))
            offset += 4
            guard naluLen > 0, offset + naluLen <= totalLen else { break }
            annexB.append(contentsOf: startCode)
            basePtr.advanced(by: offset).withMemoryRebound(to: UInt8.self, capacity: naluLen) { u8 in
                annexB.append(u8, count: naluLen)
            }
            offset += naluLen
        }

        if !annexB.isEmpty {
            let nowUs = nowMicros()
            let encUs = (startUs > 0 && nowUs >= startUs && (nowUs - startUs) < 5_000_000) ? (nowUs - startUs) : 0
            onEncoded(isKey, activeHevc, nowUs, encUs, annexB)
        }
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
    private var encoder: H264Encoder?
    private var preferHevc = false
    private var udpSessionId: UInt32 = 0
    private var udpKeyBase64: String?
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
    private var inFlightFrames = 0
    private var needRecoveryIdr = false
    private var dropUntilKeyframe = false
    private var sentFramesInWindow = 0
    private var sentBytesInWindow = 0
    private var droppedFramesInWindow = 0
    private var encodeUsSumInWindow: Int64 = 0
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

    // 统一 CGEventSource（零本地抑制延迟）+ 鼠标移动最新坐标合并（Move Coalescing）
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
    private let audioQueue = DispatchQueue(label: "cn.remoteflow.mac-agent.audio", qos: .userInteractive)
    private let fileReceiver = MacHostFileReceiver()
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
            self.latestPixelBuffer = nil
            if let s = self.stream {
                s.stopCapture { _ in }
                self.stream = nil
            }
            self.encoder?.invalidate()
            self.encoder = nil
            self.fileReceiver.disposeAll()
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
        if hello.lanUdp == true, let udp = udpTransport {
            let reg = udp.registerSession { [weak self] ctrlPayload in
                guard let self = self, !self.closed else { return }
                self.handleControl(ctrlPayload)
            }
            udpSessionId = reg.sessionId
            udpKeyBase64 = reg.keyBase64
        }
        applyQualityPreset(currentQuality, requestedFps: hello.fps, requestedBitrate: hello.bitrateKbps)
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

    private func applyQualityPreset(_ quality: String, requestedFps: Int? = nil, requestedBitrate: Int? = nil) {
        let isLan = (udpSessionId != 0)
        switch quality {
        case "smooth":
            currentFps = requestedFps ?? 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 8000 : 5000)
        case "retina":
            #if arch(arm64)
            currentFps = requestedFps ?? 60
            #else
            // Intel Mac 在 2880×1800 Retina 下按 35fps 分配码率预算，每帧获得 2.5 倍以上比特数，切窗口/滚屏首帧即锐利不糊。
            currentFps = requestedFps ?? 35
            #endif
            baseBitrateKbps = requestedBitrate ?? (isLan ? 28000 : 18000)
        default:
            currentFps = requestedFps ?? 60
            baseBitrateKbps = requestedBitrate ?? (isLan ? 16000 : 10000)
        }
        adaptiveBitrateKbps = baseBitrateKbps
    }

    private func computeCaptureDimensions(logicalW: Int, logicalH: Int, scale: Double) -> (Int, Int) {
        let nativeW = Int(Double(logicalW) * scale)
        let nativeH = Int(Double(logicalH) * scale)
        var targetW: Int
        var targetH: Int
        let qualityMaxW: Int
        switch currentQuality {
        case "smooth": qualityMaxW = min(logicalW, 1440)
        case "retina": qualityMaxW = min(nativeW, 3840)
        default: qualityMaxW = min(nativeW, 1920)
        }

        if nativeW <= qualityMaxW {
            targetW = nativeW
            targetH = nativeH
        } else {
            let ratio = Double(qualityMaxW) / Double(nativeW)
            targetW = Int(Double(nativeW) * ratio)
            targetH = Int(Double(nativeH) * ratio)
        }

        // 仅在非“超清原画”档位且客户端窗口明显偏小时才按视口缩编；“超清原画”始终保持原生 Retina 像素锐度。
        if currentQuality != "retina" && viewportMaxW >= 960 && viewportMaxH >= 540 {
            let capW = Double(viewportMaxW) * 1.05
            let capH = Double(viewportMaxH) * 1.05
            let vpRatio = min(1.0, capW / Double(max(1, targetW)), capH / Double(max(1, targetH)))
            if vpRatio < 0.88 {
                targetW = Int(Double(targetW) * vpRatio)
                targetH = Int(Double(targetH) * vpRatio)
            }
        }

        // 宽度 16 像素对齐、高度 2 像素对齐，避免奇数宏块裁剪触发 Windows D3D11/NVDEC 解码错误。
        let alignedW = max(320, (targetW + 8) & ~15)
        let alignedH = max(240, Int((Double(alignedW) * Double(nativeH) / Double(max(1, nativeW))).rounded()) & ~1)
        return (min(nativeW, alignedW) & ~1, min(nativeH, alignedH) & ~1)
    }

    private func startCaptureAndReplyHello() {
        let accessOk = AXIsProcessTrusted()

        // macOS 15 Sequoia 下 CGPreflightScreenCaptureAccess() 已被标记为废弃，后台代理常误报 false；
        // 直接以 ScreenCaptureKit 的 SCShareableContent + startCapture 实际结果为准。
        SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: true) { [weak self] content, error in
            guard let self = self, !self.closed else { return }
            guard error == nil, let displays = content?.displays, !displays.isEmpty else {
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
                }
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
                self?.sendVideoFrame(isKey: isKey, isHevc: isHevc, tsUs: tsUs, encUs: encUs, annexB: annexB)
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
            // 画面不含硬件光标：客户端保留 0ms 原生光标并按需同步形状，消除延迟与静置移动鼠标时的多余编码。
            scCfg.showsCursor = false
            // queueDepth = 5：避免 latestPixelBuffer 钉住 1 帧 IOSurface 时采集池饥饿掉帧（原 queueDepth=2 仅剩 1 块可用缓冲）。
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
                    if capErr != nil {
                        self.stream = nil
                    }
                    let resp = ServerHello(
                        ok: true,
                        error: capErr?.localizedDescription,
                        agentVersion: kAgentVersion,
                        agentBuild: kAgentBuild,
                        width: Int(self.displayBounds.width),
                        height: Int(self.displayBounds.height),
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
                    }
                    self.startTimers()
                }
                self.stream = scStream
            } catch {
                self.sendErrorHello("启动 ScreenCaptureKit 失败：\(error.localizedDescription)")
            }
        }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        if type == .audio {
            guard !closed, audioEnabled else { return }
            audioEncoder.ingestSampleBuffer(sampleBuffer) { [weak self] pkt in
                guard let self = self, !self.closed, self.audioEnabled else { return }
                self.sendRaw(makePacket(type: .audioFrame, timestampUs: nowMicros(), payload: pkt))
            }
            return
        }
        guard type == .screen, !closed, CMSampleBufferDataIsReady(sampleBuffer),
              let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }

        let nowNs = DispatchTime.now().uptimeNanoseconds
        inFlightLock.lock()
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
        // 仅在连续动态（200ms 内 >= 2 帧变化）时清空无损补丁层露出实时视频，且同步置位 patchResetAll=true，
        // 防止单次弹出菜单先清全屏又只补回 2×2 菜单孤岛块而出现“框框包住菜单”。
        let needClearPatch = patchVisibleOnClient && recentDirtyCount >= 2
        if needClearPatch {
            patchVisibleOnClient = false
            patchResetAll = true
        }
        let backlog = inFlightFrames
        let wantIdr = needRecoveryIdr
        if backlog >= 8 {
            droppedFramesInWindow += 1
            needRecoveryIdr = true
            dropUntilKeyframe = true
            inFlightLock.unlock()
            if needClearPatch {
                let seq = patchEncoder.nextSeq()
                queue.async { [weak self] in self?.sendEvent(["t": "patch_clear", "seq": seq]) }
            }
            let lowered = max(2000, adaptiveBitrateKbps * 4 / 5)
            if lowered < adaptiveBitrateKbps {
                adaptiveBitrateKbps = lowered
                encoder?.updateBitrate(bitrateKbps: lowered)
            }
            return
        }
        if wantIdr && backlog <= 2 {
            needRecoveryIdr = false
            encoder?.requestKeyframe()
        }
        inFlightLock.unlock()

        if needClearPatch {
            let seq = patchEncoder.nextSeq()
            queue.async { [weak self] in self?.sendEvent(["t": "patch_clear", "seq": seq]) }
        }

        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        if let enc = encoder, !enc.encode(pixelBuffer: pixelBuffer, pts: pts) {
            // 编码器已有 2 帧在途：主动丢弃多余采集帧，彻底避免 Intel QuickSync 积压拉高延迟。
            inFlightLock.lock()
            droppedFramesInWindow += 1
            inFlightLock.unlock()
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        sendEvent(["t": "notice", "msg": "画面采集已中断：\(error.localizedDescription)"])
    }

    private func sendVideoFrame(isKey: Bool, isHevc: Bool, tsUs: Int64, encUs: Int64, annexB: Data) {
        guard !closed else { return }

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
        } else if dropUntilKeyframe || inFlightFrames >= 8 {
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

    private func startTimers() {
        if statsTimer != nil { return }
        // 256×256 无损静态 RGB 补丁定时器运行在独立低优先级 patchQueue（对标 Windows 后台补丁任务），绝不阻塞鼠标/键盘控制队列。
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
                    self.sendEvent(["t": "clip", "s": str])
                } else if let png = macPasteboardExtractPng() {
                    self.sendEvent(["t": "clip_img", "d": png.base64EncodedString()])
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
            if screenNow && self.stream == nil {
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
        let nowNs = DispatchTime.now().uptimeNanoseconds
        inFlightLock.lock()
        let pb = latestPixelBuffer
        let idleNs = nowNs >= lastFrameNs ? (nowNs - lastFrameNs) : 0
        let alreadySent = patchSentForStatic
        if pb == nil || alreadySent || idleNs < 200_000_000 {
            inFlightLock.unlock()
            return
        }
        let forceAll = patchResetAll
        let myGen = patchGen
        patchResetAll = false
        patchSentForStatic = true
        inFlightLock.unlock()

        func isStale() -> Bool {
            if closed { return true }
            inFlightLock.lock()
            let changed = (patchGen != myGen)
            inFlightLock.unlock()
            return changed
        }

        guard let pixelBuf = pb else { return }
        let fw = CVPixelBufferGetWidth(pixelBuf)
        let fh = CVPixelBufferGetHeight(pixelBuf)
        let batch = patchEncoder.encodeChangedBatch(pixelBuffer: pixelBuf, forceAll: forceAll, shouldAbort: isStale)
        guard !isStale(), (!batch.tiles.isEmpty || !batch.eraseRects.isEmpty) else { return }

        let seq = patchEncoder.nextSeq()
        if !batch.eraseRects.isEmpty {
            let rects = batch.eraseRects
            queue.async { [weak self] in self?.sendEvent(["t": "patch_erase", "seq": seq, "rects": rects]) }
        }
        for (idx, tile) in batch.tiles.enumerated() {
            if isStale() { return }
            let msg: [String: Any] = [
                "t": "patch", "seq": seq, "fw": fw, "fh": fh,
                "x": tile.x, "y": tile.y, "w": tile.w, "h": tile.h, "d": tile.pngBase64
            ]
            queue.async { [weak self] in self?.sendEvent(msg) }
            if idx + 1 < batch.tiles.count { usleep(1000) }
        }
        if !batch.tiles.isEmpty && !isStale() {
            inFlightLock.lock(); patchVisibleOnClient = true; inFlightLock.unlock()
        }
        if batch.hasMore && !isStale() {
            // 还有剩余瓦片未在单波预算内发完：下一拍 120ms 继续渐进补齐整屏，不留半屏空洞且不打爆通道。
            inFlightLock.lock(); patchSentForStatic = false; inFlightLock.unlock()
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
            inputQueue.async { [weak self] in self?.handleWheel(msg) }
        case "key":
            inputQueue.async { [weak self] in self?.handleKey(msg) }
        case "mods_reset":
            inputQueue.async { [weak self] in self?.releaseAllModifiers(forceAll: true) }
        case "text":
            if let s = msg.s, !s.isEmpty {
                inputQueue.async { [weak self] in self?.injectUnicodeText(s) }
            }
        case "clip":
            if let s = msg.s {
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setString(s, forType: .string)
                lastClipboardChangeCount = pb.changeCount
            }
        case "clip_img":
            if let obj = try? JSONSerialization.jsonObject(with: payload) as? [String: Any],
               let b64 = obj["d"] as? String,
               let png = Data(base64Encoded: b64),
               png.count <= 2 * 1024 * 1024 {
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setData(png, forType: .png)
                lastClipboardChangeCount = pb.changeCount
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
            if msg.fps != nil { needRestart = true }
            applyQualityPreset(currentQuality, requestedFps: msg.fps)
            if needRestart {
                restartCapture()
            }
        case "restart":
            sendEvent(["t": "notice", "msg": "正在重启 Mac 轻代理…"])
            stop()
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) {
                exit(0)
            }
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
        if patchVisibleOnClient {
            patchVisibleOnClient = false
            sendEvent(["t": "patch_clear", "seq": patchEncoder.nextSeq()])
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

    private func mapPoint(nx: Double, ny: Double) -> CGPoint {
        let cx = max(0.0, min(1.0, nx))
        let cy = max(0.0, min(1.0, ny))
        return CGPoint(
            x: displayBounds.origin.x + cx * displayBounds.width,
            y: displayBounds.origin.y + cy * displayBounds.height
        )
    }

    private func drainCoalescedMove() {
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
        lastCursorPoint = target
    }

    private func syncCursorBeforeAction(_ pt: CGPoint, forceWarp: Bool) {
        let needSync: Bool
        if forceWarp {
            needSync = true
        } else if let prev = lastCursorPoint {
            needSync = hypot(pt.x - prev.x, pt.y - prev.y) > 0.5
        } else {
            needSync = true
        }
        guard needSync else { return }
        // macOS 15 下单纯发送 rightMouseDown / leftMouseDown 不会先将系统硬件光标移至目标坐标，
        // 导致右键菜单/悬停命中仍在旧光标位置；先 CGWarp + mouseMoved 对齐后再发送点击事件。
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
            // 右键始终强制先同步系统光标位置，避免快速移动后右击时菜单在旧坐标弹出；左/中键仅在坐标变化时同步。
            syncCursorBeforeAction(pt, forceWarp: btn == 2)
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
            syncCursorBeforeAction(mapPoint(nx: nx, ny: ny), forceWarp: false)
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

    /// 按客户端上报的实时修饰键掩码校验并释放卡死的修饰键（防止跨窗/快捷键后 Command 卡死导致 Dock 单击变成在访达中显示）。
    private func reconcileModifiers(mask: Int) {
        let sysFlags = CGEventSource.flagsState(.combinedSessionState)
        for (vk, bit, flag) in Self.allModifierKeys {
            if (mask & bit) == 0 && (activeModKeys.contains(vk) || sysFlags.contains(flag)) {
                activeModKeys.remove(vk)
                if let up = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: false) {
                    up.flags = MacKeyMap.flags(from: mask)
                    up.post(tap: .cghidEventTap)
                }
            }
        }
    }

    private func releaseAllModifiers(forceAll: Bool) {
        let sysFlags = CGEventSource.flagsState(.combinedSessionState)
        for (vk, _, flag) in Self.allModifierKeys {
            if forceAll || activeModKeys.contains(vk) || sysFlags.contains(flag) {
                activeModKeys.remove(vk)
                if let up = CGEvent(keyboardEventSource: eventSource, virtualKey: vk, keyDown: false) {
                    up.flags = []
                    up.post(tap: .cghidEventTap)
                }
            }
        }
    }

    private func handleKey(_ msg: ClientControlMsg) {
        guard let code = msg.code, let vk = MacKeyMap.codeMap[code] else { return }
        let isDown = (msg.a == "down")
        let isModKey = Self.allModifierKeys.contains { $0.0 == vk }
        if isModKey {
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
            btn.toolTip = "RemoteFlow Mac 轻代理 v\(kAgentVersion)（TCP/UDP \(listenPort)）"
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

        // 头部：产品标识与监听端口
        menu.addItem(makeMenuItem(
            title: "RemoteFlow 轻代理 v\(kAgentVersion)（端口 \(listenPort)）",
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
        if let p2pStatus = getP2pStatus() {
            menu.addItem(makeMenuItem(title: p2pStatus, symbol: "antenna.radiowaves.left.and.right", enabled: false))
        }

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

        // 诊断与定位工具
        menu.addItem(NSMenuItem.separator())
        menu.addItem(makeMenuItem(title: "在访达中显示轻代理应用…", symbol: "folder", action: #selector(revealBundle)))
        menu.addItem(makeMenuItem(title: "查看运行日志…", symbol: "doc.text", action: #selector(openLog)))

        // 生命周期管理
        menu.addItem(NSMenuItem.separator())
        menu.addItem(makeMenuItem(title: "重启轻代理", symbol: "arrow.clockwise", action: #selector(restartAgent), keyEquivalent: "r"))
        menu.addItem(makeMenuItem(title: "停止并退出轻代理", symbol: "power", action: #selector(stopAgent)))
    }

    @objc private func openScreenPerm() {
        launchPermissionHelper(kind: "screen")
    }

    @objc private func openAccessPerm() {
        launchPermissionHelper(kind: "access")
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
    let args = CommandLine.arguments
    if args.contains("--status") {
        let screenOk = CGPreflightScreenCaptureAccess() ? 1 : 0
        let accessOk = AXIsProcessTrusted() ? 1 : 0
        let p2pCfgPath = NSHomeDirectory() + "/Library/Application Support/RemoteFlow/mac-p2p.json"
        let p2pConfigured = FileManager.default.fileExists(atPath: p2pCfgPath) ? 1 : 0
        let rawUuid = MacHardwareIdentity.readPlatformUUID() ?? ""
        let derivedId = rawUuid.isEmpty ? "" : MacHardwareIdentity.deriveStableUuid(rawHardwareId: rawUuid)
        let code = derivedId.isEmpty ? "" : MacHardwareIdentity.formatDeviceCode(deviceId: derivedId)
        let hostName = Host.current().localizedName ?? ProcessInfo.processInfo.hostName
        print("screen=\(screenOk)")
        print("access=\(accessOk)")
        print("p2p=\(p2pConfigured)")
        print("deviceId=\(derivedId)")
        print("deviceCode=\(code)")
        print("hostName=\(hostName)")
        exit(0)
    }

    if args.contains("--p2p-device-id") {
        let rawUuid = MacHardwareIdentity.readPlatformUUID() ?? ""
        let derivedId = rawUuid.isEmpty ? "" : MacHardwareIdentity.deriveStableUuid(rawHardwareId: rawUuid)
        let code = derivedId.isEmpty ? "" : MacHardwareIdentity.formatDeviceCode(deviceId: derivedId)
        let hostName = Host.current().localizedName ?? ProcessInfo.processInfo.hostName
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
        p2pCoordinator?.stop()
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
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) { exit(0) }
        },
        onStop: {
            activeSession?.stop()
            p2pCoordinator?.stop()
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

runMain()
