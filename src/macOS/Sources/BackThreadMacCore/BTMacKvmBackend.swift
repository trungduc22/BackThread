import AppKit
import CoreGraphics
import Foundation

/// Native macOS Spatial KVM backend:
/// - Capture via `CGEventTap` + `CGAssociateMouseAndMouseCursorPosition(0)` + cursor hide
/// - Injection via `CGEvent` (mouse move/drag, buttons, pixel scroll wheel, HID keys with optional Ctrl<->Cmd swap,
///   and `keyboardSetUnicodeString` for Vietnamese IME / Unicode text commits)
/// - Fail-safe release hotkey (`Ctrl+Option+Home` / double `ScrollLock`/`F14`) + 500ms disconnect watchdog
public final class BTMacKvmBackend: @unchecked Sendable {
    public static let injectTag: Int64 = 0x4254_4B56 // "BTKV"

    public let layout: BTMeshLayoutEngine
    public let localNodeId: String

    public var onEdgeCrossed: (@Sendable (BTEdgeCrossingDecision) -> Void)?
    public var onCapturedInput: (@Sendable (BTInputPayload) -> Void)?
    public var onFailsafeReleased: (@Sendable () -> Void)?
    public var onReturnEdgeHit: (@Sendable (BTScreenEdge, Int) -> Void)?
    public var onLog: (@Sendable (String) -> Void)?

    private let lock = NSLock()
    private let dwell = BTEdgeDwellTracker()
    private let failsafe = BTFailsafeHotkeyDetector()
    private let watchdog = BTKvmInputWatchdog()

    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var tapThread: Thread?
    private var tapRunLoop: CFRunLoop?
    private var watchdogTimer: DispatchSourceTimer?

    private var running = false
    private var capturingForRemote = false
    private var swapCtrlCmdForTarget = true
    private var edgeDwellMs = 120
    private var cornerDeadZonePx = 24
    private var localModifiers: BTInputModifiers = []

    private var returnEdge: BTScreenEdge?
    private var pressedMouseMask: UInt32 = 0
    private var currentInjectedCursor = CGPoint(x: 400, y: 400)

    public init(layout: BTMeshLayoutEngine, localNodeId: String) {
        self.layout = layout
        self.localNodeId = localNodeId
    }

    public static func currentScreenMetrics() -> BTScreenMetrics {
        let bounds = CGDisplayBounds(CGMainDisplayID())
        let scale = NSScreen.main?.backingScaleFactor ?? 1.0
        return BTScreenMetrics(
            width: max(1, Int(bounds.width)),
            height: max(1, Int(bounds.height)),
            scale: Double(scale),
            originX: Int(bounds.origin.x),
            originY: Int(bounds.origin.y)
        )
    }

    public var isCapturingRemote: Bool {
        lock.lock()
        let v = capturingForRemote
        lock.unlock()
        return v
    }

    public var isBeingControlledRemotely: Bool {
        watchdog.isActive
    }

    public var isEventTapRunning: Bool {
        lock.lock()
        let active = eventTap != nil
        lock.unlock()
        return active
    }

    public static func isLeftMouseButtonPressed() -> Bool {
        CGEventSource.buttonState(.combinedSessionState, button: .left)
    }

    public func updateSettings(dwellMs: Int, deadZonePx: Int) {
        lock.lock()
        edgeDwellMs = min(1000, max(0, dwellMs))
        cornerDeadZonePx = min(200, max(0, deadZonePx))
        lock.unlock()
    }

    public func start() {
        lock.lock()
        if running { lock.unlock(); return }
        running = true
        lock.unlock()

        let timer = DispatchSource.makeTimerSource(queue: DispatchQueue.global(qos: .userInteractive))
        timer.schedule(deadline: .now() + .milliseconds(100), repeating: .milliseconds(100))
        timer.setEventHandler { [weak self] in
            self?.pollWatchdog()
        }
        watchdogTimer = timer
        timer.resume()

        let thread = Thread { [weak self] in
            self?.runEventTapLoop()
        }
        thread.name = "BackThread.MacKvmEventTap"
        tapThread = thread
        thread.start()
    }

    public func stop() {
        lock.lock()
        if !running { lock.unlock(); return }
        running = false
        let rl = tapRunLoop
        tapRunLoop = nil
        lock.unlock()

        exitRemoteCapture(warpPoint: nil)
        forceReleaseAllInjected()

        watchdogTimer?.cancel()
        watchdogTimer = nil

        if let rl {
            CFRunLoopStop(rl)
        }
        tapThread = nil
    }

