import CoreAudio
import Foundation

/// Converts Float32 audio frames (at arbitrary sample rate and interleaved/planar layout)
/// into 48 kHz Stereo 16-bit signed little-endian PCM packets of exactly 3840 bytes (20 ms).
public final class BTPcmPacker: @unchecked Sendable {
    public static let targetSampleRate: Double = 48_000.0
    public static let packetFrames = 960 // 20ms at 48kHz
    public static let packetBytes = packetFrames * 4 // 960 * 2ch * 2bytes = 3840

    private let lock = NSLock()
    private var staging = Data()
    private var fracPos: Double = 0.0
    private var prevL: Float = 0.0
    private var prevR: Float = 0.0
    private var hasPrev = false

    public init() {
        staging.reserveCapacity(Self.packetBytes * 4)
    }

    public func reset() {
        lock.lock()
        staging.removeAll(keepingCapacity: true)
        fracPos = 0.0
        prevL = 0.0
        prevR = 0.0
        hasPrev = false
        lock.unlock()
    }

    /// Appends interleaved stereo Float32 samples `[L0, R0, L1, R1, ...]` and emits complete 3840-byte packets.
    public func appendInterleavedFloat32(samples: UnsafeBufferPointer<Float>, sampleRate: Double, channels: Int) -> [Data] {
        guard sampleRate > 0, channels > 0, !samples.isEmpty else { return [] }
        let frameCount = samples.count / channels
        guard frameCount > 0 else { return [] }

        lock.lock()
        defer { lock.unlock() }

        if abs(sampleRate - Self.targetSampleRate) < 1.0 && channels == 2 {
            var bytes = [UInt8](repeating: 0, count: frameCount * 4)
            for i in 0..<frameCount {
                let l = floatToInt16LE(samples[i * 2])
                let r = floatToInt16LE(samples[i * 2 + 1])
                let base = i * 4
                bytes[base] = UInt8(truncatingIfNeeded: l)
                bytes[base + 1] = UInt8(truncatingIfNeeded: l >> 8)
                bytes[base + 2] = UInt8(truncatingIfNeeded: r)
                bytes[base + 3] = UInt8(truncatingIfNeeded: r >> 8)
            }
            staging.append(contentsOf: bytes)
        } else {
            let step = sampleRate / Self.targetSampleRate
            while fracPos < Double(frameCount) {
                let idx = Int(floor(fracPos))
                let t = Float(fracPos - Double(idx))
                let (l0, r0): (Float, Float)
                if idx <= 0 && hasPrev {
                    l0 = prevL
                    r0 = prevR
                } else {
                    let clampedIdx = max(0, min(frameCount - 1, idx))
                    l0 = samples[clampedIdx * channels]
                    r0 = channels >= 2 ? samples[clampedIdx * channels + 1] : l0
                }

                let nextIdx = min(frameCount - 1, max(0, idx + 1))
                let l1 = samples[nextIdx * channels]
                let r1 = channels >= 2 ? samples[nextIdx * channels + 1] : l1

                let outL = l0 + (l1 - l0) * t
                let outR = r0 + (r1 - r0) * t
                appendStereoSample(outL, outR)
                fracPos += step
            }
            fracPos -= Double(frameCount)
            if frameCount > 0 {
                prevL = samples[(frameCount - 1) * channels]
                prevR = channels >= 2 ? samples[(frameCount - 1) * channels + 1] : prevL
                hasPrev = true
            }
        }

        return drainPacketsLocked()
    }

    public func appendAudioBufferList(_ bufferList: UnsafePointer<AudioBufferList>, sampleRate: Double, isNonInterleaved: Bool) -> [Data] {
        let abl = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: bufferList))
        guard !abl.isEmpty else { return [] }

        if !isNonInterleaved || abl.count == 1 {
            let buf = abl[0]
            guard let mData = buf.mData, buf.mDataByteSize > 0 else { return [] }
            let channels = max(1, Int(buf.mNumberChannels))
            let floatCount = Int(buf.mDataByteSize) / MemoryLayout<Float>.size
            let ptr = mData.assumingMemoryBound(to: Float.self)
            return appendInterleavedFloat32(samples: UnsafeBufferPointer(start: ptr, count: floatCount), sampleRate: sampleRate, channels: channels)
        }

        // Non-interleaved planar buffers (ch0 in abl[0], ch1 in abl[1])
        let bufL = abl[0]
        let bufR = abl.count > 1 ? abl[1] : abl[0]
        guard let dataL = bufL.mData, let dataR = bufR.mData else { return [] }
        let frames = min(Int(bufL.mDataByteSize), Int(bufR.mDataByteSize)) / MemoryLayout<Float>.size
        guard frames > 0 else { return [] }

        let ptrL = dataL.assumingMemoryBound(to: Float.self)
        let ptrR = dataR.assumingMemoryBound(to: Float.self)
        var interleaved = [Float](repeating: 0, count: frames * 2)
        for i in 0..<frames {
            interleaved[i * 2] = ptrL[i]
            interleaved[i * 2 + 1] = ptrR[i]
        }
        return interleaved.withUnsafeBufferPointer {
            appendInterleavedFloat32(samples: $0, sampleRate: sampleRate, channels: 2)
        }
    }

    private func appendStereoSample(_ l: Float, _ r: Float) {
        let li = floatToInt16LE(l)
        let ri = floatToInt16LE(r)
        var bytes: [UInt8] = [
            UInt8(truncatingIfNeeded: li),
            UInt8(truncatingIfNeeded: li >> 8),
            UInt8(truncatingIfNeeded: ri),
            UInt8(truncatingIfNeeded: ri >> 8)
        ]
        staging.append(&bytes, count: 4)
    }

    private func floatToInt16LE(_ sample: Float) -> Int16 {
        let clamped = max(-1.0, min(1.0, sample.isFinite ? sample : 0.0))
        return Int16(clamping: Int(lrintf(clamped * 32767.0)))
    }

    private func drainPacketsLocked() -> [Data] {
        var out: [Data] = []
        while staging.count >= Self.packetBytes {
            let packet = staging.prefix(Self.packetBytes)
            out.append(Data(packet))
            staging.removeFirst(Self.packetBytes)
        }
        return out
    }
}
