import Foundation
import WorkLedgerCore
import XCTest
@testable import WorkLedger

@MainActor
final class HTMLTaskActionsTests: XCTestCase {
    private func makeStore() throws -> WorkStore {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-HTMLTaskActions-\(UUID())")
        addTeardownBlock { try? FileManager.default.removeItem(at: directory) }
        return try WorkStore(directory: directory)
    }

    func testClearingOrRemovingTheOnlyStepSavesAndCanBeUndone() throws {
        let store = try makeStore()
        let child = Subtask(title: "Only step")
        let task = WorkTask(title: "Verify HTML editing", subtasks: [child])
        try store.saveTask(task)
        for kind in [HTMLTaskAction.Kind.stepEdit, .stepRemove] {
            let command = HTMLTaskAction(kind: kind, taskID: task.id, field: nil, value: " \n", itemID: child.id, bounds: nil)
            guard case .edited(_, _, _, let undo) = try HTMLTaskActions.execute(command, in: store) else {
                return XCTFail("Removing a step should return an undo event")
            }
            XCTAssertTrue(try WorkStore(directory: store.directory).data.tasks[0].subtasks.isEmpty)
            let restored = try XCTUnwrap(undo).apply(to: store)
            XCTAssertEqual(restored.subtasks, [child])
        }
    }

    func testCompletingFinalStepCreatesAndCanReopenRecurringTask() throws {
        let store = try makeStore()
        let task = WorkTask(title: "Recurring task", repeatRule: RepeatRule())
        try store.saveTask(task)
        let add = HTMLTaskAction(kind: .stepAdd, taskID: task.id, field: nil, value: " Verify ", itemID: nil, bounds: nil)
        XCTAssertNil(try HTMLTaskActions.execute(add, in: store))
        let child = try XCTUnwrap(store.data.tasks[0].subtasks.first)
        XCTAssertEqual(child.title, "Verify")

        let complete = HTMLTaskAction(kind: .stepToggle, taskID: task.id, field: nil, value: nil, itemID: child.id, bounds: nil)
        guard case .completed(let result) = try HTMLTaskActions.execute(complete, in: store) else {
            return XCTFail("Completing the last step should complete the task")
        }
        XCTAssertNotNil(result.nextTask)

        let reopen = HTMLTaskAction(kind: .toggle, taskID: task.id, field: nil, value: nil, itemID: nil, bounds: nil)
        guard case .restored(let restored) = try HTMLTaskActions.execute(reopen, in: store) else {
            return XCTFail("Toggling completion should reopen the task")
        }
        XCTAssertEqual(restored.subtasks, [child])
        XCTAssertNil(restored.completedAt)
        XCTAssertEqual(try WorkStore(directory: store.directory).data.tasks, [restored])
    }
}
