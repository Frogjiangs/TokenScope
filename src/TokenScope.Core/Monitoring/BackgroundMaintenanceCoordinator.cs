namespace TokenScope.Core.Monitoring;

/// <summary>
/// Keeps heavyweight background maintenance single-flight without coupling the
/// individual maintenance implementations to one another.
/// </summary>
public sealed class BackgroundMaintenanceCoordinator : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RuntimeOperationMetrics _metrics;
    private int _disposed;

    public BackgroundMaintenanceCoordinator(RuntimeOperationMetrics metrics)
    {
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
    }

    internal BackgroundMaintenanceLease? TryAcquire(string operation)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _gate.Wait(0)
            ? new BackgroundMaintenanceLease(_gate, _metrics.Measure($"maintenance.{operation}.run"))
            : null;
    }

    public async ValueTask<BackgroundMaintenanceLease> AcquireAsync(
        string operation,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        await _metrics.MeasureAsync(
            $"maintenance.{operation}.wait",
            async () => await _gate.WaitAsync(cancellationToken));
        return new BackgroundMaintenanceLease(
            _gate,
            _metrics.Measure($"maintenance.{operation}.run"));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _gate.Dispose();
        }
    }
}

public sealed class BackgroundMaintenanceLease : IAsyncDisposable, IDisposable
{
    private SemaphoreSlim? _gate;
    private RuntimeOperationMeasurement? _measurement;

    internal BackgroundMaintenanceLease(
        SemaphoreSlim gate,
        RuntimeOperationMeasurement measurement)
    {
        _gate = gate;
        _measurement = measurement;
    }

    public void Dispose()
    {
        var gate = Interlocked.Exchange(ref _gate, null);
        if (gate is null)
        {
            return;
        }

        Interlocked.Exchange(ref _measurement, null)?.Dispose();
        gate.Release();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
