using System.Drawing.Drawing2D;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace WeekStride;

internal sealed partial class MainForm : Form
{
    private const string WorkspaceOrigin = "app.weekstride.invalid";
    private const string WorkspaceAddress = "https://app.weekstride.invalid/TaskWorkspace.html";
    private const string TaskDragFormat = "application/x-weekstride-task";
    private readonly LedgerStore store;
    private readonly DesktopSettings settings;
    private readonly string directory;
    private readonly bool smoke;
    private readonly WorkspaceState state = new();
    private readonly WorkspaceActions actions;
    private readonly ListBox sidebar = new() { Dock = DockStyle.Fill, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, BorderStyle = BorderStyle.None, ItemHeight = 35, AllowDrop = true };
    private readonly Label scopeTitle = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Panel searchBox = new() { Height = 34, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly TextBox search = new() { BorderStyle = BorderStyle.None };
    private readonly Label searchHint = new()
    {
        Dock = DockStyle.Fill, Padding = new Padding(9, 0, 9, 0), TextAlign = ContentAlignment.MiddleLeft, Cursor = Cursors.IBeam
    };
    private readonly FlowLayoutPanel periods = new() { AutoScroll = true, WrapContents = false, Dock = DockStyle.Fill, Padding = new Padding(6, 3, 6, 1) };
    private readonly ComboBox years = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 122, Margin = new Padding(4, 7, 8, 7), Dock = DockStyle.Top };
    private readonly WebView2 workspace = new() { Dock = DockStyle.Fill };
    private readonly Button add = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly Button options = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly Button addProject = new() { Dock = DockStyle.Fill };
    private readonly Button addTag = new() { Dock = DockStyle.Fill };
    private readonly NotifyIcon tray = new() { Icon = SystemIcons.Application, Text = "WeekStride" };
    private readonly System.Windows.Forms.Timer reminderTimer = new() { Interval = 20_000 };
    private readonly ContextMenuStrip trayMenu = new();
    private readonly ContextMenuStrip scopeMenu = new();
    private readonly TableLayoutPanel layout;
    private readonly TableLayoutPanel navigation;
    private readonly TableLayoutPanel area;
    private readonly TableLayoutPanel top;
    private readonly TableLayoutPanel strip;
    private readonly TableLayoutPanel navigationButtons;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, TaskCompletionSource> fences = new(StringComparer.Ordinal);
    private readonly HashSet<string> renderedTasks = new(StringComparer.OrdinalIgnoreCase);
    private Task? pendingRefresh;
    private bool refreshRequested;
    private bool loadingControls;
    private bool pageLoaded;
    private bool disposingWindow;
    private bool quitting;
    private bool ending;
    private bool flushing;
    private bool dragActive;
    private bool filesActive;
    private int dragRow = -1;
    private string? renderedSelection;
    private string? renderedPeriods;
    private string? renderedYears;
    private Color canvas = Color.White;
    private Color panel = Color.WhiteSmoke;
    private Color ink = Color.FromArgb(32, 42, 54);
    private Color muted = Color.FromArgb(94, 110, 122);
    private Color accent = Color.FromArgb(53, 114, 230);
    private Color active = Color.AliceBlue;

    private sealed record ScopeItem(string Key, string Title, int Count, int PeriodCount = 0, string? Color = null);
    private sealed record YearItem(int Year, string Caption)
    {
        public override string ToString() => Caption;
    }

    public MainForm(LedgerStore store, DesktopSettings settings, string directory, bool smoke = false)
    {
        this.store = store;
        this.settings = settings;
        this.directory = directory;
        this.smoke = smoke;
        actions = new WorkspaceActions(store, this, state);
        state.Plan = settings.ScopePlans.GetValueOrDefault(state.Scope, "thisWeek");
        state.Year = DateTime.Today.Year;

        Text = "WeekStride";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1180, 760);
        Font = new Font("Segoe UI", 10f);
        Icon = SystemIcons.Application;
        KeyPreview = true;

