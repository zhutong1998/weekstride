namespace WeekStride;

internal sealed class SettingsDialog : Form
{
    private sealed record Choice(string Value, string Caption)
    {
        public override string ToString() => Caption;
    }

    public SettingsDialog(DesktopSettings preferences, bool dark, string language,
        Action<IWin32Window> exportBackup, Action<IWin32Window> restoreBackup)
    {
        string L(string english, string chinese) => language.StartsWith("zh", StringComparison.Ordinal) ? chinese : english;
        Text = L("WeekStride Settings", "WeekStride 设置");
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(490, 410);
        ClientSize = new Size(548, 578);
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = dark ? Color.FromArgb(29, 32, 38) : Color.FromArgb(248, 250, 252);
        ForeColor = dark ? Color.FromArgb(239, 242, 247) : Color.FromArgb(32, 42, 54);

        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var form = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(20, 8, 22, 8) };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        viewport.Controls.Add(form);
        Controls.Add(viewport);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 60,
            Padding = new Padding(12, 7, 12, 7), WrapContents = false
        };
        var save = Button(L("Save", "保存"), DialogResult.OK);
        var cancel = Button(L("Cancel", "取消"), DialogResult.Cancel);
        AcceptButton = save;
        CancelButton = cancel;
        footer.Controls.AddRange([save, cancel]);
        Controls.Add(footer);

        void Add(string title, Control control)
        {
            var row = form.RowCount++;
            form.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            form.Controls.Add(new Label { Text = title, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
            control.AccessibleName = title;
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            control.BackColor = BackColor;
            control.ForeColor = ForeColor;
            form.Controls.Add(control, 1, row);
        }

        ComboBox Select(string title, string selected, params Choice[] choices)
        {
            var selector = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            selector.Items.AddRange(choices);
            var index = Array.FindIndex(choices, option => option.Value == selected);
            selector.SelectedIndex = index >= 0 ? index : 0;
            Add(title, selector);
            return selector;
        }

        CheckBox Toggle(string title, bool checkedValue)
        {
            var control = new CheckBox { Checked = checkedValue };
            Add(title, control);
            return control;
        }

        static string Selected(ComboBox options) => ((Choice)options.SelectedItem!).Value;
        var languageChoice = Select(L("Language", "语言"), preferences.Language,
            new("system", L("System", "跟随系统")), new("en", "English"), new("zh", "简体中文"));
        var appearance = Select(L("Appearance", "外观"), preferences.Appearance,
            new("system", L("System", "跟随系统")), new("light", L("Light", "浅色")), new("dark", L("Dark", "深色")));
        var columns = Select(L("Task columns", "任务列数"), preferences.Columns.ToString(),
            new("1", L("One", "一列")), new("2", L("Two", "两列")), new("3", L("Three", "三列")), new("4", L("Adaptive", "自适应")));
        var details = Select(L("Task details", "任务详情"), preferences.DetailsMode,
            new("expanded", L("Show details in list", "显示详情")), new("titles", L("Titles first", "仅标题，可展开")));
        var fontSize = new NumericUpDown { Minimum = 85, Maximum = 125, Increment = 5,
            Value = Math.Clamp((int)Math.Round(preferences.TextScale * 100), 85, 125) };
        Add(L("Text size (%)", "字号 (%)"), fontSize);
        var week = Select(L("Week starts on", "每周从这一天开始"), preferences.WeekStart.ToString(),
            new("2", L("Monday", "星期一")), new("3", L("Tuesday", "星期二")), new("4", L("Wednesday", "星期三")),
            new("5", L("Thursday", "星期四")), new("6", L("Friday", "星期五")), new("7", L("Saturday", "星期六")), new("1", L("Sunday", "星期日")));
        var unit = Select(L("Work cycle", "工作周期"), preferences.CycleUnit == "month" ? "month" : preferences.CycleDays is 7 or 14 or 21 or 28 ? preferences.CycleDays.ToString() : "custom",
            new("7", L("One week", "一周")), new("14", L("Two weeks", "两周")), new("21", L("Three weeks", "三周")),
            new("28", L("Four weeks", "四周")), new("month", L("Calendar month", "自然月")), new("custom", L("Custom", "自定义")));
        var length = new NumericUpDown { Minimum = 1, Maximum = 365, Value = Math.Clamp(preferences.CycleDays, 1, 365) };
        Add(L("Custom cycle (days)", "自定义周期（天）"), length);
        length.Enabled = Selected(unit) == "custom";
        unit.SelectedIndexChanged += (_, _) => length.Enabled = Selected(unit) == "custom";
        var tabStyle = Select(L("Cycle tabs", "周期标签"), preferences.CycleTabStyle,
            new("compact", L("Compact", "简约")), new("detailed", L("Detailed", "明细")));
        var dateStyle = Select(L("Cycle tab dates", "周期日期"), preferences.CycleDateStyle,
            new("range", L("Start and end", "起止日期")), new("start", L("Start only", "仅开始")), new("end", L("End only", "仅结束")));
        var transition = Select(L("View transitions", "页面切换效果"), preferences.Transition,
            new("slide", L("Slide", "滑动")), new("slideFade", L("Slide and fade", "滑动与淡入淡出")),
            new("scaleFade", L("Scale and fade", "缩放与淡入淡出")), new("none", L("None", "关闭")));
        var reduced = Toggle(L("Reduce motion", "减少动态效果"), preferences.ReduceMotion);
        var reminders = Toggle(L("Task reminders", "任务提醒"), preferences.Reminders);
        var tray = Toggle(L("Keep running in the tray", "关闭窗口时留在托盘"), preferences.CloseToTray);
        var backup = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        var export = Button(L("Export…", "导出…"));
        var restore = Button(L("Restore…", "恢复…"));
        export.Click += (_, _) => exportBackup(this);
        restore.Click += (_, _) => restoreBackup(this);
        backup.Controls.AddRange([export, restore]);
        Add(L("Backup and restore", "备份与恢复"), backup);

        save.Click += (_, _) =>
        {
            preferences.Language = Selected(languageChoice);
            preferences.Appearance = Selected(appearance);
            preferences.Columns = int.Parse(Selected(columns));
            preferences.DetailsMode = Selected(details);
            preferences.TextScale = (double)fontSize.Value / 100;
            preferences.WeekStart = int.Parse(Selected(week));
            var cycle = Selected(unit);
            preferences.CycleUnit = cycle == "month" ? "month" : "days";
            preferences.CycleDays = cycle == "custom" ? (int)length.Value : int.TryParse(cycle, out var days) ? days : preferences.CycleDays;
            preferences.CycleTabStyle = Selected(tabStyle);
            preferences.CycleDateStyle = Selected(dateStyle);
            preferences.Transition = Selected(transition);
            preferences.ReduceMotion = reduced.Checked;
            preferences.Reminders = reminders.Checked;
            preferences.CloseToTray = tray.Checked;
        };
    }

    private Button Button(string text, DialogResult result = DialogResult.None) => new()
    {
        Text = text, DialogResult = result, AutoSize = true, MinimumSize = new Size(76, 28), ForeColor = ForeColor,
        FlatStyle = FlatStyle.Flat, BackColor = BackColor
    };
}
