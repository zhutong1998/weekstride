import Foundation

public struct Project: Codable, Identifiable, Equatable {
    public var id: UUID
    public var name: String
    public var colorHex: String
    public var isArchived: Bool
    public var members: [ProjectMember]?
    public var logEntries: [ProjectLogEntry]?

    public init(id: UUID = UUID(), name: String, colorHex: String = "3478F6", isArchived: Bool = false,
                members: [ProjectMember]? = nil, logEntries: [ProjectLogEntry]? = nil) {
        self.id = id; self.name = name; self.colorHex = colorHex; self.isArchived = isArchived
        self.members = members; self.logEntries = logEntries
    }
}

public struct ProjectMember: Codable, Identifiable, Equatable {
    public var id: UUID
    public var name: String

    public init(id: UUID = UUID(), name: String) {
        self.id = id
        self.name = name
    }
}

public struct ProjectLogEntry: Codable, Identifiable, Equatable {
    public var id: UUID
    public var memberIDs: [String] {
        didSet { memberIDs = Self.normalizedMemberIDs(memberIDs) }
    }
    public var body: String
    public var steps: [String]
    /// One optional recording time per step. Omitted when all steps are undated.
    public var stepRecordedAt: [Date?]?
    public var links: [String]
    public var startedAt: Date?
    public var endedAt: Date

    public init(id: UUID = UUID(), memberIDs: [String] = ["self"], body: String, steps: [String] = [],
                stepRecordedAt: [Date?]? = nil, links: [String] = [],
                startedAt: Date? = nil, endedAt: Date) {
        self.id = id
        self.memberIDs = Self.normalizedMemberIDs(memberIDs)
        self.body = body
        self.steps = steps
        self.stepRecordedAt = stepRecordedAt
        self.links = links
        self.startedAt = startedAt
        self.endedAt = endedAt
    }

    public init(from decoder: Decoder) throws {
        let fields = try decoder.container(keyedBy: CodingKeys.self)
        try self.init(id: fields.decode(UUID.self, forKey: .id),
                      memberIDs: fields.decode([String].self, forKey: .memberIDs),
                      body: fields.decode(String.self, forKey: .body),
                      steps: fields.decode([String].self, forKey: .steps),
                      stepRecordedAt: fields.decodeIfPresent([Date?].self, forKey: .stepRecordedAt),
                      links: fields.decode([String].self, forKey: .links),
                      startedAt: fields.decodeIfPresent(Date.self, forKey: .startedAt),
                      endedAt: fields.decode(Date.self, forKey: .endedAt))
    }

    private static func normalizedMemberIDs(_ ids: [String]) -> [String] {
        ids.map { UUID(uuidString: $0)?.uuidString ?? $0 }
    }

    public static func isValidLink(_ link: String) -> Bool {
        let disallowed = CharacterSet.whitespacesAndNewlines.union(.controlCharacters)
        guard link.utf8.count <= 2_048, !link.contains("\\"), link.rangeOfCharacter(from: disallowed) == nil,
              let components = URLComponents(string: link),
              let scheme = components.scheme?.lowercased(), scheme == "http" || scheme == "https",
              let host = components.host, !host.isEmpty,
              components.user == nil, components.password == nil,
              components.port.map({ (0...65_535).contains($0) }) ?? true else { return false }
        return components.url != nil
    }
}

public struct TaskTag: Codable, Identifiable, Equatable {
    public var id: UUID
    public var name: String
    public var colorHex: String

    public init(id: UUID = UUID(), name: String, colorHex: String = "9462C4") {
        self.id = id; self.name = name; self.colorHex = colorHex
    }
}

public struct Subtask: Codable, Identifiable, Equatable {
    public var id: UUID
    public var title: String
    public var completedAt: Date?

    public init(id: UUID = UUID(), title: String, completedAt: Date? = nil) {
        self.id = id; self.title = title; self.completedAt = completedAt
    }
}

public struct Attachment: Codable, Identifiable, Equatable {
    public var id: UUID
    public var name: String
    public var storedName: String
    public var size: Int64

    public init(id: UUID = UUID(), name: String, storedName: String, size: Int64) {
        self.id = id; self.name = name; self.storedName = storedName; self.size = size
    }
}

public enum RepeatUnit: String, Codable, CaseIterable {
    case day, week, month, year

    public var calendarComponent: Calendar.Component {
        switch self {
        case .day: return .day
        case .week: return .weekOfYear
        case .month: return .month
        case .year: return .year
        }
    }
}

