import AppKit
import Combine
import SwiftUI
import UniformTypeIdentifiers
import WebKit
import WorkLedgerCore

struct HTMLTaskPresentation {
    var page: TaskListPageID
    var slide: TaskListSlide?
    var effect: TaskListEffect
    var reduceMotion: Bool
    var columns: Int
    var textScale: Double
    var detailsMode: TaskDetailsMode
    var language: String
    var dark: Bool
    var draft: WorkTask?
    var planningToday: Date
    var weekStart: Int
    var isHistory: Bool
    var emptyTitle: String
    var emptyDetail: String
    var reveal: TaskReveal?
    var isTimeSensitive = false
    var timeFormat: AppTimeFormat = .system
    var cycle: WorkCycle? = nil

    var workCycle: WorkCycle { cycle ?? WorkCycle(firstWeekday: weekStart) }
}

struct HTMLTaskAction {
    enum Kind: String {
        case edit, toggle, star, stepToggle, stepEdit, stepAdd, stepRemove
        case nativeEditor, attachment, delete, drag, fileDrop, focus, dateRemove, navigate
        case draftCommit, planPreset, editState
    }

    let kind: Kind
    let taskID: UUID
    var field: String? = nil
    var value: String? = nil
    var itemID: UUID? = nil
    var bounds: CGRect? = nil
    var files: [URL] = []

    fileprivate init?(body: Any) {
        guard let message = body as? [String: Any], let type = message["type"] as? String,
              let kind = Kind(rawValue: type), kind != .fileDrop,
              let id = message["taskID"] as? String, let taskID = UUID(uuidString: id) else { return nil }
        let field = message["field"] as? String
        let value = message["value"] as? String
        let itemID = (message["itemID"] as? String).flatMap(UUID.init(uuidString:))
        guard (field?.utf8.count ?? 0) <= 64, (value?.utf8.count ?? 0) <= 1_000_000 else { return nil }

        var rect: CGRect?
        if let coordinates = message["bounds"] as? [String: Double],
           let x = coordinates["x"], let y = coordinates["y"], let width = coordinates["width"], let height = coordinates["height"],
           [x, y, width, height].allSatisfy({ $0.isFinite && abs($0) <= 100_000 }), width > 0, height > 0 {
            rect = CGRect(x: x, y: y, width: width, height: height)
        }
        self.init(kind: kind, taskID: taskID, field: field, value: value, itemID: itemID, bounds: rect)
    }

    init(kind: Kind, taskID: UUID, field: String? = nil, value: String? = nil, itemID: UUID? = nil,
         bounds: CGRect? = nil, files: [URL] = []) {
        self.kind = kind
        self.taskID = taskID
        self.field = field
        self.value = value
        self.itemID = itemID
        self.bounds = bounds
        self.files = files
    }
}

struct ProjectLogControls {
    struct Request {
        enum Action { case addEntry, manageMembers, exportEntries }
        let action: Action
        let id = UUID()
    }

    var showing = false
    var horizontal = true
    var memberID = "all"
    var search = ""
    var request: Request?
}

struct HTMLTaskWorkspace: NSViewRepresentable {
    var store: WorkStore
    var rows: [TaskListRow]
    var presentation: HTMLTaskPresentation
    var onAction: (HTMLTaskAction) -> Void
    var nativeEditor: (HTMLTaskAction, @escaping () -> Void) -> AnyView?
    var draftStorage: TaskDraftStorage? = nil
    var onFinishDraft: ((UUID) -> Bool)? = nil
    var projectLog = ProjectLogControls()
    var onProjectLogFilter: (String) -> Void = { _ in }

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> Browser {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.userContentController.add(context.coordinator, name: "workspace")
        let view = Browser(frame: .zero, configuration: configuration)
        view.navigationDelegate = context.coordinator
        view.workspace = context.coordinator
        view.registerForDraggedTypes(Array(Set(view.registeredDraggedTypes + [.fileURL])))
        context.coordinator.install(view)
        context.coordinator.update(self)
        context.coordinator.load()
        return view
    }

    func updateNSView(_ nsView: Browser, context: Context) { context.coordinator.update(self) }

    static func dismantleNSView(_ nsView: Browser, coordinator: Coordinator) {
        nsView.configuration.userContentController.removeScriptMessageHandler(forName: "workspace")
        nsView.navigationDelegate = nil
        coordinator.dismantle()
    }

    final class Browser: WKWebView {
        weak var workspace: Coordinator?

        override func draggingEntered(_ sender: any NSDraggingInfo) -> NSDragOperation {
            guard workspace?.canReceiveFiles(sender) == true else { return super.draggingEntered(sender) }
            workspace?.fileHover(sender.draggingLocation)
            return .copy
        }

        override func draggingUpdated(_ sender: any NSDraggingInfo) -> NSDragOperation {
            guard workspace?.canReceiveFiles(sender) == true else { return super.draggingUpdated(sender) }
            workspace?.fileHover(sender.draggingLocation)
            return .copy
        }

