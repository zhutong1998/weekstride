using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using WeekStride;

var testDirectory = Directory.CreateTempSubdirectory("weekstride-core-tests-").FullName;
try
{
    TestBackupRoundTrip(testDirectory);
    TestCompletion(testDirectory);
    TestProjectLog(testDirectory);
    TestDailyLog(testDirectory);
    Console.WriteLine("WeekStride storage, Mac backup compatibility, recurrence, daily log and report checks passed.");
}
finally
{
    Directory.Delete(testDirectory, recursive: true);
}

static void TestDailyLog(string root)
{
    var store = new LedgerStore(Path.Combine(root, "daily"));
    var projectID = LedgerStore.NewId();
    store.Update(ledger => ledger["projects"]!.AsArray().Add(new JsonObject
    {
        ["id"] = projectID, ["name"] = "研发 & QA", ["isArchived"] = false, ["colorHex"] = "3478F6"
    }));
    var day = new DateOnly(2026, 12, 14);
    var midnight = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
    double At(int seconds) => LedgerStore.EncodeDate(midnight.AddSeconds(seconds));
    void Save(JsonObject entry) => store.UpdateProjectLog(projectID,
        new JsonObject { ["action"] = "saveEntry", ["entry"] = entry });
    JsonObject Entry(string body, int seconds) => new()
    {
        ["body"] = body, ["memberIDs"] = new JsonArray("self"), ["endedAt"] = At(seconds),
        ["steps"] = new JsonArray("First step", "Second\nstep"), ["links"] = new JsonArray()
    };
    var plain = Entry("Last second", 86_399);
    plain["stepRecordedAt"] = new JsonArray(null, null);
    Save(plain);
    var v2 = store.Read();
    Expect(v2["schemaVersion"]!.GetValue<int>() == 2 && v2["projects"]![0]!["logEntries"]![0]!["stepRecordedAt"] is null,
        "all-null step dates keep v2 and are omitted");
    var oldBackup = Path.Combine(root, "untimed.workledgerbackup");
    store.ExportBackup(oldBackup);
    foreach (var invalid in new[] { new JsonArray(), new JsonArray(null, "today"), new JsonArray(null, 1e20) })
    {
        var bad = Entry("Invalid", 0);
        bad["stepRecordedAt"] = invalid;
        ExpectFailure(() => Save(bad), "invalid step timestamp or number of dates");
    }
    Expect(JsonNode.DeepEquals(store.Read(), v2), "rejected times keep the previous ledger");

    const string link = "https://example.org/?a=1&b=2";
    var text = new string('=', 32_766) + "🙂 & <first>\n" + new string('\n', 260) + "end";
    var timed = Entry(text, 0);
    timed["stepRecordedAt"] = new JsonArray(null, At(-60));
    timed["links"] = new JsonArray(JsonValue.Create(link));
    Save(timed);
    Save(Entry("Exclude yesterday", -1));
    Save(Entry("Exclude tomorrow", 86_400));
    ExpectFailure(() => store.Update(ledger => ledger["schemaVersion"] = 2), "v2 cannot represent step times");
    var backup = Path.Combine(root, "timed.workledgerbackup");
    store.ExportBackup(backup);
    var restored = new LedgerStore(Path.Combine(root, "daily-restored"));
    restored.RestoreBackup(backup);
    var saved = restored.Read();
    var project = saved["projects"]![0]!.AsObject();
    var record = project["logEntries"]![1]!;
    Expect(saved["schemaVersion"]!.GetValue<int>() == 3 &&
        JsonNode.DeepEquals(record["stepRecordedAt"], timed["stepRecordedAt"]), "backup preserves optional step times");

    byte[] Export(string format)
    {
        using var stream = new MemoryStream();
        ProjectLogExport.Write(stream, project, day, day, format, chinese: format != "docx");
        return stream.ToArray();
    }
    Dictionary<string, XDocument> Parts(string format)
    {
        using var archive = new ZipArchive(new MemoryStream(Export(format)), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(part => part.FullName, part => XDocument.Load(part.Open()));
    }
    var txt = Encoding.UTF8.GetString(Export("txt"));
    Expect(txt.Contains("研发 & QA · 项目日结记录") && !txt.Contains("Exclude") &&
        txt.IndexOf(text, StringComparison.Ordinal) >= 0 && txt.IndexOf("Last second", StringComparison.Ordinal) > text.Length &&
        txt.Contains("记录时间  2026-12-13 23:59:00") && txt.Contains(link), "local inclusive range and chronological text");
    var doc = Parts("docx");
    var body = doc["word/document.xml"].Root!.Value;
    Expect(body.Contains("Project daily log") && body.Contains("Recorded at  2026-12-13 23:59:00") &&
        !body.Contains("Exclude") && doc["word/_rels/document.xml.rels"].Root!.Elements().Single().Attribute("Target")!.Value == link,
        "Word report includes step dates and valid hyperlinks");
    var workbook = Parts("xlsx");
    XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    var rows = workbook["xl/worksheets/sheet1.xml"].Descendants(ns + "row").Skip(1);
    var cells = rows.SelectMany(row => row.Elements(ns + "c"));
    var content = cells.Where(c => c.Attribute("r")!.Value.StartsWith('F'));
    var steps = workbook["xl/worksheets/sheet2.xml"].Descendants(ns + "row").Skip(1).ToArray();
    Expect(cells.All(c => (string?)c.Attribute("t") == "inlineStr" && c.Value.Length <= 32_767) &&
        string.Concat(content.Select(c => c.Value)) == text + "Last second" &&
        steps.Length == 4 && steps[0].Elements().Last().Value == "" && steps[1].Elements().Last().Value == "2026-12-13 23:59:00",
        "Excel preserves long text as inert strings and keeps times aligned on the steps sheet");
    ExpectFailure(() => Export("csv"), "unknown format");
    ExpectFailure(() => ProjectLogExport.Write(Stream.Null, project, day.AddDays(1), day, "txt", false), "reversed export dates");

    var edit = new JsonObject { ["action"] = "saveEntry", ["expected"] = record.DeepClone(), ["entry"] = record.DeepClone() };
    edit["entry"]!.AsObject().Remove("stepRecordedAt");
    restored.UpdateProjectLog(projectID, edit);
    ExpectFailure(() => restored.UpdateProjectLog(projectID, edit), "changing only step recording times invalidates a stale editor");
    Expect(restored.Read()["schemaVersion"]!.GetValue<int>() == 3, "clearing last step date keeps v3");
    restored.RestoreBackup(oldBackup);
    Expect(restored.Read()["schemaVersion"]!.GetValue<int>() == 3, "restoring v2 backup keeps v3");
}

static void TestProjectLog(string root)
{
    var store = new LedgerStore(Path.Combine(root, "project-log-source"));
    var projectID = LedgerStore.NewId();
    store.Update(ledger => ledger["projects"]!.AsArray().Add(new JsonObject
    {
        ["id"] = projectID, ["name"] = "Example site", ["colorHex"] = "3478F6", ["isArchived"] = false
    }));
    var legacy = Path.Combine(root, "legacy.workledgerbackup");
    store.ExportBackup(legacy);
    store.UpdateProjectLog(projectID, new JsonObject
    {
        ["action"] = "saveMember", ["member"] = new JsonObject { ["name"] = " 开发 " }
    });
    var member = store.Read()["projects"]![0]!["members"]![0]!;
    var memberID = member["id"]!.GetValue<string>();
    Expect(member["name"]!.GetValue<string>() == "开发", "member normalization");
    store.UpdateProjectLog(projectID, new JsonObject
    {
        ["action"] = "saveMember", ["member"] = new JsonObject { ["name"] = "QA" }
    });
    var qaID = store.Read()["projects"]![0]!["members"]![1]!["id"]!.GetValue<string>();
    var log = new JsonObject
    {
        ["memberIDs"] = new JsonArray("self", memberID.ToLowerInvariant(), qaID),
        ["body"] = "Reviewed the change.\nDocumented follow-up work.",
        ["steps"] = new JsonArray(JsonValue.Create("Review the change")),
        ["links"] = new JsonArray(JsonValue.Create("https://github.com/example/project/pull/1")),
        ["endedAt"] = 800_000_000d
    };
    var save = new JsonObject { ["action"] = "saveEntry", ["entry"] = log };
    store.UpdateProjectLog(projectID, save);
    var saved = store.Read();
    var entry = saved["projects"]![0]!["logEntries"]![0]!;
    Expect(JsonNode.DeepEquals(entry["memberIDs"], new JsonArray("self", memberID, qaID)) &&
        !entry.AsObject().ContainsKey("memberID"), "self and multiple roles share an entry in the selected order");
    TestProjectLogView(saved, projectID, memberID);
    Expect(saved["schemaVersion"]!.GetValue<int>() == 2, "version gate protects project log data from older WeekStride");
    ExpectFailure(() => store.Update(ledger => ledger["schemaVersion"] = 1), "cannot write project logs in version 1");
    log.Remove("memberIDs");
    ExpectFailure(() => store.UpdateProjectLog(projectID, save), "missing entry roles");
    foreach (var invalid in new[]
    {
        new JsonArray(), new JsonArray("self", "self"), new JsonArray(memberID, memberID.ToLowerInvariant()),
        new JsonArray("all"), new JsonArray("self", LedgerStore.NewId()), new JsonArray("self", null)
    })
    {
        log["memberIDs"] = invalid;
        ExpectFailure(() => store.UpdateProjectLog(projectID, save), "empty, duplicate, unknown or invalid entry roles");
    }
    log["memberIDs"] = new JsonArray("self");
    log["startedAt"] = 800_000_001d;
    ExpectFailure(() => store.UpdateProjectLog(projectID, save), "reversed project log dates");
    log.Remove("startedAt");
    log["links"]![0] = "file:///etc/hosts";
    ExpectFailure(() => store.UpdateProjectLog(projectID, save), "unsafe project log URL");
    ExpectFailure(() => store.UpdateProjectLog(projectID, new JsonObject
    {
        ["action"] = "deleteMember", ["memberID"] = qaID
    }), "deleting a role in the last position of a shared entry");
    Expect(JsonNode.DeepEquals(saved, store.Read()), "rejected journal writes preserve data");
    var backup = Path.Combine(root, "project-log.workledgerbackup");
    store.ExportBackup(backup);
    var restored = new LedgerStore(Path.Combine(root, "project-log-restored"));
    restored.RestoreBackup(backup);
    Expect(JsonNode.DeepEquals(saved, restored.Read()), "project log and member backup round trip");
    restored.RestoreBackup(legacy);
    var reloaded = new LedgerStore(restored.DirectoryPath).Read();
    Expect(reloaded["schemaVersion"]!.GetValue<int>() == 2 && reloaded["projects"]![0]!["logEntries"] is null,
        "restoring a v1 backup replaces project content while preserving v2 on disk");

    var secondWriter = new LedgerStore(store.DirectoryPath);
    var rename = new JsonObject
    {
        ["action"] = "saveMember", ["expected"] = member.DeepClone(),
        ["member"] = new JsonObject { ["id"] = memberID, ["name"] = "Review lead" }
    };
    secondWriter.UpdateProjectLog(projectID, rename);
    rename["member"]!["name"] = "Reviewer";
    ExpectFailure(() => store.UpdateProjectLog(projectID, rename), "stale role rename rejected");
    Expect(store.Read()["projects"]![0]!["members"]![0]!["name"]!.GetValue<string>() == "Review lead",
        "stale edit cannot overwrite a newer role name");

    var edit = new JsonObject { ["action"] = "saveEntry", ["entry"] = entry.DeepClone() };
    edit["entry"]!["body"] = "Approval received";
    ExpectFailure(() => store.UpdateProjectLog(projectID, edit), "editing without an original snapshot");
    edit["expected"] = entry.DeepClone();
    edit["expected"]!["startedAt"] = null;
    edit["expected"]!["endedAt"] = JsonNode.Parse("8.0e8");
    secondWriter.UpdateProjectLog(projectID, edit);
    edit["entry"]!["body"] = "Local draft";
    ExpectFailure(() => store.UpdateProjectLog(projectID, edit), "stale project log edit rejected");
    Expect(store.Read()["projects"]![0]!["logEntries"]![0]!["body"]!.GetValue<string>() == "Approval received"
        && edit["entry"]!["body"]!.GetValue<string>() == "Local draft", "preserves both newer record and draft");

    edit["expected"] = store.Read()["projects"]![0]!["logEntries"]![0]!.DeepClone();
    edit["entry"]!["body"] = "Approval received";
    edit["entry"]!["memberIDs"] = new JsonArray("self");
    store.UpdateProjectLog(projectID, edit);
    ExpectFailure(() => store.UpdateProjectLog(projectID, edit), "stale edit after only assigned roles changed");
    ExpectFailure(() => store.UpdateProjectLog(projectID, new JsonObject
    {
        ["action"] = "deleteMember", ["memberID"] = memberID, ["expected"] = member.DeepClone()
    }), "stale role removal rejected");
    ExpectFailure(() => store.UpdateProjectLog(projectID, new JsonObject
    {
        ["action"] = "deleteEntry", ["entryID"] = entry["id"]!.DeepClone(), ["expected"] = entry.DeepClone()
    }), "stale log removal rejected");
    store.UpdateProjectLog(projectID, new JsonObject { ["action"] = "deleteMember", ["memberID"] = memberID });
    store.UpdateProjectLog(projectID, new JsonObject { ["action"] = "deleteMember", ["memberID"] = qaID });
    store.UpdateProjectLog(projectID, new JsonObject { ["action"] = "deleteEntry", ["entryID"] = entry["id"]!.DeepClone() });
    Expect(store.Read()["schemaVersion"]!.GetValue<int>() == 2, "deleting the last project log keeps v2");
    ExpectFailure(() => store.UpdateProjectLog(projectID, edit), "a stale edit cannot recreate a deleted entry");
}

static void TestProjectLogView(JsonObject ledger, string projectID, string memberID)
{
    var state = new WorkspaceState { Search = "task query" };
    JsonNode? Page() => WorkspaceProjection.Build(ledger, state)["page"]!["projectLog"];
    Expect(Page() is null, "non-project scopes have no project toolbar");
    state.Scope = "project:" + projectID;
    var tasks = Page()!;
    Expect(!tasks["showing"]!.GetValue<bool>() && tasks["horizontal"]!.GetValue<bool>() &&
        tasks["logEntries"]!.AsArray().Count == 0, "projects open on tasks with a horizontal log by default");
    state.ShowingProjectLog = true;
    state.ProjectLogHorizontal = false;
    state.ProjectLogMemberID = memberID;
    state.ProjectLogSearch = "review";
    var log = Page()!;
    Expect(log["firstWeekday"]!.GetValue<int>() == state.WeekStart, "export presets match workspace week start");
    Expect(log["showing"]!.GetValue<bool>() && !log["horizontal"]!.GetValue<bool>() &&
        log["memberID"]!.GetValue<string>() == memberID && log["search"]!.GetValue<string>() == "review" &&
        log["members"]!.AsArray().Count == 2 && log["logEntries"]!.AsArray().Count == 1 &&
        log["logEntries"]![0]!["memberIDs"]!.AsArray().Count == 3, "log view projection includes all roles");
    log["logEntries"]!.AsArray().Clear();
    state.Scope = "all";
    Expect(Page() is null && !state.ShowingProjectLog && state.ProjectLogMemberID == "all" &&
        state.ProjectLogSearch == "" && state.Search == "task query" && !state.ProjectLogHorizontal,
        "scope changes reset log filters independently of task search and layout");
    Expect(ledger["projects"]![0]!["logEntries"]!.AsArray().Count == 1, "log views never mutate the ledger");
}

static void TestBackupRoundTrip(string root)
{
    var sourcePath = Path.Combine(root, "source");
    var store = new LedgerStore(sourcePath);
    var task = NewTask();
    var id = task["id"]!.GetValue<string>();
    var file = Path.Combine(root, "附件.txt");
    File.WriteAllText(file, "WeekStride");
    store.AddAttachments(id, [file], task);
    store.Update(ledger =>
    {
        ledger.Remove("tags");
        ledger["futureField"] = new JsonObject { ["preserve"] = true };
    });

    var backup = Path.Combine(root, "transfer.workledgerbackup");
    store.ExportBackup(backup);
    var written = JsonNode.Parse(File.ReadAllText(Path.Combine(backup, "data.json")))!;
    var attachment = written["tasks"]![0]!["attachments"]![0]!;
    var name = attachment["storedName"]!.GetValue<string>();
    Expect(attachment["name"]!.GetValue<string>() == "附件.txt", "Unicode filename");
    Expect(File.ReadAllText(Path.Combine(backup, "attachments", name)) == "WeekStride", "backup bytes");
    Expect(!written.AsObject().ContainsKey("tags"), "legacy schema");

    var destination = new LedgerStore(Path.Combine(root, "destination"));
    destination.RestoreBackup(backup);
    Expect(JsonNode.DeepEquals(store.Read(), destination.Read()), "ledger round trip");
    Expect(File.ReadAllText(destination.AttachmentPath(name)) == "WeekStride", "restored bytes");
    Expect(written["futureField"]!["preserve"]!.GetValue<bool>(), "unknown field preservation");

    var incomingFile = Path.Combine(backup, "attachments", name);
    var installedFile = destination.AttachmentPath(name);
    File.WriteAllText(incomingFile, "bad");
    ExpectFailure(() => destination.RestoreBackup(backup), "corrupt backup rejected");
    Expect(JsonNode.DeepEquals(store.Read(), destination.Read()), "ledger preserved after rejected import");
    Expect(File.ReadAllText(destination.AttachmentPath(name)) == "WeekStride", "attachment preserved after rejected import");
    File.WriteAllText(incomingFile, "Weekstride");
    ExpectFailure(() => destination.RestoreBackup(backup), "same-size content conflict rejected");
    File.WriteAllText(incomingFile, "WeekStride");
    File.WriteAllText(installedFile, "bad");
    destination.RestoreBackup(backup);
    Expect(File.ReadAllText(installedFile) == "WeekStride", "valid backup repairs an incomplete attachment");
    var rescue = Directory.GetDirectories(Path.Combine(root, "destination", "Backups"), "*.workledgerrescue").Single();
    Expect(File.ReadAllText(Path.Combine(rescue, "replaced-originals", name)) == "bad", "rescue retains original bytes");
    ExpectFailure(() => destination.AttachmentPath(@"..\outside.txt"), "unsafe attachment path rejected");

    var secondWriter = new LedgerStore(sourcePath);
    store.Update(data => data["oneWriter"] = true);
    secondWriter.Update(data => data["anotherWriter"] = true);
    var merged = new LedgerStore(sourcePath).Read();
    Expect(merged["oneWriter"]!.GetValue<bool>() && merged["anotherWriter"]!.GetValue<bool>(), "sequential multi-instance saves");
    ExpectFailure(() => store.Update(data => data["schemaVersion"] = 99), "invalid write rejected");
    Expect(new LedgerStore(sourcePath).Read()["schemaVersion"]!.GetValue<int>() == 1, "previous disk version preserved");
}

static void TestCompletion(string root)
{
    var store = new LedgerStore(Path.Combine(root, "recurrence"));
    var task = NewTask();
    var taskId = task["id"]!.GetValue<string>();
    var stepId = LedgerStore.NewId();
    var january = new DateTimeOffset(new DateTime(2024, 1, 31, 12, 0, 0, DateTimeKind.Local));
    task["dueAt"] = LedgerStore.EncodeDate(january);
    task["repeatRule"] = new JsonObject { ["every"] = 1, ["unit"] = "month", ["basis"] = "schedule" };
    task["subtasks"] = new JsonArray(new JsonObject { ["id"] = stepId, ["title"] = "Check" });
    store.Update(state => state["tasks"]!.AsArray().Add(task));

    store.ToggleSubtask(taskId, stepId);
    var tasks = store.Read()["tasks"]!.AsArray();
    Expect(tasks[0]!["completedAt"] is not null, "last step completes parent");
    Expect(tasks[1]!["subtasks"]![0]!["completedAt"] is null, "recurrence resets steps");
    Expect(LocalDay(tasks[1]!) == new DateOnly(2024, 2, 29), "month end clips to leap day");
    store.ToggleCompletion(taskId);
    tasks = store.Read()["tasks"]!.AsArray();
    Expect(tasks.Count == 1 && tasks[0]!["subtasks"]![0]!["completedAt"] is null, "reopen restores step and removes untouched successor");

    store.ToggleCompletion(taskId);
    tasks = store.Read()["tasks"]!.AsArray();
    var successorId = tasks[1]!["id"]!.GetValue<string>();
    store.ToggleCompletion(successorId);
    tasks = store.Read()["tasks"]!.AsArray();
    Expect(LocalDay(tasks[2]!) == new DateOnly(2024, 3, 31), "fixed recurrence retains original month end");
    ExpectFailure(() => store.ToggleCompletion(taskId), "reopen preserves a completed successor");

    store.DeleteTask(taskId);
    tasks = store.Read()["tasks"]!.AsArray();
    Expect(tasks.Count == 2 && tasks[0]!["scheduleAnchor"] is not null, "deletion preserves schedule anchor");
}

static DateOnly LocalDay(JsonNode task) =>
    DateOnly.FromDateTime(LedgerStore.DecodeDate(task["dueAt"]!.GetValue<double>()).LocalDateTime);

static JsonObject NewTask()
{
    var now = LedgerStore.EncodeDate(DateTimeOffset.UtcNow);
    return new JsonObject
    {
        ["id"] = LedgerStore.NewId(),
        ["title"] = "A task",
        ["details"] = "",
        ["notes"] = "",
        ["createdAt"] = now,
        ["updatedAt"] = now,
        ["subtasks"] = new JsonArray(),
        ["attachments"] = new JsonArray(),
    };
}

static void Expect(bool condition, string name)
{
    if (!condition)
        throw new Exception("Failed: " + name);
}

static void ExpectFailure(Action action, string name)
{
    try
    {
        action();
    }
    catch (IOException)
    {
        return;
    }
    throw new Exception("Failed: " + name);
}
