using System.Globalization;
using System.Text.Json.Nodes;

namespace WeekStride;

public sealed record WorkspacePeriod(string Key, string Title, int Count);
public sealed record WorkspaceYear(int Year, int Count);
public sealed record WorkspaceCount(int Total, int Current);

public static class WorkspaceProjection
{
    private const string All = "all";
    private const string Current = "thisWeek";
    private const string Next = "nextWeek";
    private const string Unscheduled = "unscheduled";
    private static readonly DateTimeOffset CocoaEpoch = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static JsonObject Build(JsonObject ledger, WorkspaceState state)
    {
        var data = new Ledger(ledger);
        var cycle = new Cycle(state);
        var scope = NormalizeScope(state.Scope);
        var plan = EffectivePlan(state, scope);
        var year = ShowPeriods(scope) && state.CycleTabStyle == "detailed" ? state.Year : 0;
        var candidates = InScope(data, scope, cycle)
            .Where(task => (year == 0 || task.Year == year) && cycle.Includes(task, plan) && data.Matches(task, state.Search));
        var rows = new JsonArray();
        var cards = new JsonArray();
        var draft = state.Draft is { } draftValue && scope != "completed" ? new TaskItem(draftValue) : null;
        if (draft is { Id.Length: > 0 }) AddCards([draft], isDraft: true);
        var visible = candidates.Where(task => task.Id != draft?.Id).ToArray();

        if (scope == "completed")
        {
            AddPrioritized(Completed(visible), "history");
        }
        else
        {
            var pending = Pending(visible.Where(task => !task.Completed), scope);
            var completed = Completed(visible.Where(task => task.Completed));
            AddPrioritized(pending, "pending");
            if (completed.Length > 0)
            {
                var collapsible = plan == All && scope != "period" && !TimeSensitive(scope);
                rows.Add(Heading("completed", L(state, "Completed", "已完成"), completed.Length,
                    kind: collapsible ? "completedHeading" : "heading"));
                AddPrioritized(completed, "completed");
            }
        }

        var known = data.Tasks.Keys.ToHashSet(StringComparer.Ordinal);
        if (draft is { Id.Length: > 0 }) known.Add(draft.Id);
        var removed = new JsonArray(state.KnownTasks.Except(known).Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        state.KnownTasks = known;
        var axis = state.LastScope is not null && state.LastScope != scope ? "Y" : "X";
        var forward = IsForward(state, data, cycle, scope, plan, year, axis);
        state.LastScope = scope;
        state.LastPlan = plan;
        state.LastYear = year;

        return new JsonObject
        {
            ["page"] = new JsonObject
            {
                ["key"] = $"{scope}:{plan}:{year}", ["axis"] = axis, ["direction"] = forward ? 1 : -1,
                ["effect"] = state.Transition, ["reduceMotion"] = state.ReduceMotion,
                ["columns"] = Math.Clamp(state.Columns, 1, 3), ["textScale"] = state.TextScale,
                ["detailsMode"] = state.DetailsMode, ["language"] = state.Language,
                ["dark"] = state.Dark, ["weeklyCycle"] = cycle.Weekly,
                ["projectLog"] = scope.StartsWith("project:", StringComparison.Ordinal)
                    && data.Projects.GetValueOrDefault(scope[8..]) is { } project
                    ? new JsonObject
                    {
                        ["projectID"] = scope[8..], ["name"] = Text(project, "name"),
                        ["firstWeekday"] = state.WeekStart,
                        ["showing"] = state.ShowingProjectLog, ["horizontal"] = state.ProjectLogHorizontal,
                        ["memberID"] = state.ProjectLogMemberID, ["search"] = state.ProjectLogSearch,
                        ["members"] = state.ShowingProjectLog ? project["members"]?.DeepClone() ?? new JsonArray() : new JsonArray(),
                        ["logEntries"] = state.ShowingProjectLog ? project["logEntries"]?.DeepClone() ?? new JsonArray() : new JsonArray()
                    }
                    : null
            },
            ["rows"] = rows,
            ["tasks"] = cards,
            ["empty"] = new JsonObject
            {
                ["title"] = L(state, "No tasks", "没有任务"),
                ["detail"] = string.IsNullOrWhiteSpace(state.Search)
                    ? L(state, "Tasks will appear here when they match this view.", "符合此视图的任务会显示在这里。")
                    : L(state, "Try a different search.", "试试其他搜索词。")
            },
            ["reveal"] = state.Reveal?.DeepClone(),
            ["removedTaskIDs"] = removed
        };

        void AddCards(IEnumerable<TaskItem> tasks, bool isDraft = false)
        {
            foreach (var task in tasks)
            {
                cards.Add(Card(data, task, state, cycle, scope, isDraft));
                rows.Add(new JsonObject { ["id"] = $"task:{task.Id}", ["kind"] = "task", ["taskId"] = task.Id });
            }
        }

        void AddPrioritized(TaskItem[] tasks, string section)
        {
            if (tasks.Length == 0) return;
            if (TimeSensitive(scope))
            {
                AddCards(tasks);
                return;
            }
            var stars = tasks.Where(task => task.Starred).ToArray();
            if (stars.Length > 0)
            {
                rows.Add(Heading($"starred:{section}", L(state, "Starred tasks", "星标任务"), stars.Length));
                AddCards(stars);
            }
            var rest = tasks.Where(task => !task.Starred);
            if (scope == "completed")
            {
                AddProjects(rest, section);
                return;
            }
            var groups = rest.GroupBy(task => cycle.Group(task, includeOverdue: year == 0 || plan == Current))
                .OrderBy(group => cycle.Order(group.Key));
            foreach (var group in groups)
            {
                if (plan == All && scope != "period")
                {
                    string? subtitle = null;
                    if (group.Key is Current or Next && cycle.Start(group.Key) is { } start)
                        subtitle = FullRange(start, cycle.Shift(start, 1));
                    rows.Add(Heading($"week:{section}:{group.Key}", PeriodTitle(state, cycle, group.Key), group.Count(), subtitle: subtitle));
                }
                AddProjects(group, $"{section}:{group.Key}");
            }
        }

        void AddProjects(IEnumerable<TaskItem> tasks, string section)
        {
            if (scope.StartsWith("project:", StringComparison.Ordinal))
            {
                AddCards(tasks);
                return;
            }
            var grouped = tasks.GroupBy(task => task.Project).ToDictionary(group => group.Key);
            foreach (var id in data.Projects.Keys.Concat(grouped.Keys.Where(id => !data.Projects.ContainsKey(id))))
            {
                if (!grouped.TryGetValue(id, out var projectTasks)) continue;
                var project = data.Projects.GetValueOrDefault(id);
                rows.Add(Heading($"project:{section}:{id}", project is null ? L(state, "No project", "未关联项目") : Text(project, "name"),
                    projectTasks.Count(), project is null ? null : Text(project, "colorHex"),
                    project is not null && Flag(project, "isArchived") ? L(state, "Archived", "已归档") : null));
                AddCards(projectTasks);
            }
        }
    }

    public static IReadOnlyList<WorkspacePeriod> Periods(JsonObject ledger, WorkspaceState state, bool includeDropTargets = false)
    {
        var scope = NormalizeScope(state.Scope);
        if (!ShowPeriods(scope)) return [];
        var data = new Ledger(ledger);
        var cycle = new Cycle(state);
        var detailed = state.CycleTabStyle == "detailed";
        var tasks = InScope(data, scope, cycle).Where(task => !detailed || task.Year == state.Year);
        var counts = new Dictionary<string, int> { [All] = 0 };
        if (!detailed || cycle.OverlapsYear(cycle.CurrentStart, state.Year)) counts[Current] = 0;
        if (detailed)
        {
            var prior = cycle.Shift(cycle.CurrentStart, -1);
            if (cycle.OverlapsYear(prior, state.Year)) counts[Key(prior)] = 0;
            if (cycle.OverlapsYear(cycle.NextStart, state.Year)) counts[Next] = 0;
        }
        foreach (var task in tasks)
        {
            var key = cycle.Group(task, includeOverdue: !detailed);
            var matches = data.Matches(task, state.Search);
            if (!detailed && ((task.Completed && key != Current) || (!matches && !includeDropTargets))) continue;
            var count = !task.Completed && matches ? 1 : 0;
            counts[key] = counts.GetValueOrDefault(key) + count;
            counts[All] += count;
            if (detailed && counts.ContainsKey(Current) && key != Current && cycle.Includes(task, Current))
                counts[Current] += count;
        }
        if (state.Plan != All && (state.Plan == Unscheduled ||
            (cycle.Start(state.Plan) is { } selected && (!detailed || cycle.OverlapsYear(selected, state.Year)))))
            counts.TryAdd(state.Plan, 0);
        if (includeDropTargets)
        {
            if (!detailed || cycle.OverlapsYear(cycle.NextStart, state.Year)) counts.TryAdd(Next, 0);
            counts.TryAdd(Unscheduled, 0);
        }
        return counts.OrderBy(entry => cycle.Order(entry.Key))
            .Select(entry => new WorkspacePeriod(entry.Key, PeriodTitle(state, cycle, entry.Key, detailed), entry.Value)).ToArray();
    }

    public static IReadOnlyList<WorkspaceYear> Years(JsonObject ledger, WorkspaceState state)
    {
        var cycle = new Cycle(state);
        var data = new Ledger(ledger);
        var counts = new Dictionary<int, int> { [cycle.Today.Year] = 0 };
        counts.TryAdd(InclusiveEnd(cycle.Shift(cycle.NextStart, 1)).Year, 0);
        if (state.Year is >= 1 and <= 9999) counts.TryAdd(state.Year, 0);
        foreach (var task in InScope(data, NormalizeScope(state.Scope), cycle))
            if (task.Year > 0) counts[task.Year] = counts.GetValueOrDefault(task.Year) + (task.Completed ? 0 : 1);
        return counts.OrderByDescending(entry => entry.Key).Select(entry => new WorkspaceYear(entry.Key, entry.Value)).ToArray();
    }

    public static IReadOnlyDictionary<string, WorkspaceCount> SidebarCounts(JsonObject ledger, WorkspaceState state)
    {
        var data = new Ledger(ledger);
        var cycle = new Cycle(state);
        var counts = new Dictionary<string, WorkspaceCount>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in data.Tasks.Values.Where(task => !task.Completed))
        {
            var current = cycle.Includes(task, Current);
            if (task.Project.Length > 0)
            {
                Add($"project:{task.Project}", current);
                if (!data.ActiveProject(task)) continue;
            }
            Add(All, current);
            if (current) Add("period", true);
            if (task.Starred) Add("starred", current);
            if (task.Due is { } due)
            {
                if (due < cycle.Today) Add("overdue", current);
                else if (due < cycle.Today.AddDays(8)) Add("upcoming", current);
            }
            if (task.Reminder <= cycle.Now) Add("reminders", current);
            foreach (var tag in task.Tags.Distinct()) Add($"tag:{tag}", current);
        }
        return counts;

        void Add(string scope, bool current)
        {
            var value = counts.GetValueOrDefault(scope) ?? new WorkspaceCount(0, 0);
            counts[scope] = new WorkspaceCount(value.Total + 1, value.Current + (current ? 1 : 0));
        }
    }