    public static func postTaggedEscape() {
        for isDown in [true, false] {
            if let ev = CGEvent(keyboardEventSource: nil, virtualKey: 53, keyDown: isDown) {
                ev.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
                ev.post(tap: .cghidEventTap)
            }
        }
    }

    public static func postTaggedLeftMouseDown(at cgPoint: CGPoint) {
        if let ev = CGEvent(mouseEventSource: nil, mouseType: .leftMouseDown, mouseCursorPosition: cgPoint, mouseButton: .left) {
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
            ev.post(tap: .cghidEventTap)
        }
    }

    @discardableResult
    public func enterRemoteCapture(swapCtrlCmd: Bool, cancelLocalDrag: Bool = false) -> Bool {
        let leftHeld = Self.isLeftMouseButtonPressed()
        lock.lock()
        capturingForRemote = true
        swapCtrlCmdForTarget = swapCtrlCmd
        localModifiers = []
        dwell.reset()
        failsafe.reset()
        lock.unlock()

        if cancelLocalDrag && leftHeld {
            // Abort Finder's local drag modal cleanly before parking cursor across edge (Copy semantics).
            Self.postTaggedEscape()
        }

        CGAssociateMouseAndMouseCursorPosition(boolean_t(0))
        CGDisplayHideCursor(CGMainDisplayID())
        return leftHeld
    }

    public func exitRemoteCapture(warpPoint: (x: Int, y: Int)?) {
        lock.lock()
        let wasCapturing = capturingForRemote
        capturingForRemote = false
        localModifiers = []
        dwell.reset()
        lock.unlock()

        if wasCapturing {
            CGAssociateMouseAndMouseCursorPosition(boolean_t(1))
            CGDisplayShowCursor(CGMainDisplayID())
            if let pt = warpPoint {
                CGWarpMouseCursorPosition(CGPoint(x: CGFloat(pt.x), y: CGFloat(pt.y)))
            }
        }
    }

    public func beginRemoteTargetSession(entryEdge: BTScreenEdge, normalizedCoord: Int) {
        let metrics = Self.currentScreenMetrics()
        let pt = BTMeshLayoutEngine.mapEntryPoint(entryEdge: entryEdge, normalizedCoord: normalizedCoord, width: metrics.width, height: metrics.height)
        lock.lock()
        returnEdge = entryEdge
        currentInjectedCursor = CGPoint(x: CGFloat(pt.x), y: CGFloat(pt.y))
        lock.unlock()
        watchdog.recordActivity(nowMs: Self.nowMs())
        CGWarpMouseCursorPosition(CGPoint(x: CGFloat(pt.x), y: CGFloat(pt.y)))
    }