        override func draggingExited(_ sender: (any NSDraggingInfo)?) {
            workspace?.clearFileHover()
            if sender.map({ workspace?.canReceiveFiles($0) == true }) != true { super.draggingExited(sender) }
        }

        override func prepareForDragOperation(_ sender: any NSDraggingInfo) -> Bool {
            workspace?.canReceiveFiles(sender) == true || super.prepareForDragOperation(sender)
        }

        override func performDragOperation(_ sender: any NSDraggingInfo) -> Bool {
            guard let workspace, workspace.canReceiveFiles(sender) else { return super.performDragOperation(sender) }
            return workspace.receiveFiles(sender)
        }
    }

    @MainActor
    final class Coordinator: NSObject, WKNavigationDelegate, WKScriptMessageHandler, NSPopoverDelegate, NSDraggingSource {
        private weak var browser: Browser?
        private var workspace: HTMLTaskWorkspace?
        private var subscription: AnyCancellable?
        private var draftSubscription: AnyCancellable?
        private var editNotifications: Set<AnyCancellable> = []
        private var tasksByID: [UUID: WorkTask] = [:]
        private var tagsByID: [UUID: TaskTag] = [:]
        private var ready = false
        private var loadGeneration = 0
        private var needsApply = false
        private var queued = false
        private var applying = false
        private var lastView: WorkspaceView?
        private var handledLogRequest: UUID?
        private var sentTasks: [UUID: Card] = [:]
        private var records: [UUID: CachedCard] = [:]
        private var visibleIDs: Set<UUID> = []
        private var editingID: UUID?
        private var dirtyEditorID: UUID?
        private var editorFocused = false
        private var popover: NSPopover?
        private var eventMonitor: Any?
        private var mouseDown: NSEvent?
        private var dragEvent: NSEvent?
        private var pendingDrag: HTMLTaskAction?
        private var draggingID: UUID?
        private var fileHoverInFlight = false

