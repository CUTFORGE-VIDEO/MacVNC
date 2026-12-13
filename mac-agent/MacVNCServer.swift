import Foundation
import CoreGraphics
import CoreMedia
import CoreVideo
import VideoToolbox
import ScreenCaptureKit
import CryptoKit
import AppKit
import Network

// MARK: - Configuration & CLI Args

struct ServerConfig {
    var port: UInt16 = 5950
    var password: String = ""
    var defaultWidth: Int = 2560
    var defaultHeight: Int = 1440
    var defaultFps: Int = 120
    var defaultBitrateKbps: Int = 45000
}

func parseArgs() -> ServerConfig {
    var cfg = ServerConfig()
    let args = CommandLine.arguments
    var i = 1
    while i < args.count {
        switch args[i] {
        case "--port", "-p":
            if i + 1 < args.count, let v = UInt16(args[i + 1]) { cfg.port = v; i += 1 }
        case "--password", "-pw":
            if i + 1 < args.count { cfg.password = args[i + 1]; i += 1 }
        case "--fps":
            if i + 1 < args.count, let v = Int(args[i + 1]) { cfg.defaultFps = max(15, min(240, v)); i += 1 }
        case "--width":
            if i + 1 < args.count, let v = Int(args[i + 1]) { cfg.defaultWidth = v; i += 1 }
        case "--height":
            if i + 1 < args.count, let v = Int(args[i + 1]) { cfg.defaultHeight = v; i += 1 }
        case "--bitrate":
            if i + 1 < args.count, let v = Int(args[i + 1]) { cfg.defaultBitrateKbps = v; i += 1 }
        default:
            break
        }
        i += 1
    }
    if cfg.password.isEmpty, let envPw = ProcessInfo.processInfo.environment["MACVNC_PASSWORD"] {
        cfg.password = envPw
    }
    return cfg
}

// MARK: - Binary Helpers

extension Data {
    mutating func appendBE(_ value: UInt16) {
        var be = value.bigEndian
        Swift.withUnsafeBytes(of: &be) { append(contentsOf: $0) }
    }
    mutating func appendBE(_ value: UInt32) {
        var be = value.bigEndian
        Swift.withUnsafeBytes(of: &be) { append(contentsOf: $0) }
    }
    mutating func appendBE(_ value: Int64) {
        var be = value.bigEndian
        Swift.withUnsafeBytes(of: &be) { append(contentsOf: $0) }
    }
    func readUInt16BE(at offset: Int) -> UInt16 {
        let b0 = UInt16(self[offset])
        let b1 = UInt16(self[offset + 1])
        return (b0 << 8) | b1
    }
    func readInt16BE(at offset: Int) -> Int16 {
        Int16(bitPattern: readUInt16BE(at: offset))
    }
    func readUInt32BE(at offset: Int) -> UInt32 {
        let b0 = UInt32(self[offset])
        let b1 = UInt32(self[offset + 1])
        let b2 = UInt32(self[offset + 2])
        let b3 = UInt32(self[offset + 3])
        return (b0 << 24) | (b1 << 16) | (b2 << 8) | b3
    }
    func readFloat32BE(at offset: Int) -> Float {
        Float(bitPattern: readUInt32BE(at: offset))
    }
}

// MARK: - VideoToolbox Hardware H.264 Low-Latency Encoder

final class HardwareH264Encoder {
    private var session: VTCompressionSession?
    private let width: Int
    private let height: Int
    private let fps: Int
    private let bitrateBps: Int
    private var forceNextKeyframe = true
    private let onEncodedFrame: (Data, Bool, Int64) -> Void

    init(width: Int, height: Int, fps: Int, bitrateKbps: Int, onEncodedFrame: @escaping (Data, Bool, Int64) -> Void) throws {
        self.width = width
        self.height = height
        self.fps = fps
        self.bitrateBps = max(2_000_000, bitrateKbps * 1000)
        self.onEncodedFrame = onEncodedFrame
        try setupSession()
    }

    private func setupSession() throws {
        let encoderSpec: [CFString: Any] = [
            kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder: true
        ]
        let pixelAttrs: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        ]

