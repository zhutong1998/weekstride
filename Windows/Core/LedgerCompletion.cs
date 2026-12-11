using System.Text.Json.Nodes;

namespace WeekStride;

public sealed partial class LedgerStore
{
    private sealed record RepeatRule(int Every, string Unit, string Basis);
    private sealed record ScheduleAnchor(DateTimeOffset Date, int Occurrence, RepeatRule Rule);

    public void ToggleCompletion(string taskId) => Update(ledger =>
    {
        var task = TaskById(ledger, taskId);
        if (task["completedAt"] is null)
            Complete(ledger, task, DateTimeOffset.Now, (JsonArray)RequireArray(task, "subtasks").DeepClone());
        else
            Reopen(ledger, task);
    });

    public void ToggleSubtask(string taskId, string stepId) => Update(ledger =>
    {
        var task = TaskById(ledger, taskId);
        if (task["completedAt"] is not null)
            throw Invalid("Reopen the task before changing its completed steps.");
        var id = RequireId(JsonValue.Create(stepId));
        var steps = RequireArray(task, "subtasks");
        var step = Objects(steps).FirstOrDefault(item => RequireId(item["id"]) == id)
            ?? throw Invalid("The step no longer exists.");
        var now = DateTimeOffset.Now;
        task["updatedAt"] = EncodeDate(now);
        if (step["completedAt"] is not null)
        {
            step.Remove("completedAt");
            return;
        }
        var snapshot = (JsonArray)steps.DeepClone();
        step["completedAt"] = EncodeDate(now);
        var dates = Objects(steps).Select(item => OptionalDate(item, "completedAt")).ToArray();
        if (dates.All(date => date.HasValue))
            Complete(ledger, task, dates.Max()!.Value, snapshot);
    });

    public void DeleteTask(string taskId) => Update(ledger =>
    {
        var task = TaskById(ledger, taskId);
        var tasks = RequireArray(ledger, "tasks");
        if (task["nextTaskID"] is { } next)
        {
            var successor = TaskById(ledger, RequireText(next, "nextTaskID"));
            if (successor["scheduleAnchor"] is null && RecoverAnchor(tasks, successor) is { } anchor)
                successor["scheduleAnchor"] = WriteAnchor(anchor, successor["repeatRule"]!);
        }
        var id = RequireId(task["id"]);
        tasks.Remove(task);
        foreach (var previous in Objects(tasks).Where(item => OptionalId(item, "nextTaskID") == id))
            previous.Remove("nextTaskID");
        // A recurring task or a prior backup can still refer to its attachment bytes.
    });

    private static void Complete(JsonObject ledger, JsonObject task, DateTimeOffset date, JsonArray snapshot)
    {
        task["completionSubtaskSnapshot"] = snapshot;
        task["completedAt"] = EncodeDate(date);
        task["completionSource"] = "interface";
        task["updatedAt"] = EncodeDate(DateTimeOffset.Now);
        var steps = RequireArray(task, "subtasks");
        foreach (var step in Objects(steps).Where(step => step["completedAt"] is null))
            step["completedAt"] = EncodeDate(date);

        if (task["repeatRule"] is not { } ruleNode)
            return;
        var tasks = RequireArray(ledger, "tasks");
        var rule = ReadRule(ruleNode);
        var previousDue = OptionalDate(task, "dueAt");
        var anchor = RecoverAnchor(tasks, task);
        var baseDate = rule.Basis == "completion" ? LocalDate(date.LocalDateTime.Date) : anchor?.Date ?? previousDue ?? date;
        var occurrence = (anchor?.Occurrence ?? 0) + 1;
        var due = AddIntervals(baseDate, rule, occurrence);
        var reminder = NextReminder(previousDue, OptionalDate(task, "reminderAt"), due, date);
        var series = (task["seriesID"] ?? task["id"])!.DeepClone();
        var now = EncodeDate(DateTimeOffset.Now);
        var successor = new JsonObject
        {
            ["id"] = NewId(),
            ["createdAt"] = now,
            ["updatedAt"] = now,
            ["seriesID"] = series,
            ["dueAt"] = EncodeDate(due),
            ["subtasks"] = new JsonArray(Objects(steps).Select(ResetStep).ToArray()),
        };
        foreach (var field in new[] { "title", "details", "notes", "attachments", "projectID", "tagIDs", "isStarred", "repeatRule" })
            if (task[field] is { } value)
                successor[field] = value.DeepClone();
        if (rule.Basis == "schedule")
            successor["scheduleAnchor"] = WriteAnchor(new(baseDate, occurrence, rule), ruleNode);
        if (reminder is { } nextReminder)
            successor["reminderAt"] = EncodeDate(nextReminder);
        task["seriesID"] = series.DeepClone();
        task["nextTaskID"] = successor["id"]!.DeepClone();
        tasks.Add(successor);
    }

