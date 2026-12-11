import AppKit
import WebKit
import WorkLedgerCore
import XCTest
@testable import WorkLedger

final class HTMLTaskWorkspaceBackupTests: XCTestCase {
    @MainActor
    func testBackupsCannotRunWithAnInvalidHTMLTitleEdit() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-HTMLBackup-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = try WorkStore(directory: directory)
        let task = WorkTask(title: "Saved title")
        try store.saveTask(task)

        try await withHTMLTaskWorkspace(store: store, task: task) { browser in
            let cleared = try await evaluate("""
                (() => {
                    document.querySelector('.field[data-field=title]').click();
                    const titleInput = document.querySelector('.field-title input');
                    titleInput.value = '';
                    titleInput.dispatchEvent(new Event('input', {bubbles: true}));
                    return titleInput.value === '';
                })()
                """, in: browser)
            XCTAssertEqual(cleared as? Bool, true)
            // Round-trip through the WebKit message queue before entering the synchronous backup route.
            _ = try await evaluate("document.querySelector('.field-title input').value", in: browser)

            let request = LocalAPIRequest(head: LocalAPIRequestHead(method: "POST", target: "/v1/backups",
                headers: [:], bodyLength: 0, headerLength: 0), body: Data())
            let backups = directory.appendingPathComponent("APIBackups", isDirectory: true)
            XCTAssertThrowsError(try LocalAPIFileRoutes.respond(to: request, store: store)) {
                XCTAssertEqual(($0 as? LocalAPIHTTPError)?.status, 400)
            }
            XCTAssertFalse(FileManager.default.fileExists(atPath: backups.path))
            XCTAssertEqual(store.data.tasks.first?.title, task.title)

            let corrected = try await evaluate("""
                (() => {
                    const titleInput = document.querySelector('.field-title input');
                    titleInput.value = 'Corrected title';
                    titleInput.dispatchEvent(new Event('input', {bubbles: true}));
                    titleInput.dispatchEvent(new KeyboardEvent('keydown', {key: 'Enter', bubbles: true}));
                    return titleInput.value === 'Corrected title';
                })()
                """, in: browser)
            XCTAssertEqual(corrected as? Bool, true)
            for _ in 0..<80 {
                if store.data.tasks.first?.title == "Corrected title" { break }
                try await Task.sleep(for: .milliseconds(25))
            }
            let response = try XCTUnwrap(LocalAPIFileRoutes.respond(to: request, store: store))
            XCTAssertEqual(response.status, 201)
            let record = try XCTUnwrap(JSONSerialization.jsonObject(with: response.body) as? [String: Any])
            let id = try XCTUnwrap(record["id"] as? String)
            let backup = backups.appendingPathComponent("\(id).workledgerbackup", isDirectory: true)
            let snapshot = try JSONDecoder().decode(LedgerData.self, from: Data(contentsOf: backup.appendingPathComponent("data.json")))
            XCTAssertEqual(snapshot.tasks.first?.title, "Corrected title")
            XCTAssertEqual(browser.window?.isVisible, false)
            XCTAssertEqual(store.data.tasks.first?.title, "Corrected title")
        }
    }
}

final class HTMLTaskWorkspaceDragTests: XCTestCase {
    @MainActor
    func testPointerDownRequestsDragOnlyFromEligiblePartsOfSavedCards() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-HTMLDrag-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = try WorkStore(directory: directory)
        let task = WorkTask(title: "Saved title")
        try store.saveTask(task)
        let draft = WorkTask(title: "")