        var vtSession: VTCompressionSession?
        let status = VTCompressionSessionCreate(
            allocator: kCFAllocatorDefault,
            width: Int32(width),
            height: Int32(height),
            codecType: kCMVideoCodecType_H264,
            encoderSpecification: encoderSpec as CFDictionary,
            imageBufferAttributes: pixelAttrs as CFDictionary,
            compressedDataAllocator: nil,
            outputCallback: nil,
            refcon: nil,
            compressionSessionOut: &vtSession
        )
        guard status == noErr, let s = vtSession else {
            throw NSError(domain: "VideoToolbox", code: Int(status), userInfo: [NSLocalizedDescriptionKey: "VTCompressionSessionCreate failed (\(status))"])
        }

        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanTrue)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_High_AutoLevel)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_H264EntropyMode, value: kVTH264EntropyMode_CABAC)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: NSNumber(value: fps))
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameInterval, value: NSNumber(value: fps * 2))
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, value: NSNumber(value: 2.0))
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AverageBitRate, value: NSNumber(value: bitrateBps))
        // Peak rate limit: 1.5x average per second for crisp motion bursts without choking TCP
        let dataRateLimits: [NSNumber] = [NSNumber(value: Double(bitrateBps) / 8.0 * 1.5), NSNumber(value: 1.0)]
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_DataRateLimits, value: dataRateLimits as CFArray)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ColorPrimaries, value: kCVImageBufferColorPrimaries_ITU_R_709_2)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_TransferFunction, value: kCVImageBufferTransferFunction_ITU_R_709_2)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_YCbCrMatrix, value: kCVImageBufferYCbCrMatrix_ITU_R_709_2)

        VTCompressionSessionPrepareToEncodeFrames(s)
        self.session = s
    }

    func requestKeyframe() {
        forceNextKeyframe = true
    }

    func encode(pixelBuffer: CVPixelBuffer, pts: CMTime) {
        guard let s = session else { return }
        var props: CFDictionary? = nil
        if forceNextKeyframe {
            forceNextKeyframe = false
            props = [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary
        }
        let duration = CMTime(value: 1, timescale: CMTimeScale(max(1, fps)))
        let tsMicros = Int64(CMTimeGetSeconds(pts) * 1_000_000.0)

        VTCompressionSessionEncodeFrame(
            s,
            imageBuffer: pixelBuffer,
            presentationTimeStamp: pts,
            duration: duration,
            frameProperties: props,
            infoFlagsOut: nil
        ) { [weak self] status, _, sampleBuffer in
            guard status == noErr, let sampleBuffer = sampleBuffer, let self = self else { return }
            self.handleEncodedSample(sampleBuffer, tsMicros: tsMicros)
        }
    }

    private func handleEncodedSample(_ sampleBuffer: CMSampleBuffer, tsMicros: Int64) {
        guard let dataBuffer = CMSampleBufferGetDataBuffer(sampleBuffer) else { return }

        var isKeyframe = false
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[CFString: Any]],
           let first = attachments.first {
            let notSync = (first[kCMSampleAttachmentKey_NotSync] as? Bool) ?? false
            isKeyframe = !notSync
        }

        var annexB = Data()
        annexB.reserveCapacity(65536)
        let startCode: [UInt8] = [0x00, 0x00, 0x00, 0x01]

        // Prepend SPS & PPS before every IDR keyframe so decoder starts/recovers instantaneously
        if isKeyframe, let formatDesc = CMSampleBufferGetFormatDescription(sampleBuffer) {
            var paramCount = 0
            CMVideoFormatDescriptionGetH264ParameterSetAtIndex(formatDesc, parameterSetIndex: 0, parameterSetPointerOut: nil, parameterSetSizeOut: nil, parameterSetCountOut: &paramCount, nalUnitHeaderLengthOut: nil)
            for idx in 0..<paramCount {
                var ptr: UnsafePointer<UInt8>?
                var len = 0
                if CMVideoFormatDescriptionGetH264ParameterSetAtIndex(formatDesc, parameterSetIndex: idx, parameterSetPointerOut: &ptr, parameterSetSizeOut: &len, parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr,
                   let p = ptr, len > 0 {
                    annexB.append(contentsOf: startCode)
                    annexB.append(p, count: len)
                }
            }
        }

        // Convert AVCC 4-byte length-prefixed NALUs to Annex-B start codes
        var totalLen = 0
        var rawPtr: UnsafeMutablePointer<Int8>?
        guard CMBlockBufferGetDataPointer(dataBuffer, atOffset: 0, lengthAtOffsetOut: nil, totalLengthOut: &totalLen, dataPointerOut: &rawPtr) == noErr,
              let basePtr = rawPtr else { return }

        var offset = 0
        while offset + 4 <= totalLen {
            var naluLenBE: UInt32 = 0
            memcpy(&naluLenBE, basePtr.advanced(by: offset), 4)
            let naluLen = Int(UInt32(bigEndian: naluLenBE))
            offset += 4
            if naluLen <= 0 || offset + naluLen > totalLen { break }
            annexB.append(contentsOf: startCode)
            let u8 = UnsafeRawPointer(basePtr.advanced(by: offset)).assumingMemoryBound(to: UInt8.self)
            annexB.append(u8, count: naluLen)
            offset += naluLen
        }

        if !annexB.isEmpty {
            onEncodedFrame(annexB, isKeyframe, tsMicros)
        }
    }

    func invalidate() {
        if let s = session {
            VTCompressionSessionInvalidate(s)
            session = nil
        }
    }

    deinit {
        invalidate()
    }
}

