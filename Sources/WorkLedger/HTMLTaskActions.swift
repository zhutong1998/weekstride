import Foundation
import WorkLedgerCore

@MainActor
enum HTMLTaskActions {
    static func execute(_ action: HTMLTaskAction, in store: WorkStore, undoManager: UndoManager? = nil) throws -> TaskOperationEvent? {
        let taskID = action.taskID
        guard let task = store.data.tasks.first(where: { $0.id == taskID }) else {
            throw LedgerError.notFound(L("任务已不存在。"))
        }

        switch action.kind {
        case .edit:
            guard let value = action.value else { return nil }
            switch action.field {
            case "title":
                guard let title = try InlineEditableText.valueToSave(
                    value, required: true, allowEmpty: false, removesWhenEmpty: false, commitEmpty: true
                ) else { return nil }
                try store.updateTask(id: taskID) { $0.title = title }
            case "details":
                try store.updateTask(id: taskID) { $0.details = value }
            case "notes":
                try store.updateTask(id: taskID) { $0.notes = value }
            default:
                break
            }
        case .toggle:
            if task.completedAt == nil {
                let result = try store.completeTask(id: taskID)
                return result.alreadyCompleted ? nil : .completed(result)
            }
            try store.undoCompletion(id: taskID)
            return store.data.tasks.first(where: { $0.id == taskID }).map(TaskOperationEvent.restored)
        case .star:
            try store.setTaskStarred(id: taskID, isStarred: !task.isStarred)
        case .stepToggle:
            guard let id = action.itemID, let before = task.subtasks.first(where: { $0.id == id }) else { return nil }
            if before.completedAt != nil {
                try store.undoSubtaskCompletion(taskID: taskID, subtaskID: id)
            } else if let result = try store.completeSubtask(taskID: taskID, subtaskID: id), !result.alreadyCompleted {
                return .completed(result)
            }
            guard let updated = store.data.tasks.first(where: { $0.id == taskID }),
                  let after = updated.subtasks.first(where: { $0.id == id }),
                  before.completedAt != after.completedAt else { return nil }
            let undo = TaskUndoRecord(.subtaskCompletion(taskID: taskID, subtaskID: id, before: before.completedAt, after: after.completedAt))
            undo.register(in: undoManager, store: store, name: L("步骤完成状态"))
            let message = after.completedAt == nil ? L("步骤已恢复未完成") : L("步骤已完成")
            return .edited(task: updated, message: message, symbol: "checkmark.circle", undo: undo)
        case .stepAdd:
            let title = action.value?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            guard !title.isEmpty else { return nil }
            let child = Subtask(title: title, completedAt: task.completedAt)
            try store.updateTask(id: taskID) { $0.subtasks.append(child) }
        case .stepEdit, .stepRemove:
            guard let id = action.itemID else { return nil }
            guard let index = task.subtasks.firstIndex(where: { $0.id == id }) else {
                if action.kind == .stepEdit { throw LedgerError.notFound(L("此步骤已被移除。")) }
                return nil
            }
            if action.kind == .stepEdit {
                guard let value = action.value else { return nil }
                let title = value.trimmingCharacters(in: .whitespacesAndNewlines)
                if !title.isEmpty {
                    try store.updateTask(id: taskID) { $0.subtasks[index].title = title }
                    return nil
                }
            }
            let child = task.subtasks[index]
            try store.updateTask(id: taskID) { $0.subtasks.remove(at: index) }
            guard let updated = store.data.tasks.first(where: { $0.id == taskID }) else { return nil }
            let undo = TaskUndoRecord(.removedSubtask(taskID: taskID, child: child, index: index, parentCompletedAt: task.completedAt))
            undo.register(in: undoManager, store: store, name: L("移除步骤"))
            return .edited(task: updated, message: L("已移除步骤「\(child.title)」"), symbol: "checklist", undo: undo)
        default:
            break
        }
        return nil
    }
}

struct HTMLDraftAttachments {
    let directory: URL

    init(taskID: UUID) {
        directory = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStride-HTML-Draft-\(taskID)", isDirectory: true)
    }

    func url(for attachment: Attachment) -> URL {
        directory.appendingPathComponent(attachment.storedName, isDirectory: true).appendingPathComponent(attachment.name)
    }

    func stage(_ urls: [URL]) throws -> [Attachment] {
        let files = FileManager.default
        var folders: [URL] = []
        do {
            return try urls.map { source in
                let scoped = source.startAccessingSecurityScopedResource()
                defer { if scoped { source.stopAccessingSecurityScopedResource() } }
                let info = try source.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
                guard source.isFileURL, info.isRegularFile == true, info.isSymbolicLink != true else {
                    throw LedgerError.invalid(L("附件必须是文件：\(source.lastPathComponent)"))
                }
                let id = UUID()
                let attachment = Attachment(id: id, name: source.lastPathComponent, storedName: id.uuidString, size: Int64(info.fileSize ?? 0))
                let destination = url(for: attachment)
                let folder = destination.deletingLastPathComponent()
                try files.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
                folders.append(folder)
                try files.copyItem(at: source, to: destination)
                try files.setAttributes([.posixPermissions: 0o600], ofItemAtPath: destination.path)
                return attachment
            }
        } catch {
            folders.forEach { try? files.removeItem(at: $0) }
            throw error
        }
    }

    func remove(_ attachment: Attachment) throws {
        try FileManager.default.removeItem(at: url(for: attachment).deletingLastPathComponent())
    }

    func discard() { try? FileManager.default.removeItem(at: directory) }
}
