using System.Globalization;
using System.Text;

namespace TokenScope.Core.OpenTelemetry;

public static class CodexOtelConfigSnippet
{
    public static string Create(int port, string headerSecret)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        return Create(new Uri($"http://127.0.0.1:{port}/v1/logs"), headerSecret);
    }

    public static string Create(Uri endpoint, string headerSecret)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ValidateEndpoint(endpoint);
        ValidateSecret(headerSecret);

        var endpointValue = EscapeBasicString(endpoint.AbsoluteUri);
        var authorizationValue = EscapeBasicString("Bearer " + headerSecret);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"[otel]\nlog_user_prompt = false\nexporter = {{ otlp-http = {{ endpoint = \"{endpointValue}\", protocol = \"json\", headers = {{ authorization = \"{authorizationValue}\" }} }} }}\n");
    }

    private static void ValidateEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri
            || !string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(endpoint.Host, "127.0.0.1", StringComparison.Ordinal)
            || !string.Equals(endpoint.AbsolutePath, "/v1/logs", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(endpoint.Query)
            || !string.IsNullOrEmpty(endpoint.Fragment)
            || !string.IsNullOrEmpty(endpoint.UserInfo))
        {
            throw new ArgumentException(
                "The Codex OTLP endpoint must be an absolute HTTP URL on 127.0.0.1 ending in /v1/logs, without credentials, query, or fragment.",
                nameof(endpoint));
        }
    }

    private static void ValidateSecret(string headerSecret)
    {
        if (string.IsNullOrWhiteSpace(headerSecret)
            || headerSecret.Length is < 16 or > 512
            || headerSecret.Any(char.IsControl))
        {
            throw new ArgumentException(
                "The OTLP header secret must contain 16-512 non-control characters.",
                nameof(headerSecret));
        }
    }

    private static string EscapeBasicString(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\':
                    builder.Append(@"\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                default:
                    builder.Append(character);
                    break;
            }
        }

        return builder.ToString();
    }
}
