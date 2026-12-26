using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.Data.Sqlite;

using TheKrystalShip.Embedding;

namespace TheKrystalShip.Assistant.LongPast;

/// <summary>README.md says what each command does and in which order they run.</summary>
internal static class Program
{
    public const string Model = "embeddinggemma-2-q8_0.gguf";

    /// <summary>How many turns of each search by meaning are kept.</summary>
    private const int Deep = 100;

    /// <summary>Texts of like length go in one request; so many wait to be sorted by it.</summary>
    private const int Sorted = 8192;

    private static readonly double[] Shares = [0.125, 0.25, 0.5, 1];
    private static readonly ItemOwner Owner = new("person", "long-past");
    private static readonly ModelFamily Family = ModelFamily.EmbeddingGemma2;
    private static readonly string Runs = Path.Combine(
        Environment.GetEnvironmentVariable("LONG_PAST_DIR") ?? throw new InvalidOperationException("Run this through run.sh."), "runs");

    private static readonly string PassageFile = Path.Combine(Runs, "passages.bin"), SentenceFile = Path.Combine(Runs, "sentences.bin");

    private static async Task<int> Main(string[] args)
    {
        switch (args)
        {
            case ["embed", "passages" or "sentences", .. var rest]:
                await EmbedAsync(args[1] == "sentences", TimeSpan.FromSeconds(rest is [var most] ? int.Parse(most) : 7200));
                return 0;
            case ["search", .. var rest]:
                await SearchAsync(rest is [var take] ? int.Parse(take) : int.MaxValue);
                return 0;
            default:
                Console.Error.WriteLine("long-past: embed <passages|sentences> [seconds] | search [questions]");
                return 2;
        }
    }

    private static IEnumerable<Question> Questions() =>
        File.ReadLines(Path.Combine(Runs, "questions.jsonl")).Select(l => JsonSerializer.Deserialize(l, Json.Default.Question)!);

    private static EmbeddingEngine Engine(string file, ITextEmbedder? embedder) => new(new SqliteConnectionFactory(file), embedder, new EmbeddingOptions
    {
        PauseBetweenBatches = TimeSpan.Zero,
        EmbedBatchSize = 512,
        QueryTimeout = TimeSpan.FromMinutes(1),
    });

    private static async Task WriteAsync(EmbeddingEngine engine, string file, IEnumerable<Turn> turns)
    {
        await engine.WriteLock.WaitAsync();
        try
        {
            using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
            connection.Open();
            engine.PrepareConnection(connection);
            using var transaction = connection.BeginTransaction();
            foreach (var turn in turns)
                engine.WriteItem(connection, transaction, new HostItem(ItemKinds.ConversationTurn, Owner, turn.Key, turn.Title, turn.Text)
                {
                    Subject = turn.Conversation,
                    At = DateTimeOffset.FromUnixTimeSeconds(turn.At),
                });
            transaction.Commit();
        }
        finally
        {
            engine.WriteLock.Release();
        }
    }

    // ---- the vectors ------------------------------------------------------------------------------

    /// <summary>A sentence stands alone, under no title, as memhole embeds it.</summary>
    private static string Phrased(string sentence) => Family.PhraseDocument(null, sentence);

