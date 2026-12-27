namespace TokenScope.Core.Configuration;

public sealed class DeferredClickArbitration
{
    private long _generation;
    private bool _singlePending;

    public long BeginSingle()
    {
        _singlePending = true;
        return ++_generation;
    }

    public bool TryConsumeSingle(long generation)
    {
        if (!_singlePending || generation != _generation)
        {
            return false;
        }

        _singlePending = false;
        return true;
    }

    public void CancelSingleForDoubleClick()
    {
        _singlePending = false;
        _generation++;
    }
}
