import XCTest
import WorkLedgerCore
@testable import WorkLedger

@MainActor
final class LocalAPIWorkRoutesTests: XCTestCase {
    private func withStore(_ body: (WorkStore) throws -> Void) throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WorkLedgerWorkRoutes-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        try body(WorkStore(directory: directory))
    }

    private func request(_ method: String, _ target: String, body: [String: Any]? = nil, raw: String? = nil) throws -> LocalAPIRequest {
        let data = try raw.map { Data($0.utf8) } ?? body.map { try JSONSerialization.data(withJSONObject: $0) } ?? Data()
        let head = LocalAPIRequestHead(method: method, target: target, headers: data.isEmpty ? [:] : ["content-type": "application/json"], bodyLength: data.count, headerLength: 0)
        return LocalAPIRequest(head: head, body: data)
    }

    private func route(_ method: String, _ target: String, store: WorkStore, body: [String: Any]? = nil, raw: String? = nil) throws -> LocalAPIResponse {
        let response = try LocalAPIWorkRoutes.respond(to: request(method, target, body: body, raw: raw), store: store, firstWeekday: 5)
        return try XCTUnwrap(response)
    }

    private func decode<T: Decodable>(_ type: T.Type, _ response: LocalAPIResponse) throws -> T {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(type, from: response.body)
    }

    private func assertHTTP(_ status: Int, _ body: () throws -> Void, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertThrowsError(try body(), file: file, line: line) { error in
            XCTAssertEqual((error as? LocalAPIHTTPError)?.status, status, "\(error)", file: file, line: line)
        }
    }

    func testDailyLogStepTimesAreOptionalAndNeverMoveImplicitly() async throws {
        try withStore { store in
            let project = try store.addProject(name: "Operations")
            let path = "/v1/projects/\(project.id)/logs"
            let time = "2026-12-14T09:00:00+08:00"
            let date = try XCTUnwrap(ISO8601DateFormatter().date(from: time))
            let created = try route("POST", path, store: store, body: [
                "body": "Result", "endedAt": "2026-12-14T10:00:00+08:00",
                "steps": ["A", "B"], "stepRecordedAt": [time, NSNull()] as [Any]
            ])
            let entry = try decode(ProjectLogEntry.self, created)
            XCTAssertEqual(entry.stepRecordedAt, [date, nil])
            let item = "\(path)/\(entry.id)"
            let server = LocalAPIServer()
            @MainActor func patch(_ body: [String: Any]) throws -> LocalAPIResponse {
                server.respond(to: try request("PATCH", item, body: body), store: store)
            }
            let before = store.data
            let invalid: [Any] = [[time], [NSNull()], ["yesterday", time], [time, "2026-02-30T10:00:00Z"],
                                  [1, 2], time, [time, time, time]]
            for value in invalid {
                XCTAssertEqual(try patch(["stepRecordedAt": value]).status, 400)
            }
            XCTAssertEqual(try patch(["steps": ["B", "A"]]).status, 409)
            XCTAssertEqual(try patch(["steps": ["B"]]).status, 409)
            XCTAssertEqual(store.data, before)
            let edit = try decode(ProjectLogEntry.self, patch(["body": "Revised", "steps": [" A ", "B"]]))
            XCTAssertEqual(edit.stepRecordedAt, [date, nil])
            let reordered = try decode(ProjectLogEntry.self, patch([
                "steps": ["B", "A"], "stepRecordedAt": [NSNull(), time] as [Any]
            ]))
            XCTAssertEqual(reordered.stepRecordedAt, [nil, date])
            let cleared = try patch(["stepRecordedAt": NSNull()])
            XCTAssertNil(try decode(ProjectLogEntry.self, cleared).stepRecordedAt)
            XCTAssertFalse(String(decoding: cleared.body, as: UTF8.self).contains("stepRecordedAt"))
            XCTAssertEqual(try patch(["stepRecordedAt": [time, time]]).status, 200)
            let empty = try decode(ProjectLogEntry.self, patch(["steps": [String]()]))
            XCTAssertTrue(empty.steps.isEmpty)
            XCTAssertNil(empty.stepRecordedAt)
        }
    }

    func testDailyLogExportUsesLocalDaysAndConfiguredWeekStart() async throws {
        try withStore { store in
            let project = try store.addProject(name: "Reports")
            let path = "/v1/projects/\(project.id)/logs/export"
            let day = try ProjectLogExport.dayRange(from: "2025-12-31", to: "2025-12-31")
            let now = Date()
            let today = try XCTUnwrap(Calendar.current.dateInterval(of: .day, for: now))
            let week = WorkPeriod.range(containing: now, firstWeekday: 5)
            let month = try XCTUnwrap(Calendar(identifier: .gregorian).dateInterval(of: .month, for: now))
            for (name, end) in [("StartDay", day.start), ("LastSecond", day.end.addingTimeInterval(-1)),
                                ("BeforeToday", today.start.addingTimeInterval(-1)), ("TodayStart", today.start),
                                ("TodayLastSecond", today.end.addingTimeInterval(-1)), ("Tomorrow", today.end),
                                ("NextDay", day.end), ("WeekStart", week.start), ("WeekEnd", week.end),
                                ("PreviousWeek", week.start.addingTimeInterval(-1)),
                                ("MonthStart", month.start), ("MonthEnd", month.end)] {
                try store.saveProjectLogEntry(projectID: project.id, entry: ProjectLogEntry(body: name, endedAt: end))
            }
            let before = store.data
            @MainActor func text(_ query: String) throws -> String {
                let response = try route("GET", path + "?format=txt" + query, store: store)
                XCTAssertEqual(response.status, 200)
                return String(decoding: response.body, as: UTF8.self)
            }
            let daily = try text("&from=2025-12-31&to=2025-12-31")
            XCTAssertTrue(daily.contains("StartDay"))
            XCTAssertTrue(daily.contains("LastSecond"))
            XCTAssertFalse(daily.contains("NextDay"))
            let iso = ISO8601DateFormatter()
            XCTAssertEqual(try text("&from=\(iso.string(from: day.start))&to=\(iso.string(from: day.end))"), daily)
            let defaultReport = try text("")
            XCTAssertEqual(defaultReport, try text("&period=today"))
            XCTAssertTrue(defaultReport.contains("TodayStart"))
            XCTAssertTrue(defaultReport.contains("TodayLastSecond"))
            XCTAssertFalse(defaultReport.contains("BeforeToday"))
            XCTAssertFalse(defaultReport.contains("Tomorrow"))
            let current = try text("&period=thisWeek")
            XCTAssertTrue(current.contains("WeekStart"))
            XCTAssertFalse(current.contains("WeekEnd"))
            XCTAssertFalse(current.contains("PreviousWeek"))
            let previous = try text("&period=lastWeek")
            XCTAssertTrue(previous.contains("PreviousWeek"))
            XCTAssertFalse(previous.contains("WeekStart"))
            let monthly = try text("&period=thisMonth")
            XCTAssertTrue(monthly.contains("MonthStart"))
            XCTAssertFalse(monthly.contains("MonthEnd"))

            let server = LocalAPIServer()
            let suite = "WeekStride-export-test-\(UUID())"
            let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
            defer { defaults.removePersistentDomain(forName: suite) }
            for (language, heading) in [("en", "Project daily log"), ("zh-Hans", "项目日结记录")] {
                defaults.set(language, forKey: "appLanguage")
                let localized = server.respond(to: try request("GET", path + "?format=txt"), store: store, defaults: defaults)
                XCTAssertTrue(String(decoding: localized.body, as: UTF8.self).contains(heading))
            }
            for query in ["", "?format=pdf", "?format=txt&period=yesterday", "?format=txt&from=2026-01-01",
                          "?format=txt&from=2026-01-01&to=2026-01-01&period=thisWeek",
                          "?format=txt&from=2026-02-30&to=2026-03-01", "?format=txt&from=2026-02-24&to=2026-02-23",
                          "?format=txt&from=2026-02-24&to=2026-02-26T00:00:00Z",
                          "?format=txt&from=2026-02-24T00:00:00Z&to=2026-02-24T00:00:00Z",
                          "?format=txt&format=xlsx", "?format=txt&filename=ignore"] {
                XCTAssertEqual(server.respond(to: try request("GET", path + query), store: store).status, 400, query)
            }
            XCTAssertEqual(server.respond(to: try request("POST", path + "?format=txt"), store: store).status, 405)
            XCTAssertEqual(store.data, before)
        }
    }

    func testProjectLogRoutesValidateFilterAndRemoveRecords() async throws {
        try withStore { store in
            let project = try store.addProject(name: "Operations")
            let otherProject = try store.addProject(name: "Other")
            let path = "/v1/projects/\(project.id)"
            let server = LocalAPIServer()
            @MainActor func send(_ method: String, _ target: String, _ body: [String: Any]? = nil) throws -> LocalAPIResponse {
                server.respond(to: try request(method, target, body: body), store: store)
            }
            let members = path + "/members"
            let logs = path + "/logs"
            let createdMember = try send("POST", members, ["name": " 开发 "])
            XCTAssertEqual(createdMember.status, 201)
            let member = try decode(ProjectMember.self, createdMember)
            XCTAssertEqual(member.name, "开发")
            XCTAssertEqual(try decode([ProjectMember].self, send("GET", members)), [member])
            let memberPath = members + "/\(member.id)"
            let reviewer = try decode(ProjectMember.self, send("POST", members, ["name": "评审"]))
            let entry: [String: Any] = [
                "memberIDs": [reviewer.id.uuidString.lowercased(), "self", member.id.uuidString],
                "body": "Reviewed login.\nValidated the fix.",
                "steps": ["Review change", "Test login"], "links": ["https://github.com/example/project/pull/42"],
                "startedAt": "2026-12-14T09:00:00+08:00", "endedAt": "2026-12-14T10:30:00+08:00"
            ]
            let createdLog = try send("POST", logs, entry)
            XCTAssertEqual(createdLog.status, 201)
            let log = try decode(ProjectLogEntry.self, createdLog)
            let response = try XCTUnwrap(JSONSerialization.jsonObject(with: createdLog.body) as? [String: Any])
            XCTAssertEqual(response["memberIDs"] as? [String], [reviewer.id.uuidString, "self", member.id.uuidString])
            XCTAssertNil(response["memberID"])
            let logPath = logs + "/\(log.id)"
            XCTAssertEqual(try decode(ProjectLogEntry.self, send("GET", logPath)), log)
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs + "?memberID=self")), [log])
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs + "?memberID=\(reviewer.id.uuidString.lowercased())")), [log])
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs + "?memberID=\(member.id)&from=2026-12-14T02:30:00Z")), [log])
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs + "?to=2026-12-14T02:30:00Z")), [])
            XCTAssertEqual(try send("GET", "/v1/projects/\(otherProject.id)/logs/\(log.id)").status, 404)
            XCTAssertEqual(try send("DELETE", memberPath).status, 409)
            XCTAssertEqual(try send("DELETE", members + "/\(reviewer.id)").status, 409)
            let otherLogs = "/v1/projects/\(otherProject.id)/logs"
            let otherMember = try store.saveProjectMember(projectID: otherProject.id, member: ProjectMember(name: "Other member"))
            let before = store.data
            XCTAssertEqual(try send("POST", otherLogs, entry).status, 404)
            XCTAssertEqual(try send("GET", otherLogs + "?memberID=\(member.id)").status, 404)
            XCTAssertEqual(try send("PATCH", logPath, ["memberIDs": ["self", otherMember.id.uuidString]]).status, 404)
            let invalidMemberLists: [Any] = [
                NSNull(), "self", [String](), ["self", "self"], ["all"], [1], [NSNull()],
                [member.id.uuidString, member.id.uuidString.lowercased()]
            ]
            for value in invalidMemberLists {
                XCTAssertEqual(try send("PATCH", logPath, ["memberIDs": value]).status, 400)
            }
            XCTAssertEqual(try send("PATCH", logPath, ["memberID": "self"]).status, 400)
            XCTAssertEqual(try send("POST", logs, ["body": "No end date", "endedAt": NSNull()]).status, 400)
            XCTAssertEqual(try send("PATCH", logPath, ["body": NSNull()]).status, 400)
            XCTAssertEqual(try send("PATCH", logPath, ["links": ["file:///private/test"]]).status, 400)
            XCTAssertEqual(try send("PATCH", logPath, ["steps": NSNull()]).status, 400)
            XCTAssertEqual(try send("PATCH", logPath, ["endedAt": NSNull()]).status, 400)
            XCTAssertEqual(try send("PATCH", logPath, ["endedAt": "2026-12-13T23:59:00Z"]).status, 400)
            XCTAssertEqual(try send("GET", logs + "?from=2026-12-14T02:00:00Z&to=2026-12-13T02:00:00Z").status, 400)
            XCTAssertEqual(store.data, before)
            XCTAssertEqual(try WorkStore(directory: store.directory).data, before)

            let renamed = try decode(ProjectMember.self, send("PATCH", memberPath, ["name": "曹同学"]))
            XCTAssertEqual(renamed.id, member.id)
            XCTAssertEqual(renamed.name, "曹同学")
            XCTAssertEqual(try decode(ProjectMember.self, send("GET", memberPath)), renamed)
            let cleared = try decode(ProjectLogEntry.self, send("PATCH", logPath, ["startedAt": NSNull()]))
            XCTAssertEqual(cleared.memberIDs, log.memberIDs)
            let assigned = try decode(ProjectLogEntry.self, send("PATCH", logPath, ["memberIDs": [reviewer.id.uuidString.lowercased()]]))
            XCTAssertEqual(assigned.memberIDs, [reviewer.id.uuidString])
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs + "?memberID=self")), [])
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs + "?memberID=\(member.id)")), [])
            let edited = try decode(ProjectLogEntry.self, send("PATCH", logPath, ["memberIDs": ["self"]]))
            XCTAssertEqual(edited.memberIDs, ["self"])
            XCTAssertNil(edited.startedAt)
            XCTAssertEqual(edited.endedAt, log.endedAt)
            XCTAssertEqual(edited.body, log.body)
            XCTAssertEqual(edited.steps, log.steps)
            XCTAssertEqual(edited.links, log.links)
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs + "?memberID=self")), [edited])
            let summary = try decode(Project.self, send("GET", path))
            XCTAssertNil(summary.members)
            XCTAssertNil(summary.logEntries)
            XCTAssertEqual(try decode(ProjectMember.self, send("DELETE", memberPath)), renamed)
            XCTAssertEqual(try decode(ProjectLogEntry.self, send("DELETE", logPath)), edited)
            XCTAssertEqual(try decode([ProjectLogEntry].self, send("GET", logs)), [])
        }
    }

    func testTagLifecycleKeepsProjectsOtherTagsAndStarredState() throws {
        try withStore { store in
            let response = try route("POST", "/v1/tags", store: store, body: ["name": " Follow up ", "colorHex": "#ABCDEF"])
            XCTAssertEqual(response.status, 201)
            let first = try decode(TaskTag.self, response)
            let second = try store.addTag(name: "Operations")
            XCTAssertEqual(first.name, "Follow up")
            XCTAssertEqual(try decode([TaskTag].self, route("GET", "/v1/tags", store: store)).map(\.id), [first.id, second.id])
            let renamed = try decode(TaskTag.self, route("PATCH", "/v1/tags/\(first.id)", store: store, body: ["name": "Waiting", "colorHex": "112233"]))
            XCTAssertEqual(renamed.name, "Waiting")
            XCTAssertEqual(try decode(TaskTag.self, route("GET", "/v1/tags/\(first.id)", store: store)), renamed)
            let project = try store.addProject(name: "Website")
            let created = try route("POST", "/v1/tasks", store: store, body: ["title": "Keep this work", "projectID": project.id.uuidString, "tagIDs": [first.id.uuidString, second.id.uuidString], "isStarred": true])
            let task = try decode(WorkTask.self, created)
            XCTAssertEqual(task.tagIDs, [first.id, second.id])
            XCTAssertTrue(task.isStarred)
            let deletion = try route("DELETE", "/v1/tags/\(first.id)", store: store)
            let object = try XCTUnwrap(JSONSerialization.jsonObject(with: deletion.body) as? [String: Any])
            XCTAssertEqual(object["untaggedTaskIDs"] as? [String], [task.id.uuidString])
            XCTAssertEqual(store.data.tags.map(\.id), [second.id])
            XCTAssertEqual(store.data.tasks.count, 1)
            XCTAssertEqual(store.data.tasks[0].projectID, project.id)
            XCTAssertEqual(store.data.tasks[0].tagIDs, [second.id])
            XCTAssertTrue(store.data.tasks[0].isStarred)
            assertHTTP(404) { _ = try route("GET", "/v1/tags/\(first.id)", store: store) }
            XCTAssertNil(try LocalAPIWorkRoutes.respond(to: request("GET", "/v1/tags/\(second.id)/view"), store: store, firstWeekday: 5))
        }
    }

    func testTaskTagAndStarPatchValidateBeforeFlushingAndRebaseOnCurrentTask() throws {
        try withStore { store in
            let tag = try store.addTag(name: "Review")
            let project = try store.addProject(name: "Website")
            let task = WorkTask(projectID: project.id, title: "Existing")
            try store.saveTask(task)
            let original = store.data
            let bridge = TaskEditingBoundary.BoundaryView()
            var flushes = 0
            bridge.onFlush = { request in
                guard request.taskID == task.id else { return }
                flushes += 1
                do { try store.updateTask(id: task.id) { $0.notes = "Current local edit" } }
                catch { request.failed = true }
            }
            bridge.setEnabled(true); defer { bridge.setEnabled(false) }
            let invalidBodies: [[String: Any]] = [
                ["tagIDs": NSNull()], ["tagIDs": tag.id.uuidString], ["tagIDs": [1]],
                ["tagIDs": ["bad-uuid"]], ["tagIDs": [tag.id.uuidString, tag.id.uuidString]],
                ["isStarred": 1], ["isStarred": "true"], ["isStarred": NSNull()],
                ["isStarred": true, "tagIDs": ["bad-uuid"]]
            ]
            for body in invalidBodies {
                assertHTTP(400) { _ = try route("PATCH", "/v1/tasks/\(task.id)", store: store, body: body) }
            }
            assertHTTP(404) { _ = try route("PATCH", "/v1/tasks/\(task.id)", store: store, body: ["tagIDs": [UUID().uuidString]]) }
            XCTAssertEqual(store.data, original)
            XCTAssertEqual(flushes, 0)
            let updated = try decode(WorkTask.self, route("PATCH", "/v1/tasks/\(task.id)", store: store, body: ["tagIDs": [tag.id.uuidString], "isStarred": true]))
            XCTAssertEqual(updated.notes, "Current local edit")
            XCTAssertEqual(updated.projectID, project.id)
            XCTAssertEqual(updated.tagIDs, [tag.id])
            XCTAssertTrue(updated.isStarred)
            let cleared = try decode(WorkTask.self, route("PATCH", "/v1/tasks/\(task.id)", store: store, body: ["tagIDs": [], "isStarred": false]))
            XCTAssertTrue(cleared.tagIDs.isEmpty)
            XCTAssertFalse(cleared.isStarred)
            XCTAssertEqual(cleared.projectID, project.id)
            XCTAssertEqual(cleared.notes, updated.notes)
        }
    }

    func testTagAndStarTaskFiltersCombineWithoutChangingStoredOrder() throws {
        try withStore { store in
            let tag = try store.addTag(name: "Followup")
            let project = try store.addProject(name: "Operations")
            let first = WorkTask(projectID: project.id, title: "First", tagIDs: [tag.id], isStarred: true)
            let second = WorkTask(title: "Second", tagIDs: [tag.id])
            let third = WorkTask(title: "Third", isStarred: true)
            for task in [first, second, third] { try store.saveTask(task) }
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?starred=true", store: store)).map(\.id), [first.id, third.id])
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?starred=false&tagId=\(tag.id)", store: store)).map(\.id), [second.id])
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?starred=true&tagId=\(tag.id)&projectId=\(project.id)", store: store)).map(\.id), [first.id])
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?search=followup", store: store)).map(\.id), [first.id, second.id])
            for query in ["starred=1", "starred=True", "starred=true&starred=false", "tagId=none", "tagId=bad-uuid", "tagId=\(tag.id)&tagId=\(tag.id)"] {
                assertHTTP(400) { _ = try route("GET", "/v1/tasks?\(query)", store: store) }
            }
            assertHTTP(404) { _ = try route("GET", "/v1/tasks?tagId=\(UUID())", store: store) }
        }
    }

    func testTaggedStarredTaskDeletionSnapshotRetainsBothFieldsExactly() throws {
        try withStore { store in
            let tag = try store.addTag(name: "Retained")
            let task = WorkTask(title: "Restore tagged work", tagIDs: [tag.id], isStarred: true)
            try store.saveTask(task)
            let original = store.data
            let deletion = try route("DELETE", "/v1/tasks/\(task.id)", store: store)
            let snapshot = try XCTUnwrap(JSONSerialization.jsonObject(with: deletion.body) as? [String: Any])
            let restored = try decode(WorkTask.self, route("POST", "/v1/tasks/restore", store: store, body: ["snapshot": snapshot]))
            XCTAssertEqual(restored.tagIDs, [tag.id])
            XCTAssertTrue(restored.isStarred)
            XCTAssertEqual(store.data, original)
        }
    }

    func testInvalidTagMutationsAndFailedPendingEditsLeaveAssignmentsIntact() throws {
        try withStore { store in
            let tag = try store.addTag(name: "Keep")
            let task = WorkTask(title: "Work", tagIDs: [tag.id])
            try store.saveTask(task)
            let original = store.data
            let invalidBodies: [[String: Any]] = [["name": " "], ["colorHex": "bad"], ["name": NSNull()], ["isArchived": true], [:]]
            for body in invalidBodies {
                assertHTTP(400) { _ = try route("PATCH", "/v1/tags/\(tag.id)", store: store, body: body) }
            }
            assertHTTP(400) { _ = try route("GET", "/v1/tags?status=all", store: store) }
            let bridge = TaskEditingBoundary.BoundaryView()
            bridge.onFinish = { $0.fail(for: task.id) }
            bridge.setEnabled(true); defer { bridge.setEnabled(false) }
            assertHTTP(400) { _ = try route("DELETE", "/v1/tags/\(tag.id)", store: store) }
            XCTAssertEqual(store.data, original)
        }
    }

    func testProjectLifecycleAndDeletingProjectPreservesTasks() async throws {
        try withStore { store in
            let created = try route("POST", "/v1/projects", store: store, body: ["name": " Website ", "colorHex": "#ABCDEF"])
            XCTAssertEqual(created.status, 201)
            let project = try decode(Project.self, created)
            XCTAssertEqual(project.name, "Website")
            let task = WorkTask(projectID: project.id, title: "Keep this work", notes: "Must remain after deleting project")
            try store.saveTask(task)
            let updated = try route("PATCH", "/v1/projects/\(project.id)", store: store, body: ["name": "Operations", "colorHex": "112233", "isArchived": true])
            XCTAssertTrue(try decode(Project.self, updated).isArchived)
            XCTAssertEqual(try decode([Project].self, route("GET", "/v1/projects?status=active", store: store)).count, 0)
            XCTAssertEqual(try decode([Project].self, route("GET", "/v1/projects?status=archived", store: store)).map(\.id), [project.id])
            assertHTTP(409) { _ = try route("POST", "/v1/tasks", store: store, body: ["title": "Cannot assign", "projectID": project.id.uuidString]) }
            assertHTTP(400) { _ = try route("PATCH", "/v1/projects/\(project.id)", store: store, body: ["isArchived": 1]) }
            _ = try route("DELETE", "/v1/projects/\(project.id)", store: store)
            XCTAssertTrue(store.data.projects.isEmpty)
            XCTAssertEqual(store.data.tasks.count, 1)
            XCTAssertNil(store.data.tasks[0].projectID)
            XCTAssertEqual(store.data.tasks[0].notes, task.notes)
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?projectId=none", store: store)).map(\.id), [task.id])
            XCTAssertNil(try LocalAPIWorkRoutes.respond(to: request("GET", "/v1/projects/\(project.id)/view"), store: store, firstWeekday: 5), "Unknown suffixes must remain available to the settings router")
        }
    }

    func testTaskPatchRebasesOnFlushedEditsAndRejectsInvalidRequestsBeforeFlushing() async throws {
        try withStore { store in
            let created = try route("POST", "/v1/tasks", store: store, body: ["title": "Original", "details": "Steps", "plannedAt": "2020-01-02T00:00:00Z", "planGranularity": "week"])
            let task = try decode(WorkTask.self, created)
            let bridge = TaskEditingBoundary.BoundaryView()
            var flushes = 0
            bridge.onFlush = { request in
                guard request.taskID == task.id else { return }
                flushes += 1
                do { try store.updateTask(id: task.id) { $0.notes = "Typed locally before API patch" } }
                catch { request.failed = true }
            }
            bridge.setEnabled(true); defer { bridge.setEnabled(false) }
            let invalidBodies: [[String: Any]] = [
                ["title": NSNull()], ["completedAt": "2020-01-01T00:00:00Z"], ["attachments": []],
                ["repeatRule": ["every": true, "unit": "month", "basis": "completion"]],
                ["repeatRule": ["every": 1, "unit": "month", "basis": "completion", "extra": true]],
                ["plannedAt": NSNull(), "planGranularity": "week"], ["projectID": UUID().uuidString]
            ]
            for body in invalidBodies { XCTAssertThrowsError(try route("PATCH", "/v1/tasks/\(task.id)", store: store, body: body)) }
            assertHTTP(400) { _ = try route("PATCH", "/v1/tasks/\(task.id)", store: store, raw: #"{"title":"one","title":"two"}"#) }
            XCTAssertEqual(flushes, 0)
            let response = try route("PATCH", "/v1/tasks/\(task.id)", store: store, body: ["title": " API title ", "plannedAt": NSNull()])
            let updated = try decode(WorkTask.self, response)
            XCTAssertEqual(flushes, 1)
            XCTAssertEqual(updated.title, "API title")
            XCTAssertEqual(updated.notes, "Typed locally before API patch")
            XCTAssertEqual(updated.details, "Steps")
            XCTAssertNil(updated.plannedAt)
            XCTAssertNil(updated.planGranularity)
            XCTAssertNil(updated.completedAt)
        }
    }

    func testRepeatPatchAndRelativePlanningPreserveIndependentDates() async throws {
        try withStore { store in
            let due = Date(timeIntervalSince1970: 1_700_000_000)
            let task = WorkTask(title: "Repeat", dueAt: due, reminderAt: due.addingTimeInterval(-3600), repeatRule: RepeatRule(every: 1, unit: .month, basis: .schedule), plannedAt: due, planGranularity: .day)
            try store.saveTask(task)
            XCTAssertTrue(task.isPlanOverdue(firstWeekday: 5))
            let planned = try decode(WorkTask.self, route("POST", "/v1/tasks/\(task.id)/plan", store: store, body: ["plan": "thisWeek"]))
            XCTAssertFalse(planned.isPlanOverdue(firstWeekday: 5))
            XCTAssertEqual(planned.planGranularity, .week)
            XCTAssertEqual(planned.dueAt, due)
            XCTAssertEqual(planned.reminderAt, task.reminderAt)
            _ = try route("POST", "/v1/tasks/\(task.id)/plan", store: store, body: ["plan": "weekAfterNext"])
            let week = WorkPeriod.range(containing: store.data.tasks[0].plannedAt!, firstWeekday: 5)
            let current = WorkPeriod.range(containing: Date(), firstWeekday: 5)
            XCTAssertEqual(week.start, Calendar.current.date(byAdding: .day, value: 7, to: current.end))
            let cleared = try decode(WorkTask.self, route("PATCH", "/v1/tasks/\(task.id)", store: store, body: ["dueAt": NSNull()]))
            XCTAssertNil(cleared.dueAt)
            XCTAssertEqual(cleared.repeatRule?.basis, .completion, "Removing a fixed due date mirrors the native editor's switch to completion-based recurrence")
            _ = try route("POST", "/v1/tasks/\(task.id)/plan", store: store, body: ["plan": "unscheduled"])
            XCTAssertNil(store.data.tasks[0].plannedAt)
            assertHTTP(400) { _ = try route("POST", "/v1/tasks/\(task.id)/plan", store: store, body: ["plan": "week"]) }
        }
    }

    func testConfiguredCycleRoutesRemainSeparateFromLegacyWeekRoutes() throws {
        try withStore { store in
            let suite = "WeekStride-cycle-routes-\(UUID())"
            let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
            defer { defaults.removePersistentDomain(forName: suite) }
            let calendar = Calendar.current
            let today = calendar.startOfDay(for: Date())
            func shifted(_ days: Int) -> Date { calendar.date(byAdding: .day, value: days, to: today)! }
            let anchor = shifted(-8), nextStart = shifted(15)
            let weekEnd = WorkPeriod.range(containing: today, firstWeekday: 5).end
            defaults.set(23, forKey: AppWorkCycle.daysKey)
            defaults.set(anchor.timeIntervalSince1970, forKey: AppWorkCycle.anchorKey)
            defaults.set(5, forKey: "weekStart")
            let whole = WorkTask(title: "Current cycle", plannedAt: anchor, planGranularity: .week)
            let day = WorkTask(title: "Past exact day", plannedAt: anchor, planGranularity: .day)
            let future = WorkTask(title: "After the calendar week", plannedAt: weekEnd, planGranularity: .week)
            let next = WorkTask(title: "After the whole cycle", plannedAt: nextStart, planGranularity: .week)
            for task in [whole, day, future, next] { try store.saveTask(task) }

            let server = LocalAPIServer()
            @MainActor func send(_ method: String, _ target: String, body: [String: Any]? = nil) throws -> LocalAPIResponse {
                server.respond(to: try request(method, target, body: body), store: store, defaults: defaults)
            }
            @MainActor func ids(_ query: String) throws -> [UUID] {
                let response = try send("GET", "/v1/tasks?\(query)")
                XCTAssertEqual(response.status, 200)
                return try decode([WorkTask].self, response).map(\.id)
            }
            let dated = ISO8601DateFormatter().string(from: shifted(18))
            XCTAssertEqual(try ids("plan=thisWeek"), [whole.id, day.id])
            XCTAssertEqual(try ids("plan=thisCycle"), [whole.id, day.id, future.id])
            XCTAssertEqual(try ids("plan=nextCycle"), [next.id])
            XCTAssertEqual(try ids("plan=cycle&cycle=\(dated)"), [next.id])
            XCTAssertEqual(try ids("overduePlan=true"), [day.id])

            let plan = "/v1/tasks/\(whole.id)/plan"
            let original = store.data
            XCTAssertEqual(try send("GET", "/v1/tasks?plan=week&cycle=\(dated)").status, 400)
            XCTAssertEqual(try send("GET", "/v1/tasks?plan=cycle&week=\(dated)").status, 400)
            XCTAssertEqual(try send("POST", plan, body: ["plan": "cycle"]).status, 400)
            XCTAssertEqual(try send("POST", plan, body: ["plan": "nextCycle", "date": dated]).status, 400)
            XCTAssertEqual(store.data, original)

            let calendarWeek = try decode(WorkTask.self, send("POST", plan, body: ["plan": "nextWeek"]))
            XCTAssertEqual(calendarWeek.plannedAt, shifted(7))
            let nextCycle = try decode(WorkTask.self, send("POST", plan, body: ["plan": "nextCycle"]))
            XCTAssertEqual(nextCycle.plannedAt, shifted(23))
            let chosen = try decode(WorkTask.self, send("POST", plan, body: ["plan": "cycle", "date": dated]))
            XCTAssertEqual(chosen.plannedAt, nextStart)
            XCTAssertEqual(chosen.planGranularity, .week)
            let current = try decode(WorkTask.self, send("POST", plan, body: ["plan": "thisCycle"]))
            XCTAssertEqual(current.plannedAt, today)
        }
    }

    func testSubtaskCRUDReopenAndCompletionDateUseSharedLifecycle() async throws {
        try withStore { store in
            let task = WorkTask(title: "Parent", repeatRule: RepeatRule(every: 6, unit: .month))
            try store.saveTask(task)
            let first = try decode(Subtask.self, route("POST", "/v1/tasks/\(task.id)/subtasks", store: store, body: ["title": "First"]))
            let second = try decode(Subtask.self, route("POST", "/v1/tasks/\(task.id)/subtasks", store: store, body: ["title": "Second"]))
            let renamed = try decode(Subtask.self, route("PATCH", "/v1/tasks/\(task.id)/subtasks/\(first.id)", store: store, body: ["title": "Renamed"]))
            XCTAssertEqual(renamed.title, "Renamed")
            _ = try store.completeSubtask(taskID: task.id, subtaskID: first.id)
            _ = try route("PATCH", "/v1/tasks/\(task.id)/subtasks/\(first.id)/completion-date", store: store, body: ["completedAt": "2020-10-20T08:00:00+08:00"])
            XCTAssertEqual(store.data.tasks[0].subtasks[0].completedAt, ISO8601DateFormatter().date(from: "2020-10-20T00:00:00Z"))
            _ = try route("POST", "/v1/tasks/\(task.id)/subtasks/\(first.id)/reopen", store: store)
            XCTAssertNil(store.data.tasks[0].subtasks[0].completedAt)
            _ = try store.completeSubtask(taskID: task.id, subtaskID: first.id)
            let completion = try XCTUnwrap(store.completeSubtask(taskID: task.id, subtaskID: second.id))
            XCTAssertNotNil(completion.nextTask)
            XCTAssertEqual(store.data.tasks.count, 2)
            assertHTTP(409) { _ = try route("POST", "/v1/tasks/\(task.id)/subtasks/\(first.id)/reopen", store: store) }
            assertHTTP(409) { _ = try route("POST", "/v1/tasks/\(task.id)/subtasks", store: store, body: ["title": "Cannot add after completion"]) }
            assertHTTP(400) { _ = try route("PATCH", "/v1/tasks/\(task.id)/completion-date", store: store, body: ["completedAt": "9999-01-01T00:00:00Z"]) }
            _ = try route("PATCH", "/v1/tasks/\(task.id)/completion-date", store: store, body: ["completedAt": "2020-10-21T00:00:00Z"])
            _ = try route("POST", "/v1/tasks/\(task.id)/reopen", store: store)
            XCTAssertEqual(store.data.tasks.count, 1)
            XCTAssertNil(store.data.tasks[0].completedAt)
            XCTAssertNotNil(store.data.tasks[0].subtasks[0].completedAt, "Reopening restores the previous partial completion snapshot")
            XCTAssertNil(store.data.tasks[0].subtasks[1].completedAt)
            _ = try route("DELETE", "/v1/tasks/\(task.id)/subtasks/\(second.id)", store: store)
            XCTAssertEqual(store.data.tasks[0].subtasks.map(\.id), [first.id])
            XCTAssertNil(store.data.tasks[0].completedAt, "Deleting a subtask must not implicitly generate another occurrence")
        }
    }

    func testReopenFlushesNextOccurrenceBeforeCheckingWhetherItCanBeRemoved() async throws {
        try withStore { store in
            let task = WorkTask(title: "Recurring", repeatRule: RepeatRule(every: 1, unit: .day))
            try store.saveTask(task)
            let next = try XCTUnwrap(store.completeTask(id: task.id).nextTask)
            let bridge = TaskEditingBoundary.BoundaryView()
            bridge.onFlush = { request in
                guard request.taskID == next.id else { return }
                do { try store.updateTask(id: next.id) { $0.notes = "Uncommitted next occurrence edit" } }
                catch { request.failed = true }
            }
            bridge.setEnabled(true); defer { bridge.setEnabled(false) }
            XCTAssertThrowsError(try route("POST", "/v1/tasks/\(task.id)/reopen", store: store))
            XCTAssertEqual(store.data.tasks.count, 2)
            XCTAssertNotNil(store.data.tasks.first(where: { $0.id == task.id })?.completedAt)
            XCTAssertEqual(store.data.tasks.first(where: { $0.id == next.id })?.notes, "Uncommitted next occurrence edit")
        }
    }

    func testDeleteRestoreRoundTripRejectsInvalidOrDuplicateSnapshots() async throws {
        try withStore { store in
            let task = WorkTask(title: "Restore me", details: "Original detail", subtasks: [Subtask(title: "Step")])
            try store.saveTask(task)
            let original = store.data
            let deletion = try route("DELETE", "/v1/tasks/\(task.id)", store: store)
            XCTAssertTrue(store.data.tasks.isEmpty)
            let snapshot = try XCTUnwrap(JSONSerialization.jsonObject(with: deletion.body) as? [String: Any])
            var invalid = snapshot
            var invalidTask = try XCTUnwrap(snapshot["task"] as? [String: Any])
            invalidTask["unknown"] = "Forbidden"
            invalid["task"] = invalidTask
            assertHTTP(400) { _ = try route("POST", "/v1/tasks/restore", store: store, body: ["snapshot": invalid]) }
            XCTAssertTrue(store.data.tasks.isEmpty)
            let restored = try decode(WorkTask.self, route("POST", "/v1/tasks/restore", store: store, body: ["snapshot": snapshot]))
            XCTAssertEqual(restored.id, task.id)
            XCTAssertEqual(restored.details, task.details)
            XCTAssertEqual(restored.subtasks.map(\.id), task.subtasks.map(\.id))
            XCTAssertThrowsError(try route("POST", "/v1/tasks/restore", store: store, body: ["snapshot": snapshot]))
            XCTAssertEqual(store.data.tasks.count, 1)
            XCTAssertEqual(store.data, original, "Deletion snapshots must preserve every timestamp exactly")
        }
    }

    func testDeleteRestoreCannotMakeEditedRecurringSuccessorLookUnmodified() throws {
        try withStore { store in
            let original = WorkTask(title: "Recurring", repeatRule: RepeatRule(every: 1, unit: .month))
            try store.saveTask(original)
            let result = try store.completeTask(id: original.id)
            let nextID = try XCTUnwrap(result.nextTask?.id)
            try store.updateTask(id: nextID) { $0.notes = "Work already started" }
            let before = store.data
            let response = try route("DELETE", "/v1/tasks/\(nextID)", store: store)
            let snapshot = try XCTUnwrap(JSONSerialization.jsonObject(with: response.body) as? [String: Any])
            _ = try route("POST", "/v1/tasks/restore", store: store, body: ["snapshot": snapshot])
            XCTAssertEqual(store.data, before)
            XCTAssertThrowsError(try route("POST", "/v1/tasks/\(original.id)/reopen", store: store))
            XCTAssertEqual(store.data, before, "Reopening must never delete a restored successor that was edited")
        }
    }

    func testTaskQueriesRespectConfiguredWorkWeekAndExclusiveDateRanges() async throws {
        try withStore { store in
            let project = try store.addProject(name: "Grouped")
            let current = WorkPeriod.range(containing: Date(), firstWeekday: 5)
            let first = WorkTask(projectID: project.id, title: "Find me", notes: "certificate detail", dueAt: current.start, plannedAt: current.start, planGranularity: .week)
            let second = WorkTask(title: "Next", dueAt: current.end, plannedAt: current.end, planGranularity: .week)
            let third = WorkTask(title: "No schedule")
            for task in [first, second, third] { try store.saveTask(task) }
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?status=open&plan=thisWeek", store: store)).map(\.id), [first.id])
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?plan=nextWeek", store: store)).map(\.id), [second.id])
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?plan=unscheduled", store: store)).map(\.id), [third.id])
            XCTAssertEqual(try decode([WorkTask].self, route("GET", "/v1/tasks?search=certificate&projectId=\(project.id)", store: store)).map(\.id), [first.id])
            var components = URLComponents()
            components.path = "/v1/tasks"
            let formatter = ISO8601DateFormatter()
            components.queryItems = [URLQueryItem(name: "dueFrom", value: formatter.string(from: current.start)), URLQueryItem(name: "dueBefore", value: formatter.string(from: current.end))]
            XCTAssertEqual(try decode([WorkTask].self, route("GET", components.string!, store: store)).map(\.id), [first.id])
            components.queryItems = [URLQueryItem(name: "plan", value: "week"), URLQueryItem(name: "week", value: formatter.string(from: current.end))]
            XCTAssertEqual(try decode([WorkTask].self, route("GET", components.string!, store: store)).map(\.id), [second.id])
            assertHTTP(400) { _ = try route("GET", "/v1/tasks?status=open&status=completed", store: store) }
            assertHTTP(400) { _ = try route("GET", "/v1/tasks?week=2020-01-01T00:00:00Z", store: store) }
            assertHTTP(400) { _ = try route("GET", "/v1/tasks?overduePlan=1", store: store) }
        }
    }
}
