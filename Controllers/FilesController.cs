using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using TestProject.Configuration;
using TestProject.Contracts;
using TestProject.FileSystem;

namespace TestProject.Controllers;

/// <summary>
/// HTTP surface. Thin: bind, call <see cref="FileSystemService"/>, shape the response.
/// Failures are domain exceptions turned into ProblemDetails by <see cref="FileBrowserExceptionHandler"/>.
/// </summary>
[ApiController]
[Route("api/files")]
public sealed class FilesController(FileSystemService files, FileBrowserOptions options) : ControllerBase
{
    /// <summary>GET api/files?path=a/b — the folder's children with counts and sizes.</summary>
    [HttpGet]
    public DirectoryListing List(string? path, CancellationToken ct) => files.List(path, ct);

    /// <summary>GET api/files/search?path=a&amp;q=needle&amp;limit=100 — recursive, case-insensitive name search.</summary>
    [HttpGet("search")]
    public Task<SearchResponse> Search(string? path, [Required] string q, int? limit, CancellationToken ct)
        => files.SearchAsync(path, q, limit, ct);

    /// <summary>GET api/files/download?path=a/b.txt — always an attachment, never rendered inline.</summary>
    [HttpGet("download")]
    public IActionResult Download([Required] string path)
    {
        var file = files.GetFile(path);
        var etag = new EntityTagHeaderValue($"\"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}\"");
        return PhysicalFile(
            file.FullName,
            "application/octet-stream",        // with nosniff (see FileBrowserApp), uploaded HTML/SVG can't execute
            fileDownloadName: file.Name,       // Content-Disposition: attachment; filename*=UTF-8''...
            lastModified: file.LastWriteTimeUtc,
            entityTag: etag,
            enableRangeProcessing: true);
    }

    /// <summary>GET api/files/zip?path=a — everything the browser shows below the folder, as one zip built while it's sent.</summary>
    [HttpGet("zip")]
    public async Task DownloadZip(string? path, CancellationToken ct)
    {
        var folder = files.GetFolder(path);
        // The root's real name stays private, like every physical path.
        var name = folder.Virtual.Length == 0 ? "files" : Path.GetFileName(folder.Virtual);
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName($"{name}.zip");
        Response.ContentType = "application/zip";
        Response.Headers.ContentDisposition = disposition.ToString();

        // ZipArchive writes its small headers synchronously, which Response.Body refuses; the pipe's stream allows it.
        // If this fails after the first bytes, the server closes the connection early, so the browser reports a failed
        // download. Before that, the exception handler can still answer with an ordinary error.
        await FolderZip.WriteAsync(folder.Physical, Response.BodyWriter.AsStream(leaveOpen: true), ct);
    }

    /// <summary>GET api/files/limits — the largest file an upload may contain.</summary>
    [HttpGet("limits")]
    public UploadLimits Limits() => new(options.MaxUploadBytes);

    /// <summary>POST api/files/upload?path=a (multipart, field "file") — one file per request; 409 if the name is taken.</summary>
    [HttpPost("upload")]
    public async Task<ActionResult<FileEntry>> Upload(string? path, [Required] IFormFile file, CancellationToken ct)
    {
        await using var content = file.OpenReadStream();
        var saved = await files.SaveFileAsync(path, file.FileName, content, file.Length, ct);
        return CreatedAtAction(nameof(Download), new { path = saved.Path }, saved);
    }

    /// <summary>DELETE api/files?path=a/b[&amp;recursive=true] — a folder with contents needs recursive=true. 204.</summary>
    [HttpDelete]
    public IActionResult Delete([Required] string path, bool recursive, CancellationToken ct)
    {
        files.Delete(path, recursive, ct);
        return NoContent();
    }

    /// <summary>POST api/files/move {path, destination, name?} — move and/or rename; never overwrites (409).</summary>
    [HttpPost("move")]
    public FileEntry Move(TransferRequest request) => files.Move(request.Path, request.Destination, request.Name);

    /// <summary>POST api/files/copy {path, destination, name?} — 201 with the copy and how many hidden entries were left out.</summary>
    [HttpPost("copy")]
    public async Task<IActionResult> Copy(TransferRequest request, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, await files.CopyAsync(request.Path, request.Destination, request.Name, ct));
}
