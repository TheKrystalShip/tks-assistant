using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>Who may call a relayed route, beyond being signed in.</summary>
internal enum Gate
{
    /// <summary>Any signed-in person.</summary>
    None,

    /// <summary>A person whose <c>assistant</c> token lists the drawing action.</summary>
    Draw,

    /// <summary>A person whose site token lists the agent's application's review action.</summary>
    Review,

    /// <summary>
    /// A person whose <c>assistant</c> token lists the action of seeing the models: the host's operators, who also manage every
    /// agent's knowledge and switch its tools.
    /// </summary>
    Models,
}

/// <summary>How a relayed route's body and answer are handled.</summary>
internal enum Shape
{
    /// <summary>A small JSON body, and a JSON answer.</summary>
    Json,

    /// <summary>A small JSON body that may be empty, which is sent as <c>{}</c>.</summary>
    JsonOrEmpty,

    /// <summary>A file the person uploads: the body is the file itself, at most the route's <see cref="RelayRoute.MaxBytes"/>.</summary>
    Upload,

    /// <summary>An answer that is a file's bytes, which never changes under its address.</summary>
    Download,
}

/// <summary>
/// One route of the wire contract that is a relay and nothing more: the caller's request goes to the harness as the
/// signed-in person, and the harness's answer comes back as it is. <see cref="Harness"/> is the harness's path, in which
/// <c>{me}</c> is the signed-in person's subject and every other <c>{name}</c> is the request's own value. A route with an
/// <see cref="AgentValue"/> acts for the agent that request value names rather than the caller's.
/// </summary>
/// <param name="MaxBytes">The largest body of an <see cref="Shape.Upload"/>, in bytes.</param>
/// <param name="AgentValue">The name of the request value that holds the agent the route acts for; null acts for the caller's agent.</param>
internal sealed record RelayRoute(
    string Method, string Pattern, string Harness, Gate Gate = Gate.None, Shape Shape = Shape.Json,
    int MaxBytes = AttachmentUploads.MaxBytes, string? AgentValue = null);

/// <summary>The relayed routes of <c>reference/assistant-wire-contract.md</c>.</summary>
internal static class RelayRoutes
{
    private const string Conversation = "/people/{me}/conversations/{id}";

    // The host's agents, and then every route of one agent's knowledge twice: for the caller's agent, and for the agent an
    // operator names, which the harness is sent as the route itself with that agent in the agent header.
    private static IReadOnlyList<RelayRoute> Knowledge { get; } =
    [
        new("GET", "/knowledge/agents", "/knowledge/agents", Gate.Models),
        .. KnowledgeOf.SelectMany(r => new[]
        {
            r,
            r with { Pattern = "/knowledge/agents/{agent}" + r.Pattern["/knowledge".Length..], AgentValue = "agent" },
        }),
    ];

    private static IEnumerable<RelayRoute> KnowledgeOf =>
    [
        Own("GET", ""),
        Own("GET", "/browse"),
        Own("POST", "/directories"),
        Own("DELETE", "/sources/{source}"),
        Own("POST", "/sources/{source}/read", Shape.JsonOrEmpty),
        Own("GET", "/sources/{source}/entries"),
        Own("GET", "/sources/{source}/document"),
        Own("PUT", "/sources/{source}/labels"),
        Own("POST", "/sources/{source}/remove"),
        Own("POST", "/sources/{source}/put-back"),
        Own("PUT", "/sources/{source}/description"),
        Own("DELETE", "/sources/{source}/description"),
        Own("POST", "/folder/folders"),
        Own("POST", "/folder/documents"),
        Own("PUT", "/folder/documents"),
        new("POST", "/knowledge/folder/upload", "/knowledge/folder/upload", Gate.Models, Shape.Upload, KnowledgeUploads.MaxBytes),
        Own("GET", "/drafts"),
        Own("PUT", "/drafts/{key}"),
        Own("POST", "/write-ups/{id}/confirm"),
        Own("DELETE", "/write-ups/{id}"),
    ];

    // A route of the agent's knowledge: the operators', and the harness's path is the front's.
    private static RelayRoute Own(string method, string path, Shape shape = Shape.Json) =>
        new(method, "/knowledge" + path, "/knowledge" + path, Gate.Models, shape);

