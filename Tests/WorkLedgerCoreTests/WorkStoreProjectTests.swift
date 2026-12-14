import XCTest
@testable import WorkLedgerCore

@MainActor
final class WorkStoreProjectTests: XCTestCase {
    func testProjectLogPreservesAttributionAndBackupRoundTrip() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-project-log-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        let store = try WorkStore(directory: root.appendingPathComponent("original"))
        let project = try store.addProject(name: "Workspace")
        XCTAssertNil(project.members)
        XCTAssertNil(project.logEntries)
        let oldBackup = root.appendingPathComponent("before-log.workledgerbackup")
        XCTAssertEqual(store.data.schemaVersion, 1)
        try store.exportBackup(to: oldBackup)

        var member = try store.saveProjectMember(projectID: project.id, member: ProjectMember(name: " 开发 "))
        let reviewer = try store.saveProjectMember(projectID: project.id, member: ProjectMember(name: "评审"))
        XCTAssertEqual(member.name, "开发")
        let end = Date(timeIntervalSinceReferenceDate: 800_000_000)
        var entry = try store.saveProjectLogEntry(projectID: project.id, entry: ProjectLogEntry(
            memberIDs: [reviewer.id.uuidString.lowercased(), "self", member.id.uuidString],
            body: "Fixed build\nVerified deployment", steps: [" Run tests "],
            links: [" https://github.com/example/repo/pull/1 "], endedAt: end
        ))
        XCTAssertNil(entry.startedAt)
        XCTAssertEqual(entry.memberIDs, [reviewer.id.uuidString, "self", member.id.uuidString])
        XCTAssertEqual(entry.steps, ["Run tests"])
        XCTAssertEqual(entry.links, ["https://github.com/example/repo/pull/1"])
        XCTAssertThrowsError(try store.deleteProjectMember(projectID: project.id, memberID: member.id)) { error in
            guard case LedgerError.conflict = error else { return XCTFail("Expected an in-use member conflict") }
        }
        XCTAssertThrowsError(try store.deleteProjectMember(projectID: project.id, memberID: reviewer.id))