        func install(_ view: Browser) {
            browser = view
            NotificationCenter.default.publisher(for: finishTaskEdits).sink { [weak self] note in
                guard let request = note.object as? TaskEditingExitRequest else { return }
                self?.finish(request)
            }.store(in: &editNotifications)
            NotificationCenter.default.publisher(for: flushTaskEdits).sink { [weak self] note in
                guard let request = note.object as? InlineFlushRequest, request.taskID == self?.dirtyEditorID else { return }
                request.failed = true
            }.store(in: &editNotifications)
            eventMonitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .leftMouseDragged, .leftMouseUp, .keyDown]) { [weak self] event in
                guard let self, let window = self.browser?.window,
                      event.window === window || (event.type == .leftMouseUp && self.mouseDown != nil) else { return event }
                return self.handleWindowEvent(event)
            }
        }

        private func handleWindowEvent(_ event: NSEvent) -> NSEvent? {
            switch event.type {
            case .leftMouseDown:
                mouseDown = event
                dragEvent = nil
                pendingDrag = nil
            case .leftMouseDragged:
                dragEvent = event
                if startPendingDrag() { return nil }
            case .leftMouseUp:
                mouseDown = nil
                dragEvent = nil
                pendingDrag = nil
            case .keyDown:
                let modifiers = event.modifierFlags.intersection([.command, .shift, .option, .control])
                if editorFocused, modifiers == .command, event.charactersIgnoringModifiers?.lowercased() == "a",
                   let browser, let responder = browser.window?.firstResponder as? NSView,
                   responder === browser || responder.isDescendant(of: browser) {
                    browser.evaluateJavaScript("window.workspace.selectAll()", completionHandler: nil)
                    return nil
                }
            default: break
            }
            return event
        }

        func dismantle() {
            if let eventMonitor { NSEvent.removeMonitor(eventMonitor) }
            eventMonitor = nil
            popover?.close()
            subscription?.cancel()
            draftSubscription?.cancel()
            editNotifications.removeAll()
        }

        private func finish(_ request: TaskEditingExitRequest) {
            if let dirtyEditorID, request.targets(dirtyEditorID) { request.fail(for: dirtyEditorID) }
            if !request.failed, let id = currentDraft?.id, request.targets(id), workspace?.onFinishDraft?(id) == false {
                request.fail(for: id)
            }
        }

        private var currentDraft: WorkTask? {
            guard let draft = workspace?.presentation.draft else { return nil }
            guard let storage = workspace?.draftStorage else { return draft }
            return storage.task?.id == draft.id ? storage.task : nil
        }

        func load() {
            #if SWIFT_PACKAGE
            let bundle = Bundle.module
            #else
            let bundle = Bundle.main
            #endif
            guard let url = bundle.url(forResource: "TaskWorkspace", withExtension: "html"),
                  let html = try? String(contentsOf: url, encoding: .utf8) else {
                workspace?.store.errorMessage = L("无法加载任务列表。")
                return
            }
            ready = false
            loadGeneration += 1
            applying = false
            lastView = nil
            editingID = nil
            dirtyEditorID = nil
            editorFocused = false
            sentTasks.removeAll()
            browser?.loadHTMLString(html, baseURL: nil)
        }

        func update(_ view: HTMLTaskWorkspace) {
            let previous = workspace
            workspace = view
            if previous?.presentation.page != view.presentation.page { popover?.close() }
            if previous?.store !== view.store {
                subscription = view.store.$data.sink { [weak self] data in
                    guard let self else { return }
                    self.tasksByID = Dictionary(data.tasks.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
                    self.tagsByID = Dictionary(data.tags.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
                    self.scheduleApply()
                }
            }
            if previous?.draftStorage !== view.draftStorage {
                draftSubscription = view.draftStorage?.changes.sink { [weak self] _ in self?.scheduleApply() }
            }
            scheduleApply()
        }

        private func scheduleApply() {
            needsApply = true
            guard ready, !queued, !applying else { return }
            queued = true
            DispatchQueue.main.async { [weak self] in
                guard let self else { return }
                self.queued = false
                self.apply()
            }
        }

        private func apply() {
            guard ready, needsApply, !applying, let workspace, let browser else { return }
            needsApply = false
            let presentation = workspace.presentation
            let context = CardContext(presentation)
            let activeDraft = currentDraft
            var newRecords: [UUID: CachedCard] = [:]
            let rows = workspace.rows.compactMap { row -> Row? in
                guard case .task(let original, let project) = row else { return Row(row, presentation: presentation) }
                let draft = activeDraft?.id == original.id
                guard let task = draft ? activeDraft : tasksByID[original.id] else { return nil }
                let tags = task.tagIDs.compactMap { tagsByID[$0] }
                let next = task.nextTaskID.flatMap { tasksByID[$0] }
                let record = records[task.id]
                if let record, record.task == task, record.project == project, record.tags == tags,
                   record.context == context, record.card.draft == draft,
                   record.card.nextTaskID == next?.id, record.nextTaskDue == next?.dueAt {
                    newRecords[task.id] = record
                } else {
                    newRecords[task.id] = CachedCard(task: task, project: project, tags: tags, context: context,
                                                     nextTaskDue: next?.dueAt,
                                                     card: Card(task, project: project, tags: tags, context: context, draft: draft, nextTask: next))
                }
                return Row(id: row.id, kind: "task", taskId: task.id)
            }
            records = newRecords
            visibleIDs = Set(newRecords.keys)
            let projectLog: ProjectLogPage?
            if case .project(let id) = presentation.page.scope,
               let project = workspace.store.data.projects.first(where: { $0.id == id }) {
                projectLog = ProjectLogPage(project, controls: workspace.projectLog, firstWeekday: presentation.workCycle.firstWeekday)
            } else {
                projectLog = nil
            }
            let view = WorkspaceView(presentation, rows: rows, projectLog: projectLog)
            let changed = newRecords.values.compactMap { record in
                sentTasks[record.task.id] == record.card ? nil : record.card
            }
            let removed = sentTasks.keys.filter { tasksByID[$0] == nil && newRecords[$0] == nil }
            guard lastView != view || !changed.isEmpty || !removed.isEmpty else {
                deliverLogRequest()
                return
            }

            do {
                let payload = Payload(page: view.page, rows: view.rows, tasks: changed, empty: view.empty,
                                      reveal: view.reveal, removedTaskIDs: removed)
                let json = try JSONSerialization.jsonObject(with: JSONEncoder().encode(payload))
                let generation = loadGeneration
                applying = true
                browser.callAsyncJavaScript("return window.workspace.apply(payload)", arguments: ["payload": json],
                                            in: nil, in: .page) { [weak self] result in
                    guard let self, self.loadGeneration == generation else { return }
                    self.applying = false
                    if case .success = result, self.ready {
                        self.lastView = view
                        for card in changed { self.sentTasks[card.id] = card }
                        for id in removed { self.sentTasks.removeValue(forKey: id) }
                        if !self.needsApply { self.deliverLogRequest() }
                    }
                    if self.needsApply { self.scheduleApply() }
                }
            } catch {
                workspace.store.errorMessage = localizedError(error)
            }
        }

        func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
            ready = true
            scheduleApply()
        }

        func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { load() }

        func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                     decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
            let localDocument = navigationAction.request.url?.absoluteString == "about:blank"
            decisionHandler(!ready && localDocument && navigationAction.targetFrame?.isMainFrame == true ? .allow : .cancel)
        }

        // A toolbar click may arrive while WebKit is still mounting the selected project.
        private func deliverLogRequest() {
            guard let workspace, workspace.projectLog.showing, let request = workspace.projectLog.request,
                  handledLogRequest != request.id, lastView?.page.projectLog?.showing == true else { return }
            handledLogRequest = request.id
            let method = switch request.action {
            case .addEntry: "openProjectLogEditor"
            case .manageMembers: "showProjectRoles"
            case .exportEntries: "openProjectLogExport"
            }
            browser?.evaluateJavaScript("window.workspace.\(method)()", completionHandler: nil)
        }

        private func receiveProjectLog(_ body: [String: Any]) {
            let requestID = body["requestID"] as? String
            guard let workspace, workspace.projectLog.showing, case .project(let activeID) = workspace.presentation.page.scope,
                  let rawID = body["projectID"] as? String, UUID(uuidString: rawID) == activeID,
                  let project = workspace.store.data.projects.first(where: { $0.id == activeID }),
                  let action = body["action"] as? String else {
                if let requestID, requestID.utf8.count <= 80 { finishLogRequest(requestID, error: L("请返回原项目后重试。")) }
                return
            }
            if action == "filterMember", let id = body["memberID"] as? String {
                if id == "all" || id == "self" {
                    workspace.onProjectLogFilter(id)
                } else if let memberID = UUID(uuidString: id), project.members?.contains(where: { $0.id == memberID }) == true {
                    workspace.onProjectLogFilter(memberID.uuidString)
                }
                return
            }
            if action == "openLink" {
                if let link = body["url"] as? String, project.logEntries?.contains(where: { $0.links.contains(link) }) == true,
                   ProjectLogEntry.isValidLink(link), let url = URL(string: link) {
                    NSWorkspace.shared.open(url)
                }
                return
            }
            guard let requestID, !requestID.isEmpty, requestID.utf8.count <= 80 else { return }
            var failure: String?
            do {
                switch action {
                case "exportEntries":
                    try exportLog(body, project: project, requestID: requestID)
                    return
                case "saveMember":
                    let member = try logRecord(body["member"], existing: project.members ?? [], expected: body["expected"])
                    _ = try workspace.store.saveProjectMember(projectID: activeID, member: member)
                case "saveEntry":
                    let entry = try logRecord(body["entry"], existing: project.logEntries ?? [], expected: body["expected"])
                    _ = try workspace.store.saveProjectLogEntry(projectID: activeID, entry: entry)
                case "deleteMember":
                    let id = try logID(body["memberID"])
                    try checkLogVersion(id, existing: project.members ?? [], expected: body["expected"])
                    _ = try workspace.store.deleteProjectMember(projectID: activeID, memberID: id)
                case "deleteEntry":
                    let id = try logID(body["entryID"])
                    try checkLogVersion(id, existing: project.logEntries ?? [], expected: body["expected"])
                    _ = try workspace.store.deleteProjectLogEntry(projectID: activeID, entryID: id)
                default: throw LedgerError.invalid(L("记录信息无效。"))
                }
                scheduleApply()
            } catch {
                failure = localizedError(error)
            }
            finishLogRequest(requestID, error: failure)
        }

        private func exportLog(_ body: [String: Any], project: Project, requestID: String) throws {
            guard let window = browser?.window, window.attachedSheet == nil,
                  let format = ProjectLogExport.Format(rawValue: body["format"] as? String ?? ""),
                  let start = body["startDay"] as? String, let end = body["endDay"] as? String else {
                throw LedgerError.invalid(L("记录信息无效。"))
            }
            let range = try ProjectLogExport.dayRange(from: start, to: end)
            let english = AppLocalization.languageIdentifier == "en"
            let panel = NSSavePanel()
            panel.title = L("导出日结记录")
            panel.allowedContentTypes = [UTType(filenameExtension: format.rawValue) ?? .data]
            panel.canCreateDirectories = true
            let safeName = project.name.components(separatedBy: .controlCharacters.union(CharacterSet(charactersIn: "/:")))
                .joined(separator: "-").prefix(40)
            panel.nameFieldStringValue = "\(safeName)-\(start)_\(end).\(format.rawValue)"
            panel.beginSheetModal(for: window) { [weak self] result in
                guard result == .OK, let url = panel.url else {
                    self?.finishLogRequest(requestID, error: nil)
                    return
                }
                // Export the snapshot the user chose, without blocking WebKit or the main thread.
                Task { @MainActor [weak self] in
                    do {
                        try await Task.detached(priority: .userInitiated) {
                            let bytes = try ProjectLogExport.data(project: project, range: range, format: format, english: english)
                            try bytes.write(to: url, options: .atomic)
                        }.value
                        self?.finishLogRequest(requestID, error: nil)
                    } catch {
                        self?.finishLogRequest(requestID, error: localizedError(error))
                    }
                }
            }
        }

        private func finishLogRequest(_ requestID: String, error failure: String?) {
            browser?.callAsyncJavaScript("window.workspace.projectLogResult(id, error)", arguments: [
                "id": requestID, "error": failure.map { $0 as Any } ?? NSNull()
            ], in: nil, in: .page, completionHandler: nil)
        }

        private func logID(_ raw: Any?) throws -> UUID {
            guard let raw = raw as? String, let id = UUID(uuidString: raw) else {
                throw LedgerError.invalid(L("记录信息无效。"))
            }
            return id
        }

        private func logRecord<Record: Decodable & Identifiable & Equatable>(_ raw: Any?, existing: [Record],
                                                                            expected: Any?) throws -> Record where Record.ID == UUID {
            guard var fields = raw as? [String: Any] else { throw LedgerError.invalid(L("记录信息无效。")) }
            if let rawID = fields["id"] {
                try checkLogVersion(logID(rawID), existing: existing, expected: expected)
            } else {
                fields["id"] = UUID().uuidString
            }
            return try decodeLogRecord(fields, as: Record.self)
        }

        private func checkLogVersion<Record: Decodable & Identifiable & Equatable>(_ id: UUID, existing: [Record],
                                                                                  expected: Any?) throws where Record.ID == UUID {
            guard let saved = existing.first(where: { $0.id == id }) else { throw LedgerError.notFound(L("记录已删除，请刷新后重试。")) }
            guard let original = expected as? [String: Any], try decodeLogRecord(original, as: Record.self) == saved else {
                throw LedgerError.conflict(L("这条记录已被修改。请重新打开后再保存。"))
            }
        }

        private func decodeLogRecord<Record: Decodable>(_ fields: [String: Any], as type: Record.Type) throws -> Record {
            let bytes = try JSONSerialization.data(withJSONObject: fields)
            guard bytes.count <= 1_048_576, let value = try? JSONDecoder().decode(type, from: bytes) else {
                throw LedgerError.invalid(L("记录信息无效。"))
            }
            return value
        }

        func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
            guard message.webView === browser, message.frameInfo.isMainFrame else { return }
            if let body = message.body as? [String: Any], body["type"] as? String == "projectLog" {
                receiveProjectLog(body)
                return
            }
            guard let action = HTMLTaskAction(body: message.body) else { return }
            switch action.kind {
            case .editState:
                if action.value == "clean" || (message.body as? [String: Any])?["dirty"] as? Bool == false {
                    if dirtyEditorID == action.taskID { dirtyEditorID = nil }
                } else if allowed(action.taskID), currentDraft?.id != action.taskID {
                    dirtyEditorID = action.taskID
                }
            case .edit, .stepEdit, .stepAdd, .stepRemove, .draftCommit, .planPreset:
                // The outgoing editor commits while the incoming page is being applied.
                guard taskExists(action.taskID), allowed(action.taskID) || editingID == action.taskID
                    || lastView?.rows.contains(where: { $0.taskId == action.taskID }) == true else { return }
                if editingID == action.taskID { editingID = nil }
                if dirtyEditorID == action.taskID { dirtyEditorID = nil }
                workspace?.onAction(action)
                if action.kind == .draftCommit, currentDraft?.id == action.taskID {
                    browser?.callAsyncJavaScript("window.workspace.draftRejected(taskID)",
                                                 arguments: ["taskID": action.taskID.uuidString], in: nil, in: .page, completionHandler: nil)
                }
                // Resend the authoritative card if an optimistic browser edit failed to save.
                sentTasks.removeValue(forKey: action.taskID)
                scheduleApply()
            default:
                guard allowed(action.taskID) else { return }
                switch action.kind {
                case .focus:
                    editingID = action.taskID
                    editorFocused = (message.body as? [String: Any])?["value"] as? Bool ?? false
                case .nativeEditor: showEditor(action)
                case .drag: armDrag(action)
                case .navigate:
                    if let next = action.itemID, records[action.taskID]?.card.nextTaskID == next { workspace?.onAction(action) }
                default: workspace?.onAction(action)
                }
            }
        }

        private func allowed(_ id: UUID) -> Bool {
            visibleIDs.contains(id) && taskExists(id)
        }

        private func taskExists(_ id: UUID) -> Bool {
            tasksByID[id] != nil || currentDraft?.id == id
        }

        private func showEditor(_ action: HTMLTaskAction) {
            guard let browser, browser.window != nil, let cssRect = action.bounds else { return }
            let anchor = nativeRect(cssRect, in: browser).intersection(browser.bounds)
            guard !anchor.isEmpty, !anchor.isNull else { return }
            let editor = NSPopover()
            guard let content = workspace?.nativeEditor(action, { [weak editor] in editor?.close() }) else { return }
            popover?.close()
            editor.behavior = .transient
            editor.animates = workspace?.presentation.reduceMotion != true
            editor.delegate = self
            editor.contentViewController = NSHostingController(rootView: content)
            popover = editor
            editor.show(relativeTo: anchor, of: browser, preferredEdge: .maxY)
        }

        func popoverDidClose(_ notification: Notification) {
            if notification.object as? NSPopover === popover { popover = nil }
        }

        private func nativeRect(_ css: CGRect, in view: NSView) -> CGRect {
            let y = view.isFlipped ? css.minY : view.bounds.height - css.maxY
            return CGRect(x: css.minX, y: y, width: css.width, height: css.height)
        }

        private func armDrag(_ action: HTMLTaskAction) {
            guard let browser, let mouseDown, let rect = action.bounds, mouseDown.window === browser.window,
                  nativeRect(rect, in: browser).contains(browser.convert(mouseDown.locationInWindow, from: nil)) else { return }
            pendingDrag = action
            _ = startPendingDrag()
        }

        private func startPendingDrag() -> Bool {
            // The monitor tracks the button sequence while WebKit resolves the pressed card.
            guard let action = pendingDrag, mouseDown != nil, let event = dragEvent,
                  let browser, let host = browser.window?.contentView,
                  event.window === browser.window,
                  TaskDragState.shared.taskID == nil, draggingID == nil,
                  let task = tasksByID[action.taskID],
                  let data = try? JSONEncoder().encode(TaskDragItem(taskID: action.taskID)) else { return false }
            pendingDrag = nil
            let pasteboardItem = NSPasteboardItem()
            pasteboardItem.setData(data, forType: .init(UTType.workLedgerTask.identifier))
            let item = NSDraggingItem(pasteboardWriter: pasteboardItem)
            let title = NSAttributedString(string: task.title, attributes: [
                .font: NSFont.systemFont(ofSize: 13, weight: .semibold), .foregroundColor: NSColor.labelColor
            ])
            let size = NSSize(width: min(max(title.size().width + 28, 115), 285), height: 34)
            let image = NSImage(size: size, flipped: false) { frame in
                NSColor.windowBackgroundColor.setFill()
                NSBezierPath(roundedRect: frame.insetBy(dx: 1, dy: 1), xRadius: 9, yRadius: 9).fill()
                let paragraph = NSParagraphStyle.default.mutableCopy() as? NSMutableParagraphStyle
                paragraph?.lineBreakMode = .byTruncatingTail
                let previewTitle = NSMutableAttributedString(attributedString: title)
                if let paragraph { previewTitle.addAttribute(.paragraphStyle, value: paragraph, range: NSRange(location: 0, length: title.length)) }
                previewTitle.draw(with: frame.insetBy(dx: 14, dy: 8), options: [.usesLineFragmentOrigin, .truncatesLastVisibleLine])
                return true
            }
            item.setDraggingFrame(TaskDragGeometry.previewFrame(mouse: host.convert(event.locationInWindow, from: nil), size: size), contents: image)
            draggingID = task.id
            let session = host.beginDraggingSession(with: [item], event: event, source: self)
            session.draggingFormation = .none
            session.animatesToStartingPositionsOnCancelOrFail = false
            return true
        }

        func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
            context == .withinApplication ? [.copy, .move] : []
        }

        func draggingSession(_ session: NSDraggingSession, willBeginAt screenPoint: NSPoint) {
            guard let draggingID else { return }
            TaskDragState.shared.begin(draggingID)
            browser?.callAsyncJavaScript("window.workspace.setDragging(taskID)",
                                         arguments: ["taskID": draggingID.uuidString], in: nil, in: .page, completionHandler: nil)
        }

        func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) {
            if let draggingID { TaskDragState.shared.end(draggingID) }
            draggingID = nil
            browser?.evaluateJavaScript("window.workspace.setDragging(null)", completionHandler: nil)
        }

        func canReceiveFiles(_ sender: any NSDraggingInfo) -> Bool {
            ready && workspace?.projectLog.showing != true && sender.draggingSource == nil && sender.draggingPasteboard.types?.contains(.fileURL) == true
        }

        func fileHover(_ location: NSPoint) {
            guard !fileHoverInFlight else { return }
            fileHoverInFlight = true
            fileTarget(at: location) { [weak self] _ in self?.fileHoverInFlight = false }
        }

        func clearFileHover() { browser?.evaluateJavaScript("window.workspace.fileHover()", completionHandler: nil) }

        func receiveFiles(_ sender: any NSDraggingInfo) -> Bool {
            guard canReceiveFiles(sender),
                  let urls = sender.draggingPasteboard.readObjects(forClasses: [NSURL.self],
                                                                  options: [.urlReadingFileURLsOnly: true]) as? [URL],
                  !urls.isEmpty else {
                clearFileHover()
                return false
            }
            fileTarget(at: sender.draggingLocation) { [weak self] taskID in
                guard let self else { return }
                self.clearFileHover()
                guard let taskID, self.allowed(taskID) else { return }
                self.workspace?.onAction(HTMLTaskAction(kind: .fileDrop, taskID: taskID, files: urls))
            }
            return true
        }

        private func fileTarget(at location: NSPoint, completion: @escaping (UUID?) -> Void) {
            guard let browser else { completion(nil); return }
            let point = browser.convert(location, from: nil)
            browser.callAsyncJavaScript("return window.workspace.fileHover(x, y)",
                                         arguments: ["x": point.x, "y": browser.isFlipped ? point.y : browser.bounds.height - point.y],
                                         in: nil, in: .page) { result in
                let id = (try? result.get()) as? String
                completion(id.flatMap(UUID.init(uuidString:)))
            }
        }
    }
}

