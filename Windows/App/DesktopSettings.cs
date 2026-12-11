using System.Text.Json;

namespace WeekStride;

internal sealed class DesktopSettings
{
    public string Language { get; set; } = "system";
    public string Appearance { get; set; } = "system";
    public int Columns { get; set; } = 1;
    public string DetailsMode { get; set; } = "expanded";
    public double TextScale { get; set; } = 1;
    public int WeekStart { get; set; } = 5;
    public int CycleDays { get; set; } = 7;
    public string CycleUnit { get; set; } = "days";
    public double CycleAnchor { get; set; }
    public string CycleTabStyle { get; set; } = "compact";
    public string CycleDateStyle { get; set; } = "range";
    public string Transition { get; set; } = "slide";
    public bool ReduceMotion { get; set; }
    public bool Reminders { get; set; } = true;
    public bool CloseToTray { get; set; }
    public Dictionary<string, string> ScopePlans { get; set; } = [];
    public Dictionary<string, double> Notified { get; set; } = [];

    public static DesktopSettings Load(string directory)
    {
        var path = Path.Combine(directory, "settings.json");
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(path)) ?? new();
        }
        catch (JsonException) { }
        return new();
    }

    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "settings.json");
        var temporary = Path.Combine(directory, $"settings-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void Apply(WorkspaceState state, bool systemDark)
    {
        state.Language = Language switch
        {
            "en" => "en",
            "zh" => "zh",
            _ => System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en"
        };
        state.Dark = Appearance switch { "dark" => true, "light" => false, _ => systemDark };
        state.Columns = Math.Clamp(Columns, 1, 4);
        state.DetailsMode = DetailsMode == "titles" ? "titles" : "expanded";
        state.TextScale = Math.Clamp(TextScale, 0.85, 1.25);
        state.WeekStart = Math.Clamp(WeekStart, 1, 7);
        state.CycleDays = Math.Clamp(CycleDays, 1, 365);
        state.CycleUnit = CycleUnit == "month" ? "month" : "days";
        state.CycleAnchor = CycleAnchor;
        state.CycleTabStyle = CycleTabStyle == "detailed" ? "detailed" : "compact";
        state.CycleDateStyle = CycleDateStyle is "start" or "end" ? CycleDateStyle : "range";
        state.Transition = Transition is "slide" or "slideFade" or "scaleFade" ? Transition : "none";
        state.ReduceMotion = ReduceMotion || !SystemInformation.IsMenuAnimationEnabled;
    }
}
