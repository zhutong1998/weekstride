using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WeekStride;

public sealed class WorkspaceState
{
    public string Scope
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            ShowingProjectLog = false;
            ProjectLogMemberID = "all";
            ProjectLogSearch = "";
        }
    } = "all";
    public bool ShowingProjectLog { get; set; }
    public bool ProjectLogHorizontal { get; set; } = true;
    public string ProjectLogMemberID { get; set; } = "all";
    public string ProjectLogSearch { get; set; } = "";
    public string Plan { get; set; } = "all";
    public int Year { get; set; } = DateTime.Today.Year;
    public string Search { get; set; } = "";
    public string Language { get; set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-Hans" : "en";
    public bool Dark { get; set; }
    public int Columns { get; set; } = 1;
    public string DetailsMode { get; set; } = "expanded";
    public double TextScale { get; set; } = 1;
    public int WeekStart { get; set; } = 5;
    public int CycleDays { get; set; } = 7;
    public string CycleUnit { get; set; } = "days";
    public double CycleAnchor { get; set; }
    public string CycleTabStyle { get; set; } = "compact";
    public string CycleDateStyle { get; set; } = "range";
    public string TimeFormat { get; set; } = "system";
    public bool ReduceMotion { get; set; }
    public string Transition { get; set; } = "slide";

    [JsonIgnore] public JsonObject? Draft { get; set; }
    [JsonIgnore] public JsonObject? Reveal { get; set; }
    [JsonIgnore] public DateTimeOffset? ReferenceTime { get; set; }

    internal HashSet<string> KnownTasks { get; set; } = [];
    internal string? LastScope { get; set; }
    internal string? LastPlan { get; set; }
    internal int LastYear { get; set; }
}
