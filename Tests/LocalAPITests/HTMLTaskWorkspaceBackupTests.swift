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

        _ = NSApplication.shared
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 680, height: 360), styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        defer { window.close() }
        let presentation = HTMLTaskPresentation(page: TaskListPageID(scope: .all, filter: .all), slide: nil, effect: .none,
            reduceMotion: true, columns: 1, textScale: 1, detailsMode: .expanded, language: "en", dark: false, draft: nil,
            planningToday: Date(), weekStart: 2, isHistory: false, emptyTitle: "", emptyDetail: "", reveal: nil)
        let workspace = HTMLTaskWorkspace(store: store, rows: [.task(task, nil)], presentation: presentation,
            onAction: { action in
                do { _ = try HTMLTaskActions.execute(action, in: store) }
                catch { XCTFail(error.localizedDescription) }
            }, nativeEditor: { _, _ in nil })
        let coordinator = workspace.makeCoordinator()
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.userContentController.add(coordinator, name: "workspace")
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
        XCTAssertFalse(window.isVisible)
        XCTAssertEqual(store.data.tasks.first?.title, "Corrected title")
    }

    @MainActor private func evaluate(_ script: String, in browser: WKWebView) async throws -> Any? {
        try await withCheckedThrowingContinuation { continuation in
            browser.evaluateJavaScript(script) { value, error in
                if let error { continuation.resume(throwing: error) }
                else { continuation.resume(returning: value) }
            }
        }
    }
}
