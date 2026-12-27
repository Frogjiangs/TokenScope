using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TokenScope.Core.OpenTelemetry;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private readonly object _otelConfigurationManagerSync = new();
    private CodexOtelConfigurationManager? _otelConfigurationManager;

    private void MapOtelConfigurationWizardEndpoints(WebApplication app)
    {
        app.MapPost(
            "/api/v1/otel/config/preview",
            (CancellationToken token) =>
                PreviewOtelConfigurationAsync(token));
        app.MapPost(
            "/api/v1/otel/config/apply",
            (CodexOtelConfigApplyRequest request, CancellationToken token) =>
                ApplyOtelConfigurationAsync(request, token));
        app.MapPost(
            "/api/v1/otel/config/rollback",
            (CodexOtelConfigRollbackRequest request, CancellationToken token) =>
                RollbackOtelConfigurationAsync(request, token));
    }

    private async Task<IResult> PreviewOtelConfigurationAsync(
        CancellationToken cancellationToken)
    {
        var prerequisite =
            await ResolveOtelConfigurationPrerequisiteAsync(cancellationToken);
        if (prerequisite.Failure is not null)
        {
            return prerequisite.Failure;
        }

        try
        {
            var snippet = await _otelRuntime!.CreateConfigurationSnippetAsync(
                cancellationToken);
            var preview = await prerequisite.Manager!.PreviewAsync(
                prerequisite.Runtime!.Port,
                snippet,
                cancellationToken);
            var statusCode = preview.State switch
            {
                "ready" or "unchanged" => StatusCodes.Status200OK,
                "blocked" => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status500InternalServerError
            };
            return Results.Json(
                new
                {
                    preview.State,
                    preview.ConfigPath,
                    preview.ConfigExists,
                    preview.OriginalSha256,
                    preview.ProposedSha256,
                    preview.HasChanges,
                    diff = RedactBearerValues(preview.Diff),
                    preview.IssueCodes
                },
                statusCode: statusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return MapOtelConfigurationException(exception);
        }
    }

    private async Task<IResult> ApplyOtelConfigurationAsync(
        CodexOtelConfigApplyRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.Confirmed)
        {
            return Results.BadRequest(
                new
                {
                    error = "Applying Codex OTel configuration requires explicit confirmation.",
                    errorCode = "confirmation_required"
                });
        }

        if (!IsSha256(request.ExpectedOriginalSha256))
        {
            return Results.BadRequest(
                new
                {
                    error = "expectedOriginalSha256 must be a 64-character SHA-256 value.",
                    errorCode = "invalid_original_sha256"
                });
        }

        var prerequisite =
            await ResolveOtelConfigurationPrerequisiteAsync(cancellationToken);
        if (prerequisite.Failure is not null)
        {
            return prerequisite.Failure;
        }

        try
        {
            var snippet = await _otelRuntime!.CreateConfigurationSnippetAsync(
                cancellationToken);
            var result = await prerequisite.Manager!.ApplyAsync(
                prerequisite.Runtime!.Port,
                snippet,
                request.ExpectedOriginalSha256!,
                confirmed: true,
                cancellationToken);
            return MapOtelConfigurationApplyResult(
                result,
                rollbackOperation: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return MapOtelConfigurationException(exception);
        }
    }

    private async Task<IResult> RollbackOtelConfigurationAsync(
        CodexOtelConfigRollbackRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.Confirmed)
        {
            return Results.BadRequest(
                new
                {
                    error = "Rolling back Codex OTel configuration requires explicit confirmation.",
                    errorCode = "confirmation_required"
                });
        }

        if (string.IsNullOrWhiteSpace(request.BackupPath))
        {
            return Results.BadRequest(
                new
                {
                    error = "backupPath is required.",
                    errorCode = "backup_path_required"
                });
        }

        if (!IsSha256(request.ExpectedCurrentSha256))
        {
            return Results.BadRequest(
                new
                {
                    error = "expectedCurrentSha256 must be a 64-character SHA-256 value.",
                    errorCode = "invalid_current_sha256"
                });
        }

        CodexOtelConfigurationManager manager;
        try
        {
            manager = GetOtelConfigurationManager();
        }
        catch (Exception exception)
        {
            return MapOtelConfigurationException(exception);
        }

        try
        {
            var result = await manager.RollbackAsync(
                request.BackupPath,
                request.ExpectedCurrentSha256!,
                confirmed: true,
                cancellationToken);
            return MapOtelConfigurationApplyResult(
                result,
                rollbackOperation: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return MapOtelConfigurationException(exception);
        }
    }

    private async Task<OtelConfigurationPrerequisite>
        ResolveOtelConfigurationPrerequisiteAsync(
            CancellationToken cancellationToken)
    {
        if (_otelRuntime is null)
        {
            return OtelConfigurationPrerequisite.Failed(
                Results.Json(
                    new
                    {
                        error = "The Codex OTel runtime is unavailable.",
                        errorCode = "runtime_unavailable"
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable));
        }

        if (!_otelRuntime.Enabled)
        {
            return OtelConfigurationPrerequisite.Failed(
                Results.Conflict(
                    new
                    {
                        error = "Enable the Codex OTel receiver before configuring Codex.",
                        errorCode = "runtime_disabled"
                    }));
        }

        var configured = _settings.Current;
        if (!configured.CodexOtelEnabled
            || configured.CodexOtelPort != _otelRuntime.Port)
        {
            return OtelConfigurationPrerequisite.Failed(
                Results.Conflict(
                    new
                    {
                        error =
                            "The configured OTel receiver does not match the active runtime. Restart TokenScope first.",
                        errorCode = "runtime_settings_mismatch",
                        restartRequired = true,
                        configuredEnabled = configured.CodexOtelEnabled,
                        configuredPort = configured.CodexOtelPort,
                        runtimeEnabled = _otelRuntime.Enabled,
                        runtimePort = _otelRuntime.Port
                    }));
        }

        CodexOtelRuntimeSnapshot runtime;
        try
        {
            runtime = await _otelRuntime.GetSnapshotAsync(
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return OtelConfigurationPrerequisite.Failed(
                Results.Json(
                    new
                    {
                        error = "The OTel receiver state could not be verified.",
                        errorCode = "runtime_state_unavailable"
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable));
        }

        if (!string.Equals(runtime.State, "running", StringComparison.Ordinal)
            && !string.Equals(runtime.State, "listening", StringComparison.Ordinal))
        {
            return OtelConfigurationPrerequisite.Failed(
                Results.Json(
                    new
                    {
                        error =
                            "The OTel receiver is not listening. Resolve its runtime diagnostic before changing Codex configuration.",
                        errorCode = "runtime_not_listening",
                        runtimeState = runtime.State,
                        runtimeErrorCode = runtime.ErrorCode
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable));
        }

        try
        {
            return new OtelConfigurationPrerequisite(
                GetOtelConfigurationManager(),
                runtime,
                null);
        }
        catch (Exception exception)
        {
            return OtelConfigurationPrerequisite.Failed(
                MapOtelConfigurationException(exception));
        }
    }

    private CodexOtelConfigurationManager GetOtelConfigurationManager()
    {
        if (_otelConfigurationInspector is null)
        {
            throw new InvalidOperationException(
                "The Codex OTel configuration inspector is unavailable.");
        }

        lock (_otelConfigurationManagerSync)
        {
            return _otelConfigurationManager ??=
                CodexOtelConfigurationManager.FromConfigPath(
                    _otelConfigurationInspector.ConfigPath);
        }
    }

    private static IResult MapOtelConfigurationApplyResult(
        CodexOtelConfigApplyResult result,
        bool rollbackOperation)
    {
        var statusCode = result.State switch
        {
            "applied" or "unchanged" =>
                StatusCodes.Status200OK,
            "rolled_back" when rollbackOperation => StatusCodes.Status200OK,
            "rolled_back" => StatusCodes.Status500InternalServerError,
            "conflict" or "blocked" => StatusCodes.Status409Conflict,
            "failed" => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status500InternalServerError
        };
        return Results.Json(result, statusCode: statusCode);
    }

    private static IResult MapOtelConfigurationException(Exception exception)
    {
        return exception switch
        {
            ArgumentException => Results.BadRequest(
                new
                {
                    error = "The OTel configuration request is invalid.",
                    errorCode = "invalid_request"
                }),
            UnauthorizedAccessException => Results.Json(
                new
                {
                    error = "Access to Codex config.toml was denied.",
                    errorCode = "config_access_denied"
                },
                statusCode: StatusCodes.Status403Forbidden),
            IOException => Results.Conflict(
                new
                {
                    error = "Codex config.toml is unavailable or changed during the operation.",
                    errorCode = "config_io_conflict"
                }),
            InvalidOperationException => Results.Json(
                new
                {
                    error = "The Codex OTel configuration manager is unavailable.",
                    errorCode = "configuration_manager_unavailable"
                },
                statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Json(
                new
                {
                    error = "The Codex OTel configuration operation failed.",
                    errorCode = "configuration_operation_failed"
                },
                statusCode: StatusCodes.Status500InternalServerError)
        };
    }

    private static bool IsSha256(string? value)
    {
        return value is { Length: 64 }
               && value.All(Uri.IsHexDigit);
    }

    private static string RedactBearerValues(string value)
    {
        const string marker = "Bearer ";
        if (string.IsNullOrEmpty(value)
            || value.IndexOf(marker, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        var copiedThrough = 0;
        while (copiedThrough < value.Length)
        {
            var markerIndex = value.IndexOf(
                marker,
                copiedThrough,
                StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                builder.Append(value, copiedThrough, value.Length - copiedThrough);
                break;
            }

            builder.Append(value, copiedThrough, markerIndex - copiedThrough);
            builder.Append(value, markerIndex, marker.Length);
            builder.Append("***");
            var tokenEnd = markerIndex + marker.Length;
            while (tokenEnd < value.Length
                   && value[tokenEnd] is not '"' and not '\'' and not '\r'
                       and not '\n' and not ',' and not '}' and not ']')
            {
                tokenEnd++;
            }

            copiedThrough = tokenEnd;
        }

        return builder.ToString();
    }

    private sealed record OtelConfigurationPrerequisite(
        CodexOtelConfigurationManager? Manager,
        CodexOtelRuntimeSnapshot? Runtime,
        IResult? Failure)
    {
        public static OtelConfigurationPrerequisite Failed(IResult failure)
        {
            return new OtelConfigurationPrerequisite(null, null, failure);
        }
    }
}

public sealed record CodexOtelConfigApplyRequest(
    string? ExpectedOriginalSha256,
    bool Confirmed);

public sealed record CodexOtelConfigRollbackRequest(
    string? BackupPath,
    string? ExpectedCurrentSha256,
    bool Confirmed);
