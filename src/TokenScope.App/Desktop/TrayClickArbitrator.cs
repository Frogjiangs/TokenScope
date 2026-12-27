using Forms = System.Windows.Forms;
using TokenScope.Core.Configuration;

namespace TokenScope.App.Desktop;

internal sealed class TrayClickArbitrator : IDisposable
{
    private readonly Forms.Timer _singleClickTimer;
    private readonly Action _singleClick;
    private readonly Action _doubleClick;
    private readonly DeferredClickArbitration _arbitration = new();
    private long _pendingGeneration;
    private bool _disposed;

    public TrayClickArbitrator(
        int doubleClickMilliseconds,
        Action singleClick,
        Action doubleClick)
    {
        _singleClick = singleClick;
        _doubleClick = doubleClick;
        _singleClickTimer = new Forms.Timer
        {
            Interval = Math.Max(1, doubleClickMilliseconds)
        };
        _singleClickTimer.Tick += OnSingleClickTimer;
    }

    internal bool HasPendingSingleClick => _singleClickTimer.Enabled;

    public void RegisterSingleClick()
    {
        if (_disposed)
        {
            return;
        }

        _pendingGeneration = _arbitration.BeginSingle();
        _singleClickTimer.Stop();
        _singleClickTimer.Start();
    }

    public void RegisterDoubleClick()
    {
        if (_disposed)
        {
            return;
        }

        _arbitration.CancelSingleForDoubleClick();
        _singleClickTimer.Stop();
        _doubleClick();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _singleClickTimer.Stop();
        _singleClickTimer.Tick -= OnSingleClickTimer;
        _singleClickTimer.Dispose();
    }

    private void OnSingleClickTimer(object? sender, EventArgs args)
    {
        _singleClickTimer.Stop();
        if (!_disposed
            && _arbitration.TryConsumeSingle(_pendingGeneration))
        {
            _singleClick();
        }
    }
}