    private static JsonObject ResetStep(JsonObject former)
    {
        var step = (JsonObject)former.DeepClone();
        step["id"] = NewId();
        step.Remove("completedAt");
        return step;
    }

    private static void Reopen(JsonObject ledger, JsonObject task)
    {
        var tasks = RequireArray(ledger, "tasks");
        var steps = RequireArray(task, "subtasks");
        JsonObject? successor = null;
        if (task["nextTaskID"] is { } next)
        {
            successor = TaskById(ledger, RequireText(next, "nextTaskID"));
            if (!JsonNode.DeepEquals(successor["createdAt"], successor["updatedAt"]) ||
                successor["completedAt"] is not null || successor["nextTaskID"] is not null ||
                Objects(RequireArray(successor, "subtasks")).Any(step => step["completedAt"] is not null))
                throw Invalid("The next recurrence has already been edited or started. Reopening would delete that work.");
        }
        if (task["completionSubtaskSnapshot"] is not JsonArray && steps.Count != 0)
            throw Invalid("This task has no saved step history to restore.");
        Dictionary<Guid, JsonObject> snapshot = task["completionSubtaskSnapshot"] is JsonArray history
            ? Objects(history).ToDictionary(step => RequireId(step["id"])) : [];
        foreach (var step in Objects(steps))
        {
            var id = RequireId(step["id"]);
            if (snapshot.TryGetValue(id, out var previous) && previous["completedAt"] is { } completed)
                step["completedAt"] = completed.DeepClone();
            else
                step.Remove("completedAt");
        }
        task.Remove("completedAt");
        task.Remove("completionSource");
        task.Remove("completionSubtaskSnapshot");
        task.Remove("nextTaskID");
        task["updatedAt"] = EncodeDate(DateTimeOffset.Now);
        if (successor is not null)
            tasks.Remove(successor);
    }

    private static ScheduleAnchor? RecoverAnchor(JsonArray tasks, JsonObject task)
    {
        if (task["repeatRule"] is not { } ruleNode ||
            OptionalDate(task, "dueAt") is not { } due)
            return null;
        var rule = ReadRule(ruleNode);
        if (rule.Basis != "schedule")
            return null;

        var reset = new ScheduleAnchor(due, 0, rule);
        var current = task;
        var preceding = Objects(tasks)
            .Where(item => item["nextTaskID"] is not null && item["repeatRule"] is { } node && ReadRule(node) == rule)
            .ToLookup(item => RequireId(item["nextTaskID"]));
        var hops = 0;
        while (true)
        {
            if (current["scheduleAnchor"] is { } saved)
            {
                var anchor = ReadAnchor(saved);
                var candidate = anchor with { Occurrence = anchor.Occurrence + hops };
                return anchor.Rule == rule && IsSameDue(candidate, due) ? candidate : reset;
            }
            var predecessor = preceding[RequireId(current["id"])].FirstOrDefault();
            if (predecessor is null)
                break;
            current = predecessor;
            hops++;
        }
        if (OptionalDate(current, "dueAt") is { } original)
        {
            var candidate = new ScheduleAnchor(original, hops, rule);
            if (IsSameDue(candidate, due))
                return candidate;
        }
        return reset;
    }

