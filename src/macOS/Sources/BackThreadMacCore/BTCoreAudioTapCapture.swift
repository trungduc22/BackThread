import CoreAudio
import Foundation

@available(macOS 14.2, *)
public final class BTCoreAudioTapCapture: @unchecked Sendable {
    private let lock = NSLock()
    private var tapID: AudioObjectID = kAudioObjectUnknown
    private var aggregateDeviceID: AudioObjectID = kAudioObjectUnknown
    private var ioProcID: AudioDeviceIOProcID?
    private var sampleRate: Double = 48_000.0
    private var isNonInterleaved: Bool = false
    private let packer = BTPcmPacker()
    private var onPcmPacket: ((Data) -> Void)?
    private var isRunning = false

    public init() {}

    public func start(onPcmPacket: @escaping (Data) -> Void) throws {
        lock.lock()
        if isRunning {
            self.onPcmPacket = onPcmPacket
            lock.unlock()
            return
        }
        self.onPcmPacket = onPcmPacket
        packer.reset()
        lock.unlock()

        var excludedProcesses: [AudioObjectID] = []
        if let selfProcObj = currentProcessAudioObjectID() {
            excludedProcesses.append(selfProcObj)
        }

        let tapDesc = CATapDescription(stereoGlobalTapButExcludeProcesses: excludedProcesses)
        tapDesc.name = "BackThread System Audio Tap"
        tapDesc.isPrivate = true
        tapDesc.muteBehavior = .unmuted

        var createdTapID: AudioObjectID = kAudioObjectUnknown
        let tapStatus = AudioHardwareCreateProcessTap(tapDesc, &createdTapID)
        guard tapStatus == noErr, createdTapID != kAudioObjectUnknown else {
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(tapStatus), userInfo: [
                NSLocalizedDescriptionKey: "AudioHardwareCreateProcessTap failed (OSStatus \(tapStatus)). Grant System Audio Recording permission in System Settings."
            ])
        }

        let aggDesc: [String: Any] = [
            kAudioAggregateDeviceNameKey as String: "BackThread Process Tap Aggregate",
            kAudioAggregateDeviceUIDKey as String: "app.backthread.tap.\(UUID().uuidString)",
            kAudioAggregateDeviceIsPrivateKey as String: true,
            kAudioAggregateDeviceIsStackedKey as String: false,
            kAudioAggregateDeviceTapAutoStartKey as String: true,
            kAudioAggregateDeviceTapListKey as String: [
                [
                    kAudioSubTapUIDKey as String: tapDesc.uuid.uuidString,
                    kAudioSubTapDriftCompensationKey as String: true
                ]
            ]
        ]

        var createdAggID: AudioObjectID = kAudioObjectUnknown
        let aggStatus = AudioHardwareCreateAggregateDevice(aggDesc as CFDictionary, &createdAggID)
        guard aggStatus == noErr, createdAggID != kAudioObjectUnknown else {
            AudioHardwareDestroyProcessTap(createdTapID)
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(aggStatus), userInfo: [
                NSLocalizedDescriptionKey: "AudioHardwareCreateAggregateDevice failed (OSStatus \(aggStatus))"
            ])
        }

        let format = readInputStreamFormat(deviceID: createdAggID)
        let capturedRate = format.mSampleRate > 0 ? format.mSampleRate : 48_000.0
        let capturedNonInterleaved = (format.mFormatFlags & kAudioFormatFlagIsNonInterleaved) != 0

        var createdIOProcID: AudioDeviceIOProcID?
        let ioStatus = AudioDeviceCreateIOProcIDWithBlock(&createdIOProcID, createdAggID, nil) { [weak self] _, inInputData, _, _, _ in
            guard let self else { return }
            let packets = self.packer.appendAudioBufferList(
                inInputData,
                sampleRate: capturedRate,
                isNonInterleaved: capturedNonInterleaved
            )
            guard !packets.isEmpty else { return }
            self.lock.lock()
            let cb = self.onPcmPacket
            self.lock.unlock()
            if let cb {
                for packet in packets {
                    cb(packet)
                }
            }
        }

        guard ioStatus == noErr, let createdIOProcID else {
            AudioHardwareDestroyAggregateDevice(createdAggID)
            AudioHardwareDestroyProcessTap(createdTapID)
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(ioStatus), userInfo: [
                NSLocalizedDescriptionKey: "AudioDeviceCreateIOProcIDWithBlock failed (OSStatus \(ioStatus))"
            ])
        }

        let startStatus = AudioDeviceStart(createdAggID, createdIOProcID)
        guard startStatus == noErr else {
            AudioDeviceDestroyIOProcID(createdAggID, createdIOProcID)
            AudioHardwareDestroyAggregateDevice(createdAggID)
            AudioHardwareDestroyProcessTap(createdTapID)
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(startStatus), userInfo: [
                NSLocalizedDescriptionKey: "AudioDeviceStart failed (OSStatus \(startStatus))"
            ])
        }

        lock.lock()
        tapID = createdTapID
        aggregateDeviceID = createdAggID
        ioProcID = createdIOProcID
        sampleRate = capturedRate
        isNonInterleaved = capturedNonInterleaved
        isRunning = true
        lock.unlock()
    }

    public func stop() {
        lock.lock()
        let agg = aggregateDeviceID
        let proc = ioProcID
        let tap = tapID
        aggregateDeviceID = kAudioObjectUnknown
        ioProcID = nil
        tapID = kAudioObjectUnknown
        isRunning = false
        onPcmPacket = nil
        lock.unlock()

        if agg != kAudioObjectUnknown, let proc {
            AudioDeviceStop(agg, proc)
            AudioDeviceDestroyIOProcID(agg, proc)
        }
        if agg != kAudioObjectUnknown {
            AudioHardwareDestroyAggregateDevice(agg)
        }
        if tap != kAudioObjectUnknown {
            AudioHardwareDestroyProcessTap(tap)
        }
        packer.reset()
    }

    deinit {
        stop()
    }

    private func currentProcessAudioObjectID() -> AudioObjectID? {
        var pid = ProcessInfo.processInfo.processIdentifier
        var objID: AudioObjectID = kAudioObjectUnknown
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyTranslatePIDToProcessObject,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let status = AudioObjectGetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &addr,
            UInt32(MemoryLayout<pid_t>.size),
            &pid,
            &size,
            &objID
        )
        return (status == noErr && objID != kAudioObjectUnknown) ? objID : nil
    }

    private func readInputStreamFormat(deviceID: AudioObjectID) -> AudioStreamBasicDescription {
        var asbd = AudioStreamBasicDescription()
        var size = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyStreamFormat,
            mScope: kAudioObjectPropertyScopeInput,
            mElement: kAudioObjectPropertyElementMain
        )
        _ = AudioObjectGetPropertyData(deviceID, &addr, 0, nil, &size, &asbd)
        return asbd
    }
}