public enum RepeatBasis: String, Codable, CaseIterable {
    case completion, schedule
}

public struct RepeatRule: Codable, Equatable {
    public var every: Int
    public var unit: RepeatUnit
    public var basis: RepeatBasis

    public init(every: Int = 1, unit: RepeatUnit = .month, basis: RepeatBasis = .completion) {
        self.every = every; self.unit = unit; self.basis = basis
    }
}

public struct ScheduleAnchor: Codable, Equatable {
    public var date: Date
    public var occurrence: Int
    public var rule: RepeatRule

    public init(date: Date, occurrence: Int, rule: RepeatRule) {
        self.date = date; self.occurrence = occurrence; self.rule = rule
    }
}

public enum TaskPlanGranularity: String, Codable, CaseIterable {
    case day, week
}

public enum TaskPlanBucket: String, CaseIterable, Identifiable {
    case thisWeek, nextWeek, weekAfterNext, later, unscheduled

    public var id: String { rawValue }

    public var title: String {
        switch self {
        case .thisWeek: return "本周"
        case .nextWeek: return "下周"
        case .weekAfterNext: return "下下周"
        case .later: return "后续"
        case .unscheduled: return "未安排"
        }
    }
}

public enum TaskPlanFilter: Codable, Hashable, Identifiable {
    case all, thisWeek, nextWeek, week(Date), unscheduled

    public var id: Self { self }

