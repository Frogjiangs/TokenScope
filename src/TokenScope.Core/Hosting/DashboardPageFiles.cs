using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace TokenScope.Core.Hosting;

/// <summary>
/// The page files of this build, read once when the service starts. The page served at "/" names every
/// file below an address made from the content of the whole set. A browser may therefore keep the files
/// for good, and two builds can never be mixed: the page itself is not stored, another build has other
/// addresses, and an address of another build is not answered here.
/// </summary>
internal sealed partial class DashboardPageFiles
{
    internal const string AddressPrefix = "/build-";
    private readonly Dictionary<string, PageFile> _files;
    private readonly byte[] _page, _englishPage, _browserPage;

    private sealed record PageFile(byte[] Content, string ContentType);

    private DashboardPageFiles(Dictionary<string, PageFile> files, string version, string page)
    {
        _files = files;
        _page = Encoding.UTF8.GetBytes(page);
        _englishPage = WithLanguage(page, "en");
        _browserPage = WithLanguage(page, "auto");
        Version = version;
        Base = AddressPrefix + version + "/";
    }

    /// <summary>Names the content and the paths of every page file.</summary>
    public string Version { get; }
    public string Base { get; }

    /// <summary>Null when the folder has no page. The plain file handler then answers as it always has.</summary>
    public static DashboardPageFiles? Load(string root)
    {
        var types = new FileExtensionContentTypeProvider();
        var files = new Dictionary<string, PageFile>(StringComparer.Ordinal);
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            // The plain file handler keeps these to itself as well.
            if (file.Name.StartsWith('.') || (file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                continue;
            }

            var name = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
            if (types.TryGetContentType(name, out var type))
            {
                files.Add(name, new PageFile(File.ReadAllBytes(file.FullName), type));
            }
        }

        if (!files.TryGetValue("index.html", out var index))
        {
            return null;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, file) in files.OrderBy(static item => item.Key, StringComparer.Ordinal))
        {
            // Lengths keep a moved boundary between a name and its content from giving the same version.
            hash.AppendData(Encoding.UTF8.GetBytes($"{name}\n{file.Content.Length}\n"));
            hash.AppendData(file.Content);
        }

        var version = Convert.ToHexString(hash.GetHashAndReset())[..16].ToLowerInvariant();
        var address = AddressPrefix + version + "/";
        var page = RootedAddress().Replace(
            Encoding.UTF8.GetString(index.Content),
            match => files.ContainsKey(match.Groups["path"].Value)
                ? $"{match.Groups["name"].Value}=\"{address}{match.Groups["path"].Value}"
                : match.Value);
        return new DashboardPageFiles(files, version, page);
    }

    // i18n.js reads it where the browser holds no choice of its own.
    private static byte[] WithLanguage(string page, string language) =>
        Encoding.UTF8.GetBytes(page.Replace("<html ", $"<html data-default-lang=\"{language}\" ", StringComparison.Ordinal));

    /// <summary>Answers "/" and this build's own addresses. Returns false for everything else.</summary>
    public async Task<bool> TryServeAsync(HttpContext context, string? language = null)
    {
        var path = context.Request.Path.Value;
        if (path == "/")
        {
            var page = language switch { "en" => _englishPage, "auto" => _browserPage, _ => _page };
            await WriteAsync(context, page, "text/html", stored: false);
            return true;
        }

        if (path?.StartsWith(Base, StringComparison.Ordinal) != true
            || !_files.TryGetValue(path[Base.Length..], out var file))
        {
            return false;
        }

        await WriteAsync(context, file.Content, file.ContentType, stored: true);
        return true;
    }

    private static async Task WriteAsync(HttpContext context, byte[] content, string type, bool stored)
    {
        var response = context.Response;
        response.ContentType = type;
        response.ContentLength = content.Length;
        if (stored)
        {
            response.Headers.CacheControl = "private, max-age=31536000, immutable";
        }
        else
        {
            response.Headers.CacheControl = "no-store, private";
            response.Headers.Pragma = "no-cache";
            response.Headers.Expires = "0";
        }

        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(content, context.RequestAborted);
        }
    }

    [GeneratedRegex("""(?<name>\b(?:href|src))="/(?<path>[^"?#]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex RootedAddress();
}