private struct Payload: Encodable {
    let page: Page
    let rows: [Row]
    let tasks: [Card]
    let empty: Empty
    let reveal: Reveal?
    let removedTaskIDs: [UUID]
}

private struct WorkspaceView: Equatable {
    let page: Page
    let rows: [Row]
    let empty: Empty
    let reveal: Reveal?

    init(_ presentation: HTMLTaskPresentation, rows: [Row], projectLog: ProjectLogPage?) {
        page = Page(presentation, projectLog: projectLog)
        self.rows = rows
        empty = Empty(title: presentation.emptyTitle, detail: presentation.emptyDetail)
        reveal = presentation.reveal.map {
            Reveal(taskID: $0.taskID, token: $0.id, animated: $0.animatedScroll, draft: $0.taskID == presentation.draft?.id)
        }
    }
}

private struct ProjectLogPage: Codable, Equatable {
    let projectID: UUID
    let name: String
    let members: [ProjectMember]
    let logEntries: [ProjectLogEntry]
    let showing: Bool
    let horizontal: Bool
    let memberID: String
    let search: String

    let firstWeekday: Int

    init(_ project: Project, controls: ProjectLogControls, firstWeekday: Int) {
        self.firstWeekday = firstWeekday
        projectID = project.id
        name = project.name
        showing = controls.showing
        horizontal = controls.horizontal
        memberID = controls.memberID
        search = controls.search
        members = showing ? project.members ?? [] : []
        logEntries = showing ? project.logEntries ?? [] : []
    }
}

