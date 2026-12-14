import Foundation
import WorkLedgerCore

@MainActor
enum LocalAPIWorkRoutes {
    private static let taskFields: Set<String> = ["title", "details", "notes", "projectID", "tagIDs", "isStarred", "plannedAt", "planGranularity", "dueAt", "reminderAt", "repeatRule"]

    static func respond(to request: LocalAPIRequest, store: WorkStore, firstWeekday: Int,
                        cycle: WorkCycle? = nil, defaults: UserDefaults = .standard) throws -> LocalAPIResponse? {
        guard let components = URLComponents(string: request.head.target), components.scheme == nil, components.host == nil else {
            throw invalid("Invalid request target.")
        }
        let path = components.path.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
        guard path.count >= 3, path[0].isEmpty, path[1] == "v1", ["projects", "tags", "tasks"].contains(path[2]) else { return nil }
        if request.head.method == "GET", !request.body.isEmpty { throw invalid("GET requests do not accept a body.") }
        let query = try queryValues(components.queryItems ?? [])
        if path[2] == "tags" { return try tags(request, path: path, query: query, store: store) }
        if path[2] == "projects" {
            if path.count == 3 { return try projects(request, query: query, store: store) }
            if (5...6).contains(path.count), ["members", "logs"].contains(path[4]) {
                let projectID = try uuid(path[3], field: "project ID")
                guard let project = store.data.projects.first(where: { $0.id == projectID }) else { throw missing("Project not found.") }
                if path.count == 6, path[4] == "logs", path[5] == "export" {
                    guard request.head.method == "GET" else { throw methodNotAllowed() }
                    let language = AppLocalization.resolvedLanguageIdentifier(for: defaults.string(forKey: "appLanguage") ?? "system")
                    return try exportProjectLogs(project, query: query, firstWeekday: firstWeekday, english: language == "en")
                }
                let recordID = try path.count == 6 ? uuid(path[5], field: "record ID") : nil
                return try path[4] == "members"
                    ? projectMembers(request, query: query, project: project, recordID: recordID, store: store)
                    : projectLogs(request, query: query, project: project, recordID: recordID, store: store)
            }
            if path.count == 4 {
                let id = try uuid(path[3], field: "project ID")
                guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
                guard let project = store.data.projects.first(where: { $0.id == id }) else { throw missing("Project not found.") }
                switch request.head.method {
                case "GET": return try .json(projectSummary(project))
                case "PATCH":
                    let json = try LocalAPIJSON(request, allowed: ["name", "colorHex", "isArchived"])
                    guard !json.raw.isEmpty else { throw invalid("Provide at least one project field.") }
                    let name = try json.string("name", allowEmpty: false)
                    let color = try json.string("colorHex", allowEmpty: false)
                    let archived = try json.bool("isArchived")
                    try validateProject(name: name, color: color)
                    return try .json(projectSummary(store.updateProject(id: id, name: name, colorHex: color, isArchived: archived)))
                case "DELETE":
                    _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
                    try LocalAPIJSON.flushEdits()
                    let taskIDs = store.data.tasks.filter { $0.projectID == id }.map(\.id)
                    let removed = try store.deleteProject(id: id)
                    return try .json(ProjectDeletion(project: removed, unassignedTaskIDs: taskIDs))
                default: throw methodNotAllowed()
                }
            }
            return nil
        }
        if path.count == 3 {
            switch request.head.method {
            case "GET": return try .json(tasks(query: query, store: store, firstWeekday: firstWeekday, cycle: cycle))
            case "POST":
                guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
                let json = try LocalAPIJSON(request, allowed: taskFields, required: ["title"])
                let candidate = try patched(WorkTask(title: ""), json: json, store: store)
                try store.saveTask(candidate)
                return try .json(task(candidate.id, in: store), status: 201)
            default: throw methodNotAllowed()
            }
        }
        if path.count == 4, path[3] == "restore" {
            guard request.head.method == "POST" else { throw methodNotAllowed() }
            guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
            let json = try LocalAPIJSON(request, allowed: ["snapshot"], required: ["snapshot"])
            try validateSnapshotFields(json.raw["snapshot"])
            let snapshot: TaskDeletion
            do {
                let bytes = try JSONSerialization.data(withJSONObject: json.raw["snapshot"]!)
                snapshot = try JSONDecoder().decode(TaskDeletion.self, from: bytes)
            } catch { throw invalid("snapshot must be an unchanged native-date task deletion response.") }
            try store.validateRestoringDeletedTask(snapshot)
            try LocalAPIJSON.flushEdits()
            try store.restoreDeletedTask(snapshot)
            return try .json(task(snapshot.task.id, in: store), status: 201)
        }
        let taskID = try uuid(path[3], field: "task ID")
        if path.count == 4 {
            guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
            let current = try task(taskID, in: store)
            switch request.head.method {
            case "GET": return try .json(current)
            case "PATCH":
                let json = try LocalAPIJSON(request, allowed: taskFields)
                guard !json.raw.isEmpty else { throw invalid("Provide at least one task field.") }
                _ = try patched(current, json: json, store: store)
                try LocalAPIJSON.flushEdits(taskID: taskID)
                let candidate = try patched(task(taskID, in: store), json: json, store: store)
                try store.saveTask(candidate)
                return try .json(task(taskID, in: store))
            case "DELETE":
                _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
                try LocalAPIJSON.flushEdits(taskID: taskID)
                // Exact timestamps protect edited recurring successors when deletion is undone.
                return try .json(store.deleteTask(id: taskID), dateEncodingStrategy: .deferredToDate)
            default: throw methodNotAllowed()
            }
        }
        if path.count == 5, path[4] == "reopen" {
            guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
            guard request.head.method == "POST" else { throw methodNotAllowed() }
            _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
            let current = try task(taskID, in: store)
            if current.completedAt != nil {
                try store.validateUndoCompletion(id: taskID)
                try LocalAPIJSON.flushEdits(taskID: taskID)
                if let followingID = current.nextTaskID { try LocalAPIJSON.flushEdits(taskID: followingID) }
                try store.undoCompletion(id: taskID)
            }
            return try .json(task(taskID, in: store))
        }
        if path.count == 5, path[4] == "plan" {
            guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
            guard request.head.method == "POST" else { throw methodNotAllowed() }
            let json = try LocalAPIJSON(request, allowed: ["plan", "date"], required: ["plan"])
            let plan = try json.string("plan", allowEmpty: false)!
            let date = try json.date("date")
            let reference = Date()
            let current = try task(taskID, in: store)
            _ = try planned(current, plan: plan, date: date, reference: reference, firstWeekday: firstWeekday, cycle: cycle, store: store)
            try LocalAPIJSON.flushEdits(taskID: taskID)
            let candidate = try planned(task(taskID, in: store), plan: plan, date: date, reference: reference,
                                        firstWeekday: firstWeekday, cycle: cycle, store: store)
            try store.saveTask(candidate)
            return try .json(task(taskID, in: store))
        }
        if path.count == 5, path[4] == "completion-date" {
            guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
            guard request.head.method == "PATCH" else { throw methodNotAllowed() }
            let date = try completionDate(request)
            guard try task(taskID, in: store).completedAt != nil else { throw conflict("Complete the task before changing its completion date.") }
            try LocalAPIJSON.flushEdits(taskID: taskID)
            try store.setCompletionDate(taskID: taskID, at: date)
            return try .json(task(taskID, in: store))
        }
        if path.count >= 5, path[4] == "subtasks" {
            guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
            return try subtasks(request, path: path, taskID: taskID, store: store)
        }
        return nil
    }

