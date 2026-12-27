using System.Reflection;
using System.Runtime.InteropServices;
using TokenScope.Core.Configuration;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private async Task<SupportSummary> GetSupportSummaryAsync(
        CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        var diagnostics = await _repository.GetDiagnosticsAsync(cancellationToken);
        return new SupportSummary(
            SchemaVersion: 1,
            GeneratedAt: DateTimeOffset.UtcNow,
            Application: new SupportApplication(
                Version: GetApplicationVersion(),
                Runtime: RuntimeInformation.FrameworkDescription,
                OperatingSystem: RuntimeInformation.OSDescription,
                OsArchitecture: RuntimeInformation.OSArchitecture.ToString(),
                ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString()),
            Settings: ToSupportSettings(settings),
            Diagnostics:
            [
                .. diagnostics
                    .OrderBy(
                        static diagnostic => diagnostic.SourceId,
                        StringComparer.Ordinal)
                    .Select(ToSupportDiagnostic)
            ],
            SemanticContracts: new SupportSemanticContracts(
                ContractId: CodexSemanticContract.ContractId,
                TokenAccountingContractId:
                    CodexSemanticContract.TokenAccountingContractId,
                TokenOrdinalContractId:
                    CodexSemanticContract.TokenOrdinalContractId,
                HistoryReplayContractVersion:
                    CodexSemanticContract.HistoryReplayContractVersion,
                SessionIdentityContractId:
                    CodexSemanticContract.SessionIdentityContractId,
                ProjectIdentityContractId:
                    CodexSemanticContract.ProjectIdentityContractId,
                SessionTitleContractId:
                    CodexSemanticContract.SessionTitleContractId));
    }

    private static SupportBooleanSettings ToSupportSettings(
        TokenScopeSettings settings)
    {
        return new SupportBooleanSettings(
            CaptureMessageContent: settings.CaptureMessageContent,
            MinimizeToTray: settings.MinimizeToTray,
            StartMinimized: settings.StartMinimized,
            CodexOtelEnabled: settings.CodexOtelEnabled,
            HistoryBackfillEnabled: settings.HistoryBackfillEnabled,
            HistoryBackfillOnlyWhenIdle:
                settings.HistoryBackfillOnlyWhenIdle,
            ReduceMotion: settings.ReduceMotion);
    }

    private SupportSourceDiagnostic ToSupportDiagnostic(
        SourceDiagnostic diagnostic)
    {
        return new SupportSourceDiagnostic(
            SourceId: SanitizeDiagnosticCode(
                diagnostic.SourceId,
                fallback: "redacted"),
            State: SanitizeDiagnosticCode(
                diagnostic.State,
                fallback: "unknown"),
            ParsedEvents: diagnostic.ParsedEvents,
            ParseErrors: diagnostic.ParseErrors,
            SkippedOversizedLines: diagnostic.SkippedOversizedLines,
            CoveragePercent: double.IsFinite(diagnostic.CoveragePercent)
                ? diagnostic.CoveragePercent
                : null,
            UpdatedAt: diagnostic.UpdatedAt,
            LastAttemptAt: diagnostic.LastAttemptAt,
            LastSuccessAt: diagnostic.LastSuccessAt,
            LastFailureCode: string.IsNullOrWhiteSpace(
                diagnostic.LastFailureCode)
                    ? null
                    : SanitizeDiagnosticCode(
                        diagnostic.LastFailureCode,
                        fallback: "redacted"));
    }

    private static string GetApplicationVersion()
    {
        var assembly = typeof(LocalDashboardHost).Assembly;
        return assembly
                   .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                   ?.InformationalVersion
               ?? assembly.GetName().Version?.ToString()
               ?? "unknown";
    }

    private string SanitizeDiagnosticCode(
        string? value,
        string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > 128
            || trimmed.Contains(_accessToken, StringComparison.Ordinal)
            || trimmed.Contains("bearer", StringComparison.OrdinalIgnoreCase)
            || trimmed.Any(
                static character =>
                    !char.IsAsciiLetterOrDigit(character)
                    && character is not '-' and not '_' and not '.' and not ':'))
        {
            return fallback;
        }

        return trimmed;
    }

    private sealed record SupportSummary(
        int SchemaVersion,
        DateTimeOffset GeneratedAt,
        SupportApplication Application,
        SupportBooleanSettings Settings,
        IReadOnlyList<SupportSourceDiagnostic> Diagnostics,
        SupportSemanticContracts SemanticContracts);

    private sealed record SupportApplication(
        string Version,
        string Runtime,
        string OperatingSystem,
        string OsArchitecture,
        string ProcessArchitecture);

    private sealed record SupportBooleanSettings(
        bool CaptureMessageContent,
        bool MinimizeToTray,
        bool StartMinimized,
        bool CodexOtelEnabled,
        bool HistoryBackfillEnabled,
        bool HistoryBackfillOnlyWhenIdle,
        bool ReduceMotion);

    private sealed record SupportSourceDiagnostic(
        string SourceId,
        string State,
        long ParsedEvents,
        long ParseErrors,
        long SkippedOversizedLines,
        double? CoveragePercent,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? LastAttemptAt,
        DateTimeOffset? LastSuccessAt,
        string? LastFailureCode);

    private sealed record SupportSemanticContracts(
        string ContractId,
        string TokenAccountingContractId,
        string TokenOrdinalContractId,
        int HistoryReplayContractVersion,
        string SessionIdentityContractId,
        string ProjectIdentityContractId,
        string SessionTitleContractId);
}