    public static double? PlanDate(WorkspaceState state, string plan)
    {
        var cycle = new Cycle(state);
        DateOnly? date = plan switch
        {
            Current => cycle.Today,
            Next => cycle.Shift(cycle.Today, 1),
            _ => Parse(plan)
        };
        if (date is null) return null;
        if (state.CycleTabStyle == "detailed" && state.Year is >= 1 and <= 9999 && cycle.Start(plan) is { } start && cycle.OverlapsYear(start, state.Year))
        {
            if (date.Value.Year < state.Year) date = new DateOnly(state.Year, 1, 1);
            if (date.Value.Year > state.Year) date = new DateOnly(state.Year, 12, 31);
        }
        var midnight = date.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
        return (new DateTimeOffset(midnight).ToUniversalTime() - CocoaEpoch).TotalSeconds;
    }

    public static string PeriodFor(WorkspaceState state, JsonObject task, bool includeOverdue = true) =>
        new Cycle(state).Group(new TaskItem(task), includeOverdue);

    private static string EffectivePlan(WorkspaceState state, string scope) => scope == "period" ? Current : ShowPeriods(scope) ? state.Plan : All;
    private static bool ShowPeriods(string scope) => scope == All || scope.StartsWith("project:", StringComparison.Ordinal) || scope.StartsWith("tag:", StringComparison.Ordinal);
    private static bool TimeSensitive(string scope) => scope is "upcoming" or "overdue" or "reminders" or "starred";
    private static bool Chinese(WorkspaceState state) => state.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    private static string L(WorkspaceState state, string en, string zh) => Chinese(state) ? zh : en;

