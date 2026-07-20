namespace StellarisAIBridge.App.Models;

/// <summary>
/// JSON-safe projection consumed by the Web-based Galactic Codex home page.
/// Local filesystem locations remain owned by C# and are never included here.
/// </summary>
public sealed record KnowledgeState(
    string Title,
    string Subtitle,
    string Status,
    IReadOnlyList<KnowledgeModuleState> Modules);

public sealed record KnowledgeModuleState(
    string Id,
    string Name,
    string Version,
    string Description,
    bool IsAvailable,
    string AvailabilityMessage);
