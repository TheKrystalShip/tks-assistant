using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness;

/// <summary>
/// Names the harness this process is as the home the conversation store writes on its turns. Read when the store's
/// options are first resolved, so the home is the one <see cref="HarnessOptions"/> holds then.
/// </summary>
internal sealed class ConversationHomePostConfigure(IOptions<HarnessOptions> harness) : IPostConfigureOptions<ConversationOptions>
{
    public void PostConfigure(string? name, ConversationOptions options) => options.Home = harness.Value.Home;
}
