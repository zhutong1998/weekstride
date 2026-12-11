using System.Diagnostics;
using System.Text.Json.Nodes;

namespace WeekStride;

internal sealed class WorkspaceActions(LedgerStore store, Form owner, WorkspaceState state)
{
    private readonly Dictionary<string, string> draftFiles = new(StringComparer.OrdinalIgnoreCase);

    public void BeginDraft()
    {
        if (state.Draft is not null) return;
        var now = LedgerStore.EncodeDate(DateTimeOffset.Now);
        var draft = new JsonObject
        {
            ["id"] = LedgerStore.NewId(), ["title"] = "", ["details"] = "", ["notes"] = "",
            ["createdAt"] = now, ["updatedAt"] = now, ["attachments"] = new JsonArray(), ["subtasks"] = new JsonArray()
        };
        if (state.Scope.StartsWith("project:", StringComparison.Ordinal)) draft["projectID"] = state.Scope[8..];
        if (state.Scope.StartsWith("tag:", StringComparison.Ordinal)) draft["tagIDs"] = new JsonArray(JsonValue.Create(state.Scope[4..]));
        if (state.Scope == "starred") draft["isStarred"] = true;
        SetPlan(draft, state.Plan == "all" ? "thisWeek" : state.Plan);
        state.Draft = draft;
    }

    public bool Handle(JsonObject message)
    {
        var type = Text(message, "type");
        if (type is "focus" or "editState" || !Guid.TryParse(Text(message, "taskID"), out var id)) return false;
        var draft = state.Draft is { } candidate && HasId(candidate, id);
        var ledger = store.Read();
        var task = draft ? state.Draft! : Find(Records(ledger, "tasks"), id);
        if (task is null) return false;
        var itemId = Text(message, "itemID");
        var field = Text(message, "field");
        var value = Text(message, "value");
        return type switch
        {
            "draftCommit" when draft => CommitDraft(),
            "edit" when field is "title" or "details" or "notes" => Edit(task, draft, field, value),
            "stepAdd" or "stepEdit" or "stepRemove" or "stepToggle" => ChangeStep(task, draft, type, itemId, value),
            "star" => Change(task, draft, item => item["isStarred"] = item["isStarred"]?.GetValue<bool>() != true),
            "toggle" when !draft => Run(() => store.ToggleCompletion(Text(task, "id"))),
            "delete" => Delete(task, draft),
            "planPreset" when value is "thisWeek" or "nextWeek" or "unscheduled" => Change(task, draft, item => SetPlan(item, value)),
            "dateRemove" when DateKey(field) is { } key && key != "completedAt" => Change(task, draft, item => RemoveDate(item, key)),
            "nativeEditor" => OpenEditor(ledger, task, draft, field, itemId),
            "attachment" => OpenAttachment(task, draft, itemId),
            "navigate" when Guid.TryParse(itemId, out var targetId) && string.Equals(itemId, Text(task, "nextTaskID"), StringComparison.OrdinalIgnoreCase)
                => Navigate(Find(Records(ledger, "tasks"), targetId)),
            _ => false
        };
    }

