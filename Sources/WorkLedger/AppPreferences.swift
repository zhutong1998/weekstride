import Foundation
import SwiftUI
import WorkLedgerCore

enum AppWorkCycle {
    static let daysKey = "workCycleDays"
    static let anchorKey = "workCycleAnchor"
    static let unitKey = "workCycleUnit"
    static let daysUnit = "days"
    static let monthUnit = "month"
    static let defaultDays = 7
    static let defaultWeekStart = 5

    static func make(days: Int, weekStart: Int, anchorTimestamp: Double, unit: String = daysUnit) -> WorkCycle {
        WorkCycle(firstWeekday: weekStart, lengthDays: days,
                  anchor: anchor(for: anchorTimestamp) ?? WorkCycle.defaultAnchor,
                  isCalendarMonth: unit == monthUnit)
    }

    static func make(defaults: UserDefaults = .standard) -> WorkCycle {
        make(days: defaults.object(forKey: daysKey) as? Int ?? defaultDays,
             weekStart: defaults.object(forKey: "weekStart") as? Int ?? defaultWeekStart,
             anchorTimestamp: defaults.double(forKey: anchorKey),
             unit: defaults.string(forKey: unitKey) ?? daysUnit)
    }

    static func validAnchor(_ timestamp: Double) -> Bool {
        timestamp.isFinite && (Date.distantPast.timeIntervalSince1970...Date.distantFuture.timeIntervalSince1970).contains(timestamp)
    }

    static func anchor(for timestamp: Double) -> Date? {
        guard timestamp != 0, validAnchor(timestamp) else { return nil }
        return Date(timeIntervalSince1970: timestamp)
    }

    static func seedAnchor(weekStart: Int, relativeTo date: Date = Date(), calendar: Calendar = .current) -> Date {
        WorkPeriod.range(containing: date, firstWeekday: weekStart, calendar: calendar).start
    }

    static func currentTitle(_ cycle: WorkCycle) -> String { cycle.isWeekly ? L("本周") : L("本周期") }
    static func nextTitle(_ cycle: WorkCycle) -> String { cycle.isWeekly ? L("下周") : L("下周期") }
    static var currentTasksTitle: String { L("本期任务") }

    static func planTitle(_ bucket: TaskPlanBucket, cycle: WorkCycle) -> String {
        switch bucket {
        case .thisWeek: return currentTitle(cycle)
        case .nextWeek: return nextTitle(cycle)
        case .weekAfterNext: return cycle.isWeekly ? localizedLabel(bucket.title) : L("下下周期")
        default: return localizedLabel(bucket.title)
        }
    }
}

private struct AppWorkCycleKey: EnvironmentKey {
    static let defaultValue = WorkCycle(firstWeekday: AppWorkCycle.defaultWeekStart)
}

extension EnvironmentValues {
    var workCycle: WorkCycle {
        get { self[AppWorkCycleKey.self] }
        set { self[AppWorkCycleKey.self] = newValue }
    }
}

enum CycleTabStyle: String, CaseIterable, Identifiable {
    case compact, detailed

    static let defaultsKey = "cycleTabStyle"
    var id: Self { self }
    var title: String {
        switch self {
        case .compact: return L("简约")
        case .detailed: return L("明细")
        }
    }
}

enum CycleTabDateStyle: String, CaseIterable, Identifiable {
    case range, start, end

    static let defaultsKey = "cycleTabDateStyle"
    var id: Self { self }
    var title: String {
        switch self {
        case .range: return L("开始–结束")
        case .start: return L("只显示开始")
        case .end: return L("只显示结束")
        }
    }

    func label(for range: DateInterval, locale: Locale, calendar: Calendar = .current) -> String {
        var style = Date.FormatStyle.dateTime.month(.defaultDigits).day(.defaultDigits).locale(locale)
        style.calendar = calendar
        style.timeZone = calendar.timeZone
        let start = range.start.formatted(style)
        let end = range.end.addingTimeInterval(-1).formatted(style)
        switch self {
        case .range: return start == end ? start : "\(start)–\(end)"
        case .start: return start
        case .end: return end
        }
    }
}

enum AppAppearance: String, CaseIterable, Identifiable {
    case system, light, dark
    var id: Self { self }
    var title: String {
        switch self {
        case .system: return L("跟随系统")
        case .light: return L("浅色")
        case .dark: return L("深色")
        }
    }
    var colorScheme: ColorScheme? {
        switch self {
        case .system: return nil
        case .light: return .light
        case .dark: return .dark
        }
    }
}