    private static func projects(_ request: LocalAPIRequest, query: [String: String], store: WorkStore) throws -> LocalAPIResponse {
        switch request.head.method {
        case "GET":
            guard Set(query.keys).isSubset(of: ["status"]) else { throw invalid("Unknown project query parameter.") }
            let status = query["status"] ?? "all"
            guard ["all", "active", "archived"].contains(status) else { throw invalid("status must be all, active, or archived.") }
            return try .json(store.data.projects.filter { status == "all" || $0.isArchived == (status == "archived") }.map(projectSummary))
        case "POST":
            guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
            let json = try LocalAPIJSON(request, allowed: ["name", "colorHex"], required: ["name"])
            let name = try json.string("name", allowEmpty: false)!
            let color = try json.string("colorHex", allowEmpty: false) ?? "3478F6"
            try validateProject(name: name, color: color)
            return try .json(store.addProject(name: name, colorHex: color), status: 201)
        default: throw methodNotAllowed()
        }
    }

    private static func projectSummary(_ project: Project) -> Project {
        var summary = project
        summary.members = nil
        summary.logEntries = nil
        return summary
    }

    private static func projectMembers(_ request: LocalAPIRequest, query: [String: String], project: Project,
                                       recordID: UUID?, store: WorkStore) throws -> LocalAPIResponse {
        guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
        let members = project.members ?? []
        guard let recordID else {
            switch request.head.method {
            case "GET": return try .json(members)
            case "POST":
                let json = try LocalAPIJSON(request, allowed: ["name"], required: ["name"])
                let name = try json.string("name", allowEmpty: false)!
                return try .json(store.saveProjectMember(projectID: project.id, member: ProjectMember(name: name)), status: 201)
            default: throw methodNotAllowed()
            }
        }
        guard var member = members.first(where: { $0.id == recordID }) else { throw missing("Project member not found.") }
        switch request.head.method {
        case "GET": return try .json(member)
        case "PATCH":
            let json = try LocalAPIJSON(request, allowed: ["name"], required: ["name"])
            member.name = try json.string("name", allowEmpty: false)!
            return try .json(store.saveProjectMember(projectID: project.id, member: member))
        case "DELETE":
            _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
            return try .json(store.deleteProjectMember(projectID: project.id, memberID: recordID))
        default: throw methodNotAllowed()
        }
    }

