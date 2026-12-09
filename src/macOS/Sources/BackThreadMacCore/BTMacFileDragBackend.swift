import AppKit
import Foundation
import UniformTypeIdentifiers

/// Native macOS Cross-OS Seamless File Drag backend:
/// 1. 2px invisible borderless screen-edge drag catchers (`NSDraggingDestination`) — zero Finder injection, always Copy semantics.
/// 2. True native macOS drop source (`NSFilePromiseProvider` + `beginDraggingSession`) so Finder, Desktop, Chrome, Discord,
///    and VS Code natively highlight and accept promised or speculatively pre-streamed files & streaming directories.
@MainActor
public final class BTMacFileDragBackend: NSObject {
    public var onEdgeFilesDragged: ((BTScreenEdge, [URL], CGPoint) -> Void)?
    public var onLog: ((String) -> Void)?

    private var edgeWindows: [BTScreenEdge: NSWindow] = [:]
    private var activeDragHostWindow: NSWindow?
    private var activePromiseController: BTFilePromiseSession?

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

        let hostView = NSView(frame: NSRect(x: 0, y: 0, width: 32, height: 32))
        hostWindow.contentView = hostView
        hostWindow.orderFrontRegardless()

        let session = BTFilePromiseSession(offer: offer, materializeItem: materializeItem) { [weak self] ok in
            Task { @MainActor in
                self?.activeDragHostWindow?.orderOut(nil)
                self?.activeDragHostWindow = nil
                self?.activePromiseController = nil
                onCompleted(ok)
            }
        }
        activeDragHostWindow = hostWindow
        activePromiseController = session

        var draggingItems: [NSDraggingItem] = []
        for item in offer.items {
            let uti = item.isDirectory ? UTType.folder.identifier : UTType.data.identifier
            let provider = NSFilePromiseProvider(fileType: uti, delegate: session)
            provider.userInfo = item.index
            let dragItem = NSDraggingItem(pasteboardWriter: provider)
            let icon = NSWorkspace.shared.icon(for: item.isDirectory ? .folder : .data)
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
        onFinished(operation != [])
    }

    func filePromiseProvider(_ filePromiseProvider: NSFilePromiseProvider, fileNameForType fileType: String) -> String {
        let idx = (filePromiseProvider.userInfo as? Int) ?? 0
        guard idx >= 0, idx < offer.items.count else { return "BackThreadFile" }
        return offer.items[idx].name
    }

    func operationQueue(for filePromiseProvider: NSFilePromiseProvider) -> OperationQueue {
        workQueue
    }

    func filePromiseProvider(_ filePromiseProvider: NSFilePromiseProvider, writePromiseTo url: URL, completionHandler: @escaping (Error?) -> Void) {
        let idx = (filePromiseProvider.userInfo as? Int) ?? 0
        do {
            try materializeItem(idx, url)
            completionHandler(nil)
        } catch {
            completionHandler(error)
        }
    }
}
