using System.Security.Cryptography;
using System.Text.Json;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    // Outside of the range from which Windows gives ports to other programs and, anew at every start of the PC,
    // sets whole blocks aside.
    private const int FirstKeptPort = 48_272;
    private const int LastKeptPort = 48_279;
    private bool _continuesAddress;

    private static string NewAccessToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>
    /// Goes on under the address and the key of the program that ran here before, as its endpoint file names them.
    /// A browser keeps what the pages showed by their address, and a page that is still open knows only that key.
    /// With both unchanged the next opening begins with everything the last one showed, and an open page goes on
    /// by itself. Without a usable file the service starts like the first one.
    /// </summary>
    public void ContinueAddress(string? endpointFile)
    {
        if (BaseUri is not null)
        {
            throw new InvalidOperationException("Dashboard host is already running.");
        }

        if (string.IsNullOrWhiteSpace(endpointFile))
        {
            return;
        }

        string? url;
        try
        {
            using var endpoint = JsonDocument.Parse(File.ReadAllBytes(endpointFile));
            url = endpoint.RootElement.ValueKind == JsonValueKind.Object
                && endpoint.RootElement.TryGetProperty("url", out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or ArgumentException or NotSupportedException
            or InvalidOperationException) // The last one is a text that is damaged inside its quotes.
        {
            return;
        }

        const string keyName = "#token=";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var last)
            || last is not { Scheme: "http", Host: "127.0.0.1", Port: > 0 }
            || !last.Fragment.StartsWith(keyName, StringComparison.Ordinal))
        {
            return;
        }

        var key = last.Fragment[keyName.Length..];
        if (key.Length != 64 || !key.All(char.IsAsciiHexDigitLower))
        {
            return;
        }

        _preferredPort = last.Port;
        _accessToken = key;
        _continuesAddress = true;
    }

    /// <summary>
    /// The last address is gone, and with it every page that was open there. The new one is chosen so that the next
    /// start can keep it. The key is a new one: whoever answers at the last address may be asked with the old one.
    /// </summary>
    private async Task<bool> StartOnKeptPortAsync(CancellationToken cancellationToken)
    {
        _accessToken = NewAccessToken();
        for (var port = FirstKeptPort; port <= LastKeptPort; port++)
        {
            try
            {
                await StartOnPortAsync(port, cancellationToken);
                return true;
            }
            catch (Exception exception) when (IsAddressAlreadyInUse(exception))
            {
                // The next one.
            }
        }

        return false;
    }
}
