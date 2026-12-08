using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// The index of the agent's indexed mount (<c>AgentMount.Indexed</c>) for a person: the host's calls that fill it (ask the mount
/// what changed, the quick pass, the slow pass) and the person's own (list it, read a row, write a description, have a file
/// read again, delete a description, delete the whole index).
/// </summary>
internal static class FileIndexEndpoints
{
    public static void MapFileIndex(this IEndpointRouteBuilder routes)
    {
        const string Tag = "files";
        const string Index = "/people/{subject}/files/index";

        routes.MapGet(Index, ListAsync)
            .WithName("listFileIndex").WithTags(Tag)
            .Produces<FileIndexList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapDelete(Index, DeleteAsync)
            .WithName("deleteFileIndex").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet($"{Index}/row", RowAsync)
            .WithName("readFileIndexRow").WithTags(Tag)
            .Produces<FileIndexRow>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPut($"{Index}/description", WriteAsync)
            .WithName("writeFileDescription").WithTags(Tag)
            .Accepts<FileDescriptionWrite>("application/json")
            .Produces<FileIndexRow>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete($"{Index}/description", ForgetAsync)
            .WithName("deleteFileDescription").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost($"{Index}/reread", RereadAsync)
            .WithName("rereadFiles").WithTags(Tag)
            .Accepts<FileIndexPath>("application/json")
            .Produces<FileIndexSync>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost($"{Index}/sync", SyncAsync)
            .WithName("syncFileIndex").WithTags(Tag)
            .Produces<FileIndexSync>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapPost($"{Index}/embed", EmbedAsync)
            .WithName("embedFiles").WithTags(Tag)
            .Accepts<FileIndexLimit>("application/json")
            .Produces<FileIndexProgress>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost($"{Index}/describe", DescribeAsync)
            .WithName("describeFiles").WithTags(Tag)
            .Accepts<FileIndexLimit>("application/json")
            .Produces<FileIndexProgress>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> ListAsync(
        string subject, string? kind, int? offset, int? limit, HttpContext http, [FromServices] LocalHarness harness)
    {
        var listed = await harness.ListFileIndexAsync(
            FrontAuthentication.AgentOf(http), subject, kind, offset ?? 0, limit ?? 0, http.RequestAborted);
        return listed.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(listed.Value!, AgentContractsJsonContext.Default.FileIndexList);
    }

    private static async Task<IResult> RowAsync(string subject, string? path, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (string.IsNullOrEmpty(path))
            return NoPath();
        var read = await harness.ReadFileIndexRowAsync(FrontAuthentication.AgentOf(http), subject, path, http.RequestAborted);
        return read.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(read.Value!, AgentContractsJsonContext.Default.FileIndexRow);
    }

    private static async Task<IResult> WriteAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.FileDescriptionWrite);
        if (request is null || request.Path.Length == 0)
            return Bad("The body is a description: { path, text }.");
        var written = await harness.WriteFileDescriptionAsync(FrontAuthentication.AgentOf(http), subject, request.Path, request.Text, http.RequestAborted);
        return written.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(written.Value!, AgentContractsJsonContext.Default.FileIndexRow);
    }

    private static async Task<IResult> ForgetAsync(string subject, string? path, HttpContext http, [FromServices] LocalHarness harness) =>
        string.IsNullOrEmpty(path)
            ? NoPath()
            : HarnessEndpoints.NoContentOr(await harness.ForgetFileDescriptionAsync(FrontAuthentication.AgentOf(http), subject, path, http.RequestAborted));

    private static async Task<IResult> RereadAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.FileIndexPath) ?? new FileIndexPath();
        var reread = await harness.RereadFilesAsync(FrontAuthentication.AgentOf(http), subject, request.Path, http.RequestAborted);
        return reread.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(reread.Value!, AgentContractsJsonContext.Default.FileIndexSync);
    }

    private static async Task<IResult> SyncAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var synced = await harness.SyncFileIndexAsync(FrontAuthentication.AgentOf(http), subject, http.RequestAborted);
        return synced.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(synced.Value!, AgentContractsJsonContext.Default.FileIndexSync);
    }

    private static async Task<IResult> EmbedAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.FileIndexLimit) ?? new FileIndexLimit();
        var made = await harness.EmbedFilesAsync(FrontAuthentication.AgentOf(http), subject, request.Limit, http.RequestAborted);
        return made.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(made.Value!, AgentContractsJsonContext.Default.FileIndexProgress);
    }

    private static async Task<IResult> DescribeAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.FileIndexLimit) ?? new FileIndexLimit();
        var made = await harness.DescribeFilesAsync(FrontAuthentication.AgentOf(http), subject, request.Limit, request.Path, http.RequestAborted);
        return made.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(made.Value!, AgentContractsJsonContext.Default.FileIndexProgress);
    }

    private static async Task<IResult> DeleteAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.DeleteFileIndexAsync(FrontAuthentication.AgentOf(http), subject, http.RequestAborted));

    private static IResult NoPath() => Bad("The query names the file: ?path=.");

    private static IResult Bad(string message) =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, message);
}
