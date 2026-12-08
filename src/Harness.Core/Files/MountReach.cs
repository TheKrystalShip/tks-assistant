using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// The hidden storage calls of an agent's mount made outside a turn, as the person: on its server when the harness reaches
/// the agent itself, otherwise on the in-process host that serves it (<see cref="IMountHost"/>).
/// </summary>
internal sealed class MountReach(IAgentTools? agents, IMountHost? host)
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    /// <summary>Whether the agent's mount can be reached from here at all.</summary>
    public bool Reaches(string plugin) => (agents?.Serves(plugin) ?? false) || host is not null;

    public Task<Result<FilesChangesAnswer>> ChangesAsync(string plugin, string subject, FilesChangesRequest request, CancellationToken cancellationToken) =>
        CallAsync(plugin, subject, AgentFileTools.Changes, request, Json.FilesChangesRequest, Json.FilesChangesAnswer, cancellationToken);

    public Task<Result<FilesBytesAnswer>> BytesAsync(string plugin, string subject, string path, CancellationToken cancellationToken) =>
        CallAsync(plugin, subject, AgentFileTools.Bytes, new FilesBytesRequest { Path = path }, Json.FilesBytesRequest, Json.FilesBytesAnswer, cancellationToken);

    public Task<Result<FilesContentAnswer>> ContentAsync(string plugin, string subject, string path, CancellationToken cancellationToken) =>
        CallAsync(plugin, subject, AgentFileTools.Content, new FilesContentRequest { Path = path }, Json.FilesContentRequest, Json.FilesContentAnswer, cancellationToken);

    private async Task<Result<TAnswer>> CallAsync<TRequest, TAnswer>(
        string plugin, string subject, string tool, TRequest request, JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TAnswer> answerType,
        CancellationToken cancellationToken)
        where TAnswer : class
    {
        var arguments = JsonSerializer.SerializeToElement(request, requestType);
        AgentCallResult result;
        if (agents is not null && agents.Serves(plugin))
            result = await agents.CallAsync(new AgentCall
            {
                Agent = plugin,
                Subject = subject,
                Tool = tool,
                Arguments = arguments,
                ConversationId = "",
                TurnId = "",
                CallId = $"index-{Guid.NewGuid():N}",
                Attended = false,
                TimeZone = "UTC",
            }, Quiet.Session, cancellationToken);
        else if (host is not null)
            result = await host.CallAsync(plugin, subject, tool, arguments, cancellationToken);
        else
            return Result.Failure<TAnswer>("The agent's files cannot be reached from here.");
        return AgentStorage.Decode(result, tool, answerType);
    }

    // What a storage call may ask outside a turn: nothing is asked, and a permission is never given.
    private sealed class Quiet : IAgentCallSession
    {
        public static readonly Quiet Session = new();

        public void Progress(string text)
        {
        }

        public Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken) =>
            Task.FromResult(PermissionReplies.Reject);
    }
}