        layout = Table(2, 1);
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 224));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        navigation = Table(1, 2);
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        navigation.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        navigation.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        sidebar.AccessibleName = "Workspace navigation";
        sidebar.Margin = new Padding(8, 12, 8, 0);
        navigation.Controls.Add(sidebar, 0, 0);
        navigationButtons = Table(2, 1);
        navigationButtons.Padding = new Padding(6, 4, 6, 6);
        navigationButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        navigationButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        navigationButtons.Controls.Add(addProject, 0, 0);
        navigationButtons.Controls.Add(addTag, 1, 0);
        navigation.Controls.Add(navigationButtons, 0, 1);

        area = Table(1, 3);
        area.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        area.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        area.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        area.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        top = Table(4, 1);
        top.Padding = new Padding(15, 0, 10, 0);
        top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 238));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scopeTitle.Font = new Font(Font.FontFamily, 13f, FontStyle.Bold);
        foreach (var button in new[] { add, options })
        {
            button.Dock = DockStyle.None;
            button.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            button.Margin = new Padding(6, 0, 6, 0);
            button.MinimumSize = new Size(0, 34);
        }
        searchBox.Controls.Add(search);
        searchBox.Controls.Add(searchHint);
        searchHint.BringToFront();
        searchBox.SizeChanged += (_, _) => search.SetBounds(9,
            Math.Max(0, (searchBox.ClientSize.Height - search.PreferredHeight) / 2), Math.Max(0, searchBox.ClientSize.Width - 18), search.PreferredHeight);
        searchBox.Click += (_, _) => search.Focus();
        searchHint.Click += (_, _) => search.Focus();
        search.GotFocus += (_, _) => UpdateSearchHint();
        search.LostFocus += (_, _) => UpdateSearchHint();
        var heading = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        heading.Controls.Add(scopeTitle);
        heading.Controls.Add(projectToolbar);
        top.Controls.Add(heading, 0, 0);
        top.Controls.Add(add, 1, 0);
        top.Controls.Add(searchBox, 2, 0);
        top.Controls.Add(options, 3, 0);
        InitializeProjectToolbar();
        area.Controls.Add(top, 0, 0);

        strip = Table(2, 1);
        strip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        strip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        strip.Controls.Add(periods, 0, 0);
        strip.Controls.Add(years, 1, 0);
        area.Controls.Add(strip, 0, 1);
        area.Controls.Add(workspace, 0, 2);

        layout.Controls.Add(navigation, 0, 0);
        layout.Controls.Add(area, 1, 0);
        Controls.Add(layout);
        SizeWindowChrome();
        DpiChanged += (_, _) => BeginInvoke(SizeWindowChrome);

        workspace.SizeChanged += async (_, _) =>
        {
            if (settings.Columns == 4 && UpdateAdaptiveColumns() && pageLoaded)
                await SafeAsync(RefreshAsync);
        };
        sidebar.DrawItem += DrawScope;
        sidebar.SelectedIndexChanged += async (_, _) =>
        {
            if (loadingControls) return;
            if (PickScope(sidebar.SelectedIndex) is { } selected)
                await SafeAsync(() => NavigateAsync(selected.Key));
            else
                SelectScopeControl();
        };
        sidebar.MouseUp += ShowScopeMenu;
        sidebar.DragOver += SidebarDragOver;
        sidebar.DragLeave += (_, _) => ClearDropHighlight();
        sidebar.DragDrop += (_, e) =>
        {
            var location = sidebar.PointToClient(new Point(e.X, e.Y));
            var scope = PickScope(sidebar.IndexFromPoint(location));
            ClearDropHighlight();
            if (scope is not null && DroppableScope(scope.Key) && DragTaskId(e.Data) is string id)
                BeginInvoke(async () => await SafeAsync(() => DropAsync(id, scope.Key)));
        };
        years.SelectedIndexChanged += async (_, _) =>
        {
            if (loadingControls || years.SelectedItem is not YearItem item || item.Year == state.Year) return;
            await SafeAsync(async () =>
            {
                var flushed = await FlushAsync();
                if (!flushed) { RefreshChrome(store.Read(), force: true); return; }
                state.Year = item.Year;
                var ledger = store.Read();
                if (WorkspaceProjection.Periods(ledger, state, includeDropTargets: true).All(period => period.Key != state.Plan))
                    state.Plan = "all";
                await RefreshAsync();
            });
        };
        search.TextChanged += async (_, _) =>
        {
            UpdateSearchHint();
            if (loadingControls || !pageLoaded) return;
            if (state.ShowingProjectLog)
            {
                state.ProjectLogSearch = search.Text;
                await SafeAsync(RefreshAsync);
                return;
            }
            if (search.Text == state.Search) return;
            await SafeAsync(async () =>
            {
                if (!await FlushAsync()) return;
                state.Search = search.Text;
                await RefreshAsync();
            });
        };
        add.Click += async (_, _) => await SafeAsync(BeginDraftAsync);
        options.Click += async (_, _) => await SafeAsync(OpenSettingsAsync);
        addProject.Click += async (_, _) => await SafeAsync(() => AddScopeAsync(isTag: false));
        addTag.Click += async (_, _) => await SafeAsync(() => AddScopeAsync(isTag: true));
        KeyDown += async (_, e) =>
        {
            if (!e.Control || e.KeyCode is not (Keys.N or Keys.F)) return;
            e.SuppressKeyPress = true;
            if (e.KeyCode == Keys.F) search.Focus();
            else await SafeAsync(BeginDraftAsync);
        };

        tray.DoubleClick += (_, _) => BringBack();
        tray.BalloonTipClicked += (_, _) => BringBack();
        tray.ContextMenuStrip = trayMenu;
        reminderTimer.Tick += (_, _) => CheckReminders();
        ApplySettings();
        Shown += (_, _) => BeginInvoke(async () => await InitializeAsync());
        FormClosing += OnWindowClosing;
    }

    internal Task Ready => ready.Task;
    internal WorkspaceState State => state;
    internal DesktopSettings Settings => settings;
    internal CoreWebView2 Browser => workspace.CoreWebView2;
    internal string StorageDirectory => directory;

    private static TableLayoutPanel Table(int columns, int rows) => new()
    {
        ColumnCount = columns, RowCount = rows, Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = Padding.Empty
    };

    private string L(string english, string chinese) => state.Language == "zh" ? chinese : english;

    private async Task InitializeAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(directory, "WebView"));
            await workspace.EnsureCoreWebView2Async(environment);
            var browser = workspace.CoreWebView2;
            browser.SetVirtualHostNameToFolderMapping(WorkspaceOrigin, Path.Combine(AppContext.BaseDirectory, "Web"),
                CoreWebView2HostResourceAccessKind.Deny);
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.IsZoomControlEnabled = false;
            browser.Settings.IsSwipeNavigationEnabled = false;
            browser.NavigationStarting += (_, e) => e.Cancel = !IsWorkspace(e.Uri);
            browser.FrameNavigationStarting += (_, e) => e.Cancel = true;
            browser.NewWindowRequested += (_, e) => e.Handled = true;
            browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            browser.DownloadStarting += (_, e) => e.Cancel = true;
            browser.WebMessageReceived += OnMessage;
            browser.NavigationCompleted += async (_, e) =>
            {
                if (!e.IsSuccess)
                {
                    StartupFailed(new InvalidOperationException($"Task workspace failed: {e.WebErrorStatus}."));
                    return;
                }
                try
                {
                    if (await browser.ExecuteScriptAsync("typeof window.workspace?.apply") != "\"function\"")
                        throw new InvalidDataException("The bundled task workspace did not initialize.");
                    pageLoaded = true;
                    await RefreshAsync();
                    ready.TrySetResult();
                    if (!smoke)
                    {
                        CheckReminders();
                        reminderTimer.Start();
                    }
                }
                catch (Exception error) { StartupFailed(error); }
            };
            browser.Navigate(WorkspaceAddress);
        }
        catch (Exception error) { StartupFailed(error); }
    }

    private void StartupFailed(Exception error)
    {
        ready.TrySetException(error);
        if (smoke) return;
        MessageBox.Show(this, $"{L("WeekStride could not load its task workspace.", "无法打开任务列表。")}\n\n" +
            $"{error.Message}\n\n{L("Install or repair the Microsoft Edge WebView2 Runtime and try again.",
                 "请安装或修复 Microsoft Edge WebView2 Runtime 后重新打开。")}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        Close();
    }

    private static bool IsWorkspace(string uri) => string.Equals(uri, WorkspaceAddress, StringComparison.Ordinal);

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!pageLoaded || !IsWorkspace(e.Source) || !IsWorkspace(Browser.Source)) return;
        var json = e.WebMessageAsJson;
        if (json.Length > 1_048_576) return;
        JsonObject? message;
        try { message = JsonNode.Parse(json) as JsonObject; }
        catch (System.Text.Json.JsonException) { return; }
        if (message is null) return;
        var type = StringValue(message["type"]);
        if (type == "hostFence")
        {
            var token = StringValue(message["token"]);
            BeginInvoke(() => { if (fences.Remove(token, out var fence)) fence.TrySetResult(); });
            return;
        }
        if (type == "projectLog")
        {
            BeginInvoke(async () => await SafeAsync(() => ReceiveProjectLogAsync(message)));
            return;
        }
        var id = StringValue(message["taskID"]);
        if (!Guid.TryParseExact(id, "D", out _) || !renderedTasks.Contains(id)) return;

        if (type == "fileDrop")
        {
            var paths = e.AdditionalObjects?.OfType<CoreWebView2File>().Select(file => file.Path).Take(32).ToArray() ?? [];
            BeginInvoke(async () => await SafeAsync(async () =>
            {
                if (filesActive || paths.Length == 0) return;
                filesActive = true;
                try { if (actions.ApplyFiles(id, paths)) await RefreshAsync(); }
                finally { filesActive = false; }
            }));
        }
        else if (type == "drag")
        {
            BeginInvoke(async () => await SafeAsync(() => StartDragAsync(id)));
        }
        else
        {
            // WebView2 cannot run a WinForms modal message loop inside one of its callbacks.
            BeginInvoke(async () => await SafeAsync(async () =>
            {
                try
                {
                    if (actions.Handle(message)) await RefreshAsync();
                }
                finally
                {
                    if (type == "draftCommit" && StringValue(state.Draft?["id"]).Equals(id, StringComparison.OrdinalIgnoreCase))
                        await ExecuteAsync("window.workspace.draftRejected(" + System.Text.Json.JsonSerializer.Serialize(id) + ")");
                }
            }));
        }
    }

    private async Task ReceiveProjectLogAsync(JsonObject message)
    {
        var projectID = StringValue(message["projectID"]);
        var activeProject = state.ShowingProjectLog && Guid.TryParseExact(projectID, "D", out _) &&
            state.Scope.Equals("project:" + projectID, StringComparison.OrdinalIgnoreCase);
        var action = StringValue(message["action"]);
        if (action == "filterMember")
        {
            if (activeProject) await FilterProjectLogAsync(StringValue(message["memberID"]));
            return;
        }
        if (action == "openLink")
        {
            if (!activeProject) return;
            var url = StringValue(message["url"]);
            var project = Entries(store.Read()["projects"]).FirstOrDefault(row =>
                StringValue(row["id"]).Equals(projectID, StringComparison.OrdinalIgnoreCase));
            if (LedgerStore.IsProjectLogLink(url) && Entries(project?["logEntries"]).Any(entry =>
                entry["links"] is JsonArray links && links.Any(link => StringValue(link) == url)))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            return;
        }

        var requestID = StringValue(message["requestID"]);
        if (requestID.Length is 0 or > 80) return;
        string? failure = null;
        try
        {
            if (!activeProject) throw new InvalidOperationException(L("This project daily log is no longer open.", "此项目日结记录已关闭。"));
            if (action == "exportEntries")
                await ExportProjectLogAsync(projectID, message);
            else
                store.UpdateProjectLog(projectID, message);
        }
        catch (Exception error) { failure = error.Message; }
        // Update the original record visible behind a stale editor without discarding its draft.
        try
        {
            if (activeProject && action != "exportEntries") await RefreshAsync();
        }
        finally
        {
            await ExecuteAsync("window.workspace.projectLogResult(" +
                System.Text.Json.JsonSerializer.Serialize(requestID) + "," + System.Text.Json.JsonSerializer.Serialize(failure) + ")");
        }
    }

    internal Task<string> ExecuteAsync(string source) => Browser.ExecuteScriptAsync(source);

    private async Task<bool> FlushAsync()
    {
        if (!pageLoaded) return true;
        if (flushing) return false;
        flushing = true;
        var token = Guid.NewGuid().ToString("N");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fences[token] = pending;
        try
        {
            var result = await ExecuteAsync($"(() => {{ const ok=window.workspace.flush(); window.chrome.webview.postMessage({{type:'hostFence',token:'{token}'}}); return ok; }})()");
            if (result != "true") return false;
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(3));
            return true;
        }
        finally
        {
            fences.Remove(token);
            flushing = false;
        }
    }

    internal Task RefreshAsync()
    {
        refreshRequested = true;
        return pendingRefresh ??= SendSnapshotsAsync();
    }

    private async Task SendSnapshotsAsync()
    {
        await Task.Yield();
        try
        {
            while (refreshRequested && !disposingWindow)
            {
                refreshRequested = false;
                var ledger = store.Read();
                RefreshChrome(ledger);
                if (!pageLoaded) continue;
                var payload = WorkspaceProjection.Build(ledger, state);
                renderedTasks.Clear();
                if (!state.ShowingProjectLog)
                    foreach (var row in Entries(payload["rows"]))
                        if (StringValue(row["taskId"]) is { Length: > 0 } id) renderedTasks.Add(id);
                await ExecuteAsync("window.workspace.apply(" + payload.ToJsonString() + ")");
                state.Reveal = null;
            }
        }
        finally { pendingRefresh = null; }
    }

    private void RefreshChrome(JsonObject ledger, bool force = false)
    {
        loadingControls = true;
        try
        {
            var items = ScopeItems(ledger).ToArray();
            var selection = string.Join("|", items.Select(item => $"{item.Key}:{item.Title}:{item.Count}:{item.PeriodCount}:{item.Color}"));
            if (force || renderedSelection != selection)
            {
                renderedSelection = selection;
                sidebar.BeginUpdate();
                sidebar.Items.Clear();
                sidebar.Items.AddRange(items);
                sidebar.EndUpdate();
            }
            SelectScopeControl();
            var activeScope = items.FirstOrDefault(item => item.Key == state.Scope);
            scopeTitle.Text = activeScope is null ? L("All tasks", "全部任务") :
                activeScope.Title + (activeScope.PeriodCount > 0 ? $"   {activeScope.PeriodCount}" : "");
            RefreshProjectToolbar(ledger, activeScope);
            var planItems = state.ShowingProjectLog ? [] : WorkspaceProjection.Periods(ledger, state, includeDropTargets: true);
            var periodSignature = state.Plan + "/" + state.Language + "/" + state.Dark +
                string.Join("|", planItems.Select(p => $"{p.Key}:{p.Title}:{p.Count}"));
            if (force || renderedPeriods != periodSignature)
            {
                renderedPeriods = periodSignature;
                FillPeriods(planItems);
            }
            var yearItems = state.ShowingProjectLog ? [] : WorkspaceProjection.Years(ledger, state);
            var yearSignature = state.Language + "/" + state.Year + string.Join("|", yearItems.Select(y => $"{y.Year}:{y.Count}"));
            if (force || renderedYears != yearSignature)
            {
                renderedYears = yearSignature;
                years.Items.Clear();
                var selected = 0;
                foreach (var year in yearItems)
                {
                    var current = year.Year == DateTime.Today.Year ? L("This year  ", "本年度  ") : "";
                    if (year.Year == state.Year) selected = years.Items.Count;
                    years.Items.Add(new YearItem(year.Year, $"{current}{year.Year} · {year.Count}"));
                }
                if (years.Items.Count > 0) years.SelectedIndex = selected;
            }
            years.Visible = state.CycleTabStyle == "detailed" && planItems.Count != 0;
            strip.Visible = planItems.Count != 0;
            area.RowStyles[1].Height = planItems.Count == 0 ? 0 : 52;
        }
        finally { loadingControls = false; }
    }

    private void SelectScopeControl()
    {
        var prior = loadingControls;
        loadingControls = true;
        for (var index = 0; index < sidebar.Items.Count; index++)
            if ((sidebar.Items[index] as ScopeItem)?.Key == state.Scope)
            {
                sidebar.SelectedIndex = index;
                loadingControls = prior;
                return;
            }
        sidebar.SelectedIndex = -1;
        loadingControls = prior;
    }

    private IEnumerable<ScopeItem> ScopeItems(JsonObject ledger)
    {
        var counts = WorkspaceProjection.SidebarCounts(ledger, state);
        yield return new("", L("WORKSPACE", "工作台"), 0);
        yield return Item("all", L("All tasks", "全部任务"));
        yield return Item("period", L("This period", "本期任务"));
        yield return Item("starred", L("Starred", "星标"));
        yield return Item("upcoming", L("Upcoming", "即将截止"));
        yield return Item("overdue", L("Overdue", "已超时"));
        yield return Item("reminders", L("Reminders", "提醒"));
        yield return new("", L("PROJECTS", "项目"), 0);
        foreach (var project in Entries(ledger["projects"]))
        {
            var id = StringValue(project["id"]);
            yield return Item("project:" + id,
                StringValue(project["name"]) + (Bool(project["isArchived"]) ? L(" (archived)", "（已归档）") : ""),
                StringValue(project["colorHex"]));
        }
        yield return new("", L("TAGS", "标签"), 0);
        foreach (var tag in Entries(ledger["tags"]))
            yield return Item("tag:" + StringValue(tag["id"]), StringValue(tag["name"]), StringValue(tag["colorHex"]));

        ScopeItem Item(string key, string title, string? color = null)
        {
            var count = counts.GetValueOrDefault(key);
            return new ScopeItem(key, title, key == "period" ? 0 : count?.Total ?? 0, count?.Current ?? 0, color);
        }
    }

    private void FillPeriods(IReadOnlyList<WorkspacePeriod> items)
    {
        var oldPosition = -periods.AutoScrollPosition.X;
        periods.SuspendLayout();
        try
        {
            while (periods.Controls.Count > 0) periods.Controls[0].Dispose();
            Control? selected = null;
            foreach (var item in items)
            {
                var key = item.Key;
                var button = new Button
                {
                    Text = item.Count > 0 ? $"{item.Title}  {item.Count}" : item.Title,
                    AccessibleName = item.Title,
                    AutoSize = true,
                    Height = 32,
                    Margin = new Padding(3, 1, 3, 1),
                    Padding = new Padding(8, 0, 8, 0),
                    AllowDrop = true
                };
                if (key == state.Plan) selected = button;
                StyleButton(button, key == state.Plan);
                button.Click += async (_, _) => await SafeAsync(async () =>
                {
                    if (!await FlushAsync()) return;
                    state.Plan = key;
                    settings.ScopePlans[state.Scope] = state.Plan;
                    settings.Save(directory);
                    await RefreshAsync();
                });
                button.DragOver += (_, e) =>
                {
                    e.Effect = DragTaskId(e.Data) is null ? DragDropEffects.None : DragDropEffects.Move;
                    if (e.Effect == DragDropEffects.Move) button.BackColor = active;
                };
                button.DragLeave += (_, _) => StyleButton(button, key == state.Plan);
                button.DragDrop += (_, e) =>
                {
                    StyleButton(button, key == state.Plan);
                    if (DragTaskId(e.Data) is string id)
                        BeginInvoke(async () => await SafeAsync(() => DropAsync(id, "plan:" + key)));
                };
                periods.Controls.Add(button);
            }
            periods.AutoScrollPosition = new Point(oldPosition, 0);
            if (selected is not null) periods.ScrollControlIntoView(selected);
        }
        finally { periods.ResumeLayout(); }
    }

    internal async Task NavigateAsync(string scope)
    {
        if (state.Scope == scope) return;
        if (!await FlushAsync()) { SelectScopeControl(); return; }
        state.Scope = scope;
        state.Plan = settings.ScopePlans.GetValueOrDefault(scope, "thisWeek");
        var ledger = store.Read();
        if (WorkspaceProjection.Periods(ledger, state, includeDropTargets: true).All(period => period.Key != state.Plan))
            state.Plan = scope == "period" ? "thisWeek" : "all";
        await RefreshAsync();
    }

    internal async Task BeginDraftAsync()
    {
        if (!await FlushAsync()) return;
        if (state.ShowingProjectLog)
        {
            workspace.Focus();
            await ExecuteAsync("window.workspace.openProjectLogEditor()");
            return;
        }
        actions.BeginDraft();
        await RefreshAsync();
        if (state.Draft is { } draft)
        {
            var argument = System.Text.Json.JsonSerializer.Serialize(StringValue(draft["id"]));
            await ExecuteAsync("window.workspace.focus(" + argument + ")");
        }
    }

    internal async Task DropAsync(string taskId, string destination)
    {
        if (!await FlushAsync()) return;
        if (actions.DropTask(taskId, destination)) await RefreshAsync();
    }

    private async Task StartDragAsync(string id)
    {
        if (dragActive || filesActive || (Control.MouseButtons & MouseButtons.Left) == 0) return;
        dragActive = true;
        try
        {
            await ExecuteAsync("window.workspace.setDragging(" + System.Text.Json.JsonSerializer.Serialize(id) + ")");
            if ((Control.MouseButtons & MouseButtons.Left) != 0)
                sidebar.DoDragDrop(new DataObject(TaskDragFormat, id), DragDropEffects.Move);
        }
        finally
        {
            dragActive = false;
            ClearDropHighlight();
            await ExecuteAsync("window.workspace.setDragging(null)");
        }
    }

    private static string? DragTaskId(IDataObject? data)
    {
        var value = data?.GetData(TaskDragFormat, autoConvert: false) as string;
        return Guid.TryParseExact(value, "D", out _) ? value : null;
    }

    private static bool DroppableScope(string value) => value == "all" ||
        value.StartsWith("project:", StringComparison.Ordinal) || value.StartsWith("tag:", StringComparison.Ordinal);

    private ScopeItem? PickScope(int index) => index >= 0 && index < sidebar.Items.Count
        && sidebar.Items[index] is ScopeItem { Key.Length: > 0 } row ? row : null;

    private void SidebarDragOver(object? sender, DragEventArgs e)
    {
        var index = sidebar.IndexFromPoint(sidebar.PointToClient(new Point(e.X, e.Y)));
        var item = PickScope(index);
        var accepted = item is not null && DroppableScope(item.Key) && DragTaskId(e.Data) is not null;
        e.Effect = accepted ? DragDropEffects.Move : DragDropEffects.None;
        var next = accepted ? index : -1;
        if (next != dragRow) { dragRow = next; sidebar.Invalidate(); }
    }

    private void ClearDropHighlight()
    {
        if (dragRow < 0) return;
        dragRow = -1;
        sidebar.Invalidate();
    }

    private void DrawScope(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || sidebar.Items[e.Index] is not ScopeItem item) return;
        using var background = new SolidBrush(panel);
        e.Graphics.FillRectangle(background, e.Bounds);
        var bounds = Rectangle.Inflate(e.Bounds, -2, -2);
        var selected = item.Key.Length != 0 && (item.Key == state.Scope || e.Index == dragRow);
        if (selected)
        {
            using var fill = new SolidBrush(active);
            e.Graphics.FillRectangle(fill, bounds);
        }
        var text = Rectangle.Inflate(bounds, -8, -2);
        if (item.Key.Length == 0)
        {
            using var section = new Font(Font.FontFamily, 8.5f, FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics, item.Title, section, text, muted, TextFormatFlags.VerticalCenter);
            return;
        }
        if (!string.IsNullOrEmpty(item.Color))
        {
            var value = int.TryParse(item.Color.TrimStart('#'), System.Globalization.NumberStyles.HexNumber,
                null, out var color) ? Color.FromArgb((color >> 16) & 255, (color >> 8) & 255, color & 255) : accent;
            using var mark = new SolidBrush(value);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillEllipse(mark, text.Left + 1, text.Top + (text.Height - 8) / 2, 8, 8);
            text.X += 18;
            text.Width -= 18;
        }
        if (item.Count > 0)
        {
            var count = new Rectangle(text.Right - 28, text.Top, 28, text.Height);
            TextRenderer.DrawText(e.Graphics, item.Count.ToString(), Font, count, muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            text.Width -= 33;
        }
        if (item.PeriodCount > 0)
        {
            var badge = new Rectangle(text.Right - 27, text.Top + (text.Height - 22) / 2, 24, 22);
            using var fill = new SolidBrush(selected ? panel : active);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillEllipse(fill, badge);
            TextRenderer.DrawText(e.Graphics, item.PeriodCount.ToString(), Font, badge, accent,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            text.Width -= 31;
        }
        TextRenderer.DrawText(e.Graphics, item.Title, Font, text, selected ? accent : ink,
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    internal static IEnumerable<JsonObject> Entries(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonObject>() : Enumerable.Empty<JsonObject>();

    internal static string StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private void StyleButton(Button button, bool selected = false)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = active;
        button.FlatAppearance.MouseDownBackColor = active;
        button.BackColor = selected ? active : panel;
        button.ForeColor = selected ? accent : ink;
    }

    private void ApplySettings()
    {
        var systemDark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;
        settings.Apply(state, systemDark);
        if (settings.Columns == 4) UpdateAdaptiveColumns();
        canvas = ColorTranslator.FromHtml(state.Dark ? "#15171b" : "#f9fafc");
        panel = ColorTranslator.FromHtml(state.Dark ? "#202329" : "#eef2f7");
        ink = ColorTranslator.FromHtml(state.Dark ? "#eff2f7" : "#202a36");
        muted = ColorTranslator.FromHtml(state.Dark ? "#b2bcc9" : "#5e6e7a");
        accent = ColorTranslator.FromHtml(state.Dark ? "#a2c1ff" : "#245eba");
        active = ColorTranslator.FromHtml(state.Dark ? "#333e54" : "#dbe8ff");
        BackColor = layout.BackColor = area.BackColor = top.BackColor = strip.BackColor = canvas;
        navigation.BackColor = sidebar.BackColor = navigationButtons.BackColor = panel;
        scopeTitle.ForeColor = search.ForeColor = years.ForeColor = ink;
        searchBox.BackColor = search.BackColor = years.BackColor = panel;
        searchHint.ForeColor = muted;
        workspace.DefaultBackgroundColor = canvas;
        add.Text = L("+  New task", "+  新任务");
        options.Text = L("Settings", "设置");
        addProject.Text = L("+  Project", "+  项目");
        addTag.Text = L("+  Tag", "+  标签");
        years.AccessibleName = L("Period year", "周期年份");
        foreach (var button in new[] { add, options, addProject, addTag }) StyleButton(button);
        tray.Visible = !smoke && (settings.CloseToTray || settings.Reminders);
        trayMenu.Items.Clear();
        trayMenu.Items.Add(L("Open WeekStride", "打开 WeekStride"), null, (_, _) => BringBack());
        trayMenu.Items.Add(L("Exit", "退出"), null, (_, _) => { quitting = true; Close(); });
        RefreshChrome(store.Read(), force: true);
    }

    private void UpdateSearchHint() => searchHint.Visible = !search.Focused && search.TextLength == 0;

    private void SizeWindowChrome()
    {
        MinimumSize = LogicalToDeviceUnits(new Size(760, 490));
        area.RowStyles[0].Height = LogicalToDeviceUnits(58);
        searchBox.Height = LogicalToDeviceUnits(34);
        SizeSearchBox();
        LayoutProjectToolbar();
    }

    private bool UpdateAdaptiveColumns()
    {
        var columnWidth = (int)Math.Round(340 * state.TextScale * DeviceDpi / 96);
        var columns = Math.Clamp(workspace.ClientSize.Width / columnWidth, 1, 3);
        if (state.Columns == columns) return false;
        state.Columns = columns;
        return true;
    }

    private async Task AddScopeAsync(bool isTag)
    {
        if (!await FlushAsync()) return;
        var label = isTag ? L("New tag", "新建标签") : L("New project", "新建项目");
        var name = PromptName(label, "");
        if (name is null) return;
        var id = LedgerStore.NewId();
        store.Update(ledger =>
        {
            var rows = (JsonArray)ledger[isTag ? "tags" : "projects"]!;
            string[] colors = ["#3279CF", "#1E988A", "#9867CD", "#C27D40", "#CB5A79"];
            var row = new JsonObject { ["id"] = id, ["name"] = name, ["colorHex"] = colors[rows.Count % colors.Length] };
            if (!isTag) row["isArchived"] = false;
            rows.Add(row);
        });
        await NavigateAsync((isTag ? "tag:" : "project:") + id);
    }

    private string? PromptName(string title, string value)
    {
        using var dialog = new Form
        {
            Text = title, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false,
            ClientSize = new Size(360, 96), Font = Font, BackColor = canvas, ForeColor = ink
        };
        var input = new TextBox { Text = value, Left = 12, Top = 13, Width = 336, MaxLength = 100, BackColor = panel, ForeColor = ink };
        var save = new Button { Text = L("Save", "保存"), Left = 268, Top = 49, Width = 80, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = L("Cancel", "取消"), Left = 180, Top = 49, Width = 80, DialogResult = DialogResult.Cancel };
        StyleButton(save, selected: true);
        StyleButton(cancel);
        save.Enabled = value.Trim().Length != 0;
        input.TextChanged += (_, _) => save.Enabled = input.Text.Trim().Length != 0;
        dialog.Controls.AddRange([input, save, cancel]);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog(this) == DialogResult.OK ? input.Text.Trim() : null;
    }

    private void ShowScopeMenu(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right || PickScope(sidebar.IndexFromPoint(e.Location)) is not { } item ||
            item.Key == "all" || !DroppableScope(item.Key)) return;
        var isTag = item.Key.StartsWith("tag:", StringComparison.Ordinal);
        var collection = isTag ? "tags" : "projects";
        var id = item.Key[(item.Key.IndexOf(':') + 1)..];
        JsonObject? Find(JsonObject ledger) => Entries(ledger[collection]).FirstOrDefault(row =>
            StringValue(row["id"]).Equals(id, StringComparison.OrdinalIgnoreCase));
        var current = Find(store.Read());
        if (current is null) return;
        foreach (ToolStripItem previous in scopeMenu.Items.Cast<ToolStripItem>().ToArray()) previous.Dispose();
        scopeMenu.Items.Add(L("Rename…", "重命名…"), null, async (_, _) => await SafeAsync(async () =>
        {
            if (!await FlushAsync()) return;
            var result = PromptName(L("Rename", "重命名"), StringValue(current["name"]));
            if (result is null) return;
            store.Update(ledger => { if (Find(ledger) is { } row) row["name"] = result; });
            await RefreshAsync();
        }));
        if (!isTag)
        {
            var archived = Bool(current["isArchived"]);
            scopeMenu.Items.Add(archived ? L("Unarchive", "取消归档") : L("Archive", "归档"), null,
                async (_, _) => await SafeAsync(async () =>
                {
                    if (!await FlushAsync()) return;
                    store.Update(ledger => { if (Find(ledger) is { } row) row["isArchived"] = !archived; });
                    await RefreshAsync();
                }));
        }
        scopeMenu.Items.Add(L("Remove…", "移除…"), null, async (_, _) => await SafeAsync(async () =>
        {
            if (!await FlushAsync()) return;
            var confirmation = isTag ? L($"Remove “{current["name"]}”? Its tasks will stay in WeekStride.",
                $"移除「{current["name"]}」？相关任务会保留。") : L(
                $"Remove “{current["name"]}”? Its daily log and roles will be deleted. Tasks will move to All tasks.",
                $"移除「{current["name"]}」？项目日结记录和角色将被删除，任务移到「全部任务」。");
            if (MessageBox.Show(this, confirmation, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            store.Update(ledger =>
            {
                if (Find(ledger) is { } row) ((JsonArray)ledger[collection]!).Remove(row);
                foreach (var task in Entries(ledger["tasks"]))
                {
                    if (!isTag && StringValue(task["projectID"]).Equals(id, StringComparison.OrdinalIgnoreCase)) task.Remove("projectID");
                    if (isTag && task["tagIDs"] is JsonArray ids)
                        for (var i = ids.Count - 1; i >= 0; i--)
                            if (StringValue(ids[i]).Equals(id, StringComparison.OrdinalIgnoreCase)) ids.RemoveAt(i);
                }
            });
            settings.ScopePlans.Remove(item.Key);
            settings.Save(directory);
            if (state.Scope == item.Key) await NavigateAsync("all");
            else await RefreshAsync();
        }));
        scopeMenu.Show(sidebar, e.Location);
    }

    private async Task OpenSettingsAsync()
    {
        if (!await FlushAsync()) return;
        using var dialog = new SettingsDialog(settings, state.Dark, state.Language, ExportBackup, RestoreBackup);
        var result = dialog.ShowDialog(this);
        if (result == DialogResult.OK)
        {
            settings.Save(directory);
            ApplySettings();
        }
        var ledger = store.Read();
        if (!ScopeItems(ledger).Any(item => item.Key == state.Scope)) state.Scope = "all";
        if (WorkspaceProjection.Periods(ledger, state, includeDropTargets: true).All(period => period.Key != state.Plan))
            state.Plan = state.Scope == "period" ? "thisWeek" : "all";
        await RefreshAsync();
    }

    private void ExportBackup(IWin32Window owner)
    {
        using var folder = new FolderBrowserDialog { Description = L("Choose a location for the backup", "选择备份保存的位置") };
        if (folder.ShowDialog(owner) != DialogResult.OK) return;
        try
        {
            var target = Path.Combine(folder.SelectedPath, $"WeekStride-{DateTime.Now:yyyyMMdd-HHmmssfff}.workledgerbackup");
            store.ExportBackup(target);
            MessageBox.Show(owner, target, L("Backup exported", "备份已导出"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error) { MessageBox.Show(owner, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void RestoreBackup(IWin32Window owner)
    {
        using var folder = new FolderBrowserDialog { Description = L("Choose a WeekStride backup folder", "选择 WeekStride 备份文件夹") };
        if (folder.ShowDialog(owner) != DialogResult.OK) return;
        if (MessageBox.Show(owner, L("Restore this backup and replace current tasks, attachments, project daily logs and roles?",
            "从此备份恢复并替换当前任务、附件、项目日结记录和角色？"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            store.RestoreBackup(folder.SelectedPath);
            state.Draft = null;
            state.Reveal = null;
            MessageBox.Show(owner, L("Backup restored.", "备份已恢复。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error) { MessageBox.Show(owner, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private async Task SafeAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error)
        {
            if (smoke) { Console.Error.WriteLine(error); return; }
            MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void CheckReminders()
    {
        if (!settings.Reminders || disposingWindow) return;
        var now = LedgerStore.EncodeDate(DateTimeOffset.Now);
        var pending = Entries(store.Read()["tasks"]).Where(task => task["completedAt"] is null &&
            task["reminderAt"] is JsonValue value && value.TryGetValue<double>(out var when) && when <= now &&
            settings.Notified.GetValueOrDefault(StringValue(task["id"]), double.NaN) != when).ToArray();
        if (pending.Length == 0) return;
        foreach (var task in pending) settings.Notified[StringValue(task["id"])] = task["reminderAt"]!.GetValue<double>();
        try { settings.Save(directory); }
        catch (IOException) { }
        var title = StringValue(pending[0]["title"]);
        var message = pending.Length == 1 ? title : L($"{title} and {pending.Length - 1} more", $"{title}，另有 {pending.Length - 1} 项");
        tray.ShowBalloonTip(5000, L("Task reminder", "任务提醒"), message, ToolTipIcon.Info);
    }

    private void BringBack()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void OnWindowClosing(object? sender, FormClosingEventArgs e)
    {
        if (disposingWindow || smoke || e.CloseReason is CloseReason.WindowsShutDown or CloseReason.ApplicationExitCall) return;
        e.Cancel = true;
        if (ending) return;
        ending = true;
        BeginInvoke(async () => await SafeAsync(async () =>
        {
            try
            {
                if (!await FlushAsync()) return;
                if (settings.CloseToTray && !quitting) { Hide(); return; }
                disposingWindow = true;
                Close();
            }
            finally { ending = false; }
        }));
    }

    internal async Task CaptureAsync(string path)
    {
        using var capture = new MemoryStream();
        await Browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, capture);
        capture.Position = 0;
        using var preview = Image.FromStream(capture);
        using var bitmap = new Bitmap(ClientSize.Width, ClientSize.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(canvas);
        foreach (var control in new Control[] { navigation, top, strip })
        {
            if (!control.Visible || control.Width == 0 || control.Height == 0) continue;
            var position = PointToClient(control.PointToScreen(Point.Empty));
            control.DrawToBitmap(bitmap, new Rectangle(position, control.Size));
        }
        var webPosition = PointToClient(workspace.PointToScreen(Point.Empty));
        graphics.DrawImage(preview, new Rectangle(webPosition, workspace.Size));
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            reminderTimer.Dispose();
            tray.Dispose();
            trayMenu.Dispose();
            scopeMenu.Dispose();
            roleMenu.Dispose();
            projectTips.Dispose();
        }
        base.Dispose(disposing);
    }
}