// MARK: - Native macOS Input Injection (CGEvent)

final class MacInputInjector {
    private var displayBounds: CGRect = CGDisplayBounds(CGMainDisplayID())
    private var lastClickTime: Double = 0
    private var lastClickPoint: CGPoint = .zero
    private var clickCount: Int64 = 1
    private var leftButtonDown = false
    private var rightButtonDown = false
    private var middleButtonDown = false
    private var currentFlags: CGEventFlags = []

    func refreshDisplayBounds() {
        displayBounds = CGDisplayBounds(CGMainDisplayID())
    }

    var logicalWidth: Int { Int(displayBounds.width) }
    var logicalHeight: Int { Int(displayBounds.height) }

    func handleMouse(action: UInt8, normX: Float, normY: Float, scrollDX: Int16, scrollDY: Int16) {
        let clampedX = CGFloat(max(0.0, min(1.0, normX)))
        let clampedY = CGFloat(max(0.0, min(1.0, normY)))
        let pt = CGPoint(
            x: displayBounds.origin.x + clampedX * max(1, displayBounds.width - 1),
            y: displayBounds.origin.y + clampedY * max(1, displayBounds.height - 1)
        )

        switch action {
        case 0: // Move (or Drag if button held)
            let evType: CGEventType
            let btn: CGMouseButton
            if leftButtonDown { evType = .leftMouseDragged; btn = .left }
            else if rightButtonDown { evType = .rightMouseDragged; btn = .right }
            else if middleButtonDown { evType = .otherMouseDragged; btn = .center }
            else { evType = .mouseMoved; btn = .left }
            postMouse(evType, pt, btn, clickState: 0)

        case 1: // LeftDown
            leftButtonDown = true
            let now = CFAbsoluteTimeGetCurrent()
            let dist = hypot(pt.x - lastClickPoint.x, pt.y - lastClickPoint.y)
            if now - lastClickTime < 0.45 && dist < 8.0 {
                clickCount = min(clickCount + 1, 3)
            } else {
                clickCount = 1
            }
            lastClickTime = now
            lastClickPoint = pt
            postMouse(.leftMouseDown, pt, .left, clickState: clickCount)

        case 2: // LeftUp
            leftButtonDown = false
            postMouse(.leftMouseUp, pt, .left, clickState: clickCount)

        case 3: // RightDown
            rightButtonDown = true
            postMouse(.rightMouseDown, pt, .right, clickState: 1)

        case 4: // RightUp
            rightButtonDown = false
            postMouse(.rightMouseUp, pt, .right, clickState: 1)

        case 5: // MiddleDown
            middleButtonDown = true
            postMouse(.otherMouseDown, pt, .center, clickState: 1)

        case 6: // MiddleUp
            middleButtonDown = false
            postMouse(.otherMouseUp, pt, .center, clickState: 1)

        case 7: // Smooth pixel scroll
            CGWarpMouseCursorPosition(pt)
            if let ev = CGEvent(
                scrollWheelEvent2Source: nil,
                units: .pixel,
                wheelCount: 2,
                wheel1: Int32(scrollDY),
                wheel2: Int32(scrollDX),
                wheel3: 0
            ) {
                ev.flags = currentFlags
                ev.post(tap: .cghidEventTap)
            }

        default:
            break
        }
    }

