using StellarisAIBridge.Core.Abstractions;

namespace StellarisAIBridge.Infrastructure.Services;

/// <summary>
/// Read-only save preview backed by the same bounded streaming parser used for durable indexes.
/// It never extracts a gamestate text cache and never builds a whole-save syntax tree.
/// </summary>
public sealed class SavePreviewService : ISavePreviewService, IDisposable
{
    public const long MaxGamestateBytes = StellarisSaveIndexer.MaxGamestateBytes;

    private readonly IStellarisSaveIndexer _indexer;
    private readonly bool _ownsIndexer;

    public SavePreviewService(Configuration.RuntimePaths paths)
        : this(new StellarisSaveIndexer(), ownsIndexer: true)
    {
        _ = paths;
    }

    public SavePreviewService(Configuration.RuntimePaths paths, IStellarisSaveIndexer indexer)
        : this(indexer, ownsIndexer: false)
    {
        _ = paths;
    }

    private SavePreviewService(IStellarisSaveIndexer indexer, bool ownsIndexer)
    {
        _indexer = indexer;
        _ownsIndexer = ownsIndexer;
    }

    public Task<SavePreview> PreviewAsync(string path, CancellationToken cancellationToken) =>
        _indexer.PreviewAsync(path, cancellationToken);

    public void Dispose()
    {
        if (_ownsIndexer && _indexer is IDisposable disposable) disposable.Dispose();
    }
}
