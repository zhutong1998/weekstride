using System.Text.Json.Nodes;
using WeekStride;

var testDirectory = Directory.CreateTempSubdirectory("weekstride-core-tests-").FullName;
try
{
    TestBackupRoundTrip(testDirectory);
    TestCompletion(testDirectory);
    TestProjectLog(testDirectory);
    Console.WriteLine("WeekStride storage, Mac backup compatibility, recurrence and project log checks passed.");
}
finally
{
    Directory.Delete(testDirectory, recursive: true);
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