private struct Page: Codable, Equatable {
    let key: String
    let axis: String
    let direction: Int
    let effect: String
    let reduceMotion: Bool
    let columns: Int
    let textScale: Double
    let detailsMode: String
    let language: String
    let dark: Bool
    let weeklyCycle: Bool
    let projectLog: ProjectLogPage?

    init(_ presentation: HTMLTaskPresentation, projectLog: ProjectLogPage?) {
        self.projectLog = projectLog
        let page = presentation.page
        key = "\(page.scope.planFilterPreferenceKey):\(page.filter):\(page.planningYear.map(String.init) ?? "")"
        switch presentation.slide {
        case .vertical(let forward): (axis, direction) = ("Y", forward ? 1 : -1)
        case .horizontal(let forward): (axis, direction) = ("X", forward ? 1 : -1)
        case nil: (axis, direction) = ("X", 1)
        }
        effect = presentation.effect.rawValue
        reduceMotion = presentation.reduceMotion
        columns = presentation.columns
        textScale = presentation.textScale
        detailsMode = presentation.detailsMode.rawValue
        language = presentation.language
        dark = presentation.dark
        weeklyCycle = presentation.workCycle.isWeekly
    }
}

private struct Empty: Codable, Equatable {
    let title: String
    let detail: String
}