    private static func projectLogs(_ request: LocalAPIRequest, query: [String: String], project: Project,
                                    recordID: UUID?, store: WorkStore) throws -> LocalAPIResponse {
        let entries = project.logEntries ?? []
        if recordID == nil, request.head.method == "GET" {
            guard Set(query.keys).isSubset(of: ["memberID", "from", "to"]) else { throw invalid("Unknown project log query parameter.") }
            let memberID = try query["memberID"].map { value -> String in
                if value == "self" { return value }
                let id = try uuid(value, field: "memberID")
                guard project.members?.contains(where: { $0.id == id }) == true else { throw missing("Project member not found.") }
                return id.uuidString
            }
            let start = try query["from"].map { try LocalAPIJSON.date($0, field: "from") }
            let end = try query["to"].map { try LocalAPIJSON.date($0, field: "to") }
            if let start, let end, start >= end { throw invalid("from must be earlier than to.") }
            let matching = entries.filter { entry in
                (memberID.map { entry.memberIDs.contains($0) } ?? true) && (start.map { entry.endedAt >= $0 } ?? true)
                    && (end.map { entry.endedAt < $0 } ?? true)
            }
            return try .json(matching.sorted {
                $0.endedAt == $1.endedAt ? $0.id.uuidString < $1.id.uuidString : $0.endedAt > $1.endedAt
            })
        }
        guard query.isEmpty else { throw invalid("This endpoint does not accept query parameters.") }
        let fields: Set<String> = ["memberIDs", "body", "steps", "stepRecordedAt", "links", "startedAt", "endedAt"]
        guard let recordID else {
            guard request.head.method == "POST" else { throw methodNotAllowed() }
            let json = try LocalAPIJSON(request, allowed: fields, required: ["body", "endedAt"])
            let entry = try logEntry(from: json, in: project)
            return try .json(store.saveProjectLogEntry(projectID: project.id, entry: entry), status: 201)
        }
        guard let entry = entries.first(where: { $0.id == recordID }) else { throw missing("Project log entry not found.") }
        switch request.head.method {
        case "GET": return try .json(entry)
        case "PATCH":
            let json = try LocalAPIJSON(request, allowed: fields)
            guard !json.raw.isEmpty else { throw invalid("Provide at least one project log field.") }
            let updated = try logEntry(from: json, in: project, updating: entry)
            return try .json(store.saveProjectLogEntry(projectID: project.id, entry: updated))
        case "DELETE":
            _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
            return try .json(store.deleteProjectLogEntry(projectID: project.id, entryID: recordID))
        default: throw methodNotAllowed()
        }
    }

    private static func logEntry(from json: LocalAPIJSON, in project: Project,
                                 updating entry: ProjectLogEntry? = nil) throws -> ProjectLogEntry {
        guard let body = try json.string("body", allowEmpty: false) ?? entry?.body else { throw invalid("body is required.") }
        guard let endedAt = try json.contains("endedAt") ? json.date("endedAt") : entry?.endedAt else {
            throw invalid("endedAt is required.")
        }
        var updated = entry ?? ProjectLogEntry(body: body, endedAt: endedAt)
        updated.body = body
        updated.endedAt = endedAt
        if json.contains("memberIDs") {
            guard let ids = try json.decode("memberIDs", as: [String].self), !ids.isEmpty else {
                throw invalid("memberIDs must be a nonempty array of project member UUIDs or self.")
            }
            updated.memberIDs = ids
            guard Set(updated.memberIDs).count == ids.count else { throw invalid("memberIDs cannot contain duplicates.") }
            let known = Set((project.members ?? []).map(\.id))
            for value in updated.memberIDs where value != "self" {
                guard known.contains(try uuid(value, field: "memberIDs")) else { throw missing("Project member not found.") }
            }
        }
        if json.contains("steps") {
            guard let steps = try json.decode("steps", as: [String].self) else { throw invalid("steps must be an array of strings.") }
            if steps.isEmpty {
                updated.stepRecordedAt = nil
            } else if updated.stepRecordedAt != nil, !json.contains("stepRecordedAt"),
                      steps.map({ $0.trimmingCharacters(in: .whitespacesAndNewlines) }) != updated.steps {
                throw conflict("To change timed steps, include stepRecordedAt in the new order or set it to null to clear all times.")
            }
            updated.steps = steps
        }
        if json.contains("stepRecordedAt") {
            updated.stepRecordedAt = try json.decode("stepRecordedAt", as: [Date?].self)
            if let times = updated.stepRecordedAt, times.count != updated.steps.count {
                throw invalid("stepRecordedAt must contain one timestamp or null for each step.")
            }
        }
        if json.contains("links") {
            guard let links = try json.decode("links", as: [String].self) else { throw invalid("links must be an array of strings.") }
            updated.links = links
        }
        if json.contains("startedAt") { updated.startedAt = try json.date("startedAt") }
        return updated
    }

