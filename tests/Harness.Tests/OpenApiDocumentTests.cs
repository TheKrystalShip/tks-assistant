using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The harness's OpenAPI document, <c>docs/harness-openapi.json</c>, generated from the routes' metadata
/// and the contract types, and checked against the committed copy so the two cannot drift.
/// </summary>
/// <remarks>
/// The generator runs here and not in the harness: the document is a build artifact and the
/// ahead-of-time binary carries none of it. When a route or a contract type changes, the test fails
/// until the document is regenerated with <c>TKS_UPDATE_OPENAPI=1 dotnet test tests/Harness.Tests</c>.
/// </remarks>
public class OpenApiDocumentTests
{
    private const string UpdateVariable = "TKS_UPDATE_OPENAPI";
    private const string DocumentName = "harness";

    private static async Task<string> GenerateAsync()
    {
        await using var fx = new HarnessFixture(configure: builder =>
        {
            // The schemas come from the contract's own source-generated context, the one the wire uses.
            builder.Services.ConfigureHttpJsonOptions(o =>
            {
                // A raw audio body is a byte array, which the contract's context has no reason to carry.
                o.SerializerOptions.TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
                    AgentContractsJsonContext.Default, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver());
                o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
            });
            builder.Services.AddOpenApi(DocumentName, options => options.AddDocumentTransformer(Describe));
        });

        var provider = fx.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(DocumentName);
        var document = await provider.GetOpenApiDocumentAsync();
        using var writer = new StringWriter();
        document.SerializeAsV3(new OpenApiJsonWriter(writer));
        var json = JsonNode.Parse(writer.ToString())!;
        Tidy(json);
        OrderSchemas(json);
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    // The writer orders the schemas by the current culture's collation, which a host without culture data
    // does not have; ordinal order is the same on every host.
    private static void OrderSchemas(JsonNode json)
    {
        if (json["components"]?["schemas"] is not JsonObject schemas)
            return;
        var ordered = schemas.OrderBy(schema => schema.Key, StringComparer.Ordinal)
            .Select(schema => (schema.Key, Value: schema.Value?.DeepClone()))
            .ToList();
        schemas.Clear();
        foreach (var (name, schema) in ordered)
            schemas[name] = schema;
    }

    // The descriptions come from the contract types' XML comments. A cref reaches the document as the
    // member's type and name ("long HarnessFrame.Seq"), and comment line breaks arrive with their
    // indentation; both are put right so the document reads as prose.
    private static void Tidy(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (key == "description" && obj[key] is JsonValue value && value.TryGetValue<string>(out var text))
                        obj[key] = TidyText(text);
                    else
                        Tidy(obj[key]);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                    Tidy(item);
                break;
        }
    }

    private static string TidyText(string text)
    {
        var memberRef = System.Text.RegularExpressions.Regex.Replace(
            text, @"\b(?:int|long|string|bool|double|JsonElement)\s+[A-Z]\w*\.(\w+)",
            m => char.ToLowerInvariant(m.Groups[1].Value[0]) + m.Groups[1].Value[1..]);
        return System.Text.RegularExpressions.Regex.Replace(memberRef, @"\s*\n\s*", " ").Trim();
    }

    // Names the service, declares the bearer key every route but /health needs, and adds the frames of
    // a turn's stream, which the routes describe only as an event stream.
    private static async Task Describe(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken ct)
    {
        document.Info = new OpenApiInfo
        {
            Title = "tks-assistant harness",
            Version = "1.0.0-dev",
            Description = "The central assistant service. docs/harness-protocol.md is the prose of this contract.",
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            ["pluginKey"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "A plugin's key." },
        };
        document.Security =
        [
            new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("pluginKey", document)] = [] },
        ];

        var frames = typeof(HarnessFrame).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(HarnessFrame).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        var references = new List<IOpenApiSchema>();
        foreach (var frame in frames)
        {
            var schema = await context.GetOrCreateSchemaAsync(frame, null, ct);
            if (schema.Properties?.TryGetValue("type", out var type) == true && type is OpenApiSchema typed)
            {
                typed.Type = JsonSchemaType.String;
                typed.Enum = [JsonValue.Create(((HarnessFrame)Activator.CreateInstance(frame)!).Type)];
            }

            document.Components.Schemas[frame.Name] = schema;
            references.Add(new OpenApiSchemaReference(frame.Name, document));
        }

        foreach (var path in document.Paths.Values)
            foreach (var operation in path.Operations!.Values)
            {
                if (operation.Responses?.TryGetValue("200", out var ok) == true
                    && ok.Content?.TryGetValue("text/event-stream", out var stream) == true)
                {
                    stream.Schema = new OpenApiSchema { OneOf = references };
                    ok.Description = "Server-Sent Events: each event is named by its frame type and carries that frame as JSON.";
                }
            }

        if (document.Paths.TryGetValue("/health", out var health))
            health.Operations![HttpMethod.Get].Security = [];
    }

    [Fact]
    public async Task The_committed_document_is_the_one_the_routes_and_contract_types_generate()
    {
        var path = Path.Combine(RepositoryRoot.Path, "docs", "harness-openapi.json");
        var generated = await GenerateAsync();

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
            await File.WriteAllTextAsync(path, generated);

        File.Exists(path).Should().BeTrue($"docs/harness-openapi.json is generated; run with {UpdateVariable}=1 to write it");
        (await File.ReadAllTextAsync(path)).Should().Be(
            generated, $"the routes or the contract types changed; regenerate with {UpdateVariable}=1 dotnet test tests/Harness.Tests");
    }

    [Fact]
    public async Task The_document_describes_every_route_the_harness_maps()
    {
        var document = JsonNode.Parse(await GenerateAsync())!;
        var paths = document["paths"]!.AsObject().Select(p => p.Key).ToList();

        paths.Should().Contain(
        [
            "/health", "/status", "/profiles/{plugin}", "/turns", "/turns/{turnId}/events", "/turns/{turnId}",
            "/turns/{turnId}/tools/{callId}", "/turns/{turnId}/tools/{callId}/progress", "/turns/{turnId}/pending",
            "/complete", "/commands", "/commands/{name}", "/memories/limits",
            "/people/{subject}/conversations", "/people/{subject}/conversations/{id}",
            "/people/{subject}/conversations/{id}/compact",
            "/people/{subject}/conversations/{id}/turns/{recordId}/feedback",
            "/people/{subject}/memories", "/people/{subject}/memories/{key}",
            "/speech", "/speech/wake", "/speech/transcribe", "/speech/scan", "/speech/say",
        ]);
    }

    [Fact]
    public async Task The_document_carries_every_frame_of_the_stream_and_the_contract_bodies()
    {
        var schemas = JsonNode.Parse(await GenerateAsync())!["components"]!["schemas"]!.AsObject().Select(s => s.Key).ToList();

        schemas.Should().Contain(
        [
            "TurnAdmittedFrame", "TextDeltaFrame", "StepEndedFrame", "ToolCalledFrame", "VerifyCalledFrame", "ToolSuccessFrame",
            "ToolFailedFrame", "TurnFinalFrame", "TurnErrorFrame", "LogGapFrame", "HeartbeatFrame",
            "TurnRequest", "PluginProfile", "ToolResultPost", "HarnessStatus", "MemoryEntry", "ConversationHistory",
            "AudioDeltaFrame", "SpeechCapabilities", "SpeechTranscript", "SpeechScanResult", "SpeechSayRequest",
        ]);
    }
}
