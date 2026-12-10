import Foundation
import WorkLedgerCore

enum TaskListPolicy {
    struct Counts: Equatable {
        var total = 0
        var thisWeek = 0

        mutating func add(isThisWeek: Bool) {
            total += 1
            if isThisWeek { thisWeek += 1 }
        }
    }

    static func pendingCounts(data: LedgerData, relativeTo now: Date, reminderReference: Date,
                              firstWeekday: Int, calendar: Calendar = .current, cycle: WorkCycle? = nil) -> [SidebarItem: Counts] {
        let activeProjects = Set(data.projects.lazy.filter { !$0.isArchived }.map(\.id))
        let today = calendar.startOfDay(for: now)
        let soon = calendar.date(byAdding: .day, value: 8, to: today)!
        let thisWeek = TaskPlanFilter.thisWeek.predicate(relativeTo: now, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        var counts: [SidebarItem: Counts] = [:]
        for task in data.tasks where task.completedAt == nil {
            let isThisWeek = thisWeek(task)
            if let projectID = task.projectID {
                counts[.project(projectID), default: Counts()].add(isThisWeek: isThisWeek)
                // An explicitly selected project retains its counts even when archived.
                guard activeProjects.contains(projectID) else { continue }
            }
            counts[.all, default: Counts()].add(isThisWeek: isThisWeek)
            if isThisWeek { counts[.thisWeek, default: Counts()].add(isThisWeek: true) }
            if task.isStarred { counts[.starred, default: Counts()].add(isThisWeek: isThisWeek) }
            if let due = task.dueAt {
                if due < today { counts[.overdue, default: Counts()].add(isThisWeek: isThisWeek) }
                else if due < soon { counts[.upcoming, default: Counts()].add(isThisWeek: isThisWeek) }
            }
            if let reminder = task.reminderAt, reminder <= reminderReference {
                counts[.reminders, default: Counts()].add(isThisWeek: isThisWeek)
            }
            for tagID in Set(task.tagIDs) {
                counts[.tag(tagID), default: Counts()].add(isThisWeek: isThisWeek)
            }
        }
        return counts
    }

    static func isTimeSensitive(_ scope: SidebarItem) -> Bool {
        switch scope {
        case .starred, .upcoming, .overdue, .reminders: return true
        default: return false
        }
    }

    static func planningTabs(for pending: [WorkTask], relativeTo today: Date, firstWeekday: Int,
                             calendar: Calendar = .current, cycle: WorkCycle? = nil) -> [(filter: TaskPlanFilter, count: Int)] {
        let groups = TaskPlanFilter.grouped(for: pending, relativeTo: today, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        let thisWeekCount = groups.first { $0.filter == .thisWeek }?.tasks.count ?? 0
        return [(.all, pending.count), (.thisWeek, thisWeekCount)]
            + groups.filter { $0.filter != .thisWeek }.map { ($0.filter, $0.tasks.count) }
    }

    static func planningYear(of task: WorkTask, calendar: Calendar = .current) -> Int {
        calendar.component(.year, from: task.completedAt ?? task.plannedAt ?? task.createdAt)
    }

    static func planningYearCounts(pending: [WorkTask], completed: [WorkTask], relativeTo today: Date,
                                   calendar: Calendar = .current) -> [Int: Int] {
        var counts = [calendar.component(.year, from: today): 0]
        for task in pending {
            counts[planningYear(of: task, calendar: calendar), default: 0] += 1
        }
        for task in completed {
            let year = planningYear(of: task, calendar: calendar)
            if counts[year] == nil { counts[year] = 0 }
        }
        return counts
    }

    static func detailedPlanningTabs(pending: [WorkTask], completed: [WorkTask], cycle: WorkCycle,
                                     relativeTo today: Date, matching: Set<UUID>? = nil, selected: TaskPlanFilter = .thisWeek,
                                     year: Int? = nil, calendar: Calendar = .current) -> [(filter: TaskPlanFilter, count: Int)] {
        func overlapsYear(_ range: DateInterval) -> Bool {
            guard let year else { return true }
            let firstYear = calendar.component(.year, from: range.start)
            let lastYear = calendar.component(.year, from: range.end.addingTimeInterval(-1))
            return firstYear <= year && year <= lastYear
        }

        let current = cycle.range(containing: today, calendar: calendar)
        let includesCurrent = overlapsYear(current)
        var counts: [Date: Int] = [:]
        if year != nil {
            let previous = cycle.range(containing: current.start.addingTimeInterval(-1), calendar: calendar)
            if overlapsYear(previous) { counts[previous.start] = 0 }
        }
        if includesCurrent { counts[current.start] = 0 }
        if overlapsYear(cycle.range(containing: current.end, calendar: calendar)) { counts[current.end] = 0 }
        var startByDate: [Date: Date] = [:]
        var total = 0
        var unscheduled: Int?

        func include(_ task: WorkTask, date: Date?, isPending: Bool) {
            if let year, planningYear(of: task, calendar: calendar) != year { return }
            let count = isPending && (matching?.contains(task.id) ?? true) ? 1 : 0
            total += count
            guard let date else {
                unscheduled = (unscheduled ?? 0) + count
                return
            }
            let day = calendar.startOfDay(for: date)
            let start = startByDate[day] ?? cycle.range(containing: day, calendar: calendar).start
            startByDate[day] = start
            counts[start, default: 0] += count
            // Keep overdue unfinished work visible in the active cycle too.
            if includesCurrent && start < current.start { counts[current.start, default: 0] += count }
        }

        for task in pending { include(task, date: task.plannedAt, isPending: true) }
        for task in completed { include(task, date: task.completedAt, isPending: false) }
        if case .week(let date) = selected {
            let range = cycle.range(containing: date, calendar: calendar)
            if counts[range.start] == nil, overlapsYear(range) { counts[range.start] = 0 }
        } else if selected == .unscheduled, unscheduled == nil {
            unscheduled = 0
        }

        var tabs: [(filter: TaskPlanFilter, count: Int)] = [(.all, total)]
        for start in counts.keys.sorted() {
            let filter: TaskPlanFilter = start == current.start ? .thisWeek : (start == current.end ? .nextWeek : .week(start))
            tabs.append((filter, counts[start] ?? 0))
        }
        if let unscheduled { tabs.append((.unscheduled, unscheduled)) }
        return tabs
    }

    static func tasks(in scope: SidebarItem, data: LedgerData, relativeTo now: Date, firstWeekday: Int,
                      calendar: Calendar = .current, historyInterval: DateInterval? = nil, cycle: WorkCycle? = nil) -> [WorkTask] {
        let activeProjects = Set(data.projects.filter { !$0.isArchived }.map(\.id))
        let today = calendar.startOfDay(for: now)
        let soon = calendar.date(byAdding: .day, value: 8, to: today)!
        let thisWeek = TaskPlanFilter.thisWeek.predicate(relativeTo: now, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        return data.tasks.filter { task in
            if scope == .completed { return task.matchesCompletedHistory(in: historyInterval) }
            if case .project(let id) = scope { return task.projectID == id && task.completedAt == nil }
            guard task.completedAt == nil, task.projectID.map(activeProjects.contains) != false else { return false }
            switch scope {
            case .all: return true
            case .thisWeek: return thisWeek(task)
            case .starred: return task.isStarred
            case .tag(let id): return task.tagIDs.contains(id)
            case .upcoming: return task.dueAt.map { $0 >= today && $0 < soon } == true
            case .overdue: return task.dueAt.map { $0 < today } == true
            case .reminders: return task.reminderAt.map { $0 <= now } == true
            case .completed, .project: return false
            }
        }
    }

    static func visibleTasks(_ tasks: [WorkTask], projects: [Project], tags: [TaskTag] = [], scope: SidebarItem, filter: TaskPlanFilter,
                             search: String, relativeTo today: Date, firstWeekday: Int, calendar: Calendar = .current,
                             cycle: WorkCycle? = nil) -> [WorkTask] {
        let includes = filter.predicate(relativeTo: today, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        return tasks.filter { task in
            TaskListStructure.matches(task, projects: projects, tags: tags, search: search)
                && (scope == .completed || isTimeSensitive(scope) || includes(task))
        }.sorted {
            if ($0.completedAt == nil) != ($1.completedAt == nil) { return $0.completedAt == nil }
            if $0.isStarred != $1.isStarred { return $0.isStarred }
            if scope == .completed || ($0.completedAt != nil && $1.completedAt != nil) {
                let firstDate = $0.completedAt ?? $0.updatedAt, secondDate = $1.completedAt ?? $1.updatedAt
                return firstDate == secondDate ? $0.id.uuidString > $1.id.uuidString : firstDate > secondDate
            }
            if scope == .upcoming || scope == .overdue || scope == .reminders {
                let firstDate = scope == .reminders ? $0.reminderAt : $0.dueAt
                let secondDate = scope == .reminders ? $1.reminderAt : $1.dueAt
                if firstDate != secondDate { return (firstDate ?? .distantFuture) < (secondDate ?? .distantFuture) }
                if $0.createdAt != $1.createdAt { return $0.createdAt < $1.createdAt }
                return $0.id.uuidString < $1.id.uuidString
            }
            return ($0.plannedAt ?? .distantFuture, $0.dueAt ?? .distantFuture, $0.createdAt)
                < ($1.plannedAt ?? .distantFuture, $1.dueAt ?? .distantFuture, $1.createdAt)
        }
    }

    static func completedTasks(in scope: SidebarItem, data: LedgerData, relativeTo today: Date,
                               firstWeekday: Int, calendar: Calendar = .current, cycle: WorkCycle? = nil) -> [WorkTask] {
        let activeProjects = Set(data.projects.filter { !$0.isArchived }.map(\.id))
        let thisWeek = TaskPlanFilter.thisWeek.predicate(relativeTo: today, firstWeekday: firstWeekday, calendar: calendar, cycle: cycle)
        return data.tasks.filter { task in
            guard task.completedAt != nil else { return false }
            if case .project(let id) = scope { return task.projectID == id }
            guard task.projectID.map(activeProjects.contains) != false else { return false }
            switch scope {
            case .all: return true
            case .thisWeek: return thisWeek(task)
            case .starred: return task.isStarred
            case .tag(let id): return task.tagIDs.contains(id)
            default: return false
            }
        }
    }

    static func shouldFollowCreatedTask(_ id: UUID, currentDraftID: UUID?, reveal: TaskReveal?,
                                        origin: TaskViewContext, current: TaskViewContext) -> Bool {
        currentDraftID == nil && reveal?.taskID == id && current == origin
    }
}
