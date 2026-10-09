using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The plugin's own sign-in, as the relay uses it. The plugin verifies its people exactly as it does
/// for the rest of its routes; the harness never sees what it checks.
/// </summary>
public interface IPluginPeople
{
    /// <summary>
    /// Who is calling, or null when nobody is signed in (the relay answers <c>401</c>). The
    /// <see cref="PluginPerson.Principal"/> is kept for the turn the request opens. A caller who is
    /// known and refused throws <see cref="PluginSignInException.Forbidden"/> (<c>403</c>); a sign-in
    /// whose own upstream cannot answer throws <see cref="PluginSignInException.UpstreamUnavailable"/>
    /// (<c>502</c>).
    /// </summary>
    ValueTask<PluginPerson?> ResolveAsync(HttpContext http);
}

/// <summary>
/// Who may read conversations across people. The harness never decides this: the plugin answers it
/// against its own permissions, in front of the <c>review</c> routes. A plugin that registers none
/// refuses every review request.
/// </summary>
public interface IPluginReviewAccess
{
    /// <summary>Whether <paramref name="person"/>, resolved by the plugin's sign-in for this request, may review.</summary>
    ValueTask<bool> MayReviewAsync(PluginPerson person, HttpContext http);
}

/// <summary>The live state a plugin sends with each turn: blocks the model reads after the conversation.</summary>
public interface IPluginTurnContext
{
    /// <summary>The blocks for one turn of <paramref name="person"/> in <paramref name="conversationId"/>; build only what that person may see.</summary>
    ValueTask<IReadOnlyList<ContextBlock>> BuildAsync(PluginPerson person, string conversationId, CancellationToken cancellationToken);
}

/// <summary>
/// The terms the people of a plugin say that a recogniser would otherwise spell as ordinary words: a
/// server called Ketchup, a film called Heat. Optional; a plugin without one primes nothing beyond its
/// profile's fixed vocabulary.
/// </summary>
public interface ISpeechVocabulary
{
    /// <summary>The live terms for a recording of <paramref name="person"/>; build only what that person may see.</summary>
    ValueTask<IReadOnlyList<string>> TermsAsync(PluginPerson person, CancellationToken cancellationToken);
}

internal sealed class NoTurnContext : IPluginTurnContext
{
    public ValueTask<IReadOnlyList<ContextBlock>> BuildAsync(
        PluginPerson person, string conversationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<ContextBlock>>([]);
}
