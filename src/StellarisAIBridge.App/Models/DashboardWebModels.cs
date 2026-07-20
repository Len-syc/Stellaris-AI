namespace StellarisAIBridge.App.Models;

public sealed record DashboardState(
    long Revision,
    DashboardContext Context,
    DashboardOptions Options,
    IReadOnlyList<DashboardPriority> Priorities,
    IReadOnlyList<DashboardSupplyNode> SupplyNodes,
    DashboardResourceChart ResourceChart,
    IReadOnlyList<DashboardAgenda> Agendas,
    IReadOnlyList<DashboardTimelineItem> Timeline,
    string EmptyMessage)
{
    public static DashboardState Waiting(string message, long revision = 0) => new(
        revision,
        new DashboardContext("ORBITAL / 等待帝国", message, "帝国态势", "—", message, "尚未解析"),
        DashboardOptions.Default,
        [],
        [],
        DashboardResourceChart.Waiting,
        [],
        [],
        message);
}

public sealed record DashboardContext(
    string Brand,
    string BrandSubtitle,
    string PageTitle,
    string GameDate,
    string LiveStatus,
    string SaveStatus);

public sealed record DashboardOptions(
    string SupplyMode,
    bool BottlenecksOnly,
    IReadOnlyList<string> SupplyModes,
    IReadOnlyList<string> VisibleResourceKeys)
{
    public static DashboardOptions Default { get; } = new("全部链路", false, ["全部链路", "合金供给", "科研链路"], []);
}

public sealed record DashboardPriority(
    string Id,
    string Number,
    string Severity,
    string Title,
    string Detail,
    string Domain,
    string Entity,
    string Timing);

public sealed record DashboardSupplyNode(
    string Id,
    string Stage,
    string Name,
    string Metric,
    string Detail,
    string Severity,
    string Source,
    string GameDate,
    bool IsBottleneck);

public sealed record DashboardResourceChart(
    string RangeLabel,
    IReadOnlyList<DashboardChartLabel> AxisLabels,
    IReadOnlyList<DashboardChartLabel> MonthLabels,
    IReadOnlyList<DashboardResourceSeries> Series)
{
    public static DashboardResourceChart Waiting { get; } = new("等待历史完整快照", [], [], []);
}

public sealed record DashboardChartLabel(string Text, double X, double Y);

public sealed record DashboardResourceSeries(
    string Key,
    string Name,
    string Value,
    string Change,
    string Tone,
    bool IsVisible,
    IReadOnlyList<DashboardChartPoint> Points);

public sealed record DashboardChartPoint(double X, double Y);

public sealed record DashboardAgenda(
    string Id,
    string Title,
    string Stage,
    string Support,
    string Remaining,
    string Impact,
    string Position,
    string Source,
    string GameDate);

public sealed record DashboardTimelineItem(string Category, string Title, string Detail, string Severity);
