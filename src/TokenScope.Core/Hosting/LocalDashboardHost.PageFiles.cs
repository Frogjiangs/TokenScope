using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private Task<DashboardPageFiles?>? _pageFiles;

    /// <summary>
    /// The language of a page in a browser where none was chosen: "en", "auto" for that of the browser, anything else
    /// for Chinese. Asked with every page.
    /// </summary>
    public Func<string?>? DefaultPageLanguage { get; set; }

    /// <summary>The build of the page this service answers with; null until its files are read.</summary>
    private string? PageVersion => _pageFiles is { IsCompletedSuccessfully: true } files ? files.Result?.Version : null;

    // The page and its files, kept by browsers under addresses that name this build. Every other
    // address, the plain "/index.html" and "/app.js" included, keeps its uncached answer from disk.
    private void UsePageFiles(WebApplication app, string root)
    {
        var loading = Task.Run(() => DashboardPageFiles.Load(root));
        _pageFiles = loading;
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var ofABuild = request.Path.Value?.StartsWith(DashboardPageFiles.AddressPrefix, StringComparison.Ordinal) == true;
            if ((!ofABuild && request.Path != "/")
                || (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)))
            {
                await next();
                return;
            }

            DashboardPageFiles? files = null;
            try
            {
                files = await loading;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The plain file handler reads the page from disk and reports its own failure.
            }

            if (files is not null && await files.TryServeAsync(context, DefaultPageLanguage?.Invoke()))
            {
                return;
            }

            if (!ofABuild)
            {
                await next();
                return;
            }

            // A page of another build asks for its own files. Answering with this build's would mix the two.
            context.Response.Headers.CacheControl = "no-store, private";
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });
    }
}
