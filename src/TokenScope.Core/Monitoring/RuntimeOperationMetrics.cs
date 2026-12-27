using System.Diagnostics;

namespace TokenScope.Core.Monitoring;

public sealed record RuntimeOperationAggregate(
    string Operation,
    long Count,
    long FailureCount,
    long CancellationCount,
    double TotalMilliseconds,
    double MaximumMilliseconds,
    double LastMilliseconds,
    DateTimeOffset LastFinishedAt);

public sealed record RuntimeOperationEvent(
    long Sequence,
    string Operation,
    string Outcome,
    double DurationMilliseconds,
    DateTimeOffset FinishedAt);

public sealed record RuntimeOperationMetricsSnapshot(
    DateTimeOffset GeneratedAt,
    IReadOnlyList<RuntimeOperationAggregate> Operations,
    IReadOnlyList<RuntimeOperationEvent> RecentEvents,
    long DroppedOperationNames);

internal readonly record struct CodexActivitySignalSnapshot(
    long Revision,
    DateTimeOffset? LastObservedAt);

/// <summary>
/// Process-local, bounded operational telemetry. It stores operation names and
/// timings only; callers cannot attach paths, prompts, responses, or arbitrary
/// payloads.
/// </summary>
public sealed class RuntimeOperationMetrics
{
    private const string OverflowOperation = "runtime.other";
    private readonly object _sync = new();
    private readonly Dictionary<string, MutableAggregate> _aggregates =
        new(StringComparer.Ordinal);
    private readonly RuntimeOperationEvent?[] _recent;
    private readonly int _maximumOperationNames;
    private long _nextSequence;
    private long _droppedOperationNames;
    private long _codexActivityRevision;
    private long _lastCodexActivityUtcTicks;

    public RuntimeOperationMetrics(
        int recentEventCapacity = 128,
        int maximumOperationNames = 96)
    {
        if (recentEventCapacity is < 1 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(recentEventCapacity));
        }

        if (maximumOperationNames is < 1 or > 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumOperationNames));
        }

        _recent = new RuntimeOperationEvent[recentEventCapacity];
        _maximumOperationNames = maximumOperationNames;
    }

    public RuntimeOperationMeasurement Measure(string operation) =>
        new(this, NormalizeOperation(operation));

    public async Task MeasureAsync(
        string operation,
        Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var measurement = Measure(operation);
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            measurement.MarkCancelled();
            throw;
        }
        catch
        {
            measurement.MarkFailed();
            throw;
        }
    }

    public async Task<T> MeasureAsync<T>(
        string operation,
        Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var measurement = Measure(operation);
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
        {
            measurement.MarkCancelled();
            throw;
        }
        catch
        {
            measurement.MarkFailed();
            throw;
        }
    }

    public RuntimeOperationMetricsSnapshot Snapshot()
    {
        lock (_sync)
        {
            var operations = _aggregates
                .Select(
                    static pair => new RuntimeOperationAggregate(
                        pair.Key,
                        pair.Value.Count,
                        pair.Value.FailureCount,
                        pair.Value.CancellationCount,
                        pair.Value.TotalMilliseconds,
                        pair.Value.MaximumMilliseconds,
                        pair.Value.LastMilliseconds,
                        pair.Value.LastFinishedAt))
                .OrderBy(static item => item.Operation, StringComparer.Ordinal)
                .ToArray();
            var recent = _recent
                .Where(static item => item is not null)
                .Select(static item => item!)
                .OrderBy(static item => item.Sequence)
                .ToArray();
            return new RuntimeOperationMetricsSnapshot(
                DateTimeOffset.UtcNow,
                operations,
                recent,
                _droppedOperationNames);
        }
    }

    /// <summary>
    /// Records a process-local, payload-free signal that a Codex JSONL source
    /// successfully advanced. The monotonically increasing revision lets
    /// consumers react to new work without treating a long-lived Codex process
    /// as perpetual activity.
    /// </summary>
    internal void MarkCodexActivity()
    {
        Interlocked.Exchange(
            ref _lastCodexActivityUtcTicks,
            DateTimeOffset.UtcNow.UtcTicks);
        Interlocked.Increment(ref _codexActivityRevision);
    }

    internal CodexActivitySignalSnapshot GetCodexActivitySignal()
    {
        var revision = Volatile.Read(ref _codexActivityRevision);
        var ticks = Volatile.Read(ref _lastCodexActivityUtcTicks);
        return new CodexActivitySignalSnapshot(
            revision,
            ticks <= 0
                ? null
                : new DateTimeOffset(ticks, TimeSpan.Zero));
    }

    internal void Record(
        string operation,
        string outcome,
        double durationMilliseconds)
    {
        var finishedAt = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (!_aggregates.TryGetValue(operation, out var aggregate))
            {
                if (_aggregates.Count >= _maximumOperationNames)
                {
                    operation = OverflowOperation;
                    _droppedOperationNames++;
                }

                if (!_aggregates.TryGetValue(operation, out aggregate))
                {
                    aggregate = new MutableAggregate();
                    _aggregates.Add(operation, aggregate);
                }
            }

            aggregate.Count++;
            if (string.Equals(outcome, "failed", StringComparison.Ordinal))
            {
                aggregate.FailureCount++;
            }
            else if (string.Equals(outcome, "cancelled", StringComparison.Ordinal))
            {
                aggregate.CancellationCount++;
            }

            aggregate.TotalMilliseconds += durationMilliseconds;
            aggregate.MaximumMilliseconds = Math.Max(
                aggregate.MaximumMilliseconds,
                durationMilliseconds);
            aggregate.LastMilliseconds = durationMilliseconds;
            aggregate.LastFinishedAt = finishedAt;

            var sequence = ++_nextSequence;
            _recent[(sequence - 1) % _recent.Length] = new RuntimeOperationEvent(
                sequence,
                operation,
                outcome,
                durationMilliseconds,
                finishedAt);
        }
    }

    private static string NormalizeOperation(string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        var normalized = new string(
            operation.Trim()
                .Take(96)
                .Select(static character => char.IsControl(character) ? '_' : character)
                .ToArray());
        return normalized.Length == 0 ? "runtime.unnamed" : normalized;
    }

    private sealed class MutableAggregate
    {
        public long Count;
        public long FailureCount;
        public long CancellationCount;
        public double TotalMilliseconds;
        public double MaximumMilliseconds;
        public double LastMilliseconds;
        public DateTimeOffset LastFinishedAt;
    }
}

public sealed class RuntimeOperationMeasurement : IDisposable
{
    private RuntimeOperationMetrics? _owner;
    private readonly string _operation;
    private readonly long _startedAt;
    private string _outcome = "succeeded";

    internal RuntimeOperationMeasurement(
        RuntimeOperationMetrics owner,
        string operation)
    {
        _owner = owner;
        _operation = operation;
        _startedAt = Stopwatch.GetTimestamp();
    }

    public void MarkFailed() => _outcome = "failed";

    public void MarkCancelled() => _outcome = "cancelled";

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner is null)
        {
            return;
        }

        owner.Record(
            _operation,
            _outcome,
            Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds);
    }
}
