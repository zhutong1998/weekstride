using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeekStride;

internal static class WindowsSmoke
{
    public static int Run(string output)
    {
        Directory.CreateDirectory(output);
        var temporary = Directory.CreateTempSubdirectory("WeekStrideSmoke-");
        try
        {
            var store = new LedgerStore(temporary.FullName);
            var settings = new DesktopSettings { Appearance = "light", Language = "en", Columns = 1, ReduceMotion = true };
            settings.ScopePlans["all"] = "all";
            var product = LedgerStore.NewId();
            settings.ScopePlans["project:" + product] = "all";
            var operations = LedgerStore.NewId();
            var research = LedgerStore.NewId();
            var first = LedgerStore.NewId();
            var second = LedgerStore.NewId();
            var third = LedgerStore.NewId();
            var completed = LedgerStore.NewId();
            var today = new DateTimeOffset(DateTime.Today);
            var now = LedgerStore.EncodeDate(DateTimeOffset.Now);

            store.Update(ledger =>
            {
                ((JsonArray)ledger["projects"]!).Add(Project(product, "Product studio", "3279CF"));
                ((JsonArray)ledger["projects"]!).Add(Project(operations, "Operations", "168777"));
                ((JsonArray)ledger["tags"]!).Add(new JsonObject { ["id"] = research, ["name"] = "Research", ["colorHex"] = "9460BD" });
                var tasks = (JsonArray)ledger["tasks"]!;
                var review = TaskRow(first, product, "Review the onboarding prototype", "Walk through the first-run flow and capture the points that need a follow-up.",
                    today, "Keep the checklist visible during the design review.", "Read the brief", "Test the empty state");
                review["isStarred"] = true;
                review["tagIDs"] = new JsonArray(JsonValue.Create(research));
                tasks.Add(review);
                tasks.Add(TaskRow(second, operations, "Prepare the weekly handoff", "Collect outstanding decisions and share a short summary with the team.",
                    today, "", "Confirm open items", "Send the handoff"));
                tasks.Add(TaskRow(third, product, "Plan the next release", "Prioritize the shipping checklist and document what the next cycle will focus on.",
                    today.AddDays(7), "", "Review milestones"));
                var recap = TaskRow(completed, product, "Agree on the release goal", "Summarized scope and confirmed the owners.", today, "");
                recap["completedAt"] = now;
                tasks.Add(recap);
            });
            var sample = Path.Combine(temporary.FullName, "Onboarding checklist.txt");
            File.WriteAllText(sample, "1. Verify the first-run experience.\n2. Review the empty state.\n");
            store.AddAttachments(first, [sample]);
            using var form = new MainForm(store, settings, temporary.FullName, smoke: true) { ClientSize = new Size(1080, 690) };
            var result = 1;
            form.Shown += async (_, _) =>
            {
                try
                {
                    await form.Ready.WaitAsync(TimeSpan.FromSeconds(45));
                    await RequireVisible(form, first, second, third);
                    await Task.Delay(220);
                    await form.CaptureAsync(Path.Combine(output, "windows-workspace.png"));

                    await form.NavigateAsync("project:" + product);
                    await RequireVisible(form, first, third);
                    if ((await Rows(form)).Contains(second)) throw new InvalidOperationException("Project navigation showed another project's task.");
                    await Task.Delay(220);
                    await form.CaptureAsync(Path.Combine(output, "windows-project.png"));
                    await CheckProjectLogAsync(form, store, product, output);
                    await RequireVisible(form, first, third);

                    const string renamed = "Review the final onboarding prototype";
                    var edit = await form.ExecuteAsync($$"""
                        (() => {
                          document.querySelector('.card[data-task-id="{{first}}"] .field[data-field="title"]').click();
                          const input = document.activeElement;
                          if (input.tagName !== 'INPUT') return false;
                          input.value = {{JsonSerializer.Serialize(renamed)}};
                          input.dispatchEvent(new Event('input', {bubbles:true}));
                          input.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}));
                          return true;
                        })()
                        """);
                    if (edit != "true") throw new InvalidOperationException("The title editor did not focus.");
                    await Eventually(() => MainForm.StringValue(Find(first)?["title"]) == renamed, "The WebView title edit did not persist.");

                    await form.DropAsync(third, "project:" + operations);
                    if (MainForm.StringValue(Find(third)?["projectID"]) != operations)
                        throw new InvalidOperationException("Moving a task to another project did not persist.");
                    await form.DropAsync(first, "plan:nextWeek");
                    if (Find(first)?["plannedAt"]?.GetValue<double>() != WorkspaceProjection.PlanDate(form.State, "nextWeek"))
                        throw new InvalidOperationException("Moving a task to another period did not persist.");
                    await form.NavigateAsync("all");
                    await RequireVisible(form, first, second, third);
                    await form.ExecuteAsync($$"""document.querySelector('.card[data-task-id="{{first}}"] .completion').click()""");
                    await Eventually(() => Find(first)?["completedAt"] is not null, "The completion action did not persist.");

                    await form.BeginDraftAsync();
                    const string draftTitle = "Capture the project decisions";
                    const string draftDetails = "Summarize the decisions from the smoke test.";
                    const string draftStep = "Record confirmed owners";
                    var draftId = MainForm.StringValue(form.State.Draft?["id"]);
                    var created = await form.ExecuteAsync($$"""
                        (() => {
                          const card = document.querySelector('.card.draft');
                          function type(field, value) {
                            const input = card.querySelector(`[data-draft-field="${field}"]`);
                            if (!input) throw new Error(`Missing draft field ${field}`);
                            input.value = value;
                            input.dispatchEvent(new Event('input', {bubbles:true}));
                            return input;
                          }
                          if (!card) return false;
                          const title = type('title', {{JsonSerializer.Serialize(draftTitle)}});
                          type('details', {{JsonSerializer.Serialize(draftDetails)}});
                          type('newStep', {{JsonSerializer.Serialize(draftStep)}});
                          title.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}));
                          return true;
                        })()
                        """);
                    if (created != "true") throw new InvalidOperationException("The WebView draft was not editable.");
                    await Eventually(() => Find(draftId) is { } task && MainForm.StringValue(task["title"]) == draftTitle &&
                        MainForm.StringValue(task["details"]) == draftDetails && MainForm.Entries(task["subtasks"])
                            .Any(step => MainForm.StringValue(step["title"]) == draftStep), "Draft title, details, or step did not persist.");

                    var backup = Path.Combine(temporary.FullName, "smoke.workledgerbackup");
                    store.ExportBackup(backup);
                    var copy = new LedgerStore(Path.Combine(temporary.FullName, "restored"));
                    copy.RestoreBackup(backup);
                    var restored = MainForm.Entries(copy.Read()["tasks"]).Single(task => MainForm.StringValue(task["id"]) == first);
                    var attachment = MainForm.Entries(restored["attachments"]).Single();
                    var stored = copy.AttachmentPath(MainForm.StringValue(attachment["storedName"]));
                    if (File.ReadAllText(stored) != File.ReadAllText(sample))
                        throw new InvalidOperationException("The backup did not preserve the attachment.");
                    File.WriteAllText(Path.Combine(output, "windows-smoke.txt"),
                        "Passed WebView2 rendering, project navigation, log layouts and filtering, title editing, task moves, completion, draft creation, and attachment backup/restore.\n");
                    result = 0;
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    File.WriteAllText(Path.Combine(output, "windows-smoke.txt"), error.ToString());
                }
                finally { form.Close(); }
            };
            Application.Run(form);
            return result;

            JsonObject? Find(string id) => MainForm.Entries(store.Read()["tasks"])
                .SingleOrDefault(task => MainForm.StringValue(task["id"]) == id);

            JsonObject TaskRow(string id, string project, string title, string details, DateTimeOffset plan, string notes, params string[] steps) => new()
            {
                ["id"] = id, ["projectID"] = project, ["title"] = title, ["details"] = details, ["notes"] = notes,
                ["plannedAt"] = LedgerStore.EncodeDate(plan), ["planGranularity"] = "day", ["createdAt"] = now, ["updatedAt"] = now,
                ["attachments"] = new JsonArray(), ["subtasks"] = new JsonArray(steps.Select(title => (JsonNode)new JsonObject
                { ["id"] = LedgerStore.NewId(), ["title"] = title }).ToArray())
            };
        }
        finally
        {
            try { temporary.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static JsonObject Project(string id, string name, string color) => new()
    {
        ["id"] = id, ["name"] = name, ["colorHex"] = color, ["isArchived"] = false
    };

    private static async Task CheckProjectLogAsync(MainForm form, LedgerStore store, string project, string output)
    {
        store.UpdateProjectLog(project, new JsonObject
        {
            ["action"] = "saveMember", ["member"] = new JsonObject { ["name"] = "Design" }
        });
        var role = MainForm.StringValue(store.Read()["projects"]![0]!["members"]![0]!["id"]);
        AddEntry("Reviewed the first-run flow", new JsonArray("self"), DateTimeOffset.Now);
        AddEntry("Shared the revised onboarding prototype", new JsonArray(role, "self"), DateTimeOffset.Now.AddDays(-1));
        AddEntry("Sketched the onboarding screens", new JsonArray(role), DateTimeOffset.Now.AddDays(-2));
        var saved = store.Read();
        await form.ShowProjectLogAsync(true);
        if (await form.ExecuteAsync("""
            !document.getElementById('project-log').hidden &&
            document.querySelectorAll('#project-log-records.board .log-record').length === 3
            """) != "true")
            throw new InvalidOperationException("The project timeline did not render each entry once.");
        await Task.Delay(220);
        await form.CaptureAsync(Path.Combine(output, "windows-project-log.png"));
        await Filter("self");
        await form.SetLogLayoutAsync(false);
        if (await form.ExecuteAsync("""
            !document.getElementById('project-log-records').classList.contains('board') &&
            document.querySelectorAll('#project-log-records .log-record').length === 2 &&
            document.getElementById('project-log-records').textContent.includes('Shared the revised onboarding prototype') &&
            document.getElementById('project-log-records').textContent.includes('Reviewed the first-run flow')
            """) != "true")
            throw new InvalidOperationException("Me should include solo and shared entries.");
        await Filter(role);
        await form.SetLogLayoutAsync(true);
        if (await form.ExecuteAsync("""
            document.querySelectorAll('#project-log-records.board .log-record').length === 2 &&
            document.getElementById('project-log-records').textContent.includes('Shared the revised onboarding prototype') &&
            document.getElementById('project-log-records').textContent.includes('Sketched the onboarding screens')
            """) != "true" || !JsonNode.DeepEquals(saved, store.Read()))
            throw new InvalidOperationException("The filtered project timeline is incorrect or changed the ledger.");
        if (await form.ExecuteAsync("""
            (() => {
              document.querySelector('.log-record').click();
              const editor = document.querySelector('#project-log-editor form');
              const ok = editor?.elements.step.value === 'Review notes' && !!editor.elements.stepRecordedAt.value;
              editor?.querySelector('.log-actions button').click();
              return !!ok;
            })()
            """) != "true")
            throw new InvalidOperationException("Clicking a daily log should open its editor with the recorded step time.");
        await form.OpenProjectLogExportAsync();
        if (await form.ExecuteAsync("""
            (() => {
              const form = document.querySelector('#project-log-export form');
              const now = new Date();
              const today = [now.getFullYear(), now.getMonth() + 1, now.getDate()]
                .map(part => String(part).padStart(2, '0')).join('-');
              const ok = form?.querySelector('[data-choice="today"][aria-pressed="true"]') &&
                form.elements.startDay.value === today && form.elements.endDay.value === today &&
                ['txt', 'xlsx', 'docx'].every(key => form.querySelector('[data-choice="' + key + '"]'));
              form?.querySelector('.log-actions button').click();
              return !!ok;
            })()
            """) != "true" || !JsonNode.DeepEquals(saved, store.Read()))
            throw new InvalidOperationException("Daily log export should default both dates to today without changing the ledger.");
        await form.ShowProjectLogAsync(false);

        async Task Filter(string id)
        {
            await form.ExecuteAsync($$"""
                window.chrome.webview.postMessage({type:'projectLog', projectID:'{{project}}', action:'filterMember', memberID:'{{id}}'})
                """);
            await Eventually(() => form.State.ProjectLogMemberID == id, "The host did not apply the requested role filter.");
        }

        void AddEntry(string body, JsonArray roles, DateTimeOffset when) => store.UpdateProjectLog(project, new JsonObject
        {
            ["action"] = "saveEntry", ["entry"] = new JsonObject
            {
                ["body"] = body, ["memberIDs"] = roles, ["endedAt"] = LedgerStore.EncodeDate(when),
                ["steps"] = new JsonArray(JsonValue.Create("Review notes")), ["links"] = new JsonArray(),
                ["stepRecordedAt"] = new JsonArray(JsonValue.Create(LedgerStore.EncodeDate(when.AddMinutes(-5))))
            }
        });
    }

    private static async Task<string[]> Rows(MainForm form) => JsonSerializer.Deserialize<string[]>(
        await form.ExecuteAsync("window.workspace.rows()")) ?? [];

    private static async Task RequireVisible(MainForm form, params string[] expected)
    {
        var visible = await Rows(form);
        if (!expected.All(visible.Contains))
            throw new InvalidOperationException($"Expected {string.Join(", ", expected)}, instead received {string.Join(", ", visible)}.");
    }

    private static async Task Eventually(Func<bool> condition, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(25);
        if (!condition()) throw new InvalidOperationException(failure);
    }
}