        member.name = "曹同学"
        try store.saveProjectMember(projectID: project.id, member: member)
        entry.startedAt = end.addingTimeInterval(-3_600)
        try store.saveProjectLogEntry(projectID: project.id, entry: entry)
        let snapshot = store.data
        XCTAssertEqual(snapshot.schemaVersion, 2)
        let backup = root.appendingPathComponent("log.workledgerbackup")
        try store.exportBackup(to: backup)
        let backupJSON = backup.appendingPathComponent("data.json")
        let windowsJSON = try String(contentsOf: backupJSON, encoding: .utf8)
            .replacingOccurrences(of: reviewer.id.uuidString, with: reviewer.id.uuidString.lowercased())
        try Data(windowsJSON.utf8).write(to: backupJSON, options: .atomic)
        var inconsistent = snapshot
        inconsistent.schemaVersion = 1
        XCTAssertThrowsError(try WorkStore.exportBackup(snapshot: inconsistent, directory: store.directory,
            to: root.appendingPathComponent("invalid.workledgerbackup")))
        let restored = try WorkStore(directory: root.appendingPathComponent("restored"))
        try restored.importBackup(from: backup)
        XCTAssertEqual(restored.data, snapshot)
        XCTAssertEqual(try WorkStore(directory: restored.directory).data, snapshot)
        XCTAssertEqual(try restored.deleteProjectLogEntry(projectID: project.id, entryID: entry.id), entry)
        XCTAssertEqual(try restored.deleteProjectMember(projectID: project.id, memberID: member.id), member)
        XCTAssertEqual(try restored.deleteProjectMember(projectID: project.id, memberID: reviewer.id), reviewer)
        XCTAssertEqual(restored.data.schemaVersion, 2)
        try restored.importBackup(from: oldBackup)
        XCTAssertEqual(restored.data.schemaVersion, 2)
    }

    func testStepRecordTimesUpgradeOnlyWhenNeededAndSurviveBackups() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-record-times-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        let store = try WorkStore(directory: root.appendingPathComponent("original"))
        let project = try store.addProject(name: "Daily")
        let other = try store.addProject(name: "Other")
        let time = Date(timeIntervalSinceReferenceDate: 800_000_000.125)
        var entry = try store.saveProjectLogEntry(projectID: project.id, entry: ProjectLogEntry(
            body: "Report", steps: ["Test", "Ship"], stepRecordedAt: [nil, nil], endedAt: time))
        XCTAssertNil(entry.stepRecordedAt)
        XCTAssertEqual(store.data.schemaVersion, 2)
        let oldBackup = root.appendingPathComponent("untimed.workledgerbackup")
        try store.exportBackup(to: oldBackup)
        for times: [Date?] in [[nil], [time], [Date(timeIntervalSinceReferenceDate: 1e300), nil]] {
            entry.stepRecordedAt = times
            XCTAssertThrowsError(try store.saveProjectLogEntry(projectID: project.id, entry: entry))
            XCTAssertEqual(store.data.schemaVersion, 2)
        }

        entry.stepRecordedAt = [nil, time.addingTimeInterval(600)]
        try store.saveProjectLogEntry(projectID: project.id, entry: entry)
        XCTAssertEqual(store.data.schemaVersion, 3)
        try store.saveProjectMember(projectID: other.id, member: ProjectMember(name: "Tester"))
        try store.saveProjectLogEntry(projectID: other.id, entry: ProjectLogEntry(body: "No time", endedAt: time))
        let snapshot = store.data
        XCTAssertEqual(snapshot.schemaVersion, 3)
        XCTAssertEqual(try WorkStore(directory: store.directory).data, snapshot)
        let backup = root.appendingPathComponent("timed.workledgerbackup")
        try store.exportBackup(to: backup)
        let restored = try WorkStore(directory: root.appendingPathComponent("restored"))
        try restored.importBackup(from: backup)
        XCTAssertEqual(restored.data, snapshot)
        var inconsistent = snapshot
        inconsistent.schemaVersion = 2
        let json = backup.appendingPathComponent("data.json")
        try JSONEncoder().encode(inconsistent).write(to: json)
        XCTAssertThrowsError(try restored.importBackup(from: backup))
        inconsistent.schemaVersion = 3
        let index = try XCTUnwrap(inconsistent.projects.firstIndex { $0.id == project.id })
        inconsistent.projects[index].logEntries?[0].stepRecordedAt = [time]
        try JSONEncoder().encode(inconsistent).write(to: json)
        XCTAssertThrowsError(try restored.importBackup(from: backup))
        XCTAssertEqual(restored.data, snapshot)
        try restored.importBackup(from: oldBackup)
        XCTAssertEqual(restored.data.schemaVersion, 3)
        XCTAssertNil(restored.data.projects.first { $0.id == project.id }?.logEntries?.first?.stepRecordedAt)
    }

    func testInvalidProjectLogLeavesStoredDataUntouched() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-project-log-invalid-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = try WorkStore(directory: directory)
        let project = try store.addProject(name: "Project")
        let secondProject = try store.addProject(name: "Separate")
        let member = try store.saveProjectMember(projectID: secondProject.id, member: ProjectMember(name: "Separate member"))
        let local = try store.saveProjectMember(projectID: project.id, member: ProjectMember(name: "Local member"))
        let original = store.data
        let date = Date()
        let entries = [
            ProjectLogEntry(memberIDs: ["self", member.id.uuidString], body: "Cross-project attribution", endedAt: date),
            ProjectLogEntry(memberIDs: [], body: "Missing participants", endedAt: date),
            ProjectLogEntry(memberIDs: ["self", "self"], body: "Repeated self", endedAt: date),
            ProjectLogEntry(memberIDs: [local.id.uuidString, local.id.uuidString.lowercased()], body: "Repeated member", endedAt: date),
            ProjectLogEntry(memberIDs: ["not-a-uuid"], body: "Invalid member", endedAt: date),
            ProjectLogEntry(body: " ", endedAt: date),
            ProjectLogEntry(body: "Backwards dates", startedAt: date.addingTimeInterval(60), endedAt: date),
            ProjectLogEntry(body: "Invalid link", links: ["file:///etc/hosts"], endedAt: date),
            ProjectLogEntry(body: "Invalid link credentials", links: ["https://user@example.com/"], endedAt: date)
        ]
        for entry in entries {
            XCTAssertThrowsError(try store.saveProjectLogEntry(projectID: project.id, entry: entry))
        }
        XCTAssertEqual(store.data, original)
        XCTAssertEqual(try WorkStore(directory: directory).data, original)
    }

    func testUnsupportedNativeDatesCannotBeSavedOrRestored() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-date-boundary-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = try WorkStore(directory: directory)
        let original = WorkTask(title: "Keep existing work")
        try store.saveTask(original)
        let before = store.data
        for date in [Date(timeIntervalSinceReferenceDate: 1e300), Date(timeIntervalSinceReferenceDate: -1e300)] {
            var invalid = original
            invalid.plannedAt = date
            XCTAssertThrowsError(try store.saveTask(invalid))
            var deleted = WorkTask(title: "Invalid snapshot")
            deleted.reminderAt = date
            XCTAssertThrowsError(try store.restoreDeletedTask(TaskDeletion(task: deleted)))
            XCTAssertEqual(store.data, before)
        }
    }

    func testProjectUpdatesAreValidatedAndDeletionOnlyUnassignsTasks() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WorkLedgerProjectTests-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = try WorkStore(directory: directory)
        let project = try store.addProject(name: "Original")
        let task = WorkTask(projectID: project.id, title: "Keep", subtasks: [Subtask(title: "Step")])
        try store.saveTask(task)
        let done = try store.completeTask(id: task.id, at: Date(timeIntervalSince1970: 1_700_000_000))
        let updated = try store.updateProject(id: project.id, name: " New name ", colorHex: "ABCDEF", isArchived: true)
        XCTAssertEqual(updated.name, "New name")
        XCTAssertTrue(updated.isArchived)
        let beforeInvalid = store.data
        XCTAssertThrowsError(try store.updateProject(id: project.id, colorHex: "not a color"))
        XCTAssertThrowsError(try store.updateProject(id: project.id, name: "  "))
        XCTAssertEqual(store.data, beforeInvalid)
        _ = try store.deleteProject(id: project.id)
        let retained = try XCTUnwrap(store.data.tasks.first)
        XCTAssertTrue(store.data.projects.isEmpty)
        XCTAssertNil(retained.projectID)
        XCTAssertEqual(retained.completedAt, done.task.completedAt)
        XCTAssertEqual(retained.subtasks, done.task.subtasks)
        XCTAssertEqual(try WorkStore(directory: directory).data, store.data)
    }

    func testPreflightValidationNeverWritesOrMutatesStore() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WorkLedgerPreflightTests-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = try WorkStore(directory: directory)
        let task = WorkTask(title: "Validate only", repeatRule: RepeatRule(every: 1, unit: .month))
        try store.saveTask(task)
        let before = store.data
        let url = directory.appendingPathComponent("data.json")
        let bytes = try Data(contentsOf: url)
        var candidate = task; candidate.notes = "Not yet saved"
        try store.validateTask(candidate)
        candidate.projectID = UUID()
        XCTAssertThrowsError(try store.validateTask(candidate))
        XCTAssertEqual(store.data, before)
        XCTAssertEqual(try Data(contentsOf: url), bytes)

        _ = try store.completeTask(id: task.id)
        let beforeReopen = store.data
        let completedBytes = try Data(contentsOf: url)
        try store.validateUndoCompletion(id: task.id)
        XCTAssertEqual(store.data, beforeReopen)
        XCTAssertEqual(try Data(contentsOf: url), completedBytes)
        let snapshot = try store.deleteTask(id: task.id)
        let beforeRestore = store.data
        let deletedBytes = try Data(contentsOf: url)
        try store.validateRestoringDeletedTask(snapshot)
        XCTAssertEqual(store.data, beforeRestore)
        XCTAssertEqual(try Data(contentsOf: url), deletedBytes)
        try store.restoreDeletedTask(snapshot)
        XCTAssertThrowsError(try store.validateRestoringDeletedTask(snapshot))
    }
}