private struct Reveal: Codable, Equatable {
    let taskID: UUID
    let token: UUID
    let animated: Bool
    let draft: Bool
}

private struct Row: Codable, Equatable {
    let id: String
    let kind: String
    var taskId: UUID? = nil
    var title: String? = nil
    var count: Int? = nil
    var color: String? = nil
    var subtitle: String? = nil

    init(id: String, kind: String, taskId: UUID? = nil, title: String? = nil, count: Int? = nil,
         color: String? = nil, subtitle: String? = nil) {
        self.id = id
        self.kind = kind
        self.taskId = taskId
        self.title = title
        self.count = count
        self.color = color
        self.subtitle = subtitle
    }

    init(_ row: TaskListRow, presentation: HTMLTaskPresentation) {
        let id = row.id
        switch row {
        case .week(let filter, let count, _):
            let title: String
            let subtitle: String?
            switch filter {
            case .all: (title, subtitle) = (L("全部"), nil)
            case .unscheduled: (title, subtitle) = (L("未安排"), nil)
            case .thisWeek, .nextWeek:
                let isThisWeek = filter == .thisWeek
                let cycle = presentation.workCycle
                let date = cycle.date(offset: isThisWeek ? 0 : 1, relativeTo: presentation.planningToday)
                title = isThisWeek ? L("本周期") : L("下周期")
                subtitle = Self.period(date, cycle: cycle)
            case .week(let date): (title, subtitle) = (Self.period(date, cycle: presentation.workCycle), nil)
            }
            self.init(id: id, kind: "heading", title: title, count: count, subtitle: subtitle)
        case .project(let project, let count, _):
            self.init(id: id, kind: "heading", title: project?.name ?? L("未关联项目"), count: count,
                      color: project?.colorHex, subtitle: project?.isArchived == true ? L("已归档") : nil)
        case .completed(let count):
            self.init(id: id, kind: presentation.page.collapsesCompletedSection ? "completedHeading" : "heading",
                      title: L("已完成"), count: count)
        case .starred(let count, _):
            self.init(id: id, kind: "heading", title: L("星标任务"), count: count)
        case .task(let task, _):
            self.init(id: id, kind: "task", taskId: task.id)
        }
    }

