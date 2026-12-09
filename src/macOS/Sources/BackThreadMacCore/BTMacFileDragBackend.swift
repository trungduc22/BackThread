import AppKit
import Foundation
import UniformTypeIdentifiers

/// Hybrid `NSFilePromiseProvider` subclass that also exposes `.fileURL` when a small (`<= 25 MiB`)
/// speculative file is already staged locally on disk so Chrome, Discord, and VS Code accept the drop
/// natively while Finder continues using `NSFilePromiseProvider`.
public final class BTHybridFilePromiseProvider: NSFilePromiseProvider, @unchecked Sendable {
    private var stagedURLProvider: (@Sendable () -> URL?)?

    public override init() {
        self.stagedURLProvider = nil
        super.init()
    }

    public convenience init(
        fileType: String,
        delegate: any NSFilePromiseProviderDelegate,
        stagedURLProvider: @escaping @Sendable () -> URL?
    ) {
        self.init()
        self.fileType = fileType
        self.delegate = delegate
        self.stagedURLProvider = stagedURLProvider
    }

    public override func writableTypes(for pasteboard: NSPasteboard) -> [NSPasteboard.PasteboardType] {
        var types = super.writableTypes(for: pasteboard)
        if stagedURLProvider?() != nil, !types.contains(.fileURL) {
            types.append(.fileURL)
        }
        return types
    }

    public override func pasteboardPropertyList(forType type: NSPasteboard.PasteboardType) -> Any? {
        if type == .fileURL, let url = stagedURLProvider?() {
            return url.absoluteString
        }
        return super.pasteboardPropertyList(forType: type)
    }
}

/// Native macOS Cross-OS Seamless File Drag backend:
/// 1. 2px invisible borderless screen-edge drag catchers (`NSDraggingDestination`) — zero Finder injection, always Copy semantics.
/// 2. True native macOS drop source (`NSFilePromiseProvider` + `beginDraggingSession`) so Finder, Desktop, Chrome, Discord,
///    and VS Code natively highlight and accept promised or speculatively pre-streamed files & streaming directories.
@MainActor
public final class BTMacFileDragBackend: NSObject {
    public var onEdgeFilesDragged: ((BTScreenEdge, [URL], CGPoint) -> Void)?
    public var onLog: ((String) -> Void)?

    private var edgeWindows: [BTScreenEdge: NSWindow] = [:]
    private var activeSessions: [UUID: (window: NSWindow, controller: BTFilePromiseSession)] = [:]

