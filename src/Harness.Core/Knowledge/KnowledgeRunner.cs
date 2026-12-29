using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Agent;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>What one pass of the runner did.</summary>
/// <param name="Embedded">Passages given a vector.</param>
/// <param name="Described">Pictures the image reader described.</param>
/// <param name="Waiting">Pictures that still wait for a description.</param>
public sealed record KnowledgePass(int Embedded, int Described, int Waiting);

/// <summary>
/// The pass that keeps every agent's knowledge read: each source is reconciled with what it holds now, the passages that
/// wait for a vector are embedded, and the pictures that wait for a description are read by the image reader, one request
/// each, and written through the engine. A host runs it on a timer and after any write; an app runs one bounded pass when
/// the phone is idle. A picture whose reading fails is left waiting, and a pass stops reading pictures after
/// <see cref="HarnessOptions.KnowledgePictureFailures"/> failures in a row.
/// </summary>
internal sealed class KnowledgeRunner(
    EmbeddingEngine engine, AgentKnowledge knowledge, PictureDescriber describer, PictureReading reading, ProfileRegistry registry,
    IOptions<HarnessOptions> options, TimeProvider clock, ILogger<KnowledgeRunner> logger)
{
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>The agents with knowledge to keep: those a profile is registered for and those a page has opened.</summary>
    public IReadOnlyList<string> Agents =>
        [.. registry.All().Select(p => p.Plugin).Concat(knowledge.Agents).Distinct(StringComparer.Ordinal)];

    /// <summary>Asks for a pass soon: an agent's sources are read from when its profile is there, which may be after the harness started.</summary>
    public void Wake() => knowledge.Wake();

    /// <summary>
    /// One pass over <paramref name="agent"/>'s knowledge, or every agent's. <paramref name="describe"/> reads at most
    /// <paramref name="pictures"/> pictures, and only while <paramref name="mayDescribe"/> (when given) says the model is free.
    /// Passes never overlap: a second waits for the first.
    /// </summary>
    public async Task<KnowledgePass> RunAsync(
        string? agent, bool describe, int pictures, Func<bool>? mayDescribe, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            int embedded = 0, described = 0, waiting = 0;
            foreach (var each in agent is null ? Agents : [agent])
            {
                await knowledge.ReconcileAsync(each, null, cancellationToken);
                embedded += await EmbedAsync(cancellationToken);
                if (describe && !options.Value.PersonFiles && pictures - described > 0 && await reading.ReadsAsync(cancellationToken))
                    described += await DescribeAsync(each, pictures - described, mayDescribe, cancellationToken);
                waiting += engine.PicturesToDescribe(each, null, 1000).Count;
            }

            if (embedded > 0 || described > 0)
                embedded += await EmbedAsync(cancellationToken);
            if (embedded > 0 || described > 0)
                logger.LogInformation("Read the knowledge: embedded {Embedded} passages, described {Described} pictures", embedded, described);
            return new KnowledgePass(embedded, described, waiting);
        }
        finally
        {
            _one.Release();
        }
    }

    // A person's own files get their vectors here while they are few, on the processor; more of them wait for the person's word.
    private async Task<int> EmbedAsync(CancellationToken cancellationToken) =>
        options.Value.PersonFiles && engine.WaitingForVector > options.Value.PersonFilesAtOnce ? 0 : (await engine.EmbedAsync(cancellationToken)).Embedded;

    // The card takes more texts at a time than the processor, and nobody searches beside it for long. The model may still be loading as it begins.
    private const int IndexBatch = 16;
    private static readonly TimeSpan LoadsWithin = TimeSpan.FromMinutes(2), AsksAgainAfter = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gives every passage that waits its vector, however many: the run a person asks for. No pass runs beside it. Answers why it ended
    /// before nothing waited, one of <see cref="KnowledgeIndexProblems"/>; null when it got to the end.
    /// </summary>
    public async Task<string?> IndexAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        var before = engine.Options;
        try
        {
            engine.Options = before with { EmbedBatchSize = IndexBatch, PauseBetweenBatches = TimeSpan.Zero };
            var last = clock.GetTimestamp();
            while (engine.WaitingForVector > 0)
            {
                var pass = await engine.EmbedAsync(cancellationToken);
                if (pass.Stopped is null)
                    // What still waits was looked at and has no vector: a run that went on would ask for it for ever.
                    return null;
                if (pass.Embedded > 0)
                    last = clock.GetTimestamp();
                else if (clock.GetElapsedTime(last) > LoadsWithin)
                    return KnowledgeIndexProblems.NoModel;
                await Task.Delay(AsksAgainAfter, clock, cancellationToken);
            }

            return null;
        }
        finally
        {
            // What a person set meanwhile stays.
            engine.Options = engine.Options with { EmbedBatchSize = before.EmbedBatchSize, PauseBetweenBatches = before.PauseBetweenBatches };
            _one.Release();
        }
    }

    private async Task<int> DescribeAsync(string agent, int limit, Func<bool>? mayDescribe, CancellationToken cancellationToken)
    {
        var family = registry.Current(agent)?.Family;
        var model = reading.ReaderModel ?? "image reader";
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        int done = 0, failures = 0;
        foreach (var picture in engine.PicturesToDescribe(agent, null, limit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mayDescribe is not null && !mayDescribe())
                break;
            using var marked = knowledge.Reading(agent, picture.Collection);
            if (await DescribeOneAsync(agent, picture, family, today, model, cancellationToken))
            {
                done++;
                failures = 0;
            }
            else if (++failures >= options.Value.KnowledgePictureFailures)
            {
                break;
            }
        }

        return done;
    }

    private async Task<bool> DescribeOneAsync(
        string agent, PictureToDescribe picture, string? family, DateOnly today, string model, CancellationToken cancellationToken)
    {
        var bytes = await knowledge.BytesAsync(agent, picture.Collection, picture.Path, cancellationToken);
        if (bytes is null)
        {
            logger.LogInformation("Could not read the bytes of {Path} to describe it", picture.Path);
            return false;
        }

        var name = picture.Path[(picture.Path.LastIndexOf('/') + 1)..];
        var described = await describer.DescribeAsync(
            agent, agent, name, picture.MimeType ?? "image/jpeg", bytes, family, today, cancellationToken);
        if (described is null)
            return false;
        // An operator who wrote a description while the reader read keeps theirs, and the picture counts as described.
        await engine.WriteReadingAsync(agent, picture.Collection, picture.Path, described.What, described.Text, model, cancellationToken);
        return true;
    }
}