    private func postMouse(_ type: CGEventType, _ point: CGPoint, _ button: CGMouseButton, clickState: Int64) {
        if let ev = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: point, mouseButton: button) {
            if clickState > 0 {
                ev.setIntegerValueField(.mouseEventClickState, value: clickState)
            }
            ev.flags = currentFlags
            ev.post(tap: .cghidEventTap)
        }
    }

    func handleKey(isDown: Bool, modMask: UInt8, macKeyCode: UInt16, unicodeScalar: UInt32) {
        var flags: CGEventFlags = []
        if (modMask & 0x01) != 0 { flags.insert(.maskShift) }
        if (modMask & 0x02) != 0 { flags.insert(.maskControl) }
        if (modMask & 0x04) != 0 { flags.insert(.maskAlternate) }
        if (modMask & 0x08) != 0 { flags.insert(.maskCommand) }
        currentFlags = flags

        // Pure modifier key event
        if macKeyCode != 0xFFFF && unicodeScalar == 0 {
            let code = CGKeyCode(macKeyCode)
            if isModifierKeyCode(code) {
                if let ev = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: isDown) {
                    ev.type = .flagsChanged
                    ev.flags = flags
                    ev.post(tap: .cghidEventTap)
                }
                return
            }
            if let ev = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: isDown) {
                ev.flags = flags
                ev.post(tap: .cghidEventTap)
            }
            return
        }

        // Printable Unicode character (exact fr-CH / fr-FR / international character injection!)
        if unicodeScalar != 0, let scalar = UnicodeScalar(unicodeScalar) {
            let virtualKey: CGKeyCode = (macKeyCode != 0xFFFF) ? CGKeyCode(macKeyCode) : 0
            if let ev = CGEvent(keyboardEventSource: nil, virtualKey: virtualKey, keyDown: isDown) {
                var utf16 = Array(String(scalar).utf16)
                ev.keyboardSetUnicodeString(stringLength: utf16.count, unicodeString: &utf16)
                // Only keep Cmd/Ctrl if explicitly held; clear Shift/Option so macOS doesn't alter the Unicode scalar
                var cleanFlags: CGEventFlags = []
                if (modMask & 0x02) != 0 { cleanFlags.insert(.maskControl) }
                if (modMask & 0x08) != 0 { cleanFlags.insert(.maskCommand) }
                ev.flags = cleanFlags
                ev.post(tap: .cghidEventTap)
            }
        }
    }

    func typeText(_ text: String) {
        for scalar in text.unicodeScalars {
            if scalar.value == 13 { continue }
            if scalar.value == 10 {
                handleKey(isDown: true, modMask: 0, macKeyCode: 36, unicodeScalar: 0)
                handleKey(isDown: false, modMask: 0, macKeyCode: 36, unicodeScalar: 0)
            } else if scalar.value == 9 {
                handleKey(isDown: true, modMask: 0, macKeyCode: 48, unicodeScalar: 0)
                handleKey(isDown: false, modMask: 0, macKeyCode: 48, unicodeScalar: 0)
            } else {
                handleKey(isDown: true, modMask: 0, macKeyCode: 0xFFFF, unicodeScalar: scalar.value)
                handleKey(isDown: false, modMask: 0, macKeyCode: 0xFFFF, unicodeScalar: scalar.value)
            }
        }
    }

    func releaseAll() {
        currentFlags = []
        leftButtonDown = false
        rightButtonDown = false
        middleButtonDown = false
    }

    private func isModifierKeyCode(_ code: CGKeyCode) -> Bool {
        code == 54 || code == 55 || code == 56 || code == 58 || code == 59 || code == 60 || code == 61 || code == 62
    }
}

// MARK: - ScreenCaptureKit 60-120 FPS Capture Pipeline