    public func updateEdgeCatchers(edges: [BTScreenEdge]) {
        stopEdgeCatchers()
        guard let screen = NSScreen.main else { return }
        let frame = screen.frame
        let thickness: CGFloat = 2.0
        let margin: CGFloat = 24.0

        for edge in Set(edges) {
            let rect: NSRect
            switch edge {
            case .left:
                rect = NSRect(x: frame.minX, y: frame.minY + margin, width: thickness, height: max(64, frame.height - margin * 2))
            case .right:
                rect = NSRect(x: frame.maxX - thickness, y: frame.minY + margin, width: thickness, height: max(64, frame.height - margin * 2))
            case .top:
                rect = NSRect(x: frame.minX + margin, y: frame.maxY - thickness, width: max(64, frame.width - margin * 2), height: thickness)
            case .bottom:
                rect = NSRect(x: frame.minX + margin, y: frame.minY, width: max(64, frame.width - margin * 2), height: thickness)
            }

            let win = NSWindow(contentRect: rect, styleMask: [.borderless], backing: .buffered, defer: false)
            win.level = .statusBar
            win.isOpaque = false
            win.backgroundColor = .clear
            win.alphaValue = 0.01 // Invisible to user, still hit-tested by AppKit NSDraggingDestination
            win.hasShadow = false
            win.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle]

            let view = BTEdgeDropView(edge: edge) { [weak self] e, urls, pt in
                self?.onEdgeFilesDragged?(e, urls, pt)
            }
            view.frame = NSRect(origin: .zero, size: rect.size)
            win.contentView = view
            win.orderFrontRegardless()
            edgeWindows[edge] = win
        }
    }

    public func stopEdgeCatchers() {
        for (_, win) in edgeWindows {
            win.orderOut(nil)
            win.close()
        }
        edgeWindows.removeAll()
    }

    /// Starts a real native AppKit `NSFilePromiseProvider` drag session at the current mouse cursor
    /// so Finder, Desktop, Chrome, Discord, and VS Code natively highlight and accept the drop.
    public func startNativeFilePromiseDrag(
        offer: BTBulkDragOfferManifest,
        resolveStagedURL: (@Sendable (Int) -> URL?)? = nil,
        materializeItem: @escaping @Sendable (Int, URL) throws -> Void,
        onCompleted: @escaping @Sendable (Bool) -> Void
    ) {
        let mouseLoc = NSEvent.mouseLocation
        let hostRect = NSRect(x: mouseLoc.x - 16, y: mouseLoc.y - 16, width: 32, height: 32)
        let hostWindow = NSWindow(contentRect: hostRect, styleMask: [.borderless], backing: .buffered, defer: false)
        hostWindow.level = .floating
        hostWindow.isOpaque = false
        hostWindow.backgroundColor = .clear
        hostWindow.alphaValue = 0.01
        hostWindow.hasShadow = false
        hostWindow.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle]

        let hostView = NSView(frame: NSRect(x: 0, y: 0, width: 32, height: 32))
        hostWindow.contentView = hostView
        hostWindow.orderFrontRegardless()

        if !BTMacKvmBackend.isLeftMouseButtonPressed() {
            let mainHeight = NSScreen.screens.first?.frame.height ?? NSScreen.main?.frame.height ?? 1080
            let cgPoint = CGPoint(x: mouseLoc.x, y: max(0, mainHeight - mouseLoc.y))
            BTMacKvmBackend.postTaggedLeftMouseDown(at: cgPoint)
        }

        let sessionId = UUID()
        let session = BTFilePromiseSession(offer: offer, materializeItem: materializeItem) { [weak self] ok in
            Task { @MainActor in
                if let entry = self?.activeSessions.removeValue(forKey: sessionId) {
                    entry.window.orderOut(nil)
                    entry.window.close()
                }
                onCompleted(ok)
            }
        }
        activeSessions[sessionId] = (hostWindow, session)

        var draggingItems: [NSDraggingItem] = []
        for item in offer.items {
            let utType: UTType
            if item.isDirectory {
                utType = .folder
            } else {
                let ext = URL(fileURLWithPath: item.name).pathExtension
                utType = (!ext.isEmpty ? UTType(filenameExtension: ext) : nil) ?? .data
            }
            let itemIdx = item.index
            let provider = BTHybridFilePromiseProvider(fileType: utType.identifier, delegate: session) {
                resolveStagedURL?(itemIdx)
            }
            provider.userInfo = item.index
            let dragItem = NSDraggingItem(pasteboardWriter: provider)
            let icon = NSWorkspace.shared.icon(for: utType)
            icon.size = NSSize(width: 48, height: 48)
            dragItem.setDraggingFrame(NSRect(x: 0, y: 0, width: 48, height: 48), contents: icon)
            draggingItems.append(dragItem)
        }

        if let syntheticEvent = NSEvent.mouseEvent(
            with: .leftMouseDragged,
            location: NSPoint(x: 16, y: 16),
            modifierFlags: [],
            timestamp: ProcessInfo.processInfo.systemUptime,
            windowNumber: hostWindow.windowNumber,
            context: nil,
            eventNumber: 0,
            clickCount: 1,
            pressure: 1.0
        ) {
            hostView.beginDraggingSession(with: draggingItems, event: syntheticEvent, source: session)
            onLog?("Started native macOS NSFilePromiseProvider drag session (\(offer.items.count) item(s), mode=\(offer.mode))")
        } else {
            if let entry = activeSessions.removeValue(forKey: sessionId) {
                entry.window.orderOut(nil)
                entry.window.close()
            }
            onCompleted(false)
        }
    }
}

private final class BTEdgeDropView: NSView {
    private let edge: BTScreenEdge
    private let onFiles: (BTScreenEdge, [URL], CGPoint) -> Void
    private var firedForDrag = false

