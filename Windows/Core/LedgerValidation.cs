using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeekStride;

public sealed partial class LedgerStore
{
    private sealed record AttachmentRecord(Guid Id, string Name, string StoredName, long Size);

    private static IOException Invalid(string message) => new(message);

    private static JsonArray RequireArray(JsonObject owner, string key) =>
        owner[key] as JsonArray ?? throw Invalid($"The ledger field {key} must be an array.");

    private static IEnumerable<JsonObject> Objects(JsonArray array)
    {
        foreach (var item in array)
            yield return item as JsonObject ?? throw Invalid("The ledger contains an invalid record.");
    }

    private static string RequireText(JsonNode? node, string key, bool allowBlank = false)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) ||
            text is null || !allowBlank && string.IsNullOrWhiteSpace(text))
            throw Invalid($"The ledger field {key} must contain text.");
        return text;
    }

    private static Guid RequireId(JsonNode? node) =>
        Guid.TryParseExact(RequireText(node, "ID"), "D", out var id)
            ? id : throw Invalid("The ledger contains an invalid ID.");

    private static Guid? OptionalId(JsonObject owner, string key) =>
        owner[key] is { } node ? RequireId(node) : null;

    private static void RequireBoolean(JsonNode? node, string key)
    {
        if (node is not JsonValue value || !value.TryGetValue<bool>(out _))
            throw Invalid($"The ledger field {key} must be true or false.");
    }

    private static long RequireInteger(JsonNode? node, string key)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number))
                return number;
            if (value.TryGetValue<int>(out var smallNumber))
                return smallNumber;
        }
        throw Invalid($"The ledger field {key} must be an integer.");
    }

    internal static DateTimeOffset RequireDate(JsonNode? node, string key) => DecodeDate(DateSeconds(node, key));

    private static double DateSeconds(JsonNode? node, string key)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var date))
                return date;
            if (value.GetValueKind() == JsonValueKind.Number &&
                double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out date))
                return date;
        }
        throw Invalid($"The ledger field {key} must be a date.");
    }

    private static DateTimeOffset? OptionalDate(JsonObject owner, string key) =>
        owner[key] is { } node ? RequireDate(node, key) : null;

    private static JsonObject TaskById(JsonObject ledger, string taskId)
    {
        var id = RequireId(JsonValue.Create(taskId));
        return Objects(RequireArray(ledger, "tasks")).FirstOrDefault(task => RequireId(task["id"]) == id)
            ?? throw Invalid("The task no longer exists.");
    }

    private static string CheckAttachmentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(character => char.IsControl(character) || "<>:\"/\\|?*".Contains(character)))
            throw Invalid("The ledger contains an unsafe attachment name.");

        var basename = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (basename is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            basename.Length == 4 && (basename.StartsWith("COM") || basename.StartsWith("LPT")) &&
            "0123456789¹²³".Contains(basename[3]))
            throw Invalid("The ledger contains a reserved attachment name.");
        return name;
    }

    private static Dictionary<string, AttachmentRecord> Attachments(JsonObject ledger)
    {
        var files = new Dictionary<string, AttachmentRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in Objects(RequireArray(ledger, "tasks")))
        {
            var ids = new HashSet<Guid>();
            foreach (var item in Objects(RequireArray(task, "attachments")))
            {
                var attachment = new AttachmentRecord(
                    RequireId(item["id"]),
                    RequireText(item["name"], "attachment name", allowBlank: true),
                    CheckAttachmentName(RequireText(item["storedName"], "attachment storage name")),
                    RequireInteger(item["size"], "attachment size"));
                if (attachment.Name.Length == 0 || attachment.Size < 0 || !ids.Add(attachment.Id) ||
                    files.TryGetValue(attachment.StoredName, out var existing) && existing != attachment)
                    throw Invalid("The ledger contains conflicting attachment records.");
                files[attachment.StoredName] = attachment;
            }
        }
        return files;
    }

    private static HashSet<Guid> ValidateNamesAndColors(JsonArray records)
    {
        var ids = new HashSet<Guid>();
        foreach (var item in Objects(records))
        {
            if (!ids.Add(RequireId(item["id"])))
                throw Invalid("The ledger contains duplicate IDs.");
            RequireText(item["name"], "name");
            var color = RequireText(item["colorHex"], "color");
            if (color.StartsWith('#'))
                color = color[1..];
            if (color.Length != 6 || !color.All(char.IsAsciiHexDigit))
                throw Invalid("The ledger contains an invalid color.");
        }
        return ids;
    }

    private static void ValidateSteps(JsonArray steps, HashSet<Guid> ids, DateTimeOffset tomorrow)
    {
        foreach (var step in Objects(steps))
        {
            if (!ids.Add(RequireId(step["id"])))
                throw Invalid("The ledger contains duplicate step IDs.");
            RequireText(step["title"], "step title");
            if (OptionalDate(step, "completedAt") >= tomorrow)
                throw Invalid("A step completion date is after today.");
        }
    }

    private static void Validate(JsonObject ledger)
    {
        var schemaVersion = RequireInteger(ledger["schemaVersion"], "schema version");
        if (schemaVersion is not (1 or 2 or 3))
            throw Invalid("This ledger version is unsupported.");
        var projects = RequireArray(ledger, "projects");
        var projectIds = ValidateNamesAndColors(projects);
        HashSet<Guid> tagIds = ledger.ContainsKey("tags") ? ValidateNamesAndColors(RequireArray(ledger, "tags")) : [];
        foreach (var project in Objects(projects))
        {
            RequireBoolean(project["isArchived"], "isArchived");
            if (schemaVersion == 1 && (project["members"] is JsonArray { Count: > 0 } || project["logEntries"] is JsonArray { Count: > 0 }))
                throw Invalid("Project logs require ledger version 2.");
            ValidateProjectLog(project, schemaVersion);
        }

        var tasks = RequireArray(ledger, "tasks");
        var taskIds = new HashSet<Guid>();
        var stepIds = new HashSet<Guid>();
        var successors = new Dictionary<Guid, Guid>();
        var tomorrow = LocalDate(DateTime.Now.Date.AddDays(1));
        foreach (var task in Objects(tasks))
        {
            var id = RequireId(task["id"]);
            if (!taskIds.Add(id))
                throw Invalid("The ledger contains duplicate task IDs.");
            if (OptionalId(task, "projectID") is { } project && !projectIds.Contains(project))
                throw Invalid("A task refers to an unknown project.");
            if (task.ContainsKey("tagIDs"))
            {
                var assigned = new HashSet<Guid>();
                foreach (var tag in RequireArray(task, "tagIDs").Select(RequireId))
                    if (!tagIds.Contains(tag) || !assigned.Add(tag))
                        throw Invalid("A task refers to an unknown or duplicate tag.");
            }
            if (task.ContainsKey("isStarred"))
                RequireBoolean(task["isStarred"], "isStarred");

            RequireText(task["title"], "task title");
            RequireText(task["details"], "details", allowBlank: true);
            RequireText(task["notes"], "notes", allowBlank: true);
            RequireDate(task["createdAt"], "createdAt");
            RequireDate(task["updatedAt"], "updatedAt");
            var completed = OptionalDate(task, "completedAt");
            var due = OptionalDate(task, "dueAt");
            var planned = OptionalDate(task, "plannedAt");
            OptionalDate(task, "reminderAt");
            OptionalId(task, "seriesID");
            if (completed >= tomorrow)
                throw Invalid("A task completion date is after today.");
            if (task["completionSource"] is { } source)
                RequireText(source, "completion source", allowBlank: true);
            if (task["planGranularity"] is { } granularity &&
                (planned is null || RequireText(granularity, "plan granularity") is not ("day" or "week")))
                throw Invalid("A task has an invalid plan.");

            if (task["repeatRule"] is { } rule && ReadRule(rule).Basis == "schedule" && due is null)
                throw Invalid("A fixed recurrence needs a due date.");
            if (task["scheduleAnchor"] is { } anchor)
                ReadAnchor(anchor);
            if (OptionalId(task, "nextTaskID") is { } next)
            {
                if (completed is null || next == id)
                    throw Invalid("A task has an invalid recurrence link.");
                successors.Add(id, next);
            }

            ValidateSteps(RequireArray(task, "subtasks"), stepIds, tomorrow);
            if (task["completionSubtaskSnapshot"] is not null)
                ValidateSteps(RequireArray(task, "completionSubtaskSnapshot"), [], tomorrow);
        }
        ValidateSuccessors(successors, taskIds);
        Attachments(ledger);
    }

    private static void ValidateSuccessors(Dictionary<Guid, Guid> successors, HashSet<Guid> taskIds)
    {
        var visited = new HashSet<Guid>();
        foreach (var first in successors.Keys)
        {
            var path = new HashSet<Guid>();
            var current = first;
            while (!visited.Contains(current) && successors.TryGetValue(current, out var next))
            {
                if (!path.Add(current) || !taskIds.Contains(next))
                    throw Invalid("A task has an invalid recurrence link.");
                current = next;
            }
            visited.UnionWith(path);
        }
    }
}
