using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Images;

/// <summary>
/// The picture routes (<c>docs/harness-protocol.md</c>): the presets a form is built from, a job submitted by
/// the person, and a picture read, kept or discarded. A person reaches them through the plugin's site; the
/// ones that draw are the plugin's to withhold from a person it did not vouch for.
/// </summary>
internal static class ImageEndpoints
{
    private const string Json = "application/json";
    private const string Tag = "images";

    public static void MapImages(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/people/{subject}/images/presets", PresetsAsync)
            .WithName("imagePresets").PersonReachable(capability: HarnessCapabilities.Images).WithTags(Tag)
            .Produces<ImagePresets>();

        routes.MapPost("/people/{subject}/images", SubmitAsync)
            .WithName("submitImage").PersonReachable(capability: HarnessCapabilities.Images).WithTags(Tag)
            .Accepts<ImageRequest>(Json)
            .Produces<ImageAccepted>(StatusCodes.Status202Accepted)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapDelete("/people/{subject}/images/{imageId}", CancelAsync)
            .WithName("cancelImage").PersonReachable().WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/conversations/{id}/images", ListAsync)
            .WithName("listImages").PersonReachable().WithTags(Tag)
            .Produces<ImageList>();

        routes.MapGet("/people/{subject}/conversations/{id}/images/{imageId}", ReadAsync)
            .WithName("readImage").PersonReachable(download: true).WithTags(Tag)
            .Produces(StatusCodes.Status200OK)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost("/people/{subject}/conversations/{id}/images/{imageId}/keep", KeepAsync)
            .WithName("keepImage").PersonReachable().WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost("/people/{subject}/conversations/{id}/images/{imageId}/discard", DiscardAsync)
            .WithName("discardImage").PersonReachable().WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/review/people/{subject}/conversations/{id}/images/{imageId}", ReadAsync)
            .WithName("reviewImage").WithTags("review")
            .Produces(StatusCodes.Status200OK)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> PresetsAsync(HttpContext http, [FromServices] ImageService images) =>
        Results.Json(await images.DescribeAsync(http.RequestAborted), AgentContractsJsonContext.Default.ImagePresets);

    private static async Task<IResult> SubmitAsync(string subject, HttpContext http, [FromServices] ImageService images)
    {
        if (!images.Enabled)
            return Unavailable("This host draws no pictures.");

        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ImageRequest);
        if (request is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a picture job.");

        if (string.IsNullOrWhiteSpace(request.ConversationId) || request.ConversationId.Length > 200 || request.ConversationId.Contains('/'))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                "conversationId is required, at most 200 characters, and may not contain '/'.");

        var context = new ImageContext(PluginAuthentication.PluginOf(http), subject, request.ConversationId, "");
        var (imageId, refusal) = await images.SubmitAsync(context, request.Job, http.RequestAborted);
        if (imageId is not null)
            return Results.Json(new ImageAccepted { ImageId = imageId }, AgentContractsJsonContext.Default.ImageAccepted, statusCode: StatusCodes.Status202Accepted);

        return refusal!.Reason switch
        {
            ImageFailures.Busy => HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.QueueFull, refusal.Message),
            ImageFailures.Unavailable => Unavailable(refusal.Message),
            _ => HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, refusal.Message),
        };
    }

    private static IResult CancelAsync(string subject, string imageId, HttpContext http, [FromServices] ImageService images) =>
        images.Cancel(PluginAuthentication.PluginOf(http), subject, imageId)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such picture job.");

    private static async Task<IResult> ListAsync(string subject, string id, HttpContext http, [FromServices] ImageService images) =>
        Results.Json(
            await images.ListAsync(PluginAuthentication.PluginOf(http), subject, id, http.RequestAborted),
            AgentContractsJsonContext.Default.ImageList);

    // The person's own, and a review's: only a picture of this conversation, or of one it is made from.
    private static async Task<IResult> ReadAsync(string subject, string id, string imageId, HttpContext http, [FromServices] ImageService images)
    {
        if (await images.HeldAsync(PluginAuthentication.PluginOf(http), subject, id, imageId, http.RequestAborted) is not { } stored)
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such picture.");

        http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        return Results.Bytes(stored.Bytes, stored.MimeType);
    }

    private static async Task<IResult> KeepAsync(
        string subject, string id, string imageId, HttpContext http, [FromServices] ImageService images) =>
        await images.KeepAsync(PluginAuthentication.PluginOf(http), subject, id, imageId, http.RequestAborted)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such picture.");

    private static async Task<IResult> DiscardAsync(
        string subject, string id, string imageId, HttpContext http, [FromServices] ImageService images) =>
        await images.DiscardAsync(PluginAuthentication.PluginOf(http), subject, id, imageId, http.RequestAborted)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such picture.");

    private static IResult Unavailable(string message) =>
        HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.ImagesUnavailable, message);
}