    private static async Task<IReadOnlyList<string>> PassagesAsync(Question question)
    {
        var folder = Directory.CreateTempSubdirectory("tks-long-past-").FullName;
        try
        {
            var noted = new NotingEmbedder();
            var file = Path.Combine(folder, "index.db");
            using var engine = Engine(file, noted);
            await WriteAsync(engine, file, question.Turns);
            await engine.EmbedItemsAsync(Owner);
            return [.. noted.Texts, Family.PhraseQuery(question.Text)];
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task EmbedAsync(bool sentences, TimeSpan most)
    {
        var path = sentences ? SentenceFile : PassageFile;
        var wanted = new List<string>();
        using (var have = new Vectors(path))
        {
            var seen = new HashSet<UInt128>();
            foreach (var question in Questions())
                foreach (var text in sentences ? question.Turns.SelectMany(t => Sentences.Of(t.Text)).Select(Phrased) : await PassagesAsync(question))
                    if (Vectors.KeyOf(text) is var key && !have.Has(key) && seen.Add(key))
                        wanted.Add(text);
            Console.WriteLine($"{have.Count} texts have a vector, {wanted.Count} are left");
        }

        if (wanted.Count == 0)
            return;
        using var http = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("Llm__Endpoint")! + "/"), Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", File.ReadAllText(Environment.GetEnvironmentVariable("TKS_SUITE_MODEL_KEY_FILE")!).Trim());
        using var file = new FileStream(path, FileMode.Append);
        var watch = Stopwatch.StartNew();
        var (done, said) = (0, 0);
        await Parallel.ForEachAsync(
            wanted.Chunk(Sorted).SelectMany(c => c.OrderBy(t => t.Length).Chunk(sentences ? 256 : 64)), new ParallelOptions { MaxDegreeOfParallelism = 8 },
            async (texts, cancellationToken) =>
            {
                if (watch.Elapsed > most)
                    return;
                using var answer = await http.PostAsJsonAsync("v1/embeddings", new EmbeddingRequest(texts, "embeddinggemma-2-q8_0", "base64"), Json.Default.EmbeddingRequest, cancellationToken);
                if (!answer.IsSuccessStatusCode)
                    throw new HttpRequestException(await answer.Content.ReadAsStringAsync(cancellationToken));
                var vectors = (await answer.Content.ReadFromJsonAsync(Json.Default.EmbeddingAnswer, cancellationToken))!.Data.OrderBy(d => d.Index)
                    .Select(d => Family.CutVector(MemoryMarshal.Cast<byte, float>(d.Embedding).ToArray()) ?? throw new InvalidDataException("The server gave a failed vector.")).ToList();
                lock (file)
                {
                    for (var i = 0; i < texts.Length; i++)
                        Vectors.Append(file, texts[i], vectors[i]);
                    done += texts.Length;
                    if ((int)(watch.Elapsed.TotalSeconds / 30) > said)
                    {
                        said = (int)(watch.Elapsed.TotalSeconds / 30);
                        Console.WriteLine($"{watch.Elapsed:hh\\:mm\\:ss} {done} of {wanted.Count}, {done / watch.Elapsed.TotalSeconds:0} a second");
                    }
                }
            });
        Console.WriteLine($"{done} of {wanted.Count} embedded in {watch.Elapsed:hh\\:mm\\:ss}, {done / watch.Elapsed.TotalSeconds:0} a second");
    }

    // ---- the searches -----------------------------------------------------------------------------

    private static async Task SearchAsync(int take)
    {
        using var passages = new Vectors(PassageFile);
        using var sentences = new Vectors(SentenceFile);
        var rows = new List<Row>();
        var watch = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Questions().Take(take), new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (question, _) =>
        {
            foreach (var share in Shares)
            {
                var row = await SearchAsync(question, share, passages, sentences);
                lock (rows)
                    rows.Add(row);
            }
        });
        File.WriteAllLines(
            Path.Combine(Runs, "lists.jsonl"),
            rows.OrderBy(r => r.Id, StringComparer.Ordinal).ThenBy(r => r.Share).Select(r => JsonSerializer.Serialize(r, Json.Default.Row)));
        Console.WriteLine($"{rows.Count} searches in {watch.Elapsed:hh\\:mm\\:ss}: runs/lists.jsonl");
    }

    private static async Task<Row> SearchAsync(Question question, double share, Vectors passages, Vectors sentences)
    {
        // The conversations with the answer, and a share of the others: the smaller past lies inside each larger one.
        var answering = question.Gold.Select(g => g.Split(':')[0]).ToHashSet(StringComparer.Ordinal);
        bool Kept(string conversation) => share >= 1 || answering.Contains(conversation)
            || BitConverter.ToUInt32(MD5.HashData(Encoding.UTF8.GetBytes($"{question.Id}/{conversation}"))) / (double)uint.MaxValue < share;
        var turns = question.Turns.Where(t => Kept(t.Conversation)).ToList();

        var folder = Directory.CreateTempSubdirectory("tks-long-past-").FullName;
        try
        {
            var file = Path.Combine(folder, "index.db");
            using var engine = Engine(file, new KeptEmbedder(passages));
            await WriteAsync(engine, file, turns);
            await engine.EmbedItemsAsync(Owner);
            var near = await engine.NearestItemsAsync(new HostSearchRequest(ItemKinds.ConversationTurn, HostSearchCallers.Message, Owner, question.Text, Deep));
            // An engine with no embedder answers with its word search alone.
            using var words = Engine(file, null);
            var said = await words.SearchItemsAsync(new HostSearchRequest(ItemKinds.ConversationTurn, HostSearchCallers.Message, Owner, question.Text, Deep));

            var texts = turns.Select(t => (t.Key, Sentences: Sentences.Of(t.Text).Select(Phrased).ToList())).ToList();
            var asked = passages.Of(Family.PhraseQuery(question.Text)).ToArray();
            var watch = Stopwatch.StartNew();
            var nearest = texts.Select(t => (t.Key, Near: t.Sentences.Max(s => Vectors.Near(asked, sentences.Of(s)))))
                .OrderByDescending(t => t.Near).Take(Deep).Select(t => t.Key).ToList();
            return new Row(
                question.Id, question.Kind, question.Gold, share, turns.Count, texts.Sum(t => t.Sentences.Count), [.. said.Hits.Select(h => h.Key)],
                [.. near.Hits.Select(h => h.Key)], nearest, Math.Round(watch.Elapsed.TotalMilliseconds, 1));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