    public init(task: WorkTask, relativeTo date: Date = Date(), firstWeekday: Int, calendar: Calendar = .current,
                cycle: WorkCycle? = nil) {
        if let completedAt = task.completedAt {
            let week = WorkPeriod.range(containing: completedAt, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
            let current = WorkPeriod.range(containing: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
            if week.start == current.start { self = .thisWeek }
            else if week.start == current.end { self = .nextWeek }
            else { self = .week(week.start) }
            return
        }
        guard let plannedAt = task.plannedAt else { self = .unscheduled; return }
        switch task.planBucket(relativeTo: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle) {
        case .thisWeek: self = .thisWeek
        case .nextWeek: self = .nextWeek
        case .weekAfterNext, .later:
            self = .week(WorkPeriod.range(containing: plannedAt, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle).start)
        case .unscheduled: self = .unscheduled
        }
    }

    public func includes(_ task: WorkTask, relativeTo date: Date = Date(), firstWeekday: Int, calendar: Calendar = .current,
                         cycle: WorkCycle? = nil) -> Bool {
        predicate(relativeTo: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)(task)
    }

    public func predicate(relativeTo date: Date = Date(), firstWeekday: Int, calendar: Calendar = .current,
                          cycle: WorkCycle? = nil) -> (WorkTask) -> Bool {
        switch self {
        case .all: return { _ in true }
        case .thisWeek:
            let current = WorkPeriod.range(containing: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
            return { task in
                if let completed = task.completedAt { return WorkPeriod.contains(completed, in: current) }
                return task.plannedAt.map { $0 < current.end } ?? false
            }
        case .nextWeek:
            let start = WorkPeriod.range(containing: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle).end
            let end = (cycle ?? WorkCycle(firstWeekday: firstWeekday)).shift(start, by: 1, calendar: calendar)
            let interval = DateInterval(start: start, end: end)
            return { task in (task.completedAt ?? task.plannedAt).map { WorkPeriod.contains($0, in: interval) } ?? false }
        case .week(let anchor):
            let interval = WorkPeriod.range(containing: anchor, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
            return { task in (task.completedAt ?? task.plannedAt).map { WorkPeriod.contains($0, in: interval) } ?? false }
        case .unscheduled: return { $0.completedAt == nil && $0.plannedAt == nil }
        }
    }

    public static func grouped(for tasks: [WorkTask], relativeTo date: Date = Date(), firstWeekday: Int,
                               calendar: Calendar = .current, cycle: WorkCycle? = nil,
                               includeOverdueInCurrent: Bool = true) -> [(filter: Self, tasks: [WorkTask])] {
        let current = WorkPeriod.range(containing: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        let thisWeek = Self.thisWeek.predicate(relativeTo: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        let nextWeek = Self.nextWeek.predicate(relativeTo: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        var weekForDate: [Date: Self] = [:]
        let groups = Dictionary(grouping: tasks) { task -> Self in
            if includeOverdueInCurrent && thisWeek(task) { return .thisWeek }
            if nextWeek(task) { return .nextWeek }
            guard let date = task.completedAt ?? task.plannedAt else { return .unscheduled }
            if let filter = weekForDate[date] { return filter }
            let start = WorkPeriod.range(containing: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle).start
            let filter: Self = start == current.start ? .thisWeek : .week(start)
            weekForDate[date] = filter
            return filter
        }
        let weeks = groups.keys.compactMap { filter -> Date? in
            if case .week(let start) = filter { return start }
            return nil
        }.sorted()
        let past = includeOverdueInCurrent ? 0 : weeks.prefix { $0 < current.start }.count
        let ordered = weeks.prefix(past).map(Self.week) + [.thisWeek, .nextWeek] + weeks.dropFirst(past).map(Self.week)
        return (ordered + [.unscheduled]).compactMap { filter in
            groups[filter].map { (filter, $0) }
        }
    }

    public static func options(for tasks: [WorkTask], relativeTo date: Date = Date(), firstWeekday: Int, calendar: Calendar = .current,
                               including selected: Self? = nil, cycle: WorkCycle? = nil) -> [Self] {
        var weeks = Set(grouped(for: tasks, relativeTo: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle).compactMap { group -> Date? in
            if case .week(let start) = group.filter { return start }
            return nil
        })
        if let selected, case .week(let anchor) = selected {
            weeks.insert(WorkPeriod.range(containing: anchor, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle).start)
        }
        return [.all, .thisWeek, .nextWeek] + weeks.sorted().map(Self.week) + [.unscheduled]
    }
}

public struct WorkTask: Codable, Identifiable, Equatable {
    public var id: UUID
    public var projectID: UUID?
    public var title: String
    public var details: String
    public var notes: String
    public var subtasks: [Subtask]
    public var attachments: [Attachment]
    public var dueAt: Date?
    public var reminderAt: Date?
    public var repeatRule: RepeatRule?
    public var completedAt: Date?
    public var completionSource: String?
    public var createdAt: Date
    public var updatedAt: Date
    public var seriesID: UUID?
    public var nextTaskID: UUID?
    public var completionSubtaskSnapshot: [Subtask]?
    public var scheduleAnchor: ScheduleAnchor?
    public var plannedAt: Date?
    public var planGranularity: TaskPlanGranularity?
    public var tagIDs: [UUID]
    public var isStarred: Bool

    public init(id: UUID = UUID(), projectID: UUID? = nil, title: String, details: String = "", notes: String = "", subtasks: [Subtask] = [], attachments: [Attachment] = [], dueAt: Date? = nil, reminderAt: Date? = nil, repeatRule: RepeatRule? = nil, completedAt: Date? = nil, completionSource: String? = nil, createdAt: Date = Date(), updatedAt: Date = Date(), seriesID: UUID? = nil, nextTaskID: UUID? = nil, completionSubtaskSnapshot: [Subtask]? = nil, scheduleAnchor: ScheduleAnchor? = nil, plannedAt: Date? = nil, planGranularity: TaskPlanGranularity? = nil, tagIDs: [UUID] = [], isStarred: Bool = false) {
        self.id = id; self.projectID = projectID; self.title = title; self.details = details; self.notes = notes
        self.subtasks = subtasks; self.attachments = attachments; self.dueAt = dueAt; self.reminderAt = reminderAt
        self.repeatRule = repeatRule; self.completedAt = completedAt; self.completionSource = completionSource
        self.createdAt = createdAt; self.updatedAt = updatedAt; self.seriesID = seriesID; self.nextTaskID = nextTaskID
        self.completionSubtaskSnapshot = completionSubtaskSnapshot
        self.scheduleAnchor = scheduleAnchor
        self.plannedAt = plannedAt; self.planGranularity = planGranularity
        self.tagIDs = tagIDs; self.isStarred = isStarred
    }

    private enum CodingKeys: String, CodingKey {
        case id, projectID, title, details, notes, subtasks, attachments, dueAt, reminderAt, repeatRule
        case completedAt, completionSource, createdAt, updatedAt, seriesID, nextTaskID
        case completionSubtaskSnapshot, scheduleAnchor, plannedAt, planGranularity, tagIDs, isStarred
    }

    public init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        id = try values.decode(UUID.self, forKey: .id)
        projectID = try values.decodeIfPresent(UUID.self, forKey: .projectID)
        title = try values.decode(String.self, forKey: .title)
        details = try values.decode(String.self, forKey: .details)
        notes = try values.decode(String.self, forKey: .notes)
        subtasks = try values.decode([Subtask].self, forKey: .subtasks)
        attachments = try values.decode([Attachment].self, forKey: .attachments)
        dueAt = try values.decodeIfPresent(Date.self, forKey: .dueAt)
        reminderAt = try values.decodeIfPresent(Date.self, forKey: .reminderAt)
        repeatRule = try values.decodeIfPresent(RepeatRule.self, forKey: .repeatRule)
        completedAt = try values.decodeIfPresent(Date.self, forKey: .completedAt)
        completionSource = try values.decodeIfPresent(String.self, forKey: .completionSource)
        createdAt = try values.decode(Date.self, forKey: .createdAt)
        updatedAt = try values.decode(Date.self, forKey: .updatedAt)
        seriesID = try values.decodeIfPresent(UUID.self, forKey: .seriesID)
        nextTaskID = try values.decodeIfPresent(UUID.self, forKey: .nextTaskID)
        completionSubtaskSnapshot = try values.decodeIfPresent([Subtask].self, forKey: .completionSubtaskSnapshot)
        scheduleAnchor = try values.decodeIfPresent(ScheduleAnchor.self, forKey: .scheduleAnchor)
        plannedAt = try values.decodeIfPresent(Date.self, forKey: .plannedAt)
        planGranularity = try values.decodeIfPresent(TaskPlanGranularity.self, forKey: .planGranularity)
        tagIDs = try values.contains(.tagIDs) ? values.decode([UUID].self, forKey: .tagIDs) : []
        isStarred = try values.contains(.isStarred) ? values.decode(Bool.self, forKey: .isStarred) : false
    }

    public func matchesCompletedHistory(in interval: DateInterval? = nil) -> Bool {
        guard let completedAt else { return false }
        return interval.map { WorkPeriod.contains(completedAt, in: $0) } ?? true
    }

    public func planBucket(relativeTo date: Date = Date(), firstWeekday: Int, calendar: Calendar = .current,
                           cycle: WorkCycle? = nil) -> TaskPlanBucket {
        guard let plannedAt else { return .unscheduled }
        let current = WorkPeriod.range(containing: date, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        if plannedAt < current.end { return .thisWeek }
        let workCycle = cycle ?? WorkCycle(firstWeekday: firstWeekday)
        let nextEnd = workCycle.shift(current.end, by: 1, calendar: calendar)
        if plannedAt < nextEnd { return .nextWeek }
        let followingEnd = workCycle.shift(current.end, by: 2, calendar: calendar)
        return plannedAt < followingEnd ? .weekAfterNext : .later
    }

    public func isPlanOverdue(relativeTo date: Date = Date(), firstWeekday: Int, calendar: Calendar = .current,
                              cycle: WorkCycle? = nil) -> Bool {
        guard completedAt == nil, let plannedAt else { return false }
        let today = calendar.startOfDay(for: date)
        if planGranularity == .week {
            return WorkPeriod.range(containing: plannedAt, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle).end <= today
        }
        return calendar.startOfDay(for: plannedAt) < today
    }
}

public enum TaskPlanning {
    public static func weekDate(offset: Int, relativeTo date: Date = Date(), firstWeekday: Int, calendar: Calendar = .current,
                                cycle: WorkCycle? = nil) -> Date {
        (cycle ?? WorkCycle(firstWeekday: firstWeekday)).date(offset: offset, relativeTo: date, calendar: calendar)
    }
}

public struct TaskDeletion: Codable, Equatable {
    public var task: WorkTask
    public var predecessorIDs: [UUID]

    public init(task: WorkTask, predecessorIDs: [UUID] = []) {
        self.task = task; self.predecessorIDs = predecessorIDs
    }
}

public struct LedgerData: Codable, Equatable {
    public var schemaVersion: Int
    public var projects: [Project]
    public var tasks: [WorkTask]
    public var tags: [TaskTag]

    public init(schemaVersion: Int = 1, projects: [Project] = [], tasks: [WorkTask] = [], tags: [TaskTag] = []) {
        self.schemaVersion = schemaVersion; self.projects = projects; self.tasks = tasks
        self.tags = tags
    }

    private enum CodingKeys: String, CodingKey { case schemaVersion, projects, tasks, tags }

    public init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        schemaVersion = try values.decode(Int.self, forKey: .schemaVersion)
        projects = try values.decode([Project].self, forKey: .projects)
        tasks = try values.decode([WorkTask].self, forKey: .tasks)
        tags = try values.contains(.tags) ? values.decode([TaskTag].self, forKey: .tags) : []
    }
}

public struct CompletionResult: Codable {
    public var task: WorkTask
    public var nextTask: WorkTask?
    public var alreadyCompleted: Bool

    public init(task: WorkTask, nextTask: WorkTask?, alreadyCompleted: Bool) {
        self.task = task; self.nextTask = nextTask; self.alreadyCompleted = alreadyCompleted
    }
}

public enum LedgerError: LocalizedError {
    case invalid(String)
    case notFound(String)
    case conflict(String)

    public var errorDescription: String? {
        switch self {
        case .invalid(let message), .notFound(let message), .conflict(let message): return message
        }
    }
}

public struct WorkCycle: Equatable, Sendable {
    public static let supportedDays = 1...365
    public static let defaultAnchor = Date(timeIntervalSinceReferenceDate: 0)

    public let firstWeekday: Int
    public let lengthDays: Int
    public let anchor: Date
    public let isCalendarMonth: Bool

    public var isWeekly: Bool { !isCalendarMonth && lengthDays == 7 }
    public var alignsToWeekStart: Bool { !isCalendarMonth && [7, 14, 21, 28].contains(lengthDays) }

    public init(firstWeekday: Int, lengthDays: Int = 7, anchor: Date = WorkCycle.defaultAnchor, isCalendarMonth: Bool = false) {
        self.firstWeekday = (1...7).contains(firstWeekday) ? firstWeekday : 2
        self.lengthDays = Self.supportedDays.contains(lengthDays) ? lengthDays : 7
        self.anchor = anchor.timeIntervalSinceReferenceDate.isFinite ? anchor : Self.defaultAnchor
        self.isCalendarMonth = isCalendarMonth
    }

    public func range(containing date: Date, calendar: Calendar = .current) -> DateInterval {
        if isCalendarMonth { return calendar.dateInterval(of: .month, for: date)! }
        if isWeekly { return WorkPeriod.range(containing: date, firstWeekday: firstWeekday, calendar: calendar) }
        let reference: Date
        if alignsToWeekStart {
            reference = WorkPeriod.range(containing: anchor, firstWeekday: firstWeekday, calendar: calendar).start
        } else {
            reference = calendar.startOfDay(for: anchor)
        }
        // Noon-to-noon counts whole calendar days even when a zone advances its clock at midnight.
        let referenceNoon = calendar.date(bySettingHour: 12, minute: 0, second: 0, of: reference)!
        let dateNoon = calendar.date(bySettingHour: 12, minute: 0, second: 0, of: date)!
        let elapsed = calendar.dateComponents([.day], from: referenceNoon, to: dateNoon).day!
        let position = (elapsed % lengthDays + lengthDays) % lengthDays
        let start = calendar.startOfDay(for: calendar.date(byAdding: .day, value: -position, to: dateNoon)!)
        let end = shift(start, by: 1, calendar: calendar)
        return DateInterval(start: start, end: end)
    }

    public func date(offset: Int, relativeTo date: Date = Date(), calendar: Calendar = .current) -> Date {
        shift(calendar.startOfDay(for: date), by: offset, calendar: calendar)
    }

    fileprivate func shift(_ date: Date, by offset: Int, calendar: Calendar) -> Date {
        if isCalendarMonth {
            return calendar.startOfDay(for: calendar.date(byAdding: .month, value: offset, to: date)!)
        }
        let shifted = calendar.date(byAdding: .day, value: offset * lengthDays, to: date)!
        return isWeekly ? shifted : calendar.startOfDay(for: shifted)
    }
}

public enum WorkPeriod {
    public static func range(containing date: Date, firstWeekday: Int, calendar: Calendar = .current,
                             cycle: WorkCycle? = nil) -> DateInterval {
        if let cycle { return cycle.range(containing: date, calendar: calendar) }
        let startOfDay = calendar.startOfDay(for: date)
        let weekday = calendar.component(.weekday, from: date)
        let safeFirst = (1...7).contains(firstWeekday) ? firstWeekday : 2
        let daysBack = (weekday - safeFirst + 7) % 7
        let start = calendar.date(byAdding: .day, value: -daysBack, to: startOfDay)!
        return DateInterval(start: start, end: calendar.date(byAdding: .day, value: 7, to: start)!)
    }

    public static func contains(_ date: Date, in interval: DateInterval) -> Bool {
        date >= interval.start && date < interval.end
    }
}