        var source = ""
        var dragSources: [String] = []
        let delivered = expectation(description: "WebKit delivered its drag messages")
        try await withHTMLTaskWorkspace(store: store, task: task, draft: draft, observe: { message in
            switch message["type"] as? String {
            case "dragProbe":
                source = message["source"] as? String ?? ""
            case "drag":
                dragSources.append(source)
                XCTAssertEqual(message["taskID"] as? String, task.id.uuidString)
                let bounds = message["bounds"] as? [String: Double]
                XCTAssertGreaterThan(bounds?["width"] ?? 0, 0)
                XCTAssertGreaterThan(bounds?["height"] ?? 0, 0)
            case "dragProbeFinished":
                delivered.fulfill()
            default: break
            }
        }) { browser in
            let editingChecks = try await evaluate("""
                (() => {
                    const handler = window.webkit.messageHandlers.workspace;
                    const saved = document.querySelector(".card:not(.draft)");
                    const draft = document.querySelector(".card.draft");
                    function press(source, element, button = 0) {
                        handler.postMessage({type: "dragProbe", source});
                        return element.dispatchEvent(new PointerEvent("pointerdown", {button, bubbles: true, cancelable: true}));
                    }
                    press("card padding", saved);
                    const title = saved.querySelector(".field[data-field=title]");
                    const permitsTitleClick = press("title", title);
                    press("drag handle", saved.querySelector(".handle"));
                    press("completion button", saved.querySelector(".completion"));
                    press("secondary button", saved, 2);
                    press("draft", draft);

                    title.click();
                    const input = saved.querySelector(".field-title input");
                    press("active editor", input);
                    press("padding after a valid edit", saved);
                    const finishedEdit = !saved.querySelector(".field-title input");

                    saved.querySelector(".field[data-field=title]").click();
                    saved.querySelector(".field-title input").value = "";
                    press("padding after an invalid edit", saved);
                    const keptInvalidEdit = Boolean(saved.querySelector(".field-title input"));
                    handler.postMessage({type: "dragProbeFinished"});
                    return permitsTitleClick && finishedEdit && keptInvalidEdit;
                })()
                """, in: browser)
            XCTAssertEqual(editingChecks as? Bool, true)
            await fulfillment(of: [delivered], timeout: 2)
            XCTAssertEqual(dragSources, ["card padding", "title", "drag handle", "padding after a valid edit"])
        }
    }
}

@MainActor
private func withHTMLTaskWorkspace(store: WorkStore, task: WorkTask, draft: WorkTask? = nil,
                                   observe: @escaping ([String: Any]) -> Void = { _ in },
                                   test: (HTMLTaskWorkspace.Browser) async throws -> Void) async throws {
    _ = NSApplication.shared
    let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 680, height: 360), styleMask: [.borderless], backing: .buffered, defer: false)
    window.isReleasedWhenClosed = false
    defer { window.close() }
    let presentation = HTMLTaskPresentation(page: TaskListPageID(scope: .all, filter: .all), slide: nil, effect: .none,
        reduceMotion: true, columns: 1, textScale: 1, detailsMode: .expanded, language: "en", dark: false, draft: draft,
        planningToday: Date(), weekStart: 2, isHistory: false, emptyTitle: "", emptyDetail: "", reveal: nil)
    let workspace = HTMLTaskWorkspace(store: store, rows: ([task] + (draft.map { [$0] } ?? [])).map { .task($0, nil) }, presentation: presentation,
        onAction: { action in
            do { _ = try HTMLTaskActions.execute(action, in: store) }
            catch { XCTFail(error.localizedDescription) }
        }, nativeEditor: { _, _ in nil })
    let coordinator = workspace.makeCoordinator()
    let configuration = WKWebViewConfiguration()
    configuration.websiteDataStore = .nonPersistent()
    let handler = WorkspaceMessageObserver(coordinator: coordinator, observe: observe)
    configuration.userContentController.add(handler, name: "workspace")
    let browser = HTMLTaskWorkspace.Browser(frame: window.contentRect(forFrameRect: window.frame), configuration: configuration)
    browser.navigationDelegate = coordinator
    browser.workspace = coordinator
    window.contentView = browser
    coordinator.install(browser)
    defer {
        configuration.userContentController.removeScriptMessageHandler(forName: "workspace")
        coordinator.dismantle()
    }
    coordinator.update(workspace)
    coordinator.load()
    var cardReady = false
    for _ in 0..<80 {
        cardReady = (try? await evaluate("Boolean(document.querySelector('.field[data-field=title]'))", in: browser)) as? Bool ?? false
        if cardReady { break }
        try await Task.sleep(for: .milliseconds(25))
    }
    guard cardReady else { return XCTFail("The hidden WKWebView did not render the fixture task") }
    try await test(browser)
}

@MainActor
private final class WorkspaceMessageObserver: NSObject, WKScriptMessageHandler {
    let coordinator: HTMLTaskWorkspace.Coordinator
    let observe: ([String: Any]) -> Void

    init(coordinator: HTMLTaskWorkspace.Coordinator, observe: @escaping ([String: Any]) -> Void) {
        self.coordinator = coordinator
        self.observe = observe
    }

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        if let body = message.body as? [String: Any] { observe(body) }
        coordinator.userContentController(userContentController, didReceive: message)
    }
}

@MainActor private func evaluate(_ script: String, in browser: WKWebView) async throws -> Any? {
    try await withCheckedThrowingContinuation { continuation in
        browser.evaluateJavaScript(script) { value, error in
            if let error { continuation.resume(throwing: error) }
            else { continuation.resume(returning: value) }
        }
    }
}
