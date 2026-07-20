using StellarisAIBridge.Core.Abstractions;
using StellarisAIBridge.Core.Models;
using StellarisAIBridge.Core.Protocol;

namespace StellarisAIBridge.Infrastructure.Services;

public sealed class LiveLogMonitor(Func<string> logPath, Func<int> timeoutSeconds) : ILiveLogMonitor, IDisposable
{
    private const long MaxReadBytes = 16L * 1024 * 1024;
    private static readonly byte[] SnapshotBeginMarker = "SAIB2|BEGIN|"u8.ToArray();
    private readonly LiveStateAssembler _assembler = new(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds())));
    private long _offset;
    private string _identity = "";
    private byte[] _partial = [];
    private byte[] _headSignature = [];
    private bool _protocolSeen;
    private bool _legacySeen;
    private string _protocolError = "";
    private readonly SemaphoreSlim _pollGate = new(1, 1);

    public void Reset()
    {
        _assembler.Reset();
        _offset = 0;
        _identity = "";
        _partial = [];
        _headSignature = [];
        _protocolSeen = false;
        _legacySeen = false;
        _protocolError = "";
    }

    public async Task<LivePollResult> PollAsync(CancellationToken cancellationToken = default)
    {
        await _pollGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PollCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task<LivePollResult> PollCoreAsync(CancellationToken cancellationToken)
    {
        var path = logPath();
        if (!File.Exists(path))
        {
            var hadState = _assembler.CurrentState is not null;
            if (hadState) Reset();
            return new LivePollResult([], [], _protocolSeen, _legacySeen, hadState, [], _protocolError);
        }

        var info = new FileInfo(path);
        var identity = $"{info.FullName}|{info.CreationTimeUtc.Ticks}";
        var head = await ReadHeadAsync(path, cancellationToken).ConfigureAwait(false);
        // A short initial log naturally grows beyond the probe size after an append.
        // Compare the shared prefix so that growth is not misclassified as replacement.
        var replaced = HasHeadChanged(head, _headSignature);
        var sessionChanged = false;
        if (!string.Equals(identity, _identity, StringComparison.Ordinal) || info.Length < _offset || replaced)
        {
            sessionChanged = _assembler.CurrentState is not null;
            Reset();
            _identity = identity;
            // Starting at an arbitrary tail boundary can split a large full snapshot
            // and discard every record because its BEGIN line is missing.
            _offset = await FindLatestSnapshotStartAsync(path, info.Length, cancellationToken).ConfigureAwait(false) ?? info.Length;
        }

        _headSignature = head;
        if (info.Length == _offset)
        {
            return new LivePollResult([], [], _protocolSeen, _legacySeen, sessionChanged, _assembler.Expire(), _protocolError);
        }

        var readStart = _offset;
        var readLength = (int)Math.Min(MaxReadBytes, info.Length - readStart);
        var bytes = new byte[readLength];
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            stream.Seek(readStart, SeekOrigin.Begin);
            var totalRead = 0;
            while (totalRead < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(totalRead), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                totalRead += read;
            }
            if (totalRead != bytes.Length) Array.Resize(ref bytes, totalRead);
            _offset = readStart + totalRead;
        }

        var joined = new byte[_partial.Length + bytes.Length];
        Buffer.BlockCopy(_partial, 0, joined, 0, _partial.Length);
        Buffer.BlockCopy(bytes, 0, joined, _partial.Length, bytes.Length);
        var text = System.Text.Encoding.UTF8.GetString(joined);
        var lines = text.Split('\n');
        _partial = text.EndsWith('\n') ? [] : System.Text.Encoding.UTF8.GetBytes(lines[^1]);
        var count = text.EndsWith('\n') ? lines.Length : lines.Length - 1;
        var states = new List<GameState>();
        var events = new List<IReadOnlyDictionary<string, string>>();
        var records = new List<TelemetryRecord>();
        var discarded = new List<string>();
        for (var index = 0; index < count; index++)
        {
            var result = _assembler.Feed(lines[index]);
            states.AddRange(result.States);
            events.AddRange(result.Events);
            records.AddRange(result.SafeRecords);
            discarded.AddRange(result.SafeDiscarded);
            _protocolSeen |= result.ProtocolSeen;
            _legacySeen |= result.LegacySeen;
            if (result.ValidBeginSeen) _protocolError = "";
            else if (!string.IsNullOrWhiteSpace(result.ProtocolError)) _protocolError = result.ProtocolError;
            sessionChanged |= result.SessionChanged;
        }
        discarded.AddRange(_assembler.Expire());
        return new LivePollResult(states, events, _protocolSeen, _legacySeen, sessionChanged, discarded, _protocolError, false, records);
    }

    private static async Task<long?> FindLatestSnapshotStartAsync(string path, long length, CancellationToken cancellationToken)
    {
        const int chunkSize = 64 * 1024;
        var cursor = length;
        byte[] suffix = [];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, chunkSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
        while (cursor > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = Math.Max(0, cursor - chunkSize);
            var chunk = new byte[(int)(cursor - start)];
            stream.Seek(start, SeekOrigin.Begin);
            var totalRead = 0;
            while (totalRead < chunk.Length)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(totalRead), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                totalRead += read;
            }
            if (totalRead != chunk.Length) Array.Resize(ref chunk, totalRead);

            var window = new byte[chunk.Length + suffix.Length];
            Buffer.BlockCopy(chunk, 0, window, 0, chunk.Length);
            Buffer.BlockCopy(suffix, 0, window, chunk.Length, suffix.Length);
            var marker = LastIndexOf(window, SnapshotBeginMarker);
            if (marker >= 0)
            {
                var lineStart = marker;
                while (lineStart > 0 && window[lineStart - 1] != (byte)'\n') lineStart--;
                return start + lineStart;
            }

            suffix = window[..Math.Min(window.Length, SnapshotBeginMarker.Length - 1)];
            cursor = start;
        }

        return null;
    }

    private static int LastIndexOf(ReadOnlySpan<byte> value, ReadOnlySpan<byte> needle)
    {
        for (var index = value.Length - needle.Length; index >= 0; index--)
            if (value.Slice(index, needle.Length).SequenceEqual(needle)) return index;
        return -1;
    }

    private static async Task<byte[]> ReadHeadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 512, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[Math.Min(512, (int)Math.Min(stream.Length, 512))];
        _ = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer;
    }

    private static bool HasHeadChanged(byte[] current, byte[] previous)
    {
        if (previous.Length == 0) return false;
        var length = Math.Min(current.Length, previous.Length);
        return !current.AsSpan(0, length).SequenceEqual(previous.AsSpan(0, length));
    }

    public void Dispose() => _pollGate.Dispose();
}