    private static string NormalizeScope(string scope)
    {
        var separator = scope.IndexOf(':');
        return separator < 0 ? scope : scope[..(separator + 1)] + scope[(separator + 1)..].ToUpperInvariant();
    }

    private static IEnumerable<TaskItem> InScope(Ledger data, string scope, Cycle cycle)
    {
        var tasks = data.Tasks.Values;
        if (scope == "completed") return tasks.Where(task => task.Completed);
        if (scope.StartsWith("project:", StringComparison.Ordinal)) return tasks.Where(task => task.Project == scope[8..]);
        var active = tasks.Where(data.ActiveProject);
        if (scope.StartsWith("tag:", StringComparison.Ordinal)) return active.Where(task => task.Tags.Contains(scope[4..]));
        return scope switch
        {
            "period" => active.Where(task => cycle.Includes(task, Current)),
            "starred" => active.Where(task => task.Starred),
            "upcoming" => active.Where(task => !task.Completed && task.Due >= cycle.Today && task.Due < cycle.Today.AddDays(8)),
            "overdue" => active.Where(task => !task.Completed && task.Due < cycle.Today),
            "reminders" => active.Where(task => !task.Completed && task.Reminder <= cycle.Now),
            _ => active
        };
    }

    private static TaskItem[] Pending(IEnumerable<TaskItem> tasks, string scope)
    {
        var sorted = tasks.OrderByDescending(task => task.Starred);
        return (scope switch
        {
            "upcoming" or "overdue" => sorted.ThenBy(task => task.Due ?? DateOnly.MaxValue),
            "reminders" => sorted.ThenBy(task => task.Reminder ?? DateTimeOffset.MaxValue),
            _ => sorted.ThenBy(task => task.Planned ?? DateOnly.MaxValue).ThenBy(task => task.Due ?? DateOnly.MaxValue)
        }).ThenBy(task => task.CreatedAt).ThenBy(task => task.Id, StringComparer.Ordinal).ToArray();
    }

