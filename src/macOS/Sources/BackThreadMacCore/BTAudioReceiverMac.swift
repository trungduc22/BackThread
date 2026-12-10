import AVFoundation
import CBTWire
import Foundation

/// Low-overhead 48 kHz stereo PCM16 receiver + C11 spatial DSP renderer for macOS.
/// Uses AVAudioEngine + AVAudioSourceNode for live output and exposes pure `renderPcmFrames(count:)` for headless CI tests.
public final class BTAudioReceiverMac: @unchecked Sendable {
    private let lock = NSLock()
    private let maxRingFrames = 48_000 // 1000 ms @ 48 kHz

    private var ringData: [Int16]
    private var ringHead = 0
    private var ringCountFrames = 0
    private var droppedFramesTotal: Int64 = 0
    private var silenceFramesTotal: Int64 = 0

    private var basePrimeMs = 50
    private var additionalDelayMs = 0
    private var syncEnabled = false
    private var primed = false
    private var spatialState = BTSpatialState()

    private var tingSamples: [Int16] = []
    private var tingIndex = 0

    private var engine: AVAudioEngine?
    private var sourceNode: AVAudioSourceNode?
    private var isEngineRunning = false

    public var isRunning: Bool {
        lock.lock()
        let r = isEngineRunning
        lock.unlock()
        return r
    }

    public var hardwareOutputLatencyMs: Double {
        lock.lock()
        let lat = engine?.outputNode.presentationLatency ?? 0.024
        lock.unlock()
        return max(5.0, min(150.0, lat * 1000.0))
    }

    public var bufferedMs: Double {
        lock.lock()
        let ms = Double(ringCountFrames) / 48.0
        lock.unlock()
        return ms
    }

    public var statsSnapshot: (bufferedBytes: Int64, droppedBytes: Int64, silenceBytes: Int64, hardwareLatencyMs: Double) {
        lock.lock()
        let buf = Int64(ringCountFrames) * 4
        let drop = droppedFramesTotal * 4
        let sil = silenceFramesTotal * 4
        let lat = (engine?.outputNode.presentationLatency ?? 0.024) * 1000.0
        lock.unlock()
        return (buf, drop, sil, max(5.0, min(150.0, lat)))
    }

    public init() {
        self.ringData = [Int16](repeating: 0, count: maxRingFrames * 2)
        bt_spatial_init(&spatialState, BT_SPATIAL_STEREO)
    }

    deinit {
        stop()
    }

    public func configureStream(primeMs: Int = 50, ringCapacityMs: Int = 400) {
        _ = ringCapacityMs
        lock.lock()
        basePrimeMs = max(10, min(250, primeMs))
        ringHead = 0
        ringCountFrames = 0
        primed = false
        bt_spatial_reset(&spatialState)
        lock.unlock()
    }

    public func setSpatialRole(_ role: BTSpatialRole) {
        lock.lock()
        bt_spatial_set_role(&spatialState, role)
        lock.unlock()
    }

    public func setSpatialRoleName(_ name: String) {
        let role = name.withCString { bt_spatial_role_from_name($0) }
        setSpatialRole(role)
    }

    public func setGain(_ gain: Float, muted: Bool) {
        lock.lock()
        bt_spatial_set_gain(&spatialState, gain, muted)
        lock.unlock()
    }

    public func setAdditionalDelayMs(_ delayMs: Int, enabled: Bool) {
        lock.lock()
        syncEnabled = enabled
        additionalDelayMs = enabled ? max(0, min(800, delayMs)) : 0
        lock.unlock()
    }

    public func enqueuePcm(_ pcmBytes: Data) {
        guard pcmBytes.count >= 4, pcmBytes.count % 4 == 0 else { return }
        let incomingFrames = pcmBytes.count / 4
        lock.lock()
        pcmBytes.withUnsafeBytes { raw in
            guard let src = raw.bindMemory(to: Int16.self).baseAddress else { return }
            var offset = 0
            var framesLeft = incomingFrames
            if framesLeft > maxRingFrames {
                let skip = framesLeft - maxRingFrames
                droppedFramesTotal += Int64(skip)
                offset += skip * 2
                framesLeft = maxRingFrames
            }
            if ringCountFrames + framesLeft > maxRingFrames {
                let drop = ringCountFrames + framesLeft - maxRingFrames
                ringHead = (ringHead + drop) % maxRingFrames
                ringCountFrames -= drop
                droppedFramesTotal += Int64(drop)
            }
            for f in 0..<framesLeft {
                let dstFrame = (ringHead + ringCountFrames) % maxRingFrames
                ringData[dstFrame * 2] = src[offset + f * 2]
                ringData[dstFrame * 2 + 1] = src[offset + f * 2 + 1]
                ringCountFrames += 1
            }
        }
        lock.unlock()
    }