    private static func period(_ date: Date, cycle: WorkCycle) -> String {
        let interval = cycle.range(containing: date)
        return "\(dayText(interval.start)) — \(dayText(interval.end.addingTimeInterval(-1)))"
    }
}

private struct CachedCard {
    let task: WorkTask
    let project: Project?
    let tags: [TaskTag]
    let context: CardContext
    let nextTaskDue: Date?
    let card: Card
}

private struct CardContext: Equatable {
    let today: Date
    let cycle: WorkCycle
    let isHistory: Bool
    let isTimeSensitive: Bool
    let isProject: Bool
    let language: String
    let timeFormat: AppTimeFormat

    init(_ presentation: HTMLTaskPresentation) {
        today = presentation.planningToday
        cycle = presentation.workCycle
        isHistory = presentation.isHistory
        isTimeSensitive = presentation.isTimeSensitive
        if case .project = presentation.page.scope { isProject = true }
        else { isProject = false }
        language = presentation.language
        timeFormat = presentation.timeFormat
    }
}

private struct Card: Codable, Equatable {
    struct Tag: Codable, Equatable { let id: UUID; let title: String; let color: String }
    struct Step: Codable, Equatable { let id: UUID; let title: String; let completed: Bool }
    struct File: Codable, Equatable { let id: UUID; let title: String; let size: String }
    struct DateItem: Codable, Equatable { let field: String; let title: String; let icon: String; var overdue = false }

