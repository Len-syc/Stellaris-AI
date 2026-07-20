using CommunityToolkit.Mvvm.ComponentModel;

namespace StellarisAIBridge.App.Models;

public sealed class SupplyNodeModel
{
    public SupplyNodeModel(string id, string stage, string name, string metric, string status, string severity)
    {
        Id = id;
        Stage = stage;
        Name = name;
        Metric = metric;
        Status = status;
        Severity = severity;
    }

    public string Id { get; }
    public string Stage { get; }
    public string Name { get; }
    public string Metric { get; }
    public string Status { get; }
    public string Severity { get; }
    public bool IsBottleneck => Severity is "Risk" or "Watch";
}

public sealed class ResourceSeriesModel : ObservableObject
{
    private bool _isVisible;

    public ResourceSeriesModel(string key, string name, string value, string change, string tone, System.Windows.Media.Geometry geometry, bool isVisible)
    {
        Key = key;
        Name = name;
        Value = value;
        Change = change;
        Tone = tone;
        Geometry = geometry;
        _isVisible = isVisible;
    }

    public string Key { get; }
    public string Name { get; }
    public string Value { get; }
    public string Change { get; }
    public string Tone { get; }
    public System.Windows.Media.Geometry Geometry { get; }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }
}

public sealed record AgendaItemModel(
    string Title,
    string State,
    string StateTone,
    string Support,
    string Duration,
    double Progress,
    string Impact,
    string Position,
    string Source);

public sealed record ChangeLogItemModel(string Time, string Detail, string Severity);

public sealed record PriorityItemModel(string Number, string Title, string Detail, string Priority, string Domain, string Timing);

public sealed record ChartLabelModel(string Text, double X, double Y);
