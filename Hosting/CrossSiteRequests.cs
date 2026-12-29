using Microsoft.AspNetCore.Http;

namespace TestProject.Hosting;

/// <summary>
/// Refuses changes that another website asks for through the user's browser (cross-site request forgery).
/// <para>
/// Listening on localhost doesn't prevent this: any page the user visits can make their browser send a request here,
/// and an upload is an ordinary form post, which browsers send to other sites without asking first. The page can't read
/// the reply, but the file would already be saved.
/// </para>
/// Browsers say where a request comes from, in headers that a page's script can't set, so there is no token to issue
/// or store. The check runs for every method that can change something, so a new endpoint is covered without opting in.
/// </summary>
public static class CrossSiteRequests
{
    /// <summary>Middleware. Goes before the endpoints: a refused upload's body is never read.</summary>
    public static Task RefuseChangesAsync(HttpContext context, RequestDelegate next)
        => IsReadOnly(context.Request.Method) || IsFromThisSite(context.Request)
            ? next(context)
            : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Changes can't be requested from another website.")
                .ExecuteAsync(context);

    // Reads stay open to links from elsewhere: a deep link or download link in an email or wiki has to work.
    private static bool IsReadOnly(string method)
        => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private static bool IsFromThisSite(HttpRequest request)
    {
        // Every current browser sends this to localhost and to HTTPS sites. "none" means the user did it, not a page.
        // "same-site" is refused too: it ignores the port, so it includes any other app on localhost.
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0) return site is "same-origin" or "none";

        // Older browsers, and plain HTTP to another machine: compare the page's origin with the address it called.
        // Only host and port, because behind a proxy that handles HTTPS this app sees http where the browser saw https.
        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0) return true;      // not a browser (curl, scripts), so nobody's browser is being misused
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)            // "null" (a sandboxed page) isn't a URL
               && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
