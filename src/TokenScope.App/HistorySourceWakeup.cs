using System.IO;
using System.Threading.Channels;
using TokenScope.Core.Configuration;
using TokenScope.Core.IO;
using TokenScope.Core.History;

namespace TokenScope.App;

/// <summary>
/// Interrupts history idle backoff when a new rollout or archive appears.
/// Regular appends still use the existing active/quiet cadence.
/// </summary>
internal sealed class HistorySourceWakeup : IDisposable
{
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
    private readonly List<FileSystemWatcher> _watchers = [];

    private readonly CodexHistoryBackfill? _history;

    public HistorySourceWakeup(string sessionsRoot, string? archivedSessionsRoot,
        FixtureSources? fixture = null, CodexHistoryBackfill? history = null)
    {
        _history = history;
        if (_history is not null) _history.ActiveSourceAdvanced += SignalAdvance;
        foreach (var root in new[] { sessionsRoot, archivedSessionsRoot }
                     .OfType<string>()
                     .Where(Directory.Exists)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(fixture?.RequireSourcePath(root) ?? root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName
                };
                watcher.Filters.Add("*.jsonl");
                watcher.Filters.Add("*.jsonl.zst");
                watcher.Created += Signal;
                watcher.Renamed += Signal;
                watcher.Error += Signal;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception)
                || exception is ArgumentException && !Directory.Exists(root))
            {
                // The regular sweep remains the fallback for an unavailable watch.
                watcher?.Dispose();
            }
        }
    }

    /// <param name="backlog">More active work is already queued: the next file must not wait for the settle time.</param>
    public async Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken, bool backlog = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(delay);
        try
        {
            await _changes.Reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // A creation notification can arrive before the writer flushes its first lines. With nothing
        // else queued, the appends of the next two seconds then share one batch and one commit; with
        // a backlog every batch would pay that wait, so only the short settle time applies.
        await Task.Delay(backlog ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2), cancellationToken);
        _changes.Reader.TryRead(out _);
    }

    private void SignalAdvance() => _changes.Writer.TryWrite(true);

    private int _discovery;

    /// <summary>True once after a new, renamed or unobservable source was signalled.</summary>
    public bool TakeDiscovery() => Interlocked.Exchange(ref _discovery, 0) == 1;

    private void Signal(object sender, EventArgs args)
    {
        Interlocked.Exchange(ref _discovery, 1);
        SignalAdvance();
    }

    public void Dispose()
    {
        if (_history is not null) _history.ActiveSourceAdvanced -= SignalAdvance;
        _changes.Writer.TryComplete();
        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }
    }
}
