using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TestProject.FileSystem;

namespace TestProject.Hosting;

/// <summary>
/// Maps exceptions to application/problem+json. Domain messages contain only virtual paths or the
/// client's own input, so they are returned; BCL messages contain physical paths, so those get a fixed title.
/// Anything unmapped falls through to the default 500.
/// </summary>
public sealed class FileBrowserExceptionHandler(IProblemDetailsService problems, ILogger<FileBrowserExceptionHandler> log)
    : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var (status, title) = exception switch
        {
            InvalidPathException or InvalidNameException or CannotModifyRootException or IntoItselfException
                => (StatusCodes.Status400BadRequest, exception.Message),
            OutsideRootException or ReadOnlyModeException => (StatusCodes.Status403Forbidden, exception.Message),
            EntryNotFoundException => (StatusCodes.Status404NotFound, exception.Message),
            EntryExistsException or FolderNotEmptyException or ContainsHiddenItemsException or FolderChangedException
                => (StatusCodes.Status409Conflict, exception.Message),
            FileNotFoundException or DirectoryNotFoundException => (StatusCodes.Status404NotFound, "Not found."),
            UnauthorizedAccessException => (StatusCodes.Status403Forbidden, "Access denied."),
            IOException => (StatusCodes.Status409Conflict, "The file is in use or was changed."), // after its subclasses
            OperationCanceledException when context.RequestAborted.IsCancellationRequested
                => (StatusCodes.Status499ClientClosedRequest, "Client closed request."),
            _ => (0, ""),
        };
        if (status == 0) return false;

        if (status == StatusCodes.Status499ClientClosedRequest) log.LogDebug("Request aborted by the client.");
        else log.LogInformation("{Status} {Exception}: {Title}", status, exception.GetType().Name, title);

        context.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            Exception = exception,
            ProblemDetails = { Status = status, Title = title },
        });
    }
}