    private static func exportProjectLogs(_ project: Project, query: [String: String], firstWeekday: Int,
                                          english: Bool) throws -> LocalAPIResponse {
        guard Set(query.keys).isSubset(of: ["format", "period", "from", "to"]) else {
            throw invalid("Unknown daily log export parameter.")
        }
        guard let value = query["format"], let format = ProjectLogExport.Format(rawValue: value) else {
            throw invalid("format must be txt, xlsx or docx.")
        }
        let range = try exportRange(query, firstWeekday: firstWeekday)
        let data = try ProjectLogExport.data(project: project, range: range, format: format, english: english)
        guard data.count <= LocalAPIFileRoutes.maximumBytes else {
            throw LocalAPIHTTPError(status: 413, message: "Export exceeds 16 MiB. Choose a shorter date range.")
        }
        return LocalAPIResponse(status: 200, body: data, contentType: format.contentType,
                                headers: ["Content-Disposition": "attachment; filename=\"project-daily-log.\(format.rawValue)\""])
    }

    private static func exportRange(_ query: [String: String], firstWeekday: Int) throws -> DateInterval {
        if query["from"] != nil || query["to"] != nil {
            guard let from = query["from"], let to = query["to"], query["period"] == nil else {
                throw invalid("Provide both from and to without period.")
            }
            if from.utf8.count == 10 && to.utf8.count == 10 {
                return try ProjectLogExport.dayRange(from: from, to: to)
            }
            let start = try LocalAPIJSON.date(from, field: "from")
            let end = try LocalAPIJSON.date(to, field: "to")
            guard start < end else { throw invalid("from must be earlier than to.") }
            return DateInterval(start: start, end: end)
        }
        let now = Date()
        let calendar = Calendar(identifier: .gregorian)
        switch query["period"] ?? "today" {
        case "today":
            guard let today = calendar.dateInterval(of: .day, for: now) else { throw invalid("Invalid day.") }
            return today
        case "thisWeek":
            return WorkPeriod.range(containing: now, firstWeekday: firstWeekday, calendar: calendar)
        case "lastWeek":
            guard let last = calendar.date(byAdding: .day, value: -7, to: now) else { throw invalid("Invalid week.") }
            return WorkPeriod.range(containing: last, firstWeekday: firstWeekday, calendar: calendar)
        case "thisMonth":
            guard let month = calendar.dateInterval(of: .month, for: now) else { throw invalid("Invalid month.") }
            return month
        default:
            throw invalid("period must be today, thisWeek, lastWeek or thisMonth.")
        }
    }

    private static func tags(_ request: LocalAPIRequest, path: [String], query: [String: String], store: WorkStore) throws -> LocalAPIResponse? {
        guard path.count == 3 || path.count == 4 else { return nil }
        guard query.isEmpty else { throw invalid("Tag routes do not accept query parameters.") }
        if path.count == 3 {
            switch request.head.method {
            case "GET": return try .json(store.data.tags)
            case "POST":
                let json = try LocalAPIJSON(request, allowed: ["name", "colorHex"], required: ["name"])
                let name = try json.string("name", allowEmpty: false)!
                let color = try json.string("colorHex", allowEmpty: false) ?? "9462C4"
                try validateProject(name: name, color: color)
                return try .json(store.addTag(name: name, colorHex: color), status: 201)
            default: throw methodNotAllowed()
            }
        }
        let id = try uuid(path[3], field: "tag ID")
        guard let tag = store.data.tags.first(where: { $0.id == id }) else { throw missing("Tag not found.") }
        switch request.head.method {
        case "GET": return try .json(tag)
        case "PATCH":
            let json = try LocalAPIJSON(request, allowed: ["name", "colorHex"])
            guard !json.raw.isEmpty else { throw invalid("Provide at least one tag field.") }
            let name = try json.string("name", allowEmpty: false)
            let color = try json.string("colorHex", allowEmpty: false)
            try validateProject(name: name, color: color)
            return try .json(store.updateTag(id: id, name: name, colorHex: color))
        case "DELETE":
            _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
            try LocalAPIJSON.flushEdits()
            let taskIDs = store.data.tasks.filter { $0.tagIDs.contains(id) }.map(\.id)
            return try .json(TagDeletion(tag: store.deleteTag(id: id), untaggedTaskIDs: taskIDs))
        default: throw methodNotAllowed()
        }
    }

