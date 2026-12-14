using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text.Json.Nodes;

namespace WeekStride;

internal sealed partial class MainForm
{
    private readonly Panel projectToolbar = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Button projectTasks = new();
    private readonly Button projectLog = new();
    private readonly Button projectAdd = new();
    private readonly Button logList = new();
    private readonly Button logTimeline = new();
    private readonly Button logRole = new();
    private readonly Button logExport = new();
    private readonly ContextMenuStrip roleMenu = new();
    private readonly ToolTip projectTips = new();
    private ScopeItem? toolbarProject;
    private bool searchingLogs;

    private void InitializeProjectToolbar()
    {
        foreach (var button in new[] { projectTasks, projectLog, projectAdd, logList, logTimeline, logRole, logExport })
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.Cursor = Cursors.Hand;
            button.Paint += DrawProjectButton;
            projectToolbar.Controls.Add(button);
        }
        projectTasks.Click += async (_, _) => await SafeAsync(() => ShowProjectLogAsync(false));
        projectLog.Click += async (_, _) => await SafeAsync(() => ShowProjectLogAsync(true));
        projectAdd.Click += async (_, _) => await SafeAsync(BeginDraftAsync);
        logList.Click += async (_, _) => await SafeAsync(() => SetLogLayoutAsync(false));
        logTimeline.Click += async (_, _) => await SafeAsync(() => SetLogLayoutAsync(true));
        logRole.Click += (_, _) => ShowRoleMenu();
        logExport.Click += async (_, _) => await SafeAsync(OpenProjectLogExportAsync);
        projectToolbar.Paint += DrawProjectHeading;
        projectToolbar.SizeChanged += (_, _) => LayoutProjectToolbar();
        top.SizeChanged += (_, _) => SizeSearchBox();
    }

    internal async Task OpenProjectLogExportAsync()
    {
        if (!state.ShowingProjectLog || !await FlushAsync()) return;
        workspace.Focus();
        await ExecuteAsync("window.workspace.openProjectLogExport()");
    }

    private async Task ExportProjectLogAsync(string projectID, JsonObject message)
    {
        var format = StringValue(message["format"]);
        var start = StringValue(message["startDay"]);
        var end = StringValue(message["endDay"]);
        if (format is not ("txt" or "docx" or "xlsx") ||
            !DateOnly.TryParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) ||
            !DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last) || first > last)
            throw new InvalidOperationException(L("Choose a valid date range and file format.", "请选择有效的日期范围和文件格式。"));

        var project = Entries(store.Read()["projects"]).FirstOrDefault(p =>
            StringValue(p["id"]).Equals(projectID, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(L("This project no longer exists.", "项目不存在。"));
        var name = StringValue(project["name"]);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
        var basename = string.Concat(name.EnumerateRunes().Take(40));
        var description = format switch
        {
            "xlsx" => L("Excel workbook", "Excel 工作簿"),
            "docx" => L("Word document", "Word 文档"),
            _ => L("Text document", "文本文档")
        };
        using var dialog = new SaveFileDialog
        {
            Title = L("Export daily log", "导出日结记录"),
            FileName = $"{basename}-{start}_{end}.{format}",
            Filter = $"{description} (*.{format})|*.{format}",
            DefaultExt = format,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var target = dialog.FileName;
        if (!Path.GetExtension(target).Equals("." + format, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L($"Choose a .{format} filename.", $"请选择 .{format} 格式的文件名。"));
        var chinese = state.Language == "zh";
        await Task.Run(() =>
        {
            // Publish the complete report atomically, so a failed export never truncates an existing file.
            var temp = Path.Combine(Path.GetDirectoryName(target)!, ".weekstride-" + LedgerStore.NewId());
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    ProjectLogExport.Write(file, project, first, last, format, chinese);
                File.Move(temp, target, overwrite: true);
            }
            finally { File.Delete(temp); }
        });
    }

    internal async Task ShowProjectLogAsync(bool show)
    {
        if (toolbarProject is null || state.ShowingProjectLog == show || !await FlushAsync()) return;
        state.ShowingProjectLog = show;
        await RefreshAsync();
    }

    internal Task SetLogLayoutAsync(bool horizontal)
    {
        if (!state.ShowingProjectLog || state.ProjectLogHorizontal == horizontal) return Task.CompletedTask;
        state.ProjectLogHorizontal = horizontal;
        return RefreshAsync();
    }

    private IEnumerable<JsonObject> ProjectRoles(JsonObject ledger)
    {
        var project = Entries(ledger["projects"]).FirstOrDefault(p =>
            state.Scope.Equals("project:" + StringValue(p["id"]), StringComparison.OrdinalIgnoreCase));
        return Entries(project?["members"]);
    }

    private Task FilterProjectLogAsync(string id)
    {
        if (!state.ShowingProjectLog || id == state.ProjectLogMemberID) return Task.CompletedTask;
        if (id is not ("all" or "self") && (!Guid.TryParseExact(id, "D", out _) ||
            !ProjectRoles(store.Read()).Any(member => id.Equals(StringValue(member["id"]), StringComparison.OrdinalIgnoreCase))))
            return Task.CompletedTask;
        state.ProjectLogMemberID = id;
        return RefreshAsync();
    }

    private void ShowRoleMenu()
    {
        foreach (var item in roleMenu.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        var scope = state.Scope;
        AddFilter("all", L("All roles", "全部角色"));
        AddFilter("self", L("Me", "我"));
        foreach (var member in ProjectRoles(store.Read()))
            AddFilter(StringValue(member["id"]), StringValue(member["name"]));
        roleMenu.Items.Add(new ToolStripSeparator());
        roleMenu.Items.Add(L("Manage roles…", "管理角色…"), null, async (_, _) => await SafeAsync(async () =>
        {
            if (state.Scope != scope || !state.ShowingProjectLog || !await FlushAsync()) return;
            workspace.Focus();
            await ExecuteAsync("window.workspace.showProjectRoles()");
        }));
        roleMenu.Show(logRole, new Point(0, logRole.Height));

        void AddFilter(string id, string text)
        {
            var item = new ToolStripMenuItem(text.Replace("&", "&&")) { Checked = id == state.ProjectLogMemberID };
            item.Click += async (_, _) =>
            {
                if (state.Scope == scope) await SafeAsync(() => FilterProjectLogAsync(id));
            };
            roleMenu.Items.Add(item);
        }
    }

    private void RefreshProjectToolbar(JsonObject ledger, ScopeItem? scope)
    {
        toolbarProject = scope?.Key.StartsWith("project:", StringComparison.Ordinal) == true ? scope : null;
        if (toolbarProject is null) state.ShowingProjectLog = false;
        var log = state.ShowingProjectLog;
        var project = toolbarProject is not null;
        scopeTitle.Visible = add.Visible = !project;
        projectToolbar.Visible = project;
        SizeSearchBox();
        searchHint.Text = log ? L("Search daily logs", "搜索日结记录") : project ? L("Search tasks", "搜索任务")
            : L("Search tasks and attachments", "搜索任务和附件");
        search.AccessibleName = searchHint.Text;
        var query = log ? state.ProjectLogSearch : state.Search;
        if (search.Text != query && (searchingLogs != log || !search.Focused)) search.Text = query;
        searchingLogs = log;
        UpdateSearchHint();
        if (!project) return;

        projectToolbar.AccessibleName = scopeTitle.Text;
        logList.Visible = logTimeline.Visible = logRole.Visible = logExport.Visible = log;
        Describe(projectTasks, L("My tasks", "我的任务"));
        Describe(projectLog, L("Project daily log", "项目日结记录"));
        Describe(projectAdd, log ? L("New daily log entry", "新增日结记录") : L("New task", "新增任务"));
        if (log)
        {
            Describe(logList, L("Vertical list", "纵向列表"));
            Describe(logTimeline, L("Horizontal timeline", "横向时间线"));
            Describe(logExport, L("Export", "导出"));
            projectTips.SetToolTip(logExport, L("Export daily log by date", "按日期导出日结记录"));
            var selected = ProjectRoles(ledger).FirstOrDefault(member =>
                state.ProjectLogMemberID.Equals(StringValue(member["id"]), StringComparison.OrdinalIgnoreCase));
            if (state.ProjectLogMemberID != "self")
                state.ProjectLogMemberID = selected is null ? "all" : StringValue(selected["id"]);
            Describe(logRole, selected is not null ? StringValue(selected["name"]) :
                state.ProjectLogMemberID == "self" ? L("Me", "我") : L("All roles", "全部角色"));
        }
        LayoutProjectToolbar();

        void Describe(Button button, string text)
        {
            button.AccessibleName = text;
            projectTips.SetToolTip(button, text);
        }
    }

    private void SizeSearchBox()
    {
        top.ColumnStyles[2].Width = toolbarProject is null ? LogicalToDeviceUnits(238) :
            Math.Clamp(top.Width / 6, LogicalToDeviceUnits(100), LogicalToDeviceUnits(190));
    }

    private void LayoutProjectToolbar()
    {
        if (toolbarProject is not { } project) return;
        int D(int n) => LogicalToDeviceUnits(n);
        int Measure(Button button) => TextRenderer.MeasureText(button.AccessibleName, Font).Width;
        var right = projectToolbar.Width;
        var h = D(32);
        var y = (projectToolbar.Height - h) / 2;
        var tasksWidth = Measure(projectTasks) + D(38);
        var logWidth = Measure(projectLog) + D(38);
        if (state.ShowingProjectLog)
        {
            // Collapse the secondary controls before hiding the tab labels.
            var spare = right - tasksWidth - logWidth - 3 * h - D(144);
            var roleWidth = Math.Min(D(165), Measure(logRole) + D(56));
            if (spare < roleWidth + h) roleWidth = D(42);
            var exportWidth = Measure(logExport) + D(38);
            if (spare < roleWidth + exportWidth) exportWidth = h;
            logExport.SetBounds(right - exportWidth, y, exportWidth, h);
            right -= exportWidth + D(8);
            logRole.SetBounds(right - roleWidth, y, roleWidth, h);
            right -= roleWidth + D(8);
            logTimeline.SetBounds(right - h, y, h, h);
            logList.SetBounds(right - 2 * h, y, h, h);
            right -= 2 * h + D(8);
        }
        if (right < tasksWidth + logWidth + D(120)) tasksWidth = logWidth = h;
        var available = right - tasksWidth - logWidth - h - D(16);
        var titleWidth = TextRenderer.MeasureText(project.Title, scopeTitle.Font).Width;
        var (total, current) = ProjectCountWidths(project);
        var start = Math.Clamp(titleWidth + total + current + D(51), 0, Math.Max(0, available));
        projectTasks.SetBounds(start, y, tasksWidth, h);
        projectLog.SetBounds(projectTasks.Right + D(6), y, logWidth, h);
        projectAdd.SetBounds(projectLog.Right + D(8), y, h, h);
        projectToolbar.Invalidate(true);
    }

    private (int Total, int Current) ProjectCountWidths(ScopeItem project)
    {
        var total = project.Count > 0 ? TextRenderer.MeasureText(project.Count.ToString(), Font).Width : 0;
        var current = project.PeriodCount > 0 ? Math.Max(LogicalToDeviceUnits(22),
            TextRenderer.MeasureText(project.PeriodCount.ToString(), Font).Width + LogicalToDeviceUnits(4)) : 0;
        return (total, current);
    }

    private void DrawProjectHeading(object? sender, PaintEventArgs e)
    {
        if (toolbarProject is not { } project) return;
        int D(int n) => LogicalToDeviceUnits(n);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var mid = projectToolbar.Height / 2;
        var right = projectTasks.Left - D(12);
        if (right <= D(24)) return;
        using var divider = new Pen(Color.FromArgb(50, muted));
        g.DrawLine(divider, right, mid - D(10), right, mid + D(10));
        right -= D(12);
        using var dot = new SolidBrush(ColorTranslator.FromHtml("#" + project.Color!.TrimStart('#')));
        g.FillEllipse(dot, 0, mid - D(4), D(9), D(9));
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        var (totalWidth, badgeWidth) = ProjectCountWidths(project);
        if (totalWidth > 0 && right >= totalWidth + badgeWidth + D(44))
        {
            right -= totalWidth;
            TextRenderer.DrawText(g, project.Count.ToString(), Font, new Rectangle(right, 0, totalWidth, projectToolbar.Height), muted, flags);
            if (badgeWidth > 0)
            {
                right -= badgeWidth + D(4);
                var badge = new Rectangle(right, mid - D(11), badgeWidth, D(22));
                using var fill = new SolidBrush(panel);
                g.FillRoundedRectangle(fill, badge, new Size(D(11), D(11)));
                TextRenderer.DrawText(g, project.PeriodCount.ToString(), Font, badge, ink, flags | TextFormatFlags.HorizontalCenter);
            }
            right -= D(5);
        }
        TextRenderer.DrawText(g, project.Title, scopeTitle.Font, new Rectangle(D(13), 0, right - D(13), projectToolbar.Height),
            ink, flags | TextFormatFlags.EndEllipsis);
    }

    private void DrawProjectButton(object? sender, PaintEventArgs e)
    {
        if (sender is not Button button) return;
        int D(int n) => LogicalToDeviceUnits(n);
        var g = e.Graphics;
        g.Clear(canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var segment = button == logList || button == logTimeline;
        var selected = button == projectTasks && !state.ShowingProjectLog || button == projectLog && state.ShowingProjectLog
            || button == logTimeline && state.ProjectLogHorizontal || button == logList && !state.ProjectLogHorizontal;
        var hover = button.ClientRectangle.Contains(button.PointToClient(Cursor.Position));
        var color = selected ? accent : hover || button == projectAdd ? ink : muted;
        var bounds = new Rectangle(0, 0, button.Width - 1, button.Height - 1);
        if (segment)
        {
            using var group = new SolidBrush(panel);
            g.FillRoundedRectangle(group, bounds, new Size(D(9), D(9)));
            g.FillRectangle(group, button == logList ? bounds.Width / 2 : 0, 0, bounds.Width / 2 + 1, bounds.Height);
            bounds.Inflate(-D(2), -D(2));
        }
        if (hover || selected || !segment && button != projectAdd)
        {
            var radius = segment ? D(7) : bounds.Height / 2;
            using var fill = new SolidBrush(selected ? segment ? canvas : active : hover ? active : panel);
            using var line = new Pen(Color.FromArgb(selected ? 65 : 30, color));
            g.FillRoundedRectangle(fill, bounds, new Size(radius, radius));
            g.DrawRoundedRectangle(line, bounds, new Size(radius, radius));
        }
        var labeled = button.Width > D(48);
        var mid = button.Height / 2;
        var x = labeled ? D(19) : button == logRole ? D(14) : button.Width / 2;
        using var pen = new Pen(color, 1.45f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var saved = g.Save();
        g.TranslateTransform(x, mid);
        g.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
        if (button == projectAdd)
        {
            g.DrawLine(pen, -7, 0, 7, 0);
            g.DrawLine(pen, 0, -7, 0, 7);
        }
        else if (button == logExport)
        {
            g.DrawLine(pen, 0, -7, 0, 2);
            g.DrawLines(pen, new Point[] { new(-4, -2), new(0, 2), new(4, -2) });
            g.DrawLines(pen, new Point[] { new(-7, 2), new(-7, 6), new(7, 6), new(7, 2) });
        }
        else if (segment)
        {
            if (button == logTimeline) g.RotateTransform(90);
            g.DrawRectangle(pen, -6, -5, 12, 3);
            g.DrawRectangle(pen, -6, 2, 12, 3);
        }
        else if (button == logRole)
        {
            g.DrawEllipse(pen, -5, -6, 6, 6);
            g.DrawArc(pen, -8, 2, 12, 8, 180, 180);
            g.DrawArc(pen, 0, -5, 6, 5, -65, 130);
            g.DrawArc(pen, 0, 2, 14, 8, -75, 75);
            var arrow = (button.Width - x) * 96f / DeviceDpi - 13;
            g.DrawLine(pen, arrow - 3, -1, arrow, 2);
            g.DrawLine(pen, arrow, 2, arrow + 3, -1);
        }
        else if (button == projectTasks)
        {
            g.DrawRoundedRectangle(pen, new Rectangle(-6, -6, 12, 12), new Size(2, 2));
            foreach (var y in new[] { -2, 2 })
            {
                g.DrawLine(pen, -4, y, -3, y + 1);
                g.DrawLine(pen, -3, y + 1, -1, y - 1);
                g.DrawLine(pen, 1, y, 4, y);
            }
        }
        else
        {
            g.DrawRoundedRectangle(pen, new Rectangle(-5, -6, 10, 12), new Size(1, 1));
            g.DrawLine(pen, -5, 3, 5, 3);
            g.DrawLine(pen, -2, -3, 2, -3);
            g.DrawLine(pen, -2, 0, 1, 0);
        }
        g.Restore(saved);
        if (labeled)
        {
            var label = new Rectangle(D(31), 0, button.Width - D(button == logRole ? 54 : 38), button.Height);
            TextRenderer.DrawText(g, button.AccessibleName, Font, label, color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        if (button.Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(bounds, -3, -3));
    }
}
