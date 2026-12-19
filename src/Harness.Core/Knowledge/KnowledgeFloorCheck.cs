using System.Globalization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// What an agent's floors come to on the model this host runs: a floor measured on another model or width does not apply,
/// and the deployment's floor does instead; a floor that applies stands in place of a passage floor an operator set
/// (<c>Harness:KnowledgeMatchFloor</c>). The registry logs these when an agent's cut is registered.
/// </summary>
public sealed class KnowledgeFloorCheck(ITextEmbedder embedder, EmbeddingEngine engine, Microsoft.Extensions.Options.IOptions<HarnessOptions> options)
{
    /// <summary>A sentence for each floor of <paramref name="knowledge"/> that does not apply, or overrides an operator's; none with no model.</summary>
    public IReadOnlyList<string> Notes(ProfileKnowledge knowledge)
    {
        var model = embedder.Model;
        if (ModelFamily.Resolve(model) is not { } family || model is null)
            return [];
        var vectorId = family.VectorId(model);
        var width = family.StoredWidth;
        var deployment = FloorTable.Find(new FloorKey(vectorId, width, ItemKinds.KnowledgePassage), engine.Options);
        var notes = new List<string>();
        foreach (var floor in knowledge.Floors ?? [])
        {
            var value = Number(floor.Floor ?? 0);
            if (!string.Equals(floor.Model, vectorId, StringComparison.Ordinal) || floor.Width != width)
                notes.Add(
                    $"the floor {value} of '{floor.Collection}' is measured on {floor.Model} at {floor.Width} and this host runs "
                    + $"{vectorId} at {width}, so " + (deployment is { } own ? $"the floor {Number(own)} applies instead" : "no floor applies and it is not searched by meaning"));
            else if (options.Value.KnowledgeMatchFloor is { } set)
                notes.Add($"the floor {value} of '{floor.Collection}' stands in place of the operator's floor {Number(set)}");
        }

        return notes;
    }

    private static string Number(double value) => value.ToString(CultureInfo.InvariantCulture);
}