    private static func tasks(query: [String: String], store: WorkStore, firstWeekday: Int, cycle: WorkCycle?) throws -> [WorkTask] {
        let allowed: Set<String> = ["status", "projectId", "tagId", "starred", "search", "plan", "week", "cycle", "overduePlan", "urgent", "dueFrom", "dueBefore", "reminderFrom", "reminderBefore", "completedFrom", "completedBefore"]
        guard Set(query.keys).isSubset(of: allowed) else { throw invalid("Unknown task query parameter.") }
        let now = Date()
        var result = store.data.tasks
        if let status = query["status"] {
            guard ["all", "open", "completed"].contains(status) else { throw invalid("status must be all, open, or completed.") }
            if status != "all" { result = result.filter { ($0.completedAt != nil) == (status == "completed") } }
        }
        if let project = query["projectId"] {
            let id = project == "none" ? nil : try uuid(project, field: "projectId")
            result = result.filter { $0.projectID == id }
        }
        if let value = query["tagId"] {
            let id = try uuid(value, field: "tagId")
            guard store.data.tags.contains(where: { $0.id == id }) else { throw missing("Tag not found.") }
            result = result.filter { $0.tagIDs.contains(id) }
        }
        if let value = query["starred"] {
            guard ["true", "false"].contains(value) else { throw invalid("starred must be true or false.") }
            result = result.filter { $0.isStarred == (value == "true") }
        }
        if let search = query["search"], !search.isEmpty {
            let tagNames = Dictionary(uniqueKeysWithValues: store.data.tags.map { ($0.id, $0.name) })
            result = result.filter { task in
                let text = [task.title, task.details, task.notes] + task.subtasks.map(\.title) + task.attachments.map(\.name)
                    + task.tagIDs.compactMap { tagNames[$0] }
                return text.contains { $0.localizedCaseInsensitiveContains(search) }
            }
        }
        for key in ["overduePlan", "urgent"] {
            if let value = query[key] {
                guard ["true", "false"].contains(value) else { throw invalid("\(key) must be true or false.") }
                result = result.filter { task in
                    let matches: Bool
                    if key == "overduePlan" { matches = task.isPlanOverdue(relativeTo: now, firstWeekday: firstWeekday, cycle: cycle) }
                    else { matches = task.completedAt == nil && [task.dueAt, task.reminderAt].compactMap { $0 }.contains { $0 <= now } }
                    return matches == (value == "true")
                }
            }
        }
        for field in ["week", "cycle"] where query[field] != nil && query["plan"] != field {
            throw invalid("\(field) is only valid with plan=\(field).")
        }
        if let plan = query["plan"] {
            let filter: TaskPlanFilter
            switch plan {
            case "thisWeek", "thisCycle": filter = .thisWeek
            case "nextWeek", "nextCycle": filter = .nextWeek
            case "unscheduled": filter = .unscheduled
            case "week", "cycle":
                guard let value = query[plan] else { throw invalid("plan=\(plan) requires \(plan) as an ISO 8601 date-time.") }
                filter = .week(try LocalAPIJSON.date(value, field: plan))
            default: throw invalid("plan must be thisWeek, nextWeek, week, thisCycle, nextCycle, cycle, or unscheduled.")
            }
            let planCycle = ["thisCycle", "nextCycle", "cycle"].contains(plan) ? cycle : nil
            result = result.filter(filter.predicate(relativeTo: now, firstWeekday: firstWeekday, cycle: planCycle))
        }
        for (prefix, keyPath) in [("due", \WorkTask.dueAt), ("reminder", \WorkTask.reminderAt), ("completed", \WorkTask.completedAt)] {
            let from = try query[prefix + "From"].map { try LocalAPIJSON.date($0, field: prefix + "From") }
            let before = try query[prefix + "Before"].map { try LocalAPIJSON.date($0, field: prefix + "Before") }
            if let from, let before, from >= before { throw invalid("\(prefix)From must precede \(prefix)Before.") }
            if from != nil || before != nil {
                result = result.filter { task in
                    guard let date = task[keyPath: keyPath] else { return false }
                    return (from.map { date >= $0 } ?? true) && (before.map { date < $0 } ?? true)
                }
            }
        }
        return result
    }