    public func injectInputPayload(_ payload: BTInputPayload) {
        let now = Self.nowMs()
        switch payload.kind {
        case .heartbeat:
            watchdog.recordActivity(nowMs: now)

        case .releaseAll:
            forceReleaseAllInjected()

        case .edgeEnter:
            let edge = BTScreenEdge(rawValue: payload.flags) ?? .left
            let norm = Int((edge == .left || edge == .right) ? payload.dy : payload.dx)
            beginRemoteTargetSession(entryEdge: edge, normalizedCoord: norm)

        case .mouseRel:
            watchdog.recordActivity(nowMs: now)
            let bounds = CGDisplayBounds(CGMainDisplayID())
            lock.lock()
            let cur = currentInjectedCursor
            let nx = min(bounds.maxX - 1, max(bounds.minX, cur.x + CGFloat(payload.dx)))
            let ny = min(bounds.maxY - 1, max(bounds.minY, cur.y + CGFloat(payload.dy)))
            currentInjectedCursor = CGPoint(x: nx, y: ny)
            let mask = pressedMouseMask
            lock.unlock()
            postMouseMove(to: CGPoint(x: nx, y: ny), dx: payload.dx, dy: payload.dy, pressedMask: mask)
            checkReturnEdge(at: CGPoint(x: nx, y: ny), bounds: bounds)

        case .mouseAbs:
            watchdog.recordActivity(nowMs: now)
            let bounds = CGDisplayBounds(CGMainDisplayID())
            let nx = bounds.minX + (CGFloat(payload.dx) / 65535.0) * bounds.width
            let ny = bounds.minY + (CGFloat(payload.dy) / 65535.0) * bounds.height
            lock.lock()
            currentInjectedCursor = CGPoint(x: nx, y: ny)
            let mask = pressedMouseMask
            lock.unlock()
            postMouseMove(to: CGPoint(x: nx, y: ny), dx: 0, dy: 0, pressedMask: mask)
            checkReturnEdge(at: CGPoint(x: nx, y: ny), bounds: bounds)

        case .mouseButton:
            let down = BTInputFlags(rawValue: payload.flags).contains(.pressed)
            watchdog.recordMouseButton(buttonId: payload.hidUsage, pressed: down, nowMs: now)
            injectMouseButton(buttonId: payload.hidUsage, down: down)

        case .mouseWheel:
            watchdog.recordActivity(nowMs: now)
            let scaleDelta: (Int32) -> Int32 = { d in
                guard d != 0 else { return 0 }
                let s = d / 12
                return s != 0 ? s : (d > 0 ? 1 : -1)
            }
            let vLines = scaleDelta(payload.dy)
            let hLines = scaleDelta(payload.dx)
            if let ev = CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 2, wheel1: vLines, wheel2: hLines, wheel3: 0) {
                ev.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
                ev.post(tap: .cghidEventTap)
            }

        case .key:
            let flags = BTInputFlags(rawValue: payload.flags)
            let down = flags.contains(.pressed)
            let swap = flags.contains(.swapCtrlCmd)
            let (hid, mods) = BTHidKeyMap.applySwapCtrlCmd(hidUsage: payload.hidUsage, modifiers: payload.modifiers, swap: swap)
            watchdog.recordKey(hidUsage: hid, pressed: down, nowMs: now)
            injectHidKey(hidUsage: hid, modifiers: mods, down: down)

        case .unicodeText:
            watchdog.recordActivity(nowMs: now)
            if let text = payload.unicodeText, !text.isEmpty {
                injectUnicodeText(text)
            }

        case .edgeExit:
            break
        }
    }

    public func forceReleaseAllInjected() {
        let released = watchdog.releaseAll()
        lock.lock()
        returnEdge = nil
        pressedMouseMask = 0
        lock.unlock()

        for btn in released.buttons {
            injectMouseButton(buttonId: btn, down: false)
        }
        for hid in released.keys {
            injectHidKey(hidUsage: hid, modifiers: [], down: false)
        }
    }

    private func pollWatchdog() {
        let res = watchdog.checkTimeout(nowMs: Self.nowMs(), timeoutMs: BTKvmInputWatchdog.defaultTimeoutMs)
        guard res.timedOut else { return }
        lock.lock()
        returnEdge = nil
        pressedMouseMask = 0
        lock.unlock()
        for btn in res.buttons { injectMouseButton(buttonId: btn, down: false) }
        for hid in res.keys { injectHidKey(hidUsage: hid, modifiers: [], down: false) }
        onLog?("macOS KVM 500ms watchdog auto-released \(res.keys.count) key(s) and \(res.buttons.count) button(s).")
    }

    private func checkReturnEdge(at point: CGPoint, bounds: CGRect) {
        lock.lock()
        let expected = returnEdge
        lock.unlock()
        guard let expected else { return }

        let hit: Bool
        switch expected {
        case .left: hit = point.x <= bounds.minX + 1
        case .right: hit = point.x >= bounds.maxX - 2
        case .top: hit = point.y <= bounds.minY + 1
        case .bottom: hit = point.y >= bounds.maxY - 2
        }
        guard hit else { return }

        let frac: Double = (expected == .left || expected == .right)
            ? min(1.0, max(0.0, Double((point.y - bounds.minY) / max(1, bounds.height))))
            : min(1.0, max(0.0, Double((point.x - bounds.minX) / max(1, bounds.width))))
        let norm = Int((frac * 65535.0).rounded())
        forceReleaseAllInjected()
        onReturnEdgeHit?(expected, norm)
    }

    private func postMouseMove(to pt: CGPoint, dx: Int32, dy: Int32, pressedMask: UInt32) {
        let type: CGEventType
        let btn: CGMouseButton
        if (pressedMask & 1) != 0 {
            type = .leftMouseDragged
            btn = .left
        } else if (pressedMask & 2) != 0 {
            type = .rightMouseDragged
            btn = .right
        } else if (pressedMask & 4) != 0 {
            type = .otherMouseDragged
            btn = .center
        } else {
            type = .mouseMoved
            btn = .left
        }
        if let ev = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: pt, mouseButton: btn) {
            ev.setIntegerValueField(.mouseEventDeltaX, value: Int64(dx))
            ev.setIntegerValueField(.mouseEventDeltaY, value: Int64(dy))
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
            ev.post(tap: .cghidEventTap)
        }
    }

    private func injectMouseButton(buttonId: UInt16, down: Bool) {
        lock.lock()
        let bit: UInt32 = 1 << UInt32(max(0, Int(buttonId) - 1))
        if down { pressedMouseMask |= bit } else { pressedMouseMask &= ~bit }
        let pt = CGEvent(source: nil)?.location ?? currentInjectedCursor
        lock.unlock()

        let evType: CGEventType
        let cgBtn: CGMouseButton
        switch buttonId {
        case BTMouseButtonId.left:
            evType = down ? .leftMouseDown : .leftMouseUp
            cgBtn = .left
        case BTMouseButtonId.right:
            evType = down ? .rightMouseDown : .rightMouseUp
            cgBtn = .right
        case BTMouseButtonId.middle:
            evType = down ? .otherMouseDown : .otherMouseUp
            cgBtn = .center
        default:
            evType = down ? .otherMouseDown : .otherMouseUp
            cgBtn = CGMouseButton(rawValue: UInt32(buttonId - 1)) ?? .center
        }
        if let ev = CGEvent(mouseEventSource: nil, mouseType: evType, mouseCursorPosition: pt, mouseButton: cgBtn) {
            if buttonId >= BTMouseButtonId.middle {
                ev.setIntegerValueField(.mouseEventButtonNumber, value: Int64(buttonId - 1))
            }
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
            ev.post(tap: .cghidEventTap)
        }
    }

    private func injectHidKey(hidUsage: UInt16, modifiers: BTInputModifiers, down: Bool) {
        guard let macKey = BTHidKeyMap.hidToMacKeyCode(hidUsage) else { return }
        let isModifier = (hidUsage >= BTHidKeyMap.hidLeftCtrl && hidUsage <= BTHidKeyMap.hidRightGui) || hidUsage == 0x39
        if let ev = CGEvent(keyboardEventSource: nil, virtualKey: CGKeyCode(macKey), keyDown: down) {
            if isModifier {
                ev.type = .flagsChanged
            }
            ev.flags = cgFlags(from: modifiers)
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
            ev.post(tap: .cghidEventTap)
        }
    }

    private func injectUnicodeText(_ text: String) {
        let utf16 = Array(text.utf16)
        guard !utf16.isEmpty else { return }
        if let down = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: true),
           let up = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: false) {
            utf16.withUnsafeBufferPointer { ptr in
                if let base = ptr.baseAddress {
                    down.keyboardSetUnicodeString(stringLength: utf16.count, unicodeString: base)
                    up.keyboardSetUnicodeString(stringLength: utf16.count, unicodeString: base)
                }
            }
            down.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
            up.setIntegerValueField(.eventSourceUserData, value: Self.injectTag)
            down.post(tap: .cghidEventTap)
            up.post(tap: .cghidEventTap)
        }
    }

    private func cgFlags(from mods: BTInputModifiers) -> CGEventFlags {
        var flags: CGEventFlags = []
        if mods.contains(.leftCtrl) || mods.contains(.rightCtrl) { flags.insert(.maskControl) }
        if mods.contains(.leftShift) || mods.contains(.rightShift) { flags.insert(.maskShift) }
        if mods.contains(.leftAlt) || mods.contains(.rightAlt) { flags.insert(.maskAlternate) }
        if mods.contains(.leftMeta) || mods.contains(.rightMeta) { flags.insert(.maskCommand) }
        if mods.contains(.capsLock) { flags.insert(.maskAlphaShift) }
        return flags
    }

    private func btModifiers(from flags: CGEventFlags) -> BTInputModifiers {
        var mods: BTInputModifiers = []
        if flags.contains(.maskControl) { mods.insert(.leftCtrl) }
        if flags.contains(.maskShift) { mods.insert(.leftShift) }
        if flags.contains(.maskAlternate) { mods.insert(.leftAlt) }
        if flags.contains(.maskCommand) { mods.insert(.leftMeta) }
        if flags.contains(.maskAlphaShift) { mods.insert(.capsLock) }
        return mods
    }

    private func runEventTapLoop() {
        let mask: CGEventMask =
            (1 << CGEventType.mouseMoved.rawValue)
            | (1 << CGEventType.leftMouseDown.rawValue)
            | (1 << CGEventType.leftMouseUp.rawValue)
            | (1 << CGEventType.rightMouseDown.rawValue)
            | (1 << CGEventType.rightMouseUp.rawValue)
            | (1 << CGEventType.otherMouseDown.rawValue)
            | (1 << CGEventType.otherMouseUp.rawValue)
            | (1 << CGEventType.leftMouseDragged.rawValue)
            | (1 << CGEventType.rightMouseDragged.rawValue)
            | (1 << CGEventType.otherMouseDragged.rawValue)
            | (1 << CGEventType.scrollWheel.rawValue)
            | (1 << CGEventType.keyDown.rawValue)
            | (1 << CGEventType.keyUp.rawValue)
            | (1 << CGEventType.flagsChanged.rawValue)

        let userInfo = Unmanaged.passUnretained(self).toOpaque()
        guard let tap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: mask,
            callback: { _, type, event, refcon -> Unmanaged<CGEvent>? in
                guard let refcon else { return Unmanaged.passUnretained(event) }
                let backend = Unmanaged<BTMacKvmBackend>.fromOpaque(refcon).takeUnretainedValue()
                return backend.handleTapEvent(type: type, event: event)
            },
            userInfo: userInfo
        ) else {
            onLog?("macOS CGEventTap unavailable — grant Accessibility permission to enable KVM capture.")
            return
        }

        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        let rl = CFRunLoopGetCurrent()
        lock.lock()
        eventTap = tap
        runLoopSource = source
        tapRunLoop = rl
        lock.unlock()

        CFRunLoopAddSource(rl, source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        CFRunLoopRun()

        CGEvent.tapEnable(tap: tap, enable: false)
        if let source {
            CFRunLoopRemoveSource(rl, source, .commonModes)
        }
        lock.lock()
        eventTap = nil
        runLoopSource = nil
        tapRunLoop = nil
        lock.unlock()
    }

    private func handleTapEvent(type: CGEventType, event: CGEvent) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            if let tap = eventTap { CGEvent.tapEnable(tap: tap, enable: true) }
            return Unmanaged.passUnretained(event)
        }
        if event.getIntegerValueField(.eventSourceUserData) == Self.injectTag {
            return Unmanaged.passUnretained(event)
        }

        let now = Self.nowMs()
        let tsUs = UInt64(now) * 1000
        lock.lock()
        let capturing = capturingForRemote
        let swap = swapCtrlCmdForTarget
        let dwellMs = edgeDwellMs
        let deadZone = cornerDeadZonePx
        lock.unlock()

        if !capturing {
            if type == .mouseMoved || type == .leftMouseDragged {
                let pt = event.location
                let bounds = CGDisplayBounds(CGMainDisplayID())
                var edge: BTScreenEdge?
                if pt.x <= bounds.minX + 1 { edge = .left }
                else if pt.x >= bounds.maxX - 2 { edge = .right }
                else if pt.y <= bounds.minY + 1 { edge = .top }
                else if pt.y >= bounds.maxY - 2 { edge = .bottom }

                if dwell.update(edge: edge, nowMs: now, dwellMs: dwellMs), let edge {
                    if let decision = layout.resolveEdgeCrossing(
                        sourceNodeId: localNodeId,
                        edge: edge,
                        localX: Int(pt.x - bounds.minX),
                        localY: Int(pt.y - bounds.minY),
                        cornerDeadZonePx: deadZone
                    ) {
                        dwell.reset()
                        onEdgeCrossed?(decision)
                    }
                }
            }
            return Unmanaged.passUnretained(event)
        }

        let mods = btModifiers(from: event.flags)
        switch type {
        case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
            let dx = Int32(event.getIntegerValueField(.mouseEventDeltaX))
            let dy = Int32(event.getIntegerValueField(.mouseEventDeltaY))
            if dx != 0 || dy != 0 {
                onCapturedInput?(BTInputPayload(kind: .mouseRel, modifiers: mods, dx: dx, dy: dy, eventTimeUs: tsUs))
            }
            return nil

        case .leftMouseDown, .leftMouseUp:
            let fl: UInt16 = type == .leftMouseDown ? BTInputFlags.pressed.rawValue : 0
            onCapturedInput?(BTInputPayload(kind: .mouseButton, flags: fl, hidUsage: BTMouseButtonId.left, modifiers: mods, eventTimeUs: tsUs))
            return nil

        case .rightMouseDown, .rightMouseUp:
            let fl: UInt16 = type == .rightMouseDown ? BTInputFlags.pressed.rawValue : 0
            onCapturedInput?(BTInputPayload(kind: .mouseButton, flags: fl, hidUsage: BTMouseButtonId.right, modifiers: mods, eventTimeUs: tsUs))
            return nil

        case .otherMouseDown, .otherMouseUp:
            let btnNum = UInt16(event.getIntegerValueField(.mouseEventButtonNumber)) + 1
            let fl: UInt16 = type == .otherMouseDown ? BTInputFlags.pressed.rawValue : 0
            onCapturedInput?(BTInputPayload(kind: .mouseButton, flags: fl, hidUsage: btnNum, modifiers: mods, eventTimeUs: tsUs))
            return nil

        case .scrollWheel:
            let dy = Int32(event.getIntegerValueField(.scrollWheelEventPointDeltaAxis1)) * 12
            let dx = Int32(event.getIntegerValueField(.scrollWheelEventPointDeltaAxis2)) * 12
            onCapturedInput?(BTInputPayload(kind: .mouseWheel, flags: BTInputFlags.highRes.rawValue, modifiers: mods, dx: dx, dy: dy, eventTimeUs: tsUs))
            return nil

        case .keyDown, .keyUp:
            let keyCode = UInt16(event.getIntegerValueField(.keyboardEventKeycode))
            let hid = BTHidKeyMap.macKeyCodeToHid(keyCode)
            let isDown = (type == .keyDown)

            if isDown && failsafe.checkKeyDown(hidUsage: hid, modifiers: mods, nowMs: now) {
                exitRemoteCapture(warpPoint: nil)
                onFailsafeReleased?()
                return nil
            }

            // Detect non-ASCII committed Unicode (e.g. macOS Vietnamese Telex) and forward via UNICODE_TEXT.
            if isDown && mods.subtracting([.leftShift, .rightShift, .capsLock]).isEmpty {
                var chars = [UniChar](repeating: 0, count: 16)
                var actualLen = 0
                event.keyboardGetUnicodeString(maxStringLength: chars.count, actualStringLength: &actualLen, unicodeString: &chars)
                if actualLen > 0 {
                    let str = String(utf16CodeUnits: chars, count: actualLen)
                    if str.unicodeScalars.contains(where: { $0.value > 0x7F }) {
                        onCapturedInput?(BTInputPayload(kind: .unicodeText, modifiers: mods, eventTimeUs: tsUs, unicodeText: str))
                        return nil
                    }
                }
            }

            if hid != 0 {
                var fl: BTInputFlags = isDown ? [.pressed] : []
                if swap { fl.insert(.swapCtrlCmd) }
                onCapturedInput?(BTInputPayload(kind: .key, flags: fl.rawValue, hidUsage: hid, modifiers: mods, eventTimeUs: tsUs))
            }
            return nil

        case .flagsChanged:
            let keyCode = UInt16(event.getIntegerValueField(.keyboardEventKeycode))
            let hid = BTHidKeyMap.macKeyCodeToHid(keyCode)
            if hid != 0 {
                let pressed: Bool
                switch hid {
                case BTHidKeyMap.hidLeftCtrl, BTHidKeyMap.hidRightCtrl: pressed = event.flags.contains(.maskControl)
                case BTHidKeyMap.hidLeftShift, BTHidKeyMap.hidRightShift: pressed = event.flags.contains(.maskShift)
                case BTHidKeyMap.hidLeftAlt, BTHidKeyMap.hidRightAlt: pressed = event.flags.contains(.maskAlternate)
                case BTHidKeyMap.hidLeftGui, BTHidKeyMap.hidRightGui: pressed = event.flags.contains(.maskCommand)
                default: pressed = false
                }
                var fl: BTInputFlags = pressed ? [.pressed] : []
                if swap { fl.insert(.swapCtrlCmd) }
                onCapturedInput?(BTInputPayload(kind: .key, flags: fl.rawValue, hidUsage: hid, modifiers: mods, eventTimeUs: tsUs))
            }
            return nil

        default:
            return Unmanaged.passUnretained(event)
        }
    }

    private static func nowMs() -> Int64 {
        Int64(ProcessInfo.processInfo.systemUptime * 1000.0)
    }
}