final class ScreenStreamer: NSObject, SCStreamOutput, SCStreamDelegate {
    private var stream: SCStream?
    private var encoder: HardwareH264Encoder?
    private let videoQueue = DispatchQueue(label: "macvnc.capture.video", qos: .userInteractive)
    private let sendLock = NSLock()
    private var isSendingFrame = false

    private(set) var streamWidth: Int = 2560
    private(set) var streamHeight: Int = 1440
    private(set) var targetFps: Int = 120
    private(set) var bitrateKbps: Int = 45000

    private let onFrameReady: (Data, Bool, Int64, Int, Int) -> Void
    private let onStreamError: ((Error) -> Void)?

    init(
        onFrameReady: @escaping (Data, Bool, Int64, Int, Int) -> Void,
        onStreamError: ((Error) -> Void)? = nil
    ) {
        self.onFrameReady = onFrameReady
        self.onStreamError = onStreamError
    }

    func start(width: Int, height: Int, fps: Int, bitrateKbps: Int) async throws {
        await stop()

        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        guard let display = content.displays.first else {
            throw NSError(domain: "MacVNC", code: -1, userInfo: [NSLocalizedDescriptionKey: "Aucun écran détecté sur ce Mac."])
        }

        // Clamp to even dimensions (H.264 NV12 requirement)
        let reqW = width > 0 ? width : 2560
        let reqH = height > 0 ? height : 1440
        self.streamWidth = max(640, min(5120, reqW & ~1))
        self.streamHeight = max(480, min(2880, reqH & ~1))
        self.targetFps = max(15, min(240, fps))
        self.bitrateKbps = max(4000, min(120000, bitrateKbps))

        let w = self.streamWidth
        let h = self.streamHeight

        self.encoder = try HardwareH264Encoder(
            width: w,
            height: h,
            fps: self.targetFps,
            bitrateKbps: self.bitrateKbps
        ) { [weak self] annexB, isKey, tsMicros in
            self?.onFrameReady(annexB, isKey, tsMicros, w, h)
        }

        let filter = SCContentFilter(display: display, excludingWindows: [])
        let scConfig = SCStreamConfiguration()
        scConfig.width = w
        scConfig.height = h
        scConfig.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        scConfig.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(self.targetFps))
        scConfig.queueDepth = 3
        scConfig.showsCursor = true
        scConfig.scalesToFit = true
        scConfig.colorSpaceName = CGColorSpace.sRGB

        let scStream = SCStream(filter: filter, configuration: scConfig, delegate: self)
        try scStream.addStreamOutput(self, type: .screen, sampleHandlerQueue: videoQueue)
        try await scStream.startCapture()
        self.stream = scStream
        print("[MacVNC] Capture active : \(w)x\(h) @ \(self.targetFps) FPS (\(self.bitrateKbps / 1000) Mbps H.264 VideoToolbox)")
    }

    func requestKeyframe() {
        encoder?.requestKeyframe()
    }

    func stop() async {
        if let s = stream {
            try? await s.stopCapture()
            stream = nil
        }
        encoder?.invalidate()
        encoder = nil
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sampleBuffer.isValid else { return }
        guard let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
              let statusRaw = attachments.first?[.status] as? Int,
              let status = SCFrameStatus(rawValue: statusRaw),
              status == .complete else { return }
        guard let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }

        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        encoder?.encode(pixelBuffer: pixelBuffer, pts: pts)
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        print("[MacVNC] SCStream arrêté : \(error.localizedDescription)")
        onStreamError?(error)
    }
}

// MARK: - Client Session over TCP (Network.framework, TCP_NODELAY)

final class ClientSession: @unchecked Sendable {
    private let conn: NWConnection
    private let config: ServerConfig
    private let injector = MacInputInjector()
    private var streamer: ScreenStreamer?
    private let netQueue = DispatchQueue(label: "macvnc.client.net", qos: .userInteractive)
    private let sendQueue = DispatchQueue(label: "macvnc.client.send", qos: .userInteractive)
    private var pendingFrames = 0
    private var lastKeyframeRecoveryTime: Double = 0
    private let pendingLock = NSLock()
    private var clipboardTimer: DispatchSourceTimer?
    private var lastChangeCount = NSPasteboard.general.changeCount
    private var closed = false
    private let onClose: () -> Void