    let id: UUID
    let title: String
    let details: String
    let notes: String
    let completed: Bool
    let starred: Bool
    let plan: String
    let planOverdue: Bool
    let tags: [Tag]
    let steps: [Step]
    let attachments: [File]
    let dates: [DateItem]
    let draft: Bool
    let isHistory: Bool
    let projectColor: String?
    let projectName: String?
    let nextTaskID: UUID?
    let nextTaskTitle: String?
    let completedThroughAPI: Bool

    init(_ task: WorkTask, project: Project?, tags: [TaskTag], context: CardContext, draft: Bool, nextTask: WorkTask?) {
        id = task.id
        title = task.title
        details = task.details
        notes = task.notes
        completed = task.completedAt != nil
        isHistory = context.isHistory || completed
        starred = task.isStarred
        if task.plannedAt == nil { plan = L("未安排") }
        else if isHistory, completed {
            plan = task.planGranularity == .week ? (context.cycle.isWeekly ? L("按周") : L("按周期")) : L("具体日期")
        } else {
            plan = AppWorkCycle.planTitle(task.planBucket(relativeTo: context.today, firstWeekday: context.cycle.firstWeekday, cycle: context.cycle), cycle: context.cycle)
        }
        planOverdue = task.isPlanOverdue(relativeTo: context.today, firstWeekday: context.cycle.firstWeekday, cycle: context.cycle)
        self.tags = tags.map { Tag(id: $0.id, title: $0.name, color: $0.colorHex) }
        steps = task.subtasks.map { Step(id: $0.id, title: $0.title, completed: $0.completedAt != nil) }
        let locale = Locale(identifier: context.language)
        attachments = task.attachments.map {
            File(id: $0.id, title: $0.name, size: $0.size.formatted(.byteCount(style: .file).locale(locale)))
        }
        var dates: [DateItem] = []
        if let completedAt = task.completedAt, isHistory {
            dates.append(DateItem(field: "completionDate", title: L("完成日期") + " " + dayText(completedAt), icon: "checkmark"))
        }
        if let reminder = task.reminderAt {
            let date = context.timeFormat.formatted(reminder, includesDate: true, locale: locale)
            dates.append(DateItem(field: "reminder", title: L("提醒日期") + " " + date, icon: "bell"))
        }
        if let rule = task.repeatRule {
            dates.append(DateItem(field: "recurrence", title: repeatText(rule), icon: "repeat"))
        }
        if let due = task.dueAt {
            dates.append(DateItem(field: "due", title: L("截止日期") + " " + dayText(due), icon: "calendar",
                                  overdue: !completed && due < context.today))
        }
        self.dates = dates
        self.draft = draft
        completedThroughAPI = isHistory && task.completionSource?.lowercased() == "api"
        projectColor = project?.colorHex
        projectName = (task.isStarred || context.isTimeSensitive) && !context.isProject ? project?.name : nil
        nextTaskID = nextTask?.id
        nextTaskTitle = nextTask?.dueAt.map { L("下一次任务\(" · " + dayText($0))") }
    }
}
