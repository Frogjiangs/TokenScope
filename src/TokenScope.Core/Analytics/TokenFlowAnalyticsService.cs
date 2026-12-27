using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Analytics;

public sealed class TokenFlowAnalyticsService
{
    private readonly TelemetryRepository _repository;

    public TokenFlowAnalyticsService(TelemetryRepository repository)
    {
        _repository = repository;
    }

    public Task<TokenFlowAnalysisSnapshot> GetSnapshotAsync(
        TokenFlowQuery query,
        CancellationToken cancellationToken = default)
    {
        return _repository.GetAdvancedTokenFlowAsync(query, cancellationToken);
    }
}
