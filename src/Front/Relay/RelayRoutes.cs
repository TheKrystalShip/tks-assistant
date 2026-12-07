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

    /// <summary>A person whose site token lists the agent's application's knowledge action.</summary>
    Knowledge,

    /// <summary>A person whose <c>assistant</c> token lists the action of seeing the models: the host's operators.</summary>
    Models,
}

/// <summary>How a relayed route's body and answer are handled.</summary>
internal enum Shape
{
    /// <summary>A small JSON body, and a JSON answer.</summary>
    Json,

    /// <summary>A small JSON body that may be empty, which is sent as <c>{}</c>.</summary>
    JsonOrEmpty,

    /// <summary>A file the person uploads: the body is the file itself.</summary>
    Upload,

    /// <summary>An answer that is a file's bytes, which never changes under its address.</summary>
    Download,
}

/// <summary>
/// One route of the wire contract that is a relay and nothing more: the caller's request goes to the harness as the
/// signed-in person, and the harness's answer comes back as it is. <see cref="Harness"/> is the harness's path, in which
/// <c>{me}</c> is the signed-in person's subject and every other <c>{name}</c> is the request's own value.
/// </summary>
internal sealed record RelayRoute(string Method, string Pattern, string Harness, Gate Gate = Gate.None, Shape Shape = Shape.Json);

/// <summary>The relayed routes of <c>reference/assistant-wire-contract.md</c>.</summary>
internal static class RelayRoutes
{
    private const string Conversation = "/people/{me}/conversations/{id}";

    public static IReadOnlyList<RelayRoute> All { get; } =
    [
        new("GET", "/turns", "/people/{me}/turns"),

        new("GET", "/conversations", "/people/{me}/conversations"),
        new("POST", "/conversations", "/people/{me}/conversations", Shape: Shape.JsonOrEmpty),
        new("GET", "/conversations/{id}", Conversation),
        new("DELETE", "/conversations/{id}", Conversation),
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
        new("GET", "/conversations/{id}/schedules", Conversation + "/schedules"),
        new("DELETE", "/conversations/{id}/schedules/{scheduleId}", Conversation + "/schedules/{scheduleId}"),
        new("GET", "/schedules", "/people/{me}/schedules"),
        new("GET", "/conversations/{id}/event-subscriptions", Conversation + "/event-subscriptions"),
        new("GET", "/event-subscriptions", "/people/{me}/event-subscriptions"),
        new("DELETE", "/event-subscriptions/{subscriptionId}", "/people/{me}/event-subscriptions/{subscriptionId}"),

        new("GET", "/permissions", "/people/{me}/permissions"),
        new("DELETE", "/permissions/{id}", "/people/{me}/permissions/{id}"),

        new("GET", "/memories", "/people/{me}/memories"),
        new("GET", "/memories/limits", "/memories/limits"),
        new("PUT", "/memories/{key}", "/people/{me}/memories/{key}"),
        new("DELETE", "/memories/{key}", "/people/{me}/memories/{key}"),
        new("GET", "/memories/{key}/files/{fileId}", "/people/{me}/memories/{key}/files/{fileId}", Shape: Shape.Download),
        new("POST", "/memories/{key}/read", "/people/{me}/memories/{key}/read", Shape: Shape.JsonOrEmpty),
        new("POST", "/memories/{key}/proposal", "/people/{me}/memories/{key}/proposal"),
        new("POST", "/memories/{key}/end", "/people/{me}/memories/{key}/end", Shape: Shape.JsonOrEmpty),

        new("GET", "/knowledge", "/knowledge"),
        new("GET", "/knowledge/drafts", "/knowledge/drafts", Gate.Knowledge),
        new("PUT", "/knowledge/{key}", "/knowledge/{key}", Gate.Knowledge),
        new("DELETE", "/knowledge/{key}", "/knowledge/{key}", Gate.Knowledge),
        new("POST", "/knowledge/write-ups/{id}/confirm", "/knowledge/write-ups/{id}/confirm", Gate.Knowledge, Shape.JsonOrEmpty),
        new("DELETE", "/knowledge/write-ups/{id}", "/knowledge/write-ups/{id}", Gate.Knowledge),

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

        new("GET", "/speech", "/speech"),
        new("POST", "/speech/wake", "/speech/wake", Shape: Shape.JsonOrEmpty),
    ];
}