    private static TaskItem[] Completed(IEnumerable<TaskItem> tasks) => tasks.OrderByDescending(task => task.Starred)
        .ThenByDescending(task => task.CompletedAt).ThenByDescending(task => task.Id, StringComparer.Ordinal).ToArray();

    private static bool IsForward(WorkspaceState state, Ledger data, Cycle cycle, string scope, string plan, int year, string axis)
    {
        if (axis == "Y")
        {
            List<string> scopes = [All, "period", "starred", "upcoming", "overdue", "reminders", "completed"];
            scopes.AddRange(data.Projects.Keys.Select(id => $"project:{id}"));
            scopes.AddRange(data.Tags.Keys.Select(id => $"tag:{id}"));
            return scopes.IndexOf(scope) >= scopes.IndexOf(state.LastScope ?? All);
        }
        return year != state.LastYear ? year > state.LastYear : cycle.Order(plan) >= cycle.Order(state.LastPlan ?? All);
    }

    private static JsonObject Heading(string id, string title, int count, string? color = null, string? subtitle = null, string kind = "heading") => new()
    {
        ["id"] = id, ["kind"] = kind, ["title"] = title, ["count"] = count, ["color"] = color, ["subtitle"] = subtitle
    };

    private static string PeriodTitle(WorkspaceState state, Cycle cycle, string key, bool detailed = false)
    {
        var title = key switch
        {
            All => L(state, "All", "全部"),
            Current => cycle.Weekly ? L(state, "This week", "本周") : L(state, "This cycle", "本周期"),
            Next => cycle.Weekly ? L(state, "Next week", "下周") : L(state, "Next cycle", "下周期"),
            Unscheduled => L(state, "Unscheduled", "未安排"),
            _ => ""
        };
        if (detailed && cycle.Start(key) is { } start)
        {
            if (start == cycle.Shift(cycle.CurrentStart, -1))
                title = cycle.Weekly ? L(state, "Last week", "上周") : L(state, "Last cycle", "上周期");
            var end = InclusiveEnd(cycle.Shift(start, 1));
            var format = Chinese(state) ? "M月d日" : "M/d";
            var first = start.ToString(format, CultureInfo.InvariantCulture);
            var last = end.ToString(format, CultureInfo.InvariantCulture);
            var range = state.CycleDateStyle switch { "start" => first, "end" => last, _ => start == end ? first : $"{first}–{last}" };
            return title.Length == 0 ? range : $"{title} {range}";
        }
        return title.Length == 0 && cycle.Start(key) is { } date ? FullRange(date, cycle.Shift(date, 1)) : title;
    }

