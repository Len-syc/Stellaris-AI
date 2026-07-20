using StellarisAIBridge.App.Services;

namespace StellarisAIBridge.App.ViewModels;

/// <summary>
/// Keeps the Shell navigation contract while C# owns the Galactic Codex read model.
/// </summary>
public sealed class KnowledgeViewModel(KnowledgeStateService state)
{
    public Task RefreshAsync() => state.RefreshAsync();
}