    init(connection: NWConnection, config: ServerConfig, onClose: @escaping () -> Void) {
        self.conn = connection
        self.config = config
        self.onClose = onClose
    }

    func start() {
        conn.stateUpdateHandler = { [weak self] state in
            switch state {
            case .ready:
                self?.beginHandshake()
            case .failed(let err):
                print("[MacVNC] Client erreur : \(err)")
                self?.close()
            case .cancelled:
                self?.close()
            default:
                break
            }
        }
        conn.start(queue: netQueue)
    }

    private func beginHandshake() {
        var nonce = Data(count: 32)
        _ = nonce.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, 32, $0.baseAddress!) }

        var hello = Data()
        hello.append(contentsOf: "MVNC".utf8)
        hello.append(1) // protocol v1
        hello.append(contentsOf: [0, 0, 0])
        hello.append(nonce)

        conn.send(content: hello, completion: .contentProcessed { [weak self] err in
            if err != nil { self?.close(); return }
            self?.receiveExact(42) { clientReply in
                self?.verifyHandshake(nonce: nonce, reply: clientReply)
            }
        })
    }

    private func verifyHandshake(nonce: Data, reply: Data) {
        let clientHmac = reply.subdata(in: 0..<32)
        let reqW = Int(reply.readUInt16BE(at: 32))
        let reqH = Int(reply.readUInt16BE(at: 34))
        let reqFps = Int(reply.readUInt16BE(at: 36))
        let reqBitrate = Int(reply.readUInt32BE(at: 38))

        let key = SymmetricKey(data: Data(config.password.utf8))
        let expected = Data(HMAC<SHA256>.authenticationCode(for: nonce, using: key))
        guard clientHmac == expected else {
            var resp = Data(count: 12)
            resp[0] = 1 // Auth failed
            conn.send(content: resp, completion: .contentProcessed { _ in self.close() })
            print("[MacVNC] Authentification refusée.")
            return
        }

        let hasScreenPerm = CGPreflightScreenCaptureAccess()
        let hasAccessPerm = AXIsProcessTrusted()
        injector.refreshDisplayBounds()

        let w = reqW > 0 ? reqW : config.defaultWidth
        let h = reqH > 0 ? reqH : config.defaultHeight
        let fps = reqFps > 0 ? reqFps : config.defaultFps
        let br = reqBitrate > 0 ? reqBitrate : config.defaultBitrateKbps

        let streamer = ScreenStreamer(
            onFrameReady: { [weak self] annexB, isKey, tsMicros, fw, fh in
                self?.sendVideoFrame(annexB: annexB, isKey: isKey, tsMicros: tsMicros, width: fw, height: fh)
            },
            onStreamError: { [weak self] _ in
                guard let self = self, !self.closed else { return }
                print("[MacVNC] Fermeture session suite à arrêt SCStream pour reconnexion auto.")
                self.close()
            }
        )
        self.streamer = streamer

        Task { [weak self] in
            guard let self = self else { return }
            do {
                try await streamer.start(width: w, height: h, fps: fps, bitrateKbps: br)

                var resp = Data()
                resp.append(0) // OK
                resp.appendBE(UInt16(streamer.streamWidth))
                resp.appendBE(UInt16(streamer.streamHeight))
                resp.appendBE(UInt16(self.injector.logicalWidth))
                resp.appendBE(UInt16(self.injector.logicalHeight))
                resp.appendBE(UInt16(streamer.targetFps))
                resp.append(hasAccessPerm ? 1 : 0)

                self.conn.send(content: resp, completion: .contentProcessed { [weak self] err in
                    if err != nil { self?.close(); return }
                    self?.startClipboardWatcher()
                    self?.readNextMessageHeader()
                })
            } catch {
                print("[MacVNC] Erreur démarrage capture : \(error)")
                var resp = Data(count: 12)
                resp[0] = hasScreenPerm ? 3 : 2
                self.conn.send(content: resp, completion: .contentProcessed { [weak self] _ in self?.close() })
            }
        }
    }

    private func sendVideoFrame(annexB: Data, isKey: Bool, tsMicros: Int64, width: Int, height: Int) {
        guard !closed else { return }

        // Backpressure with keyframe-storm debounce (max 1 recovery IDR per 1.0s under heavy congestion)
        pendingLock.lock()
        if !isKey && pendingFrames >= 6 {
            let now = CFAbsoluteTimeGetCurrent()
            let shouldRecover = (now - lastKeyframeRecoveryTime) >= 1.0
            if shouldRecover { lastKeyframeRecoveryTime = now }
            pendingLock.unlock()
            if shouldRecover { streamer?.requestKeyframe() }
            return
        }
        pendingFrames += 1
        pendingLock.unlock()

        var packet = Data(capacity: 5 + 13 + annexB.count)
        packet.append(0x01) // VideoFrame
        packet.appendBE(UInt32(13 + annexB.count))
        packet.appendBE(tsMicros)
        packet.appendBE(UInt16(width))
        packet.appendBE(UInt16(height))
        packet.append(isKey ? 1 : 0)
        packet.append(annexB)

        sendQueue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            self.conn.send(content: packet, completion: .contentProcessed { [weak self] err in
                guard let self = self else { return }
                self.pendingLock.lock()
                self.pendingFrames = max(0, self.pendingFrames - 1)
                self.pendingLock.unlock()
                if err != nil { self.close() }
            })
        }
    }

    private func sendFramed(type: UInt8, payload: Data) {
        guard !closed else { return }
        var packet = Data(capacity: 5 + payload.count)
        packet.append(type)
        packet.appendBE(UInt32(payload.count))
        packet.append(payload)
        sendQueue.async { [weak self] in
            guard let self = self, !self.closed else { return }
            self.conn.send(content: packet, completion: .contentProcessed { err in
                if err != nil { self.close() }
            })
        }
    }

    private func readNextMessageHeader() {
        receiveExact(5) { [weak self] header in
            guard let self = self else { return }
            let msgType = header[0]
            let len = Int(header.readUInt32BE(at: 1))
            if len == 0 {
                self.handleClientMessage(type: msgType, payload: Data())
                self.readNextMessageHeader()
            } else if len <= 4 * 1024 * 1024 {
                self.receiveExact(len) { payload in
                    self.handleClientMessage(type: msgType, payload: payload)
                    self.readNextMessageHeader()
                }
            } else {
                self.close()
            }
        }
    }

    private func handleClientMessage(type: UInt8, payload: Data) {
        switch type {
        case 0x10: // MouseEvent
            guard payload.count >= 13 else { return }
            let action = payload[0]
            let nx = payload.readFloat32BE(at: 1)
            let ny = payload.readFloat32BE(at: 5)
            let dx = payload.readInt16BE(at: 9)
            let dy = payload.readInt16BE(at: 11)
            injector.handleMouse(action: action, normX: nx, normY: ny, scrollDX: dx, scrollDY: dy)

        case 0x11: // KeyEvent
            guard payload.count >= 8 else { return }
            let isDown = payload[0] != 0
            let mods = payload[1]
            let keyCode = payload.readUInt16BE(at: 2)
            let scalar = payload.readUInt32BE(at: 4)
            injector.handleKey(isDown: isDown, modMask: mods, macKeyCode: keyCode, unicodeScalar: scalar)

        case 0x12: // ClipboardToMac
            if let str = String(data: payload, encoding: .utf8) {
                DispatchQueue.main.async {
                    let pb = NSPasteboard.general
                    pb.clearContents()
                    pb.setString(str, forType: .string)
                    self.lastChangeCount = pb.changeCount
                }
            }

        case 0x13: // ReconfigureStream
            guard payload.count >= 10 else { return }
            let newW = Int(payload.readUInt16BE(at: 0))
            let newH = Int(payload.readUInt16BE(at: 2))
            let newFps = Int(payload.readUInt16BE(at: 4))
            let newBr = Int(payload.readUInt32BE(at: 6))
            Task {
                try? await self.streamer?.start(width: newW, height: newH, fps: newFps, bitrateKbps: newBr)
            }

        case 0x14: // ForceKeyframe
            streamer?.requestKeyframe()

        case 0x15: // Ping -> echo Pong
            sendFramed(type: 0x03, payload: payload)

        case 0x16: // TypeText
            if let str = String(data: payload, encoding: .utf8) {
                injector.typeText(str)
            }

        default:
            break
        }
    }

    private func startClipboardWatcher() {
        let timer = DispatchSource.makeTimerSource(queue: DispatchQueue.main)
        timer.schedule(deadline: .now() + 0.3, repeating: 0.3)
        timer.setEventHandler { [weak self] in
            guard let self = self, !self.closed else { return }
            let pb = NSPasteboard.general
            if pb.changeCount != self.lastChangeCount {
                self.lastChangeCount = pb.changeCount
                if let str = pb.string(forType: .string), !str.isEmpty, str.utf8.count <= 1024 * 1024 {
                    self.sendFramed(type: 0x02, payload: Data(str.utf8))
                }
            }
        }
        timer.resume()
        self.clipboardTimer = timer
    }

    private func receiveExact(_ count: Int, accumulated: Data = Data(), completion: @escaping (Data) -> Void) {
        let remaining = count - accumulated.count
        if remaining <= 0 {
            completion(accumulated)
            return
        }
        conn.receive(minimumIncompleteLength: 1, maximumLength: remaining) { [weak self] data, _, isComplete, err in
            guard let self = self, !self.closed else { return }
            if err != nil {
                self.close()
                return
            }
            var next = accumulated
            if let chunk = data, !chunk.isEmpty {
                next.append(chunk)
            }
            if next.count >= count {
                completion(next)
            } else if isComplete {
                self.close()
            } else {
                self.receiveExact(count, accumulated: next, completion: completion)
            }
        }
    }

    func close() {
        if closed { return }
        closed = true
        clipboardTimer?.cancel()
        clipboardTimer = nil
        injector.releaseAll()
        let st = streamer
        streamer = nil
        Task { await st?.stop() }
        conn.cancel()
        onClose()
    }
}