    private static func patched(_ original: WorkTask, json: LocalAPIJSON, store: WorkStore) throws -> WorkTask {
        var candidate = original
        if let title = try json.string("title", allowEmpty: false) { candidate.title = title }
        if let details = try json.string("details") { candidate.details = details }
        if let notes = try json.string("notes") { candidate.notes = notes }
        if json.contains("tagIDs") {
            guard let ids = try json.decode("tagIDs", as: [UUID].self), Set(ids).count == ids.count else {
                throw invalid("tagIDs must be an array of unique tag UUIDs; use [] to remove all tags.")
            }
            let known = Set(store.data.tags.map(\.id))
            guard ids.allSatisfy(known.contains) else { throw missing("Target tag not found.") }
            candidate.tagIDs = ids
        }
        if let starred = try json.bool("isStarred") { candidate.isStarred = starred }
        if json.contains("projectID") {
            candidate.projectID = try json.uuid("projectID")
            if let id = candidate.projectID {
                guard let project = store.data.projects.first(where: { $0.id == id }) else { throw missing("Target project not found.") }
                guard !project.isArchived else { throw conflict("Restore the target project before moving tasks into it.") }
            }
        }
        if json.contains("plannedAt") {
            candidate.plannedAt = try json.date("plannedAt")
            if candidate.plannedAt == nil { candidate.planGranularity = nil }
            else if candidate.planGranularity == nil { candidate.planGranularity = .day }
        }
        if json.contains("planGranularity") {
            candidate.planGranularity = try json.decode("planGranularity", as: TaskPlanGranularity.self)
        }
        if json.contains("dueAt") {
            candidate.dueAt = try json.date("dueAt")
            if candidate.dueAt == nil {
                candidate.scheduleAnchor = nil
                if candidate.repeatRule?.basis == .schedule { candidate.repeatRule?.basis = .completion }
            }
        }
        if json.contains("reminderAt") { candidate.reminderAt = try json.date("reminderAt") }
        if json.contains("repeatRule") {
            try validateRepeatFields(json.raw["repeatRule"])
            let rule = try json.decode("repeatRule", as: RepeatRule.self)
            if candidate.repeatRule != rule { candidate.scheduleAnchor = nil }
            candidate.repeatRule = rule
        }
        try store.validateTask(candidate)
        return candidate
    }