    public func playTing(freqHz: UInt32 = 659, durationMs: UInt32 = 350) {
        let clampedHz = max(80, min(4000, freqHz))
        let clampedMs = max(80, min(1200, durationMs))
        let totalFrames = Int(clampedMs) * 48
        var samples = [Int16](repeating: 0, count: totalFrames * 2)
        samples.withUnsafeMutableBufferPointer { buf in
            bt_spatial_generate_ting_s16(buf.baseAddress, totalFrames, 0, totalFrames, clampedHz)
        }
        lock.lock()
        tingSamples = samples
        tingIndex = 0
        lock.unlock()
    }

    /// Renders `count` stereo interleaved PCM16 frames, applying priming/sync delay, spatial DSP, and Ting overlay.
    public func renderPcmFrames(count: Int) -> [Int16] {
        guard count > 0 else { return [] }
        var output = [Int16](repeating: 0, count: count * 2)

        lock.lock()
        let targetPrimeMs = max(20, min(820, basePrimeMs + (syncEnabled ? additionalDelayMs : 0)))
        let targetPrimeFrames = targetPrimeMs * 48
        let maxAllowedFrames = targetPrimeFrames + 3840

        if ringCountFrames > maxAllowedFrames {
            let trim = ringCountFrames - (targetPrimeFrames + 960)
            if trim > 0 {
                ringHead = (ringHead + trim) % maxRingFrames
                ringCountFrames -= trim
            }
        }

        if !primed && ringCountFrames >= targetPrimeFrames {
            primed = true
        }

        if primed && ringCountFrames >= count {
            for f in 0..<count {
                output[f * 2] = ringData[ringHead * 2]
                output[f * 2 + 1] = ringData[ringHead * 2 + 1]
                ringHead = (ringHead + 1) % maxRingFrames
                ringCountFrames -= 1
            }
            output.withUnsafeMutableBufferPointer { buf in
                bt_spatial_apply_s16(&spatialState, buf.baseAddress, count)
            }
        } else {
            if primed && ringCountFrames < count {
                primed = false
            }
            silenceFramesTotal += Int64(count)
        }

        if tingIndex < tingSamples.count {
            let remaining = tingSamples.count - tingIndex
            let copyCount = min(output.count, remaining)
            for i in 0..<copyCount {
                let sum = Int32(output[i]) + Int32(tingSamples[tingIndex + i])
                output[i] = Int16(max(Int32(Int16.min), min(Int32(Int16.max), sum)))
            }
            tingIndex += copyCount
            if tingIndex >= tingSamples.count {
                tingSamples = []
                tingIndex = 0
            }
        }
        lock.unlock()

        return output
    }

    @discardableResult
    public func start(primeMs: Int = 50, ringCapacityMs: Int = 400) -> Bool {
        configureStream(primeMs: primeMs, ringCapacityMs: ringCapacityMs)
        lock.lock()
        if isEngineRunning {
            lock.unlock()
            return true
        }
        lock.unlock()

        guard let format = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48_000, channels: 2, interleaved: false) else {
            return false
        }

        let newEngine = AVAudioEngine()
        let node = AVAudioSourceNode(format: format) { [weak self] _, _, frameCount, audioBufferList -> OSStatus in
            guard let self else { return noErr }
            let frames = Int(frameCount)
            let samples = self.renderPcmFrames(count: frames)
            let abl = UnsafeMutableAudioBufferListPointer(audioBufferList)
            guard abl.count >= 2,
                  let leftPtr = abl[0].mData?.assumingMemoryBound(to: Float.self),
                  let rightPtr = abl[1].mData?.assumingMemoryBound(to: Float.self) else {
                return noErr
            }
            let scale: Float = 1.0 / 32768.0
            for i in 0..<frames {
                leftPtr[i] = Float(samples[i * 2]) * scale
                rightPtr[i] = Float(samples[i * 2 + 1]) * scale
            }
            return noErr
        }

        newEngine.attach(node)
        newEngine.connect(node, to: newEngine.mainMixerNode, format: format)

        do {
            try newEngine.start()
            lock.lock()
            engine = newEngine
            sourceNode = node
            isEngineRunning = true
            lock.unlock()
            return true
        } catch {
            newEngine.stop()
            return false
        }
    }

    public func stop() {
        lock.lock()
        let eng = engine
        engine = nil
        sourceNode = nil
        isEngineRunning = false
        ringHead = 0
        ringCountFrames = 0
        primed = false
        tingSamples = []
        tingIndex = 0
        bt_spatial_reset(&spatialState)
        lock.unlock()

        eng?.stop()
    }
}