    private static string FullRange(DateOnly start, DateOnly end) => $"{DayText(start)} — {DayText(InclusiveEnd(end))}";
    private static DateOnly InclusiveEnd(DateOnly end) => end is { DayNumber: > 0 } && end != DateOnly.MaxValue ? end.AddDays(-1) : end;
    private static string DayText(DateOnly date) => date.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
    private static string Key(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly? Parse(string text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static JsonObject Card(Ledger data, TaskItem task, WorkspaceState state, Cycle cycle, string scope, bool draft)
    {
        var raw = task.Value;
        var project = data.Projects.GetValueOrDefault(task.Project);
        var tags = new JsonArray(task.Tags.Where(data.Tags.ContainsKey).Select(id => (JsonNode?)new JsonObject
        {
            ["id"] = id, ["title"] = Text(data.Tags[id], "name"), ["color"] = Text(data.Tags[id], "colorHex")
        }).ToArray());
        var steps = new JsonArray(Objects(raw, "subtasks").Select(step => (JsonNode?)new JsonObject
        {
            ["id"] = ID(step), ["title"] = Text(step, "title"), ["completed"] = Date(step, "completedAt") is not null
        }).ToArray());
        var attachments = new JsonArray(Objects(raw, "attachments").Select(file => (JsonNode?)new JsonObject
        {
            ["id"] = ID(file), ["title"] = Text(file, "name"), ["size"] = SizeText(Number(file, "size") ?? 0, state)
        }).ToArray());
        var dates = new JsonArray();
        if (task.CompletedAt is { } completed)
            dates.Add(DateRow("completionDate", L(state, "Completion date", "完成日期") + " " + DayText(LocalDay(completed)), "check"));
        if (task.Reminder is { } reminder)
            dates.Add(DateRow("reminder", L(state, "Reminder", "提醒日期") + " " + ReminderText(reminder, state), "reminder"));
        if (raw["repeatRule"] is JsonObject repeat)
            dates.Add(DateRow("recurrence", RepeatText(repeat, state), "recurrence"));
        if (task.Due is { } due)
            dates.Add(DateRow("due", L(state, "Deadline", "截止日期") + " " + DayText(due), "due", !task.Completed && due < cycle.Today));
        var next = data.Tasks.GetValueOrDefault(ID(raw, "nextTaskID"));
        var planned = task.Planned;
        var byCycle = Text(raw, "planGranularity") == "week";
        var plan = planned is null ? PeriodTitle(state, cycle, Unscheduled)
            : task.Completed ? (byCycle ? (cycle.Weekly ? L(state, "By week", "按周") : L(state, "By cycle", "按周期")) : L(state, "Specific date", "具体日期"))
            : planned < cycle.NextStart ? PeriodTitle(state, cycle, Current)
            : planned < cycle.Shift(cycle.NextStart, 1) ? PeriodTitle(state, cycle, Next)
            : planned < cycle.Shift(cycle.NextStart, 2) ? (cycle.Weekly ? L(state, "Week after next", "下下周") : L(state, "Cycle after next", "下下周期"))
            : L(state, "Later", "后续");

        return new JsonObject
        {
            ["id"] = task.Id, ["title"] = Text(raw, "title"), ["details"] = Text(raw, "details"), ["notes"] = Text(raw, "notes"),
            ["completed"] = task.Completed, ["starred"] = task.Starred, ["plan"] = plan,
            ["planOverdue"] = !task.Completed && planned is { } day && (byCycle ? cycle.Shift(cycle.RangeStart(day), 1) <= cycle.Today : day < cycle.Today),
            ["tags"] = tags, ["steps"] = steps, ["attachments"] = attachments, ["dates"] = dates,
            ["draft"] = draft, ["isHistory"] = task.Completed || scope == "completed",
            ["projectColor"] = project is null ? null : Text(project, "colorHex"),
            ["projectName"] = project is not null && (task.Starred || TimeSensitive(scope)) && !scope.StartsWith("project:", StringComparison.Ordinal)
                ? Text(project, "name") : null,
            ["nextTaskID"] = next?.Id,
            ["nextTaskTitle"] = next?.Due is { } nextDue ? L(state, "Next recurring task", "下一次任务") + " · " + DayText(nextDue) : null,
            ["completedThroughAPI"] = task.Completed && Text(raw, "completionSource").Equals("api", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static JsonObject DateRow(string field, string title, string icon, bool overdue = false) => new()
    {
        ["field"] = field, ["title"] = title, ["icon"] = icon, ["overdue"] = overdue
    };

    private static string ReminderText(DateTimeOffset date, WorkspaceState state)
    {
        var local = date.LocalDateTime;
        var culture = CultureInfo.GetCultureInfo(Chinese(state) ? "zh-CN" : "en-US");
        var time = state.TimeFormat switch { "12" => "h:mm tt", "24" => "HH:mm", _ => CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern };
        return local.ToString($"yyyy/MM/dd {time}", culture);
    }

    private static string RepeatText(JsonObject rule, WorkspaceState state)
    {
        var every = Number(rule, "every") ?? 1;
        var unit = Text(rule, "unit");
        if (Chinese(state))
        {
            var name = unit switch { "day" => "天", "week" => "周", "year" => "年", _ => "个月" };
            return $"{(Text(rule, "basis") == "completion" ? "完成后" : "按计划")}每 {every:G} {name}";
        }
        return $"Every {every:G} {unit}{(every == 1 ? "" : "s")} {(Text(rule, "basis") == "completion" ? "after completion" : "on schedule")}";
    }

    private static string SizeText(double bytes, WorkspaceState state) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1_000_000_000:0.#} GB",
        >= 1_000_000 => $"{bytes / 1_000_000:0.#} MB",
        >= 1_000 => $"{bytes / 1_000:0.#} KB",
        _ => $"{bytes:0} " + L(state, "bytes", "字节")
    };

    private static IEnumerable<JsonObject> Objects(JsonObject owner, string key) => (owner[key] as JsonArray)?.OfType<JsonObject>() ?? [];
    private static string Text(JsonObject? owner, string key) => owner?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    private static string ID(JsonObject? owner, string key = "id") => Text(owner, key).ToUpperInvariant();
    private static bool Flag(JsonObject owner, string key) => owner[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static double? Number(JsonObject owner, string key)
    {
        if (owner[key] is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number) && double.IsFinite(number)) return number;
        if (value.TryGetValue<long>(out var large)) return large;
        return value.TryGetValue<int>(out var small) ? small : null;
    }

    private static DateTimeOffset? Date(JsonObject owner, string key) => DateFrom(CocoaEpoch, Number(owner, key));

    private static DateTimeOffset? DateFrom(DateTimeOffset epoch, double? seconds)
    {
        return seconds is { } value && value > (DateTimeOffset.MinValue - epoch).TotalSeconds + 86_400
            && value < (DateTimeOffset.MaxValue - epoch).TotalSeconds - 86_400 ? epoch.AddSeconds(value) : null;
    }

    private static DateOnly LocalDay(DateTimeOffset date) => DateOnly.FromDateTime(date.LocalDateTime);
    private static DateOnly? LocalDay(DateTimeOffset? date) => date is { } value ? LocalDay(value) : null;

    private sealed class TaskItem(JsonObject value)
    {
        public JsonObject Value { get; } = value;
        public string Id { get; } = ID(value);
        public string Project { get; } = ID(value, "projectID");
        public string[] Tags { get; } = (value["tagIDs"] as JsonArray)?.OfType<JsonValue>()
            .Select(tag => tag.TryGetValue<string>(out var text) ? text.ToUpperInvariant() : "").Where(id => id.Length > 0).ToArray() ?? [];
        public DateTimeOffset? CreatedAt { get; } = Date(value, "createdAt");
        public DateTimeOffset? CompletedAt { get; } = Date(value, "completedAt");
        public DateTimeOffset? Reminder { get; } = Date(value, "reminderAt");
        public DateOnly? Planned { get; } = LocalDay(Date(value, "plannedAt"));
        public DateOnly? Due { get; } = LocalDay(Date(value, "dueAt"));
        public bool Starred { get; } = Flag(value, "isStarred");
        public bool Completed => CompletedAt is not null;
        public DateOnly? GroupDate => LocalDay(CompletedAt) ?? Planned;
        public int Year => (GroupDate ?? LocalDay(CreatedAt))?.Year ?? 0;
    }

    private sealed class Ledger
    {
        public Dictionary<string, JsonObject> Projects { get; }
        public Dictionary<string, JsonObject> Tags { get; }
        public Dictionary<string, TaskItem> Tasks { get; }

        public Ledger(JsonObject value)
        {
            Projects = Index(value, "projects");
            Tags = Index(value, "tags");
            Tasks = Index(value, "tasks").ToDictionary(entry => entry.Key, entry => new TaskItem(entry.Value));
        }

        private static Dictionary<string, JsonObject> Index(JsonObject value, string key)
        {
            var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var entry in Objects(value, key))
                if (ID(entry) is { Length: > 0 } id) result.TryAdd(id, entry);
            return result;
        }

        public bool ActiveProject(TaskItem task) => task.Project.Length == 0 ||
            (Projects.TryGetValue(task.Project, out var project) && !Flag(project, "isArchived"));

        public bool Matches(TaskItem task, string search)
        {
            var query = search.Trim();
            return query.Length == 0 || Has(Text(task.Value, "title")) || Has(Text(task.Value, "details")) || Has(Text(task.Value, "notes"))
                || Has(Text(Projects.GetValueOrDefault(task.Project), "name"))
                || task.Tags.Any(tag => Has(Text(Tags.GetValueOrDefault(tag), "name")))
                || Objects(task.Value, "subtasks").Any(step => Has(Text(step, "title")))
                || Objects(task.Value, "attachments").Any(file => Has(Text(file, "name")));

            bool Has(string value) => CultureInfo.CurrentCulture.CompareInfo.IndexOf(value, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
        }
    }

    private sealed class Cycle
    {
        private readonly int days;
        private readonly int firstWeekday;
        private readonly bool month;
        private readonly DateOnly anchor;
        public DateTimeOffset Now { get; }
        public DateOnly Today { get; }
        public DateOnly CurrentStart { get; }
        public DateOnly NextStart { get; }
        public bool Weekly => !month && days == 7;

        public Cycle(WorkspaceState state)
        {
            Now = state.ReferenceTime ?? DateTimeOffset.Now;
            Today = LocalDay(Now);
            days = state.CycleDays is >= 1 and <= 365 ? state.CycleDays : 7;
            firstWeekday = state.WeekStart is >= 1 and <= 7 ? state.WeekStart : 2;
            month = state.CycleUnit == "month";
            var fixedAnchor = LocalDay((state.CycleAnchor == 0 ? null : DateFrom(DateTimeOffset.UnixEpoch, state.CycleAnchor)) ?? CocoaEpoch);
            anchor = days is 7 or 14 or 21 or 28 ? StartOfWeek(fixedAnchor) : fixedAnchor;
            CurrentStart = RangeStart(Today);
            NextStart = Shift(CurrentStart, 1);
        }

        public DateOnly Shift(DateOnly date, int periods)
        {
            if (!month) return AddDays(date, periods * days);
            var monthNumber = (date.Year - 1) * 12 + date.Month - 1 + periods;
            if (monthNumber < 0) return DateOnly.MinValue;
            if (monthNumber >= 9999 * 12) return DateOnly.MaxValue;
            return date.AddMonths(periods);
        }

        public DateOnly RangeStart(DateOnly date)
        {
            if (month) return new DateOnly(date.Year, date.Month, 1);
            if (Weekly) return StartOfWeek(date);
            return AddDays(date, -Modulo(date.DayNumber - anchor.DayNumber, days));
        }

        public DateOnly? Start(string key) => key switch { Current => CurrentStart, Next => NextStart, _ => Parse(key) };

        public int Order(string key) => key == All ? -1 : Start(key)?.DayNumber ?? int.MaxValue;

        public bool OverlapsYear(DateOnly start, int year) => start.Year <= year && InclusiveEnd(Shift(start, 1)).Year >= year;

        public bool Includes(TaskItem task, string key)
        {
            if (key == All) return true;
            if (key == Unscheduled) return task.GroupDate is null;
            if (task.GroupDate is not { } date || Start(key) is not { } start) return false;
            if (key == Current && !task.Completed) return date < NextStart;
            return date >= start && date <= InclusiveEnd(Shift(start, 1));
        }

        public string Group(TaskItem task, bool includeOverdue)
        {
            if (task.GroupDate is not { } date) return Unscheduled;
            var start = RangeStart(date);
            if (start == CurrentStart || (includeOverdue && start < CurrentStart && !task.Completed)) return Current;
            return start == NextStart ? Next : Key(start);
        }

        private static DateOnly AddDays(DateOnly date, int number) => DateOnly.FromDayNumber(Math.Clamp(date.DayNumber + number, 0, DateOnly.MaxValue.DayNumber));
        private DateOnly StartOfWeek(DateOnly date) => AddDays(date, -Modulo((int)date.DayOfWeek + 1 - firstWeekday, 7));
        private static int Modulo(int number, int divisor) => (number % divisor + divisor) % divisor;
    }
}