    private static func subtasks(_ request: LocalAPIRequest, path: [String], taskID: UUID, store: WorkStore) throws -> LocalAPIResponse? {
        let current = try task(taskID, in: store)
        if path.count == 5 {
            switch request.head.method {
            case "GET": return try .json(current.subtasks)
            case "POST":
                let json = try LocalAPIJSON(request, allowed: ["title"], required: ["title"])
                let title = try json.string("title", allowEmpty: false)!
                guard current.completedAt == nil else { throw conflict("Reopen the parent task before adding subtasks.") }
                let child = Subtask(title: title.trimmingCharacters(in: .whitespacesAndNewlines))
                var candidate = current; candidate.subtasks.append(child)
                try store.validateTask(candidate)
                try LocalAPIJSON.flushEdits(taskID: taskID)
                guard try task(taskID, in: store).completedAt == nil else { throw conflict("Reopen the parent task before adding subtasks.") }
                try store.updateTask(id: taskID) { $0.subtasks.append(child) }
                return try .json(child, status: 201)
            default: throw methodNotAllowed()
            }
        }
        guard path.count >= 6 else { return nil }
        let childID = try uuid(path[5], field: "subtask ID")
        guard let child = current.subtasks.first(where: { $0.id == childID }) else { throw missing("Subtask not found.") }
        if path.count == 6 {
            switch request.head.method {
            case "GET": return try .json(child)
            case "PATCH":
                let json = try LocalAPIJSON(request, allowed: ["title"], required: ["title"])
                let title = try json.string("title", allowEmpty: false)!.trimmingCharacters(in: .whitespacesAndNewlines)
                var candidate = current
                candidate.subtasks[candidate.subtasks.firstIndex(where: { $0.id == childID })!].title = title
                try store.validateTask(candidate)
                try LocalAPIJSON.flushEdits(taskID: taskID)
                guard let index = try task(taskID, in: store).subtasks.firstIndex(where: { $0.id == childID }) else { throw missing("Subtask not found.") }
                try store.updateTask(id: taskID) { $0.subtasks[index].title = title }
                return try .json(task(taskID, in: store).subtasks[index])
            case "DELETE":
                _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
                try LocalAPIJSON.flushEdits(taskID: taskID)
                guard let latest = try task(taskID, in: store).subtasks.first(where: { $0.id == childID }) else { throw missing("Subtask not found.") }
                try store.updateTask(id: taskID) { $0.subtasks.removeAll { $0.id == childID } }
                return try .json(latest)
            default: throw methodNotAllowed()
            }
        }
        if path.count == 7, path[6] == "reopen" {
            guard request.head.method == "POST" else { throw methodNotAllowed() }
            _ = try LocalAPIJSON(request, allowed: [], allowEmpty: true)
            guard current.completedAt == nil else { throw conflict("Reopen the parent task before reopening its subtasks.") }
            if child.completedAt != nil {
                try LocalAPIJSON.flushEdits(taskID: taskID)
                try store.undoSubtaskCompletion(taskID: taskID, subtaskID: childID)
            }
            return try .json(task(taskID, in: store))
        }
        if path.count == 7, path[6] == "completion-date" {
            guard request.head.method == "PATCH" else { throw methodNotAllowed() }
            let date = try completionDate(request)
            guard child.completedAt != nil else { throw conflict("Complete the subtask before changing its completion date.") }
            try LocalAPIJSON.flushEdits(taskID: taskID)
            try store.setSubtaskCompletionDate(taskID: taskID, subtaskID: childID, at: date)
            return try .json(task(taskID, in: store))
        }
        return nil
    }

    private static func planned(_ task: WorkTask, plan: String, date: Date?, reference: Date, firstWeekday: Int,
                                cycle: WorkCycle?, store: WorkStore) throws -> WorkTask {
        guard task.completedAt == nil else { throw conflict("Reopen a completed task before changing its plan.") }
        let candidate: WorkTask
        if ["day", "week", "cycle"].contains(plan) {
            guard let date else { throw invalid("day, week, and cycle planning require date as an ISO 8601 date-time.") }
            if plan != "day" {
                candidate = try TaskPlanDrop.applying(.week(date), to: task, relativeTo: reference,
                                                     firstWeekday: firstWeekday, cycle: plan == "cycle" ? cycle : nil)
            } else {
                var updated = task
                updated.plannedAt = Calendar.current.startOfDay(for: date)
                updated.planGranularity = .day
                candidate = updated
            }
        } else {
            guard date == nil else { throw invalid("date is only accepted for day, week, or cycle planning.") }
            switch plan {
            case "thisWeek": candidate = try TaskPlanDrop.applying(.thisWeek, to: task, relativeTo: reference, firstWeekday: firstWeekday)
            case "nextWeek": candidate = try TaskPlanDrop.applying(.nextWeek, to: task, relativeTo: reference, firstWeekday: firstWeekday)
            case "thisCycle", "nextCycle":
                candidate = try TaskPlanDrop.applying(plan == "thisCycle" ? .thisWeek : .nextWeek, to: task, relativeTo: reference,
                                                     firstWeekday: firstWeekday, cycle: cycle)
            case "weekAfterNext":
                var updated = task
                updated.plannedAt = TaskPlanning.weekDate(offset: 2, relativeTo: reference, firstWeekday: firstWeekday)
                updated.planGranularity = .week
                candidate = updated
            case "unscheduled": candidate = try TaskPlanDrop.applying(.unscheduled, to: task, relativeTo: reference, firstWeekday: firstWeekday)
            default: throw invalid("plan must be thisWeek, nextWeek, weekAfterNext, week, thisCycle, nextCycle, cycle, day, or unscheduled.")
            }
        }
        try store.validateTask(candidate)
        return candidate
    }

    private static func completionDate(_ request: LocalAPIRequest) throws -> Date {
        let json = try LocalAPIJSON(request, allowed: ["completedAt"], required: ["completedAt"])
        guard let text = try json.string("completedAt", allowEmpty: false) else { throw invalid("completedAt is required.") }
        return try LocalAPIJSON.date(text, field: "completedAt", allowFuture: false)
    }

    private static func validateProject(name: String?, color: String?) throws {
        if let name, name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { throw invalid("Project name cannot be empty.") }
        if let color {
            let hex = color.hasPrefix("#") ? String(color.dropFirst()) : color
            guard hex.count == 6, hex.allSatisfy({ $0.isASCII && $0.isHexDigit }) else { throw invalid("colorHex requires six hexadecimal digits, optionally prefixed with #.") }
        }
    }

