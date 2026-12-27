using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Hosting;

/// <summary>
/// Read-only endpoints of the Codex per-response ledger (WS-E): coverage
/// status (including every compressed rollout that could not be read) and the
/// per local day × model × service tier totals, with the legacy samples that
/// no scanned rollout covers listed separately.
/// </summary>
public sealed partial class LocalDashboardHost
{
    private const int MaximumResponseLedgerDays = 90;
    private CodexResponseLedgerService? _codexResponseLedger;

    public void AttachCodexResponseLedger(CodexResponseLedgerService service)
    {
        _codexResponseLedger = service;
        _t3CodeAnalytics.AttachCodexLedger(new LedgerBackedCodexTurns(_repository, service));
    }

    /// <summary>The per-response ledger as native Codex evidence for the T3 view.</summary>
    private sealed class LedgerBackedCodexTurns(
        TelemetryRepository repository,
        CodexResponseLedgerService ledger) : ICodexTurnLedger
    {
        public Task<IReadOnlyDictionary<(string ThreadId, string TurnId), CodexTurnLedgerTotals>> GetTurnsAsync(
            IReadOnlyCollection<(string ThreadId, string TurnId)> turns,
            CancellationToken cancellationToken) =>
            repository.GetCodexTurnLedgerTotalsAsync(turns, cancellationToken);

        public Task<IReadOnlyList<CodexTurnLedgerTotals>> GetTurnsInWindowAsync(
            DateTimeOffset? from,
            DateTimeOffset to,
            CancellationToken cancellationToken) =>
            repository.GetCodexTurnLedgerTotalsInWindowAsync(from, to, cancellationToken);

        public Task<SourceCoverage> GetCoverageAsync(CancellationToken cancellationToken) =>
            ledger.GetCoverageAsync(cancellationToken);
    }

    /// <summary>
    /// Codex source coverage for /api/v1/live and the T3 overview. Without an
    /// attached ledger the gap is stated, not reported as zero.
    /// </summary>
    private async Task<SourceCoverage> GetCodexSourceCoverageAsync(CancellationToken cancellationToken)
    {
        if (_codexResponseLedger is { } ledger)
        {
            return await ledger.GetCoverageAsync(cancellationToken);
        }

        return new SourceCoverage(
            new SourceCoverageUnreadFiles(null, null),
            [
                new SourceCoverageEntry("codex_jsonl", "disabled", "逐响应主账未启用，无法统计未读的 rollout。"),
                new SourceCoverageEntry("codex_zst", "disabled", "逐响应主账未启用，无法统计未读的 .jsonl.zst。")
            ]);
    }

    /// <summary>Whole local days ending now (the dashboard's local day boundary).</summary>
    private static (DateTimeOffset Start, DateTimeOffset Now, TimeZoneInfo TimeZone) ResponseLedgerWindow(int? days)
    {
        var window = Math.Clamp(days ?? 7, 1, MaximumResponseLedgerDays);
        var now = DateTimeOffset.UtcNow;
        var timeZone = TimeZoneInfo.Local;
        var localToday = TimeZoneInfo.ConvertTime(now, timeZone).Date;
        var start = new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(
                DateTime.SpecifyKind(localToday.AddDays(-(window - 1)), DateTimeKind.Unspecified),
                timeZone),
            TimeSpan.Zero);
        return (start, now, timeZone);
    }

    private readonly SemaphoreSlim _ledgerChangeGate = new(1, 1);
    private CodexLedgerChange? _ledgerChange;

    private async Task<CodexLedgerChange> ReadLedgerChangeAsync(CancellationToken token)
    {
        await _ledgerChangeGate.WaitAsync(token);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_ledgerChange is { } cached && now >= cached.GeneratedAt
                && now < cached.GeneratedAt.AddMinutes(1)
                && now.LocalDateTime.Date == cached.GeneratedAt.LocalDateTime.Date)
                return cached;
            return _ledgerChange = await _repository.GetCodexLedgerChangeAsync(now, token);
        }
        finally
        {
            _ledgerChangeGate.Release();
        }
    }

    private void MapCodexResponseLedgerEndpoints(WebApplication app)
    {
        app.MapGet("/api/v1/codex/response-ledger/change", async (CancellationToken token) =>
            Results.Ok(await ReadLedgerChangeAsync(token)));
        app.MapGet("/api/v1/codex/response-ledger/status", async (CancellationToken token) =>
            _codexResponseLedger is { } ledger
                ? Results.Ok(await ledger.GetStatusAsync(token))
                : Results.Ok(new { enabled = false, state = "not_attached" }));
        app.MapGet("/api/v1/codex/response-ledger/reconciliation", async (int? days, CancellationToken token) =>
        {
            var (start, now, timeZone) = ResponseLedgerWindow(days);
            var decomposition = await _repository.GetCodexUsageDecompositionAsync(start, now, timeZone, token);
            return Results.Ok(decomposition with
            {
                Coverage = _codexResponseLedger is { } ledger ? await ledger.GetStatusAsync(token) : null
            });
        });
        app.MapGet("/api/v1/codex/response-ledger/daily", async (int? days, CancellationToken token) =>
        {
            var (start, now, timeZone) = ResponseLedgerWindow(days);
            var status = _codexResponseLedger is { } ledger
                ? await ledger.GetStatusAsync(token)
                : null;
            var (rows, residual) = await _repository.GetCodexResponseLedgerDailyAsync(
                start,
                now,
                timeZone,
                token);
            return Results.Ok(new CodexResponseLedgerDailySnapshot(
                now,
                timeZone.Id,
                start,
                now,
                status ?? new CodexResponseLedgerStatus(
                    false, "not_attached", null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null),
                rows,
                residual,
                "rows: one entry per API response (token_usage_record), model and service tier as served; "
                + "legacyResidualRows: exact token_count samples that no scanned rollout covers "
                + "(rollouts without token_usage_record, or compressed rollouts not yet read). "
                + "The two lists never describe the same response."));
        });
    }
}
