using System.Text.Json;

namespace TokenScope.Core.OpenTelemetry;

// Pure previews. A caller may supply the local receiver secret only for an explicit copy.
public static class OtelConfigSnippetGallery
{
    public static string CreateGenAi(int port, string? secret = null) =>
        $"""
        export OTEL_EXPORTER_OTLP_ENDPOINT="{Endpoint(port)}"
        export OTEL_EXPORTER_OTLP_PROTOCOL="http/json"
        export OTEL_EXPORTER_OTLP_HEADERS="{Header(secret)}"
        export OTEL_RESOURCE_ATTRIBUTES="harness.name=my-agent"
        """;

    public static string CreateClaudeCode(int port, string? secret = null) =>
        $"""
        export CLAUDE_CODE_ENABLE_TELEMETRY=1
        export OTEL_LOGS_EXPORTER=otlp
        export OTEL_EXPORTER_OTLP_PROTOCOL=http/json
        export OTEL_EXPORTER_OTLP_LOGS_ENDPOINT="{Endpoint(port)}/v1/logs"
        export OTEL_EXPORTER_OTLP_HEADERS="{Header(secret)}"
        export OTEL_LOG_USER_PROMPTS=0
        """;

    public static string CreateGeminiCli(int port) =>
        JsonSerializer.Serialize(new
        {
            telemetry = new
            {
                enabled = true,
                target = "local",
                otlpEndpoint = Endpoint(port),
                otlpProtocol = "http",
                logPrompts = false
            }
        });

    public static string CreateGeminiEnvironment(string? secret = null) =>
        $"""
        export OTEL_EXPORTER_OTLP_PROTOCOL="http/json"
        export OTEL_EXPORTER_OTLP_HEADERS="{Header(secret)}"
        """;

    private static string Endpoint(int port) => port is >= 1 and <= 65535
        ? $"http://127.0.0.1:{port}" : throw new ArgumentOutOfRangeException(nameof(port));

    private static string Header(string? secret)
    {
        if (secret is not null && (secret.Length != 64 || !secret.All(Uri.IsHexDigit)))
        {
            throw new ArgumentException("Expected a hexadecimal local receiver secret.", nameof(secret));
        }
        return "Authorization=Bearer " + (secret ?? "<local-secret>");
    }
}