    public bool DropTask(string taskId, string destination)
    {
        if (!Guid.TryParse(taskId, out var id)) return false;
        var ledger = store.Read();
        var task = Find(Records(ledger, "tasks"), id);
        if (task is null || task["completedAt"] is not null) return false;
        if (destination is "all" or "project:") return Change(task, false, item => item.Remove("projectID"));
        if (destination.StartsWith("plan:", StringComparison.Ordinal))
        {
            var plan = destination[5..];
            if (plan == "all" || plan != "unscheduled" && WorkspaceProjection.PlanDate(state, plan) is null) return false;
            return Change(task, false, item => SetPlan(item, plan));
        }

        var parts = destination.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParse(parts[1], out var destinationId)) return false;
        return parts[0] switch
        {
            "project" when Find(Records(ledger, "projects"), destinationId) is { } project && project["isArchived"]?.GetValue<bool>() != true
                => Change(task, false, item => item["projectID"] = Text(project, "id")),
            "tag" when Find(Records(ledger, "tags"), destinationId) is { } tag
                => Change(task, false, item =>
                {
                    var assigned = Records(item, "tagIDs");
                    if (!assigned.Any(value => Guid.TryParse(value?.GetValue<string>(), out var existing) && existing == destinationId))
                        assigned.Add(Text(tag, "id"));
                    if (assigned.Parent is null) item["tagIDs"] = assigned;
                }),
            _ => false
        };
    }

    public bool ApplyFiles(string taskId, IEnumerable<string> paths)
    {
        var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0 || !Guid.TryParse(taskId, out var id)) return false;
        if (state.Draft is not { } draft || !HasId(draft, id))
            return Run(() => store.AddAttachments(taskId, files));

        var additions = files.Where(path => !draftFiles.ContainsValue(path)).Select(path =>
        {
            var file = new FileInfo(path);
            return (Id: LedgerStore.NewId(), Path: path, file.Name, file.Length);
        }).ToArray();
        foreach (var file in additions)
        {
            draftFiles.Add(file.Id, file.Path);
            Records(draft, "attachments").Add(new JsonObject { ["id"] = file.Id, ["name"] = file.Name, ["size"] = file.Length });
        }
        return additions.Length > 0;
    }

    private bool CommitDraft()
    {
        if (state.Draft is not { } draft || string.IsNullOrWhiteSpace(Text(draft, "title"))) return false;
        var stored = (JsonObject)draft.DeepClone();
        stored["attachments"] = new JsonArray();
        Touch(stored);
        if (draftFiles.Count == 0) store.Update(ledger => Records(ledger, "tasks").Add(stored));
        else store.AddAttachments(Text(stored, "id"), draftFiles.Values, stored);
        if (state.Plan != "all" && !MatchesCurrentPlan(stored))
        {
            if (state.Scope == "period") state.Scope = "all";
            state.Plan = "all";
            state.Year = DateTime.Today.Year;
        }
        state.Draft = null;
        draftFiles.Clear();
        return true;
    }

    private bool MatchesCurrentPlan(JsonObject task) => WorkspaceProjection.PeriodFor(state, task) == state.Plan;

    private bool Edit(JsonObject task, bool draft, string field, string value)
    {
        if (field == "title") value = value.Trim();
        if (!draft && field == "title" && value.Length == 0) return false;
        if (Text(task, field) == value) return false;
        if (draft)
        {
            task[field] = value;
            return false;
        }
        return Change(task, false, item => item[field] = value);
    }

    private bool ChangeStep(JsonObject task, bool draft, string type, string itemId, string value)
    {
        var validId = Guid.TryParse(itemId, out var id);
        if (type == "stepToggle" && !draft && validId)
            return Run(() => store.ToggleSubtask(Text(task, "id"), itemId));
        if (type == "stepAdd" && string.IsNullOrWhiteSpace(value)) return false;
        if (type != "stepAdd" && !validId) return false;
        return Change(task, draft, item =>
        {
            var steps = Records(item, "subtasks");
            var step = validId ? Find(steps, id) : null;
            if (type == "stepAdd" && step is null)
            {
                var newStep = new JsonObject { ["id"] = validId ? id.ToString("D").ToUpperInvariant() : LedgerStore.NewId(), ["title"] = value.Trim() };
                if (item["completedAt"] is { } completion) newStep["completedAt"] = completion.DeepClone();
                steps.Add(newStep);
            }
            else if (step is not null && (type == "stepRemove" || type == "stepEdit" && string.IsNullOrWhiteSpace(value)))
                steps.Remove(step);
            else if (step is not null && type == "stepEdit") step["title"] = value.Trim();
            else if (step is not null && type == "stepToggle")
            {
                if (!step.Remove("completedAt")) step["completedAt"] = LedgerStore.EncodeDate(DateTimeOffset.Now);
            }
        });
    }

    private bool Delete(JsonObject task, bool draft)
    {
        if (draft)
        {
            state.Draft = null;
            draftFiles.Clear();
            return true;
        }
        if (MessageBox.Show(owner, Text(task, "title"), L("Delete task?", "删除任务？"), MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
        return Run(() => store.DeleteTask(Text(task, "id")));
    }

    private bool OpenEditor(JsonObject ledger, JsonObject task, bool draft, string field, string itemId) => field switch
    {
        "tags" => EditTags(ledger, task, draft),
        "attachments" => EditAttachments(task, draft, itemId),
        "recurrence" => EditRecurrence(task, draft),
        "plan" => ChoosePlan(task, draft),
        "planDate" => EditDate(task, draft, "plannedAt", L("Planned date", "计划日期")),
        "reminder" => EditDate(task, draft, "reminderAt", L("Reminder", "提醒日期")),
        "due" => EditDate(task, draft, "dueAt", L("Due date", "截止日期")),
        "completionDate" => EditDate(task, draft, "completedAt", L("Completion date", "完成日期")),
        _ => false
    };

    private bool ChoosePlan(JsonObject task, bool draft)
    {
        var weekly = state.CycleUnit != "month" && state.CycleDays == 7;
        string[] values = ["thisWeek", "nextWeek", "date", "unscheduled"];
        using var choices = Select(
            weekly ? L("This week", "本周") : L("This cycle", "本周期"),
            weekly ? L("Next week", "下周") : L("Next cycle", "下周期"),
            L("Choose date", "选择日期"), L("Unscheduled", "未安排"));
        if (!ShowDialog(L("Plan", "计划"), choices)) return false;
        return values[choices.SelectedIndex] == "date"
            ? EditDate(task, draft, "plannedAt", L("Planned date", "计划日期"))
            : Change(task, draft, item => SetPlan(item, values[choices.SelectedIndex]));
    }

    private bool EditDate(JsonObject task, bool draft, string key, string caption)
    {
        var now = DateTime.Now;
        var value = task[key] is { } date ? LedgerStore.DecodeDate(date.GetValue<double>()).LocalDateTime : now;
        var useTime = key is "reminderAt" or "completedAt";
        using var picker = new DateTimePicker
        {
            Width = 280, Format = DateTimePickerFormat.Long,
            MaxDate = key == "completedAt" ? now.Date : DateTimePicker.MaximumDateTime
        };
        picker.Value = value.Date < picker.MinDate ? picker.MinDate : value.Date > picker.MaxDate ? picker.MaxDate : value.Date;
        using var time = new DateTimePicker
        {
            Width = 128, Format = DateTimePickerFormat.Custom, ShowUpDown = true, Value = value,
            CustomFormat = state.TimeFormat switch { "12" => "h:mm tt", "24" => "HH:mm", _ => System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern }
        };
        using var quick = Select(L("Choose a shortcut", "快捷日期"), L("Today", "今天"), L("Tomorrow", "明天"),
            L("Next week", "下周"), L("Next month", "下个月"));
        quick.SelectedIndexChanged += (_, _) =>
        {
            var next = quick.SelectedIndex switch
            {
                1 => now.Date, 2 => now.Date.AddDays(1), 3 => now.Date.AddDays(7),
                4 => now.Date.AddMonths(1), _ => picker.Value
            };
            picker.Value = next > picker.MaxDate ? picker.MaxDate : next;
        };
        Control[] controls = useTime ? [picker, time, quick] : [picker, quick];
        if (!ShowDialog(caption, controls)) return false;
        var chosen = picker.Value.Date + (useTime ? time.Value.TimeOfDay : TimeSpan.Zero);
        return Change(task, draft, item =>
        {
            item[key] = LocalDate(chosen);
            if (key == "plannedAt") item["planGranularity"] = "day";
            if (key == "dueAt" && Text(item["repeatRule"] as JsonObject, "basis") == "schedule") item.Remove("scheduleAnchor");
        });
    }

    private bool EditRecurrence(JsonObject task, bool draft)
    {
        var rule = task["repeatRule"] as JsonObject;
        string[] units = ["day", "week", "month", "year"];
        using var interval = new NumericUpDown { Minimum = 1, Maximum = 10_000, Width = 110, Value = rule?["every"]?.GetValue<int>() ?? 1 };
        using var unit = Select(L("Days", "天"), L("Weeks", "周"), L("Months", "月"), L("Years", "年"));
        unit.SelectedIndex = rule is null ? 1 : Math.Max(0, Array.IndexOf(units, Text(rule, "unit")));
        using var basis = Select(L("After completion", "按完成日期"), L("Fixed due-date schedule", "按固定截止日期"));
        basis.SelectedIndex = Text(rule, "basis") == "schedule" ? 1 : 0;
        if (!ShowDialog(L("Repeat every", "循环间隔"), interval, unit, basis)) return false;
        if (basis.SelectedIndex == 1 && task["dueAt"] is null)
        {
            MessageBox.Show(owner, L("Add a due date to use a fixed schedule.", "请先添加截止日期，再使用固定周期。"));
            return false;
        }
        return Change(task, draft, item =>
        {
            item["repeatRule"] = new JsonObject
            {
                ["every"] = (int)interval.Value, ["unit"] = units[unit.SelectedIndex],
                ["basis"] = basis.SelectedIndex == 1 ? "schedule" : "completion"
            };
            item.Remove("scheduleAnchor");
        });
    }

    private bool EditTags(JsonObject ledger, JsonObject task, bool draft)
    {
        var tags = Records(ledger, "tags").OfType<JsonObject>().ToArray();
        if (tags.Length == 0)
        {
            MessageBox.Show(owner, L("Create a tag in the sidebar first.", "请先在侧栏创建标签。"));
            return false;
        }
        var assigned = Records(task, "tagIDs").Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var choices = new CheckedListBox { Width = 280, Height = 170, CheckOnClick = true };
        foreach (var tag in tags)
            choices.Items.Add(Text(tag, "name"), assigned.Contains(Text(tag, "id")));
        if (!ShowDialog(L("Task tags", "任务标签"), choices)) return false;
        return Change(task, draft, item => item["tagIDs"] = new JsonArray(
            choices.CheckedIndices.Cast<int>().Select(index => (JsonNode?)JsonValue.Create(Text(tags[index], "id"))).ToArray()));
    }

    private bool EditAttachments(JsonObject task, bool draft, string itemId)
    {
        if (Guid.TryParse(itemId, out var id) && Find(Records(task, "attachments"), id) is { } attachment)
        {
            using var choices = Select(L("Open attachment", "打开附件"), L("Remove attachment", "移除附件"));
            if (!ShowDialog(Text(attachment, "name"), choices)) return false;
            if (choices.SelectedIndex == 0) return OpenAttachment(task, draft, itemId);
            if (draft) draftFiles.Remove(Text(attachment, "id"));
            return Change(task, draft, item =>
            {
                var items = Records(item, "attachments");
                if (Find(items, id) is { } selected) items.Remove(selected);
            });
        }
        using var dialog = new OpenFileDialog { Multiselect = true, CheckFileExists = true, Title = L("Add attachments", "添加附件") };
        return dialog.ShowDialog(owner) == DialogResult.OK && ApplyFiles(Text(task, "id"), dialog.FileNames);
    }

    private bool OpenAttachment(JsonObject task, bool draft, string itemId)
    {
        if (!Guid.TryParse(itemId, out var id) || Find(Records(task, "attachments"), id) is not { } attachment) return false;
        var path = draft ? draftFiles[Text(attachment, "id")] : store.AttachmentPath(Text(attachment, "storedName"));
        if (!File.Exists(path)) throw new IOException(L("The attachment is missing.", "找不到该附件。"));
        var extension = Path.GetExtension(Text(attachment, "name"));
        if (!draft && !Path.HasExtension(path) && extension.Length is > 1 and <= 21 && extension.Skip(1).All(char.IsAsciiLetterOrDigit))
        {
            // Older macOS drafts saved attachment bytes under a bare UUID.
            var previewFolder = Path.Combine(store.DirectoryPath, "opened-attachments");
            Directory.CreateDirectory(previewFolder);
            var previewPath = Path.Combine(previewFolder, id.ToString("N") + extension);
            var source = new FileInfo(path);
            var preview = new FileInfo(previewPath);
            if (!preview.Exists || preview.Length != source.Length || preview.LastWriteTimeUtc != source.LastWriteTimeUtc)
                File.Copy(path, previewPath, overwrite: true);
            path = previewPath;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return false;
    }

    private bool Navigate(JsonObject? target)
    {
        if (target is null) return false;
        state.Search = "";
        state.Scope = target["projectID"] is { } project ? "project:" + project.GetValue<string>() : "all";
        state.Plan = "all";
        var relevantDate = target["completedAt"] ?? target["plannedAt"];
        if (state.CycleTabStyle == "detailed" && relevantDate is not null)
            state.Year = LedgerStore.DecodeDate(relevantDate.GetValue<double>()).LocalDateTime.Year;
        state.Reveal = new JsonObject { ["taskID"] = Text(target, "id"), ["token"] = LedgerStore.NewId(), ["animated"] = true, ["draft"] = false };
        return true;
    }

    private void SetPlan(JsonObject task, string plan)
    {
        if (WorkspaceProjection.PlanDate(state, plan) is { } date)
        {
            task["plannedAt"] = date;
            task["planGranularity"] = "week";
        }
        else
        {
            task.Remove("plannedAt");
            task.Remove("planGranularity");
        }
    }

    private static string? DateKey(string field) => field switch
    {
        "due" => "dueAt", "reminder" => "reminderAt", "recurrence" => "repeatRule", "completionDate" => "completedAt", _ => null
    };

    private static void RemoveDate(JsonObject task, string key)
    {
        task.Remove(key);
        if (key == "dueAt" && Text(task["repeatRule"] as JsonObject, "basis") == "schedule")
        {
            task.Remove("repeatRule");
            task.Remove("scheduleAnchor");
        }
        if (key == "repeatRule") task.Remove("scheduleAnchor");
    }

    private bool Change(JsonObject task, bool draft, Action<JsonObject> mutation)
    {
        if (draft)
        {
            mutation(task);
            return true;
        }
        if (!Guid.TryParse(Text(task, "id"), out var id)) return false;
        var changed = false;
        store.Update(ledger =>
        {
            if (Find(Records(ledger, "tasks"), id) is not { } current) return;
            var previous = current.DeepClone();
            mutation(current);
            if (JsonNode.DeepEquals(previous, current)) return;
            Touch(current);
            changed = true;
        });
        return changed;
    }

    private bool ShowDialog(string title, params Control[] inputs)
    {
        using var dialog = new Form
        {
            Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false
        };
        var stack = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Padding = new Padding(12), Dock = DockStyle.Fill
        };
        stack.Controls.AddRange(inputs);
        var buttons = new FlowLayoutPanel { WrapContents = false, AutoSize = true };
        var ok = new Button { Text = L("OK", "确定"), DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = L("Cancel", "取消"), DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.AddRange([ok, cancel]);
        stack.Controls.Add(buttons);
        dialog.Controls.Add(stack);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        var accepted = dialog.ShowDialog(owner) == DialogResult.OK;
        foreach (var input in inputs) stack.Controls.Remove(input);
        return accepted;
    }

    private static ComboBox Select(params string[] titles)
    {
        var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
        choice.Items.AddRange(titles);
        choice.SelectedIndex = 0;
        return choice;
    }

    private static JsonArray Records(JsonObject item, string key) => item[key] as JsonArray ?? new JsonArray();
    private static JsonObject? Find(JsonArray records, Guid id) => records.OfType<JsonObject>().FirstOrDefault(item => HasId(item, id));
    private static bool HasId(JsonObject item, Guid id) => Guid.TryParse(Text(item, "id"), out var record) && record == id;
    private static string Text(JsonObject? item, string key) => item?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text ?? "" : "";
    private static void Touch(JsonObject item) => item["updatedAt"] = LedgerStore.EncodeDate(DateTimeOffset.Now);
    private static double LocalDate(DateTime date) => LedgerStore.EncodeDate(new DateTimeOffset(date, TimeZoneInfo.Local.GetUtcOffset(date)));
    private static bool Run(Action action) { action(); return true; }
    private string L(string english, string chinese) => state.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? chinese : english;
}