    private static func validateRepeatFields(_ value: Any?) throws {
        guard let value, !(value is NSNull) else { return }
        let fields: Set<String> = ["every", "unit", "basis"]
        guard let object = value as? [String: Any], Set(object.keys) == fields else { throw invalid("repeatRule requires exactly every, unit, and basis.") }
        // Decode through the shared strict helper to reject boolean/float intervals and invalid enum values.
        let data = try JSONSerialization.data(withJSONObject: object)
        let head = LocalAPIRequestHead(method: "POST", target: "/", headers: ["content-type": "application/json"], bodyLength: data.count, headerLength: 0)
        let json = try LocalAPIJSON(LocalAPIRequest(head: head, body: data), allowed: fields, required: fields)
        guard let every = try json.int("every"), (1...10000).contains(every) else { throw invalid("repeatRule.every must be an integer from 1 to 10000.") }
        guard let unit = try json.string("unit"), RepeatUnit(rawValue: unit) != nil,
              let basis = try json.string("basis"), RepeatBasis(rawValue: basis) != nil else { throw invalid("Invalid repeatRule unit or basis.") }
    }

    private static func validateSnapshotFields(_ value: Any?) throws {
        guard let snapshot = value as? [String: Any], Set(snapshot.keys) == ["task", "predecessorIDs"], let task = snapshot["task"] as? [String: Any] else {
            throw invalid("snapshot must contain a task and predecessorIDs from a task deletion response.")
        }
        let fields: Set<String> = ["id", "projectID", "tagIDs", "isStarred", "title", "details", "notes", "subtasks", "attachments", "dueAt", "reminderAt", "repeatRule", "completedAt", "completionSource", "createdAt", "updatedAt", "seriesID", "nextTaskID", "completionSubtaskSnapshot", "scheduleAnchor", "plannedAt", "planGranularity"]
        guard Set(task.keys).isSubset(of: fields) else { throw invalid("Unknown task snapshot fields.") }
        try validateRepeatFields(task["repeatRule"])
        for name in ["subtasks", "completionSubtaskSnapshot"] {
            if let value = task[name], !(value is NSNull) {
                guard let children = value as? [[String: Any]], children.allSatisfy({ Set($0.keys).isSubset(of: ["id", "title", "completedAt"]) }) else { throw invalid("Invalid subtask snapshot fields.") }
            }
        }
        if let value = task["attachments"] {
            guard let attachments = value as? [[String: Any]], attachments.allSatisfy({ Set($0.keys) == ["id", "name", "storedName", "size"] }) else { throw invalid("Invalid attachment snapshot fields.") }
        }
        if let value = task["scheduleAnchor"], !(value is NSNull) {
            guard let anchor = value as? [String: Any], Set(anchor.keys) == ["date", "occurrence", "rule"] else { throw invalid("Invalid scheduleAnchor snapshot fields.") }
            try validateRepeatFields(anchor["rule"])
        }
    }

    private static func queryValues(_ items: [URLQueryItem]) throws -> [String: String] {
        var result: [String: String] = [:]
        for item in items {
            guard result[item.name] == nil, let value = item.value else { throw invalid("Query parameters require a value and cannot be repeated.") }
            result[item.name] = value
        }
        return result
    }

    private static func task(_ id: UUID, in store: WorkStore) throws -> WorkTask {
        guard let task = store.data.tasks.first(where: { $0.id == id }) else { throw missing("Task not found.") }
        return task
    }

    private static func uuid(_ value: String, field: String) throws -> UUID {
        guard let id = UUID(uuidString: value) else { throw invalid("\(field) must be a UUID.") }
        return id
    }

    private static func invalid(_ message: String) -> LocalAPIHTTPError { LocalAPIHTTPError(status: 400, message: message) }
    private static func missing(_ message: String) -> LocalAPIHTTPError { LocalAPIHTTPError(status: 404, message: message) }
    private static func conflict(_ message: String) -> LocalAPIHTTPError { LocalAPIHTTPError(status: 409, message: message) }
    private static func methodNotAllowed() -> LocalAPIHTTPError { LocalAPIHTTPError(status: 405, message: "Method not allowed for this endpoint.") }

    private struct ProjectDeletion: Encodable {
        let project: Project
        let unassignedTaskIDs: [UUID]
    }

    private struct TagDeletion: Encodable {
        let tag: TaskTag
        let untaggedTaskIDs: [UUID]
    }
}
