using System.Text;
using System.Text.Json.Nodes;

namespace WeekStride;

public sealed partial class LedgerStore
{
    public void UpdateProjectLog(string projectID, JsonObject command)
    {
        var projectId = RequireId(JsonValue.Create(projectID));
        Update(ledger =>
        {
            var project = Objects(RequireArray(ledger, "projects")).FirstOrDefault(item => RequireId(item["id"]) == projectId)
                ?? throw Invalid("The project no longer exists.");
            var action = RequireText(command["action"], "action");
            var key = action switch
            {
                "saveMember" or "deleteMember" => "members",
                "saveEntry" or "deleteEntry" => "logEntries",
                _ => throw Invalid("Unknown project log action.")
            };
            var records = project[key] as JsonArray ?? new JsonArray();
            if (action is "deleteMember" or "deleteEntry")
            {
                var id = RequireId(command[action == "deleteMember" ? "memberID" : "entryID"]);
                var record = Objects(records).FirstOrDefault(item => RequireId(item["id"]) == id)
                    ?? throw Invalid("The record no longer exists.");
                if (command["expected"] is not null)
                    CheckOriginal(record, command["expected"], action == "deleteMember");
                if (action == "deleteMember" && project["logEntries"] is JsonArray entries &&
                    Objects(entries).Any(entry => LogMemberIDs(entry).Contains(id)))
                    throw Invalid("This role is still used by a project log entry.");
                records.Remove(record);
                return;
            }

            var input = command[action == "saveMember" ? "member" : "entry"] as JsonObject
                ?? throw Invalid("Record data is missing.");
            var updatedID = OptionalId(input, "id");
            if (updatedID is null && command["expected"] is not null)
                throw Invalid("The record ID is missing.");
            var recordID = updatedID?.ToString("D").ToUpperInvariant() ?? NewId();
            var replacement = new JsonObject { ["id"] = recordID };
            if (action == "saveMember")
                replacement["name"] = RequireText(input["name"], "role name").Trim();
            else
            {
                replacement["memberIDs"] = new JsonArray(LogMemberIDs(input)
                    .Select(id => (JsonNode?)JsonValue.Create(id?.ToString("D").ToUpperInvariant() ?? "self")).ToArray());
                replacement["body"] = RequireText(input["body"], "log body");
                replacement["steps"] = LogLines(input, "steps");
                if (StepTimes(input).Length > 0)
                    replacement["stepRecordedAt"] = input["stepRecordedAt"]!.DeepClone();
                replacement["links"] = LogLines(input, "links");
                replacement["endedAt"] = input["endedAt"]?.DeepClone();
                if (input["startedAt"] is { } start) replacement["startedAt"] = start.DeepClone();
            }

            if (updatedID is { } existing)
            {
                var record = Objects(records).FirstOrDefault(item => RequireId(item["id"]) == existing)
                    ?? throw Invalid("The record no longer exists.");
                CheckOriginal(record, command["expected"], action == "saveMember");
                records[records.IndexOf(record)] = replacement;
            }
            else records.Add(replacement);
            if (records.Parent is null) project[key] = records;
            var minimum = replacement["stepRecordedAt"] is null ? 2 : 3;
            if (RequireInteger(ledger["schemaVersion"], "schema version") < minimum)
                ledger["schemaVersion"] = minimum;
        });
    }

    private static void CheckOriginal(JsonObject record, JsonNode? expected, bool member)
    {
        if (expected is not JsonObject original || !MatchesOriginal(record, original, member))
            throw Invalid("This record has changed. Copy any edits and reopen the record before trying again.");
    }

    // WebView can omit a null optional value or serialize the same timestamp with different digits.
    private static bool MatchesOriginal(JsonObject record, JsonObject original, bool member)
    {
        if (RequireId(record["id"]) != RequireId(original["id"])) return false;
        if (member) return JsonNode.DeepEquals(record["name"], original["name"]);
        return LogMemberIDs(record).SequenceEqual(LogMemberIDs(original))
            && JsonNode.DeepEquals(record["body"], original["body"])
            && JsonNode.DeepEquals(record["steps"], original["steps"])
            && StepTimes(record).SequenceEqual(StepTimes(original))
            && JsonNode.DeepEquals(record["links"], original["links"])
            && Start(record) == Start(original)
            && DateSeconds(record["endedAt"], "endedAt") == DateSeconds(original["endedAt"], "endedAt");

        static double? Start(JsonObject item) => item["startedAt"] is { } value ? DateSeconds(value, "startedAt") : null;
    }