    private static IReadOnlyList<RelayRoute> Plain { get; } =
    [
        new("GET", "/turns", "/people/{me}/turns"),

        new("GET", "/conversations", "/people/{me}/conversations"),
        new("POST", "/conversations", "/people/{me}/conversations", Shape: Shape.JsonOrEmpty),
        new("GET", "/conversations/{id}", Conversation),
        new("DELETE", "/conversations/{id}", Conversation),
        new("PATCH", "/conversations/{id}", Conversation),
        new("POST", "/conversations/{id}/branches", Conversation + "/branches", Shape: Shape.JsonOrEmpty),
        new("POST", "/conversations/{id}/turns/{recordId}/feedback", Conversation + "/turns/{recordId}/feedback", Shape: Shape.JsonOrEmpty),
        new("GET", "/conversations/{id}/context", Conversation + "/context"),
        new("POST", "/conversations/{id}/compact", Conversation + "/compact", Shape: Shape.JsonOrEmpty),
        new("POST", "/conversations/{id}/warm", Conversation + "/warm", Shape: Shape.JsonOrEmpty),
        new("GET", "/conversations/{id}/inbox", Conversation + "/inbox"),
        new("PATCH", "/conversations/{id}/inbox/{inputId}", Conversation + "/inbox/{inputId}"),
        new("DELETE", "/conversations/{id}/inbox/{inputId}", Conversation + "/inbox/{inputId}"),
        new("GET", "/conversations/{id}/rules", Conversation + "/rules"),
        new("POST", "/conversations/{id}/rules", Conversation + "/rules"),
        new("GET", "/conversations/{id}/monitors", Conversation + "/monitors"),
        new("GET", "/conversations/{id}/shell", Conversation + "/shell"),
        new("GET", "/conversations/{id}/shell/{commandId}", Conversation + "/shell/{commandId}"),
        new("DELETE", "/conversations/{id}/shell/{commandId}", Conversation + "/shell/{commandId}"),
        new("GET", "/monitors", "/people/{me}/monitors"),
        new("DELETE", "/monitors/{monitorId}", "/people/{me}/monitors/{monitorId}"),

        new("GET", "/permissions", "/people/{me}/permissions"),
        new("DELETE", "/permissions/{id}", "/people/{me}/permissions/{id}"),
        new("PUT", "/permissions/always/{rule}", "/people/{me}/permissions/always/{rule}"),

        new("GET", "/memories", "/people/{me}/memories"),
        new("GET", "/memories/limits", "/memories/limits"),
        new("PUT", "/memories/{key}", "/people/{me}/memories/{key}"),
        new("DELETE", "/memories/{key}", "/people/{me}/memories/{key}"),
        new("GET", "/memories/{key}/files/{fileId}", "/people/{me}/memories/{key}/files/{fileId}", Shape: Shape.Download),
        new("POST", "/memories/{key}/read", "/people/{me}/memories/{key}/read", Shape: Shape.JsonOrEmpty),
        new("POST", "/memories/{key}/proposal", "/people/{me}/memories/{key}/proposal"),
        new("POST", "/memories/{key}/end", "/people/{me}/memories/{key}/end", Shape: Shape.JsonOrEmpty),

        new("GET", "/past-conversations", "/people/{me}/past-conversations"),
        new("PUT", "/past-conversations", "/people/{me}/past-conversations"),

        new("GET", "/profile", "/people/{me}/profile"),
        new("PUT", "/profile/{key}", "/people/{me}/profile/{key}"),
        new("DELETE", "/profile/{key}", "/people/{me}/profile/{key}"),

        new("GET", "/attachments/limits", "/attachments/limits"),
        new("POST", "/attachments", "/people/{me}/attachments", Shape: Shape.Upload),
        new("GET", "/conversations/{id}/attachments/{attachmentId}", Conversation + "/attachments/{attachmentId}", Shape: Shape.Download),

        new("GET", "/images/presets", "/people/{me}/images/presets", Gate.Draw),
        new("POST", "/images", "/people/{me}/images", Gate.Draw),
        new("DELETE", "/images/{imageId}", "/people/{me}/images/{imageId}"),
        new("GET", "/conversations/{id}/images", Conversation + "/images"),
        new("GET", "/conversations/{id}/images/{imageId}", Conversation + "/images/{imageId}", Shape: Shape.Download),
        new("POST", "/conversations/{id}/images/{imageId}/keep", Conversation + "/images/{imageId}/keep", Shape: Shape.JsonOrEmpty),
        new("POST", "/conversations/{id}/images/{imageId}/discard", Conversation + "/images/{imageId}/discard", Shape: Shape.JsonOrEmpty),

        new("GET", "/commands", "/commands"),
        new("GET", "/tools", "/tools"),
        new("GET", "/tools/switches", "/tools/switches", Gate.Models),
        new("PUT", "/tools/switches/{tool}", "/tools/switches/{tool}", Gate.Models),
        new("GET", "/hooks", "/hooks", Gate.Models),
        new("POST", "/hooks", "/hooks", Gate.Models),
        new("POST", "/hooks/try", "/hooks/try", Gate.Models),
        new("PUT", "/hooks/{name}", "/hooks/{name}", Gate.Models),
        new("PUT", "/hooks/{name}/text", "/hooks/{name}/text", Gate.Models),
        new("DELETE", "/hooks/{name}", "/hooks/{name}", Gate.Models),
        new("GET", "/skills", "/skills"),

        new("GET", "/review/people", "/review/people", Gate.Review),
        new("GET", "/review/conversations", "/review/conversations", Gate.Review),
        new("GET", "/review/people/{subject}/conversations/{id}", "/review/people/{subject}/conversations/{id}", Gate.Review),
        new("GET", "/review/people/{subject}/conversations/{id}/attachments/{attachmentId}",
            "/review/people/{subject}/conversations/{id}/attachments/{attachmentId}", Gate.Review, Shape.Download),
        new("GET", "/review/people/{subject}/conversations/{id}/images/{imageId}",
            "/review/people/{subject}/conversations/{id}/images/{imageId}", Gate.Review, Shape.Download),
        new("GET", "/review/usage", "/review/usage", Gate.Review),

        new("GET", "/models", "/models", Gate.Models),

        new("GET", "/voice", "/people/{me}/voice"),
        new("DELETE", "/voice", "/people/{me}/voice"),
        new("POST", "/voice/alive", "/people/{me}/voice/alive", Shape: Shape.JsonOrEmpty),

        new("GET", "/speech", "/speech"),
        new("POST", "/speech/wake", "/speech/wake", Shape: Shape.JsonOrEmpty),
    ];

    /// <summary>Every relayed route.</summary>
    public static IReadOnlyList<RelayRoute> All { get; } = [.. Plain, .. Knowledge];
}