    init(edge: BTScreenEdge, onFiles: @escaping (BTScreenEdge, [URL], CGPoint) -> Void) {
        self.edge = edge
        self.onFiles = onFiles
        super.init(frame: .zero)
        registerForDraggedTypes([.fileURL])
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) unavailable") }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        firedForDrag = false
        let urls = extractURLs(from: sender.draggingPasteboard)
        guard !urls.isEmpty else { return [] }
        firedForDrag = true
        onFiles(edge, urls, NSEvent.mouseLocation)
        return .copy // ALWAYS Copy semantics (never delete source files)
    }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        firedForDrag ? .copy : []
    }

    override func draggingExited(_ sender: NSDraggingInfo?) {
        firedForDrag = false
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        if !firedForDrag {
            let urls = extractURLs(from: sender.draggingPasteboard)
            if !urls.isEmpty {
                onFiles(edge, urls, NSEvent.mouseLocation)
            }
        }
        firedForDrag = false
        return true
    }

    private func extractURLs(from pb: NSPasteboard) -> [URL] {
        let options: [NSPasteboard.ReadingOptionKey: Any] = [.urlReadingFileURLsOnly: true]
        return (pb.readObjects(forClasses: [NSURL.self], options: options) as? [URL]) ?? []
    }
}

private final class BTFilePromiseSession: NSObject, NSDraggingSource, NSFilePromiseProviderDelegate, @unchecked Sendable {
    private let offer: BTBulkDragOfferManifest
    private let materializeItem: @Sendable (Int, URL) throws -> Void
    private let onFinished: @Sendable (Bool) -> Void
    private let stateLock = NSLock()
    private var dragEnded = false
    private var dropAccepted = false
    private var completedPromises = 0
    private var finalized = false
    private let workQueue: OperationQueue = {
        let q = OperationQueue()
        q.name = "app.backthread.mac.filepromise"
        q.qualityOfService = .userInitiated
        q.maxConcurrentOperationCount = 2
        return q
    }()

    init(
        offer: BTBulkDragOfferManifest,
        materializeItem: @escaping @Sendable (Int, URL) throws -> Void,
        onFinished: @escaping @Sendable (Bool) -> Void
    ) {
        self.offer = offer
        self.materializeItem = materializeItem
        self.onFinished = onFinished
    }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        .copy
    }

    func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) {
        let accepted = (operation != [])
        stateLock.lock()
        dragEnded = true
        dropAccepted = accepted
        let shouldFinalizeNow = !accepted || completedPromises >= offer.items.count
        let alreadyFinalized = finalized
        if shouldFinalizeNow { finalized = true }
        stateLock.unlock()

        if shouldFinalizeNow && !alreadyFinalized {
            onFinished(accepted)
        } else if accepted && !alreadyFinalized {
            // Keep BTFilePromiseSession retained (NSFilePromiseProvider.delegate is weak!) while
            // Finder / target app asynchronously calls writePromiseTo on workQueue.
            DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 600) { [weak self] in
                guard let self else { return }
                self.finishIfNeeded(success: false)
            }
        }
    }

    func filePromiseProvider(_ filePromiseProvider: NSFilePromiseProvider, fileNameForType fileType: String) -> String {
        let idx = (filePromiseProvider.userInfo as? Int) ?? 0
        guard idx >= 0, idx < offer.items.count else { return "BackThreadFile" }
        return (try? BTBulkPathGuard.sanitizeItemName(offer.items[idx].name)) ?? "BackThreadFile"
    }

    func operationQueue(for filePromiseProvider: NSFilePromiseProvider) -> OperationQueue {
        workQueue
    }

    func filePromiseProvider(_ filePromiseProvider: NSFilePromiseProvider, writePromiseTo url: URL, completionHandler: @escaping (Error?) -> Void) {
        let idx = (filePromiseProvider.userInfo as? Int) ?? 0
        var writeError: Error?
        do {
            try materializeItem(idx, url)
        } catch {
            writeError = error
        }
        completionHandler(writeError)

        stateLock.lock()
        completedPromises += 1
        let readyToFinish = dragEnded && completedPromises >= offer.items.count
        stateLock.unlock()

        if readyToFinish {
            finishIfNeeded(success: writeError == nil)
        }
    }

    private func finishIfNeeded(success: Bool) {
        stateLock.lock()
        guard !finalized else {
            stateLock.unlock()
            return
        }
        finalized = true
        let ok = dropAccepted && success
        stateLock.unlock()
        onFinished(ok)
    }
}