    // The built-in "Me" role has no project UUID. Keep it distinct even from Guid.Empty.
    private static IEnumerable<Guid?> LogMemberIDs(JsonObject entry)
    {
        var ids = RequireArray(entry, "memberIDs");
        if (ids.Count == 0) throw Invalid("Select at least one role.");
        foreach (var value in ids)
        {
            var text = RequireText(value, "role ID");
            if (text == "self") yield return null;
            else if (text.Length == 36 && Guid.TryParseExact(text, "D", out var id)) yield return id;
            else throw Invalid("The entry contains an invalid role ID.");
        }
    }

    private static JsonArray LogLines(JsonObject input, string key) =>
        new(RequireArray(input, key).Select(value => (JsonNode?)JsonValue.Create(RequireText(value, key).Trim())).ToArray());

    public static bool IsProjectLogLink(string link)
    {
        if (Encoding.UTF8.GetByteCount(link) > 2048 || link.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') ||
            !Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            return false;
        var authority = link[(link.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/', '?', '#')[0];
        return !authority.Contains('@');
    }

    // The optional dates align with steps, including empty slots between recorded dates.
    // Treat an all-null list like a missing field without losing validation of its length.
    private static double?[] StepTimes(JsonObject entry)
    {
        if (entry["stepRecordedAt"] is null) return [];
        var dates = RequireArray(entry, "stepRecordedAt");
        if (dates.Count != RequireArray(entry, "steps").Count)
            throw Invalid("Each step must have a matching recorded time or null.");
        if (dates.All(date => date is null)) return [];
        return dates.Select(date => date is null ? (double?)null : DateSeconds(date, "stepRecordedAt")).ToArray();
    }

    private static void ValidateProjectLog(JsonObject project, long schemaVersion)
    {
        var members = new HashSet<Guid>();
        if (project["members"] is not null)
            foreach (var member in Objects(RequireArray(project, "members")))
            {
                if (!members.Add(RequireId(member["id"]))) throw Invalid("Duplicate project role.");
                CheckLogText(member["name"], "role name", 120);
            }

        if (project["logEntries"] is null) return;
        var ids = new HashSet<Guid>();
        foreach (var entry in Objects(RequireArray(project, "logEntries")))
        {
            if (!ids.Add(RequireId(entry["id"]))) throw Invalid("Duplicate project log entry.");
            var assigned = new HashSet<Guid?>();
            foreach (var role in LogMemberIDs(entry))
            {
                if (!assigned.Add(role)) throw Invalid("A role cannot appear twice in a project log entry.");
                if (role is { } member && !members.Contains(member))
                    throw Invalid("The selected role is not in this project.");
            }
            CheckLogText(entry["body"], "log body", 40_000);
            var start = OptionalDate(entry, "startedAt");
            var end = RequireDate(entry["endedAt"], "endedAt");
            if (start > end) throw Invalid("The start time must be at or before the end time.");
            var steps = RequireArray(entry, "steps");
            var links = RequireArray(entry, "links");
            if (steps.Count > 100 || links.Count > 30) throw Invalid("The record has too many steps or links.");
            foreach (var step in steps) CheckLogText(step, "log step", 1000);
            var dates = StepTimes(entry);
            if (entry["stepRecordedAt"] is not null && schemaVersion < 3)
                throw Invalid("Step recording times require ledger version 3.");
            foreach (var date in dates)
                if (date.HasValue) DecodeDate(date.Value);
            foreach (var link in links)
                if (!IsProjectLogLink(RequireText(link, "log link"))) throw Invalid("Log links must use HTTP or HTTPS.");
        }
    }

    private static void CheckLogText(JsonNode? value, string key, int limit)
    {
        if (Encoding.UTF8.GetByteCount(RequireText(value, key)) > limit)
            throw Invalid($"The {key} is too long.");
    }
}