enum AppTextSize: String, CaseIterable, Identifiable {
    case small, standard, large, extraLarge
    var id: Self { self }
    var title: String {
        switch self {
        case .small: return L("较小")
        case .standard: return L("标准")
        case .large: return L("较大")
        case .extraLarge: return L("特大")
        }
    }
    var scale: Double {
        switch self {
        case .small: return 0.92
        case .standard: return 1
        case .large: return 1.15
        case .extraLarge: return 1.3
        }
    }
}

enum AppLanguage: String, CaseIterable, Identifiable {
    case system
    case simplifiedChinese = "zh-Hans"
    case english = "en"
    var id: Self { self }
    var title: String {
        switch self {
        case .system: return L("跟随系统")
        case .simplifiedChinese: return L("简体中文")
        case .english: return "English"
        }
    }
    var localeIdentifier: String { AppLocalization.resolvedLanguageIdentifier(for: rawValue) }
    var locale: Locale { Locale(identifier: localeIdentifier) }
}

enum AppTimeFormat: String, CaseIterable, Identifiable {
    case system
    case twelveHour = "12"
    case twentyFourHour = "24"
    var id: Self { self }
    var title: String {
        switch self {
        case .system: return L("跟随系统")
        case .twelveHour: return L("12 小时制")
        case .twentyFourHour: return L("24 小时制")
        }
    }

    func formatted(_ date: Date, includesDate: Bool = false, locale: Locale = .current, timeZone: TimeZone = .current) -> String {
        let formatter = DateFormatter()
        var components = Locale.Components(locale: locale)
        components.hourCycle = self == .system ? Locale.current.hourCycle : (self == .twelveHour ? .oneToTwelve : .zeroToTwentyThree)
        formatter.locale = Locale(components: components)
        formatter.timeZone = timeZone
        formatter.dateStyle = includesDate ? .medium : .none
        formatter.timeStyle = .short
        return formatter.string(from: date)
    }
}

enum TaskColumnMode: String, Codable, CaseIterable, Identifiable {
    case one, two, three, automatic
    var id: Self { self }
    var title: String {
        switch self {
        case .one: return L("每行一个")
        case .two: return L("每行两个")
        case .three: return L("每行三个")
        case .automatic: return L("自适应")
        }
    }

    static let spacing: CGFloat = 12

    func columnCount(availableWidth: CGFloat, textScale: Double) -> Int {
        guard availableWidth.isFinite, availableWidth > 0 else { return 1 }
        let scale = textScale.isFinite && textScale > 0 ? textScale : 1
        let minimumWidth = CGFloat(350 * scale)
        let fitting = Int(min(3, max(1, floor((availableWidth + Self.spacing) / (minimumWidth + Self.spacing)))))
        let maximum = self == .one ? 1 : (self == .two ? 2 : 3)
        return min(maximum, fitting)
    }
}

enum TaskDetailsMode: String, Codable, CaseIterable, Identifiable {
    case expanded, titles
    var id: Self { self }
    var title: String { self == .expanded ? L("完整详情") : L("仅标题") }
}

struct TaskDisplaySetting: Codable, Equatable {
    var columns: TaskColumnMode = .one
    var details: TaskDetailsMode = .expanded
}

struct TaskDisplayPreferences {
    let defaults: UserDefaults
    init(defaults: UserDefaults = .standard) { self.defaults = defaults }

    func setting(for scope: String, defaultColumns: TaskColumnMode, defaultDetails: TaskDetailsMode) -> TaskDisplaySetting {
        guard let data = defaults.data(forKey: "taskDisplay.\(scope)"),
              let setting = try? JSONDecoder().decode(TaskDisplaySetting.self, from: data) else {
            return TaskDisplaySetting(columns: defaultColumns, details: defaultDetails)
        }
        return setting
    }

    func save(_ setting: TaskDisplaySetting, for scope: String) {
        let key = "taskDisplay.\(scope)"
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        guard let data = try? encoder.encode(setting), defaults.data(forKey: key) != data else { return }
        defaults.set(data, forKey: key)
    }

    func reset(for scope: String) { defaults.removeObject(forKey: "taskDisplay.\(scope)") }
}