// MARK: - Main TCP Server Entrypoint

setbuf(stdout, nil)
setbuf(stderr, nil)

let cfg = parseArgs()

print("==========================================================")
print("  MacVNC Turbo Server — ScreenCaptureKit + VideoToolbox")
print("  Port TCP : \(cfg.port) | Défaut : \(cfg.defaultWidth)x\(cfg.defaultHeight) @ \(cfg.defaultFps) FPS")
print("==========================================================")

if !CGPreflightScreenCaptureAccess() {
    print("[ATTENTION] Permission 'Enregistrement de l'écran' requise !")
    print("            -> Réglages Système > Confidentialité et sécurité > Enregistrement de l'écran")
    CGRequestScreenCaptureAccess()
}
if !AXIsProcessTrusted() {
    print("[ATTENTION] Permission 'Accessibilité' requise pour contrôler souris/clavier !")
    print("            -> Réglages Système > Confidentialité et sécurité > Accessibilité")
    let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
    AXIsProcessTrustedWithOptions(opts)
}

let tcpOpts = NWProtocolTCP.Options()
tcpOpts.noDelay = true
tcpOpts.enableKeepalive = true
tcpOpts.keepaliveIdle = 10
tcpOpts.keepaliveInterval = 3
tcpOpts.keepaliveCount = 3
let params = NWParameters(tls: nil, tcp: tcpOpts)
params.allowLocalEndpointReuse = true

guard let port = NWEndpoint.Port(rawValue: cfg.port) else {
    fatalError("Port invalide : \(cfg.port)")
}

let listener = try NWListener(using: params, on: port)
var activeSession: ClientSession?
let sessionLock = NSLock()

listener.stateUpdateHandler = { state in
    switch state {
    case .ready:
        print("[MacVNC] En écoute sur 0.0.0.0:\(cfg.port) — Prêt pour connexion Win11 !")
    case .failed(let err):
        print("[MacVNC] Erreur listener : \(err)")
        exit(1)
    default:
        break
    }
}

listener.newConnectionHandler = { newConn in
    print("[MacVNC] Nouveau client connecté : \(newConn.endpoint)")
    sessionLock.lock()
    let prev = activeSession
    let session = ClientSession(connection: newConn, config: cfg) {
        sessionLock.lock()
        activeSession = nil
        sessionLock.unlock()
        print("[MacVNC] Client déconnecté.")
    }
    activeSession = session
    sessionLock.unlock()

    prev?.close()
    session.start()
}

listener.start(queue: DispatchQueue(label: "macvnc.listener"))
RunLoop.main.run()
