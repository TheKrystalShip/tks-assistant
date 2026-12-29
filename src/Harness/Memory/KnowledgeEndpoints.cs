using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Knowledge;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// The agent's knowledge, as the front relays it to the host's operators: the sources (the agent's folder and the directories
/// added to it), their folders and documents, the writes into the agent's folder, and the drafts the assistant wrote. The
/// contract is <c>reference/assistant-harness-protocol.md</c>. Every route is the operators': the front gates it and marks
/// the caller with <see cref="HarnessRoutes.OperatorHeader"/>, and the harness refuses a request that lacks the mark. The
/// agent is the request's, except <c>/knowledge/agents</c>, which is the harness's own.
/// </summary>
internal static class KnowledgeEndpoints
{
    private const string Json = "application/json";

    public static void MapKnowledge(this IEndpointRouteBuilder routes)
    {
        const string Tag = "knowledge";
        var knowledge = routes.MapGroup(HarnessRoutes.Knowledge).AddEndpointFilter(OperatorsOnlyAsync);

        knowledge.MapGet("/agents", AgentsAsync)
            .WithName("listKnowledgeAgents").WithTags(Tag)
            .Produces<KnowledgeAgentList>();

        knowledge.MapGet("", SourcesAsync)
            .WithName("listKnowledgeSources").WithTags(Tag)
            .Produces<KnowledgeSourceList>();

        knowledge.MapGet("/files", FilesAsync)
            .WithName("readKnowledgeFiles").WithTags(Tag)
            .Produces<KnowledgeFiles>();

        knowledge.MapPut("/match", MatchAsync)
            .WithName("setKnowledgeMatch").WithTags(Tag)
            .Accepts<KnowledgeMatch>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        knowledge.MapPost("/index", IndexAsync)
            .WithName("startKnowledgeIndex").WithTags(Tag)
            .Produces<KnowledgeFiles>()
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        knowledge.MapDelete("/index", StopIndexAsync)
            .WithName("stopKnowledgeIndex").WithTags(Tag)
            .Produces<KnowledgeFiles>();

        knowledge.MapGet("/browse", BrowseAsync)
            .WithName("browseKnowledgeDirectories").WithTags(Tag)
            .Produces<KnowledgeBrowse>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPost("/directories", AddDirectoryAsync)
            .WithName("addKnowledgeDirectory").WithTags(Tag)
            .Accepts<KnowledgeDirectoryAdd>(Json)
            .Produces<KnowledgeSource>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        knowledge.MapDelete("/sources/{source}", RemoveSourceAsync)
            .WithName("removeKnowledgeSource").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPost("/sources/{source}/read", ReadAgainAsync)
            .WithName("readKnowledgeSourceAgain").WithTags(Tag)
            .Accepts<KnowledgePath>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapGet("/sources/{source}/entries", EntriesAsync)
            .WithName("listKnowledgeEntries").WithTags(Tag)
            .Produces<KnowledgeEntryList>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapGet("/sources/{source}/document", DocumentAsync)
            .WithName("readKnowledgeDocument").WithTags(Tag)
            .Produces<KnowledgeDocument>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPut("/sources/{source}/labels", LabelsAsync)
            .WithName("setKnowledgeLabels").WithTags(Tag)
            .Accepts<KnowledgeLabels>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPost("/sources/{source}/remove", RemoveAsync)
            .WithName("removeKnowledgeFile").WithTags(Tag)
            .Accepts<KnowledgePath>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPost("/sources/{source}/put-back", PutBackAsync)
            .WithName("putKnowledgeFileBack").WithTags(Tag)
            .Accepts<KnowledgePath>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPut("/sources/{source}/description", DescribeAsync)
            .WithName("describeKnowledgeFile").WithTags(Tag)
            .Accepts<KnowledgeDescription>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapDelete("/sources/{source}/description", ForgetDescriptionAsync)
            .WithName("forgetKnowledgeDescription").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPost("/folder/folders", NewFolderAsync)
            .WithName("newKnowledgeFolder").WithTags(Tag)
            .Accepts<KnowledgePath>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        knowledge.MapPost("/folder/documents", NewDocumentAsync)
            .WithName("newKnowledgeDocument").WithTags(Tag)
            .Accepts<KnowledgeDocumentWrite>(Json)
            .Produces<KnowledgeDocumentRow>()
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        knowledge.MapPut("/folder/documents", EditDocumentAsync)
            .WithName("editKnowledgeDocument").WithTags(Tag)
            .Accepts<KnowledgeDocumentWrite>(Json)
            .Produces<KnowledgeDocumentRow>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        knowledge.MapPost("/folder/upload", UploadAsync)
            .WithName("uploadKnowledgeFile").WithTags(Tag)
            .Accepts<byte[]>("application/octet-stream")
            .Produces<KnowledgeDocumentRow>()
            .Produces<HarnessError>(StatusCodes.Status409Conflict)
            .Produces<HarnessError>(StatusCodes.Status413PayloadTooLarge);

        knowledge.MapGet("/drafts", DraftsAsync)
            .WithName("listKnowledgeDrafts").WithTags(Tag)
            .Produces<KnowledgeDrafts>();

        knowledge.MapPut("/drafts/{key}", PutDraftAsync)
            .WithName("writeKnowledgeDraft").WithTags(Tag)
            .Accepts<KnowledgeWrite>(Json)
            .Produces<KnowledgeSection>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapPost("/write-ups/{id}/confirm", ConfirmAsync)
            .WithName("confirmKnowledgeWriteUp").WithTags(Tag)
            .Accepts<KnowledgeConfirm>(Json)
            .Produces<KnowledgeDocumentRow>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        knowledge.MapDelete("/write-ups/{id}", DiscardAsync)
            .WithName("discardKnowledgeWriteUp").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent);
    }

    // The front marks an operator; a request without the mark is refused here, whatever else it carries.
    private static async ValueTask<object?> OperatorsOnlyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (OperatorOf(context.HttpContext) is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status403Forbidden, HarnessErrors.Forbidden, "Only the host's operators manage the assistant's knowledge.");
        return await next(context);
    }

    /// <summary>The operator's subject the front marked the request with; null when it carries none.</summary>
    internal static string? OperatorOf(HttpContext http) =>
        http.Request.Headers[HarnessRoutes.OperatorHeader].ToString() is { Length: > 0 } value ? Uri.UnescapeDataString(value) : null;

    private static string By(HttpContext http) => OperatorOf(http)!;

    private static string Agent(HttpContext http) => AgentScope.AgentOf(http);

    private static async Task<IResult> AgentsAsync(
        HttpContext http, [FromServices] LocalHarness harness, [FromServices] AgentDefinitions definitions) =>
        Results.Json(
            await harness.KnowledgeAgentsAsync(definitions.All().Select(a => (a.Id, a.Name)), http.RequestAborted),
            AgentContractsJsonContext.Default.KnowledgeAgentList);

    private static async Task<IResult> SourcesAsync(
        HttpContext http, [FromServices] LocalHarness harness, [FromServices] AgentDefinitions definitions)
    {
        var agent = Agent(http);
        var title = definitions.All().FirstOrDefault(a => a.Id == agent)?.Name ?? agent;
        return Results.Json(await harness.KnowledgeAsync(agent, title, http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeSourceList);
    }

    private static async Task<IResult> FilesAsync(HttpContext http, [FromServices] PersonFiles files) =>
        Results.Json(await files.StandingAsync(Agent(http), http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeFiles);

    private static async Task<IResult> MatchAsync(HttpContext http, [FromServices] PersonFiles files)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeMatch) is not { Floor: >= 0 and <= 1 } request)
            return NotBody("a likeness from 0 to 1");
        files.Match(request.Floor.Value);
        return Results.NoContent();
    }

    // A host whose directories are nobody's own embeds all that waits by itself.
    private static async Task<IResult> IndexAsync(HttpContext http, [FromServices] PersonFiles files, [FromServices] AgentKnowledge knowledge)
    {
        if (!knowledge.PersonFiles)
            return HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.Conflict, "This host indexes its knowledge by itself.");
        files.Start();
        return await FilesAsync(http, files);
    }

    private static async Task<IResult> StopIndexAsync(HttpContext http, [FromServices] PersonFiles files)
    {
        await files.StopAsync();
        return await FilesAsync(http, files);
    }

    private static async Task<IResult> BrowseAsync(HttpContext http, [FromServices] LocalHarness harness) =>
        Of(await harness.KnowledgeBrowseAsync(Agent(http), http.Request.Query["path"], http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeBrowse);

    private static async Task<IResult> AddDirectoryAsync(HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeDirectoryAdd) is not { } request)
            return NotBody("a directory to add");
        return Of(await harness.KnowledgeAddDirectoryAsync(Agent(http), By(http), request, http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeSource);
    }

    private static async Task<IResult> RemoveSourceAsync(string source, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.KnowledgeRemoveSourceAsync(Agent(http), source, http.RequestAborted));

    private static async Task<IResult> ReadAgainAsync(string source, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadOptionalAsync(http, AgentContractsJsonContext.Default.KnowledgePath) is not { } request)
            return NotBody("a path");
        return HarnessEndpoints.NoContentOr(await harness.KnowledgeReadAgainAsync(Agent(http), source, request.Path, http.RequestAborted));
    }

    private static async Task<IResult> EntriesAsync(string source, HttpContext http, [FromServices] LocalHarness harness)
    {
        _ = int.TryParse(http.Request.Query["offset"], out var offset);
        _ = int.TryParse(http.Request.Query["limit"], out var limit);
        return Of(
            await harness.KnowledgeEntriesAsync(Agent(http), source, http.Request.Query["path"], offset, limit, http.RequestAborted),
            AgentContractsJsonContext.Default.KnowledgeEntryList);
    }

    private static async Task<IResult> DocumentAsync(string source, HttpContext http, [FromServices] LocalHarness harness) =>
        Of(await harness.KnowledgeDocumentAsync(Agent(http), source, http.Request.Query["path"], http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeDocument);

    private static async Task<IResult> LabelsAsync(string source, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeLabels) is not { } request)
            return NotBody("labels");
        return HarnessEndpoints.NoContentOr(await harness.KnowledgeLabelsAsync(Agent(http), source, request, http.RequestAborted));
    }

    private static async Task<IResult> RemoveAsync(string source, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgePath) is not { } request)
            return NotBody("a path");
        return HarnessEndpoints.NoContentOr(await harness.KnowledgeRemoveAsync(Agent(http), By(http), source, request.Path, http.RequestAborted));
    }

    private static async Task<IResult> PutBackAsync(string source, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgePath) is not { } request)
            return NotBody("a path");
        return HarnessEndpoints.NoContentOr(await harness.KnowledgePutBackAsync(Agent(http), source, request.Path, http.RequestAborted));
    }

    private static async Task<IResult> DescribeAsync(string source, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeDescription) is not { } request)
            return NotBody("a description");
        return HarnessEndpoints.NoContentOr(await harness.KnowledgeDescribeAsync(Agent(http), source, request, http.RequestAborted));
    }

    private static async Task<IResult> ForgetDescriptionAsync(string source, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.KnowledgeForgetDescriptionAsync(Agent(http), source, http.Request.Query["path"], http.RequestAborted));

    private static async Task<IResult> NewFolderAsync(HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgePath) is not { } request)
            return NotBody("a path");
        return HarnessEndpoints.NoContentOr(await harness.KnowledgeNewFolderAsync(Agent(http), request.Path, http.RequestAborted));
    }

    private static async Task<IResult> NewDocumentAsync(HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeDocumentWrite) is not { } request)
            return NotBody("a document");
        return Of(await harness.KnowledgeNewDocumentAsync(Agent(http), By(http), request, http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeDocumentRow);
    }

    private static async Task<IResult> EditDocumentAsync(HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeDocumentWrite) is not { } request)
            return NotBody("a document");
        return Of(await harness.KnowledgeEditDocumentAsync(Agent(http), By(http), request, http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeDocumentRow);
    }

    // The body is the file itself; the folder it goes into and its name are query parameters. The upload has a limit of its own,
    // which the harness's request limit does not apply to.
    private static async Task<IResult> UploadAsync(HttpContext http, [FromServices] LocalHarness harness)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = KnowledgeUploads.MaxBytes;
        byte[] bytes;
        try
        {
            using var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body, http.RequestAborted);
            bytes = body.ToArray();
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge();
        }

        if (bytes.Length > KnowledgeUploads.MaxBytes)
            return TooLarge();
        return Of(
            await harness.KnowledgeUploadAsync(Agent(http), By(http), http.Request.Query["folder"], http.Request.Query["name"], bytes, http.RequestAborted),
            AgentContractsJsonContext.Default.KnowledgeDocumentRow);
    }

    private static IResult TooLarge() => HarnessEndpoints.Refusal(
        StatusCodes.Status413PayloadTooLarge, HarnessErrors.AttachmentRefused,
        $"That file is larger than the {KnowledgeUploads.MaxBytes / (1024 * 1024)} MB a file may be.");

    private static async Task<IResult> DraftsAsync(HttpContext http, [FromServices] LocalHarness harness) =>
        Of(await harness.KnowledgeDraftsAsync(Agent(http), http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeDrafts);

    private static async Task<IResult> PutDraftAsync(string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeWrite) is not { } request)
            return NotBody("a section");
        return Of(await harness.WriteKnowledgeAsync(Agent(http), key, request, http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeSection);
    }

    private static async Task<IResult> ConfirmAsync(string id, HttpContext http, [FromServices] LocalHarness harness)
    {
        if (await HarnessEndpoints.ReadOptionalAsync(http, AgentContractsJsonContext.Default.KnowledgeConfirm) is not { } request)
            return NotBody("a folder");
        return Of(await harness.ConfirmWriteUpAsync(Agent(http), id, request.Folder, http.RequestAborted), AgentContractsJsonContext.Default.KnowledgeDocumentRow);
    }

    private static async Task<IResult> DiscardAsync(string id, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.DiscardWriteUpAsync(Agent(http), id, http.RequestAborted));

    private static IResult NotBody(string what) =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, $"The body is not {what}.");

    private static IResult Of<T>(Answer<T> answer, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        answer.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(answer.Value!, type);
}
