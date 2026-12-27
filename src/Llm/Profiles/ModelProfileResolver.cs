namespace TheKrystalShip.Llm.Profiles;

/// <summary>The profile a host's declaration resolves to, and what is wrong with the declaration.</summary>
/// <param name="Profile">The profile the harness runs with.</param>
/// <param name="DeclaredFamily">The family <c>Llm:Family</c> names; null when it names none.</param>
/// <param name="DeclaredVariant">The variant <c>Llm:Variant</c> names; null when it names none.</param>
/// <param name="Problems">Each way the declaration could not be followed, as a sentence for the log and the status.</param>
public sealed record ModelProfileResolution(
    ModelProfile Profile, string? DeclaredFamily, string? DeclaredVariant, IReadOnlyList<string> Problems);

/// <summary>
/// Resolves the declared family and variant into a profile. Each value is the first one set in this order: the host's
/// override, the variant, the family's shared values, the generic profile. The model's name is never read: a family
/// is declared (<c>Llm:Family</c>, <c>Llm:Variant</c>), or the generic profile is used.
/// </summary>
public static class ModelProfileResolver
{
    public static ModelProfileResolution Resolve(
        string? family, string? variant, ModelProfileSettings? overrides, IReadOnlyList<ModelFamily>? families = null)
    {
        var declaredFamily = string.IsNullOrWhiteSpace(family) ? null : family.Trim();
        var declaredVariant = string.IsNullOrWhiteSpace(variant) ? null : variant.Trim();
        var problems = new List<string>();

        ModelFamily? registered = null;
        ModelProfileSettings? variantSettings = null;

        if (declaredFamily is not null && !string.Equals(declaredFamily, ModelFamilies.GenericId, StringComparison.OrdinalIgnoreCase))
        {
            registered = (families ?? ModelFamilies.All)
                .FirstOrDefault(f => string.Equals(f.Family, declaredFamily, StringComparison.OrdinalIgnoreCase));

            if (registered is null)
                problems.Add($"Llm:Family names {declaredFamily}, which is not a registered model family; the generic profile is used.");
            else if (declaredVariant is null)
            {
                problems.Add($"Llm:Variant names no variant of {registered.Family} (registered: {string.Join(", ", registered.Variants.Keys)}); the generic profile is used.");
                registered = null;
            }
            else if (!registered.Variants.TryGetValue(declaredVariant, out variantSettings))
            {
                problems.Add($"Llm:Variant names {declaredVariant}, which {registered.Family} does not register (registered: {string.Join(", ", registered.Variants.Keys)}); the generic profile is used.");
                registered = null;
            }
        }

        // Most specific first: the host, the variant, the family, the generic profile.
        ModelProfileSettings?[] chain = [overrides, variantSettings, registered?.Shared, ModelFamilies.Generic];

        var profile = new ModelProfile(
            Family: registered?.Family ?? ModelFamilies.GenericId,
            Variant: registered is null ? null : registered.Variants.Keys.First(k => string.Equals(k, declaredVariant, StringComparison.OrdinalIgnoreCase)),
            BasePrompt: First(chain, s => s.BasePrompt)!,
            Temperature: chain.Select(s => s?.Temperature).First(v => v is not null)!.Value,
            TopP: chain.Select(s => s?.TopP).FirstOrDefault(v => v is not null),
            TopK: chain.Select(s => s?.TopK).FirstOrDefault(v => v is not null),
            LlamaCpp: Dialect(chain, registered, s => s.LlamaCpp),
            Ollama: Dialect(chain, registered, s => s.Ollama),
            LiteRtLm: Dialect(chain, registered, s => s.LiteRtLm))
        {
            Title = First(chain, s => s.Title),
        };

        return new ModelProfileResolution(profile, declaredFamily, declaredVariant, problems);
    }

    private static string? First(ModelProfileSettings?[] chain, Func<ModelProfileSettings, string?> read) =>
        chain.Where(s => s is not null).Select(s => read(s!)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static Dialect Dialect(ModelProfileSettings?[] chain, ModelFamily? registered, Func<ModelProfileSettings, DialectSettings?> of)
    {
        var dialects = chain.Select(s => s is null ? null : of(s)).ToArray();

        // A family has a dialect on a backend when it, one of its variants or the host says how that backend renders it.
        // The generic profile is a dialect of its own everywhere.
        var registeredHere = registered is null || dialects.Take(dialects.Length - 1).Any(d => d is not null);

        var kwarg = dialects.Where(d => d?.ThinkingTemplateKwarg is not null).Select(d => d!.ThinkingTemplateKwarg).FirstOrDefault();

        var keep = dialects.Select(d => d?.KeepThinkingTemplateKwarg).FirstOrDefault(v => v is not null);
        var tile = dialects.Select(d => d?.PictureTile).FirstOrDefault(v => v is not null);
        var tokens = dialects.Select(d => d?.PictureTokens).FirstOrDefault(v => v is not null);

        return new Dialect(
            SchemaProjection: dialects.Select(d => d?.SchemaProjection).First(v => !string.IsNullOrWhiteSpace(v))!,
            ThinkingTemplateKwarg: string.IsNullOrWhiteSpace(kwarg) ? null : kwarg,
            BarredTokensWithoutThinking: dialects.Select(d => d?.BarredTokensWithoutThinking).FirstOrDefault(v => v is not null) ?? [],
            BarredTokensWithoutTools: dialects.Select(d => d?.BarredTokensWithoutTools).FirstOrDefault(v => v is not null) ?? [],
            LaterSystemMessages: dialects.Select(d => d?.LaterSystemMessages).FirstOrDefault(v => v is not null) ?? Profiles.LaterSystemMessages.Keep,
            ReasoningReplay: dialects.Select(d => d?.ReasoningReplay).FirstOrDefault(v => v is not null) ?? Profiles.ReasoningReplay.None,
            ProbeMarkers: dialects.Select(d => d?.ProbeMarkers).FirstOrDefault(v => v is not null) ?? [],
            Registered: registeredHere)
        {
            KeepThinkingTemplateKwarg = string.IsNullOrWhiteSpace(keep) ? null : keep,
            Pictures = tile is > 0 && tokens is > 0 ? new Models.PictureBudget(tile.Value, tokens.Value) : null,
        };
    }
}
