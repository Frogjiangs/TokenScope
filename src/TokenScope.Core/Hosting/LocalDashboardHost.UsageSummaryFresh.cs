namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    // A read-only query that ignores its cancellation must not hold up the exit for longer.
    private static readonly TimeSpan SharedReadDrainLimit = TimeSpan.FromSeconds(10);
}
