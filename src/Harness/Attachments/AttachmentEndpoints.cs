using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Attachments;

/// <summary>
/// The files people attach to their messages (<c>docs/harness-protocol.md</c>, §9.4): what a message may
/// carry, an upload, and an attachment read back by the person who sent it or by a review.
/// </summary>
internal static class AttachmentEndpoints
{
    public static void MapAttachments(this IEndpointRouteBuilder routes)
    {
        const string Tag = "attachments";

        routes.MapGet("/attachments/limits", LimitsAsync)
            .WithName("attachmentLimits").WithTags(Tag)
            .Produces<AttachmentLimits>();

        routes.MapPost("/people/{subject}/attachments", UploadAsync)
            .WithName("uploadAttachment").WithTags(Tag)
            .Produces<AttachmentInfo>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status413PayloadTooLarge);

        routes.MapGet("/people/{subject}/conversations/{id}/attachments/{attachmentId}", ReadAsync)
            .WithName("readAttachment").WithTags(Tag)
            .Produces(StatusCodes.Status200OK)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/review/people/{subject}/conversations/{id}/attachments/{attachmentId}", ReadAsync)
            .WithName("reviewAttachment").WithTags("review")
            .Produces(StatusCodes.Status200OK)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);
    }

    /// <summary>What a message may carry now: whether images, by what the model server says of them.</summary>
    internal static async Task<AttachmentLimits> LimitsOfAsync(
        ILlmImageInput images, PictureReading pictures, AttachmentOptions options, CancellationToken cancellationToken)
    {
        var reads = await pictures.ReadsAsync(cancellationToken);
        // What a picture costs the language model: its own count when it reads pictures, nothing when a reader of its own
        // turns them into words first.
        var input = pictures.OwnReader ? ImageInput.None : await images.GetAsync(cancellationToken);
        return new AttachmentLimits
        {
            Images = reads,
            ImageTypes = reads ? [AttachmentIntake.Png, AttachmentIntake.Jpeg] : [],
            MaxImages = reads ? options.MaxImages : 0,
            MaxImageBytes = options.MaxImageBytes,
            MaxImagePixels = options.MaxImagePixels,
            ImageTokens = input.TokensPerImage,
            MaxTextTokens = options.MaxTextTokens,
            MaxTextBytes = options.MaxTextBytes,
            DocumentTypes = [DocumentText.Pdf],
            MaxDocumentBytes = options.MaxImageBytes,
        };
    }

    private static async Task<IResult> LimitsAsync(
        HttpContext http, [FromServices] ILlmImageInput images, [FromServices] PictureReading pictures,
        [FromServices] IOptions<HarnessOptions> options) =>
        Results.Json(
            await LimitsOfAsync(images, pictures, options.Value.Attachments, http.RequestAborted),
            AgentContractsJsonContext.Default.AttachmentLimits);

    // The body is the file itself; its name is the `name` query parameter. Its bytes, and the copies
    // taking it makes, are garbage once it is kept, and are handed back (LargeBuffers).
    private static async Task<IResult> UploadAsync(
        string subject,
        HttpContext http,
        [FromServices] LocalHarness harness,
        [FromServices] IOptions<HarnessOptions> options)
    {
        var result = await TakeAsync(subject, http, harness, options.Value.Attachments);
        LargeBuffers.Release();
        return result;
    }

    private static async Task<IResult> TakeAsync(
        string subject,
        HttpContext http,
        LocalHarness harness,
        AttachmentOptions limits)
    {
        var plugin = FrontAuthentication.AgentOf(http);

        // The harness reads a request body of a few megabytes at most; an upload alone reads as much as
        // the largest file it takes.
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = Math.Max(limits.MaxImageBytes, limits.MaxTextBytes);

        byte[] bytes;
        try
        {
            bytes = await ReadBodyAsync(http);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return HarnessEndpoints.Refusal(
                StatusCodes.Status413PayloadTooLarge, HarnessErrors.AttachmentRefused,
                $"The file is larger than the {limits.MaxImageBytes / (1024 * 1024)} MB an upload may be.");
        }
        catch (EndOfStreamException)
        {
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.AttachmentRefused, "The file arrived shorter than its stated length.");
        }

        var uploaded = await harness.UploadAttachmentAsync(plugin, subject, http.Request.Query["name"], bytes, http.RequestAborted);
        return uploaded.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(uploaded.Value!, AgentContractsJsonContext.Default.AttachmentInfo);
    }

    // The body in one array: of the length it states, when it states one, so a large file is not
    // copied as a growing buffer is.
    private static async Task<byte[]> ReadBodyAsync(HttpContext http)
    {
        if (http.Request.ContentLength is { } length and <= int.MaxValue)
        {
            var exact = new byte[length];
            await http.Request.Body.ReadExactlyAsync(exact, http.RequestAborted);
            return exact;
        }

        using var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body, http.RequestAborted);
        return body.ToArray();
    }

    // The person's own, and a review's: only an attachment a turn of this conversation named, or of a
    // conversation it is made from.
    private static async Task<IResult> ReadAsync(
        string subject, string id, string attachmentId, HttpContext http,
        [FromServices] IAttachmentStore store, [FromServices] IConversationStore conversations)
    {
        var plugin = FrontAuthentication.AgentOf(http);
        var key = ConversationKeys.Of(subject, id);
        var stored = await store.GetAsync(plugin, attachmentId, http.RequestAborted);
        if (stored is null
            || stored.Owner != ConversationKeys.ScopeOf(subject)
            || stored.ConversationId is not { } home
            || (home != key && !(await conversations.ListAncestorsAsync(plugin, key, http.RequestAborted)).Contains(home)))
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such attachment.");

        http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        var type = stored.Attachment.Kind == TurnAttachment.Text ? stored.Attachment.MimeType + "; charset=utf-8" : stored.Attachment.MimeType;
        return Results.Bytes(stored.Bytes, type);
    }
}