    private static bool IsSameDue(ScheduleAnchor anchor, DateTimeOffset due)
    {
        try
        {
            return Math.Abs((AddIntervals(anchor.Date, anchor.Rule, anchor.Occurrence) - due).TotalMilliseconds) < 1;
        }
        catch (Exception error) when (error is ArgumentOutOfRangeException or IOException)
        {
            return false;
        }
    }

    private static JsonObject WriteAnchor(ScheduleAnchor anchor, JsonNode rule) => new()
    {
        ["date"] = EncodeDate(anchor.Date),
        ["occurrence"] = anchor.Occurrence,
        ["rule"] = rule.DeepClone(),
    };

    private static ScheduleAnchor ReadAnchor(JsonNode value)
    {
        var anchor = value as JsonObject ?? throw Invalid("The schedule anchor is invalid.");
        var date = RequireDate(anchor["date"], "schedule anchor date");
        var occurrence = RequireInteger(anchor["occurrence"], "schedule anchor occurrence");
        var rule = ReadRule(anchor["rule"]);
        if (occurrence is < 0 or > 1_000_000 || rule.Basis != "schedule")
            throw Invalid("The schedule anchor is invalid.");
        return new(date, (int)occurrence, rule);
    }

    private static RepeatRule ReadRule(JsonNode? value)
    {
        var rule = value as JsonObject ?? throw Invalid("The recurrence rule is invalid.");
        var every = RequireInteger(rule["every"], "repeat interval");
        var unit = RequireText(rule["unit"], "repeat unit");
        var basis = RequireText(rule["basis"], "repeat basis");
        if (every is < 1 or > 10_000 || unit is not ("day" or "week" or "month" or "year") ||
            basis is not ("completion" or "schedule"))
            throw Invalid("The recurrence rule is invalid.");
        return new((int)every, unit, basis);
    }

    private static DateTimeOffset AddIntervals(DateTimeOffset date, RepeatRule rule, int occurrence)
    {
        if (occurrence == 0)
            return date;
        var amount = (long)rule.Every * occurrence;
        if (amount > int.MaxValue)
            throw Invalid("The next recurrence falls outside the supported date range.");
        var local = date.LocalDateTime;
        return LocalDate(rule.Unit switch
        {
            "month" => local.AddMonths((int)amount),
            "year" => local.AddYears((int)amount),
            "week" => local.AddDays(amount * 7),
            _ => local.AddDays(amount),
        });
    }

    private static DateTimeOffset? NextReminder(DateTimeOffset? previousDue, DateTimeOffset? previousReminder,
        DateTimeOffset due, DateTimeOffset completed)
    {
        if (previousReminder is not { } reminder)
            return null;
        var local = reminder.LocalDateTime;
        var time = new TimeSpan(local.Hour, local.Minute, local.Second);
        var offset = previousDue is { } oldDue ? (local.Date - oldDue.LocalDateTime.Date).Days : 0;
        var result = LocalDate(due.LocalDateTime.Date.AddDays(offset).Add(time));
        if (result > completed)
            return result;
        var today = LocalDate(completed.LocalDateTime.Date.Add(time));
        return today > completed ? today : LocalDate(completed.LocalDateTime.Date.AddDays(1).Add(time));
    }

    private static DateTimeOffset LocalDate(DateTime wallTime)
    {
        var zone = TimeZoneInfo.Local;
        wallTime = DateTime.SpecifyKind(wallTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wallTime))
        {
            var before = zone.GetUtcOffset(wallTime.AddDays(-1));
            var after = zone.GetUtcOffset(wallTime.AddDays(1));
            wallTime = wallTime.Add(after - before);
        }
        // Pick the first instance when clocks turn back.
        var offset = zone.IsAmbiguousTime(wallTime) ? zone.GetAmbiguousTimeOffsets(wallTime).Max() : zone.GetUtcOffset(wallTime);
        return new DateTimeOffset(wallTime, offset);
    }
}
