using System.Net.Http.Json;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Gpu.Testing;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Interfaces;

using Xunit;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The host's half of the search by meaning: the sweep that embeds the entries waiting for a vector, and the embedding
/// model as a tenant of the card's broker.
/// </summary>
public sealed class MemoryEmbeddingTests
{
    private const string Una = "una";

    /// <summary>An embedder that places every text at one point, and can be not ready.</summary>
    private sealed class PointEmbedder : ITextEmbedder
    {
        public string? Model => "point";

        public bool Ready { get; set; } = true;

        public int Calls { get; private set; }

        public Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Ready ? new TextEmbedding("point", [1f, 0f]) : null);
        }
    }

    private static HarnessFixture With(ITextEmbedder embedder) => new(configure: builder =>
    {
        builder.Services.RemoveAll<ITextEmbedder>();
        builder.Services.AddSingleton(embedder);
    });

    private static async Task PutAsync(HarnessFixture fx, string person, string key)
    {
        using var client = fx.Client(HarnessFixture.KgsmKey);
        var put = await client.PutAsJsonAsync(
            HarnessRoutes.Memory(person, key), new MemoryWrite { Summary = $"Entry {key}", Body = $"The text of {key}.", Always = false },
            AgentContractsJsonContext.Default.MemoryWrite);
        put.EnsureSuccessStatusCode();
    }

    private static MemoryEmbeddingSweep Sweep(HarnessFixture fx) => new(
        fx.Services.GetRequiredService<IMemoryStore>(), fx.Services.GetRequiredService<MemorySearch>(),
        fx.Services.GetRequiredService<ITextEmbedder>(), fx.Services.GetRequiredService<IOptions<HarnessOptions>>(),
        NullLogger<MemoryEmbeddingSweep>.Instance);

    [Fact]
    public async Task A_pass_embeds_every_persons_waiting_entries_and_the_next_finds_none()
    {
        await using var fx = With(new PointEmbedder());
        await PutAsync(fx, Una, "flat");
        await PutAsync(fx, Una, "car");
        await PutAsync(fx, "otto", "locker");

        var first = await Sweep(fx).SweepAsync(CancellationToken.None);
        var second = await Sweep(fx).SweepAsync(CancellationToken.None);

        first.Should().Be((3, 0));
        second.Should().Be((0, 0));
        (await fx.Services.GetRequiredService<IMemoryStore>().VectorsAsync("otto", "kgsm", "point")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_pass_stops_when_the_embedding_model_is_not_ready_and_the_next_takes_up_the_rest()
    {
        var embedder = new PointEmbedder { Ready = false };
        await using var fx = With(embedder);
        await PutAsync(fx, Una, "flat");
        await PutAsync(fx, "otto", "locker");

        var waiting = await Sweep(fx).SweepAsync(CancellationToken.None);
        var tried = embedder.Calls;
        embedder.Ready = true;
        var embedded = await Sweep(fx).SweepAsync(CancellationToken.None);

        waiting.Should().Be((0, 1), "the pass ends at the first person whose entry could not be embedded");
        tried.Should().Be(1);
        embedded.Should().Be((2, 0));
    }

    // A PNG of one pixel, enough for the upload to take it as a picture.
    private static readonly byte[] Picture =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 3, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 1, 2, 3, 0, 0, 0, 0,
        0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0, 0, 0, 0,
    ];

    private static async Task ShareAsync(HarnessFixture fx, string key)
    {
        using var client = fx.Client();
        var uploaded = await client.PostAsync($"/people/{Una}/attachments?name={key}.png", new ByteArrayContent(Picture));
        var upload = (await uploaded.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AttachmentInfo))!.Id;
        (await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = "Picture from Gallery", Always = false, Attachments = [upload] },
            AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task The_reading_sweep_reads_what_was_shared_while_the_model_is_idle_and_nothing_while_it_is_busy()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await ShareAsync(fx, "ticket");
        var sweep = fx.Services.GetRequiredService<MemoryReadingSweep>();

        fx.Scheduler.Busy = true;
        (await sweep.SweepAsync(CancellationToken.None)).Should().Be(0, "a person's turn comes first");

        fx.Scheduler.Busy = false;
        fx.Scheduler.Enqueue(Steps.Say("SALA 3 · FILA H\nIt is: a cinema ticket."));
        (await sweep.SweepAsync(CancellationToken.None)).Should().Be(1);
        (await sweep.SweepAsync(CancellationToken.None)).Should().Be(0, "a read entry is not read again");

        var entry = (await fx.Services.GetRequiredService<IMemoryStore>().GetAsync(Una, "kgsm", "ticket"))!;
        (entry.Summary, entry.Body, entry.ReadAt.HasValue).Should().Be(("a cinema ticket", "SALA 3 · FILA H", true));
    }

    [Fact]
    public async Task A_reading_that_fails_waits_before_it_is_tried_again()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await ShareAsync(fx, "ticket");
        var sweep = fx.Services.GetRequiredService<MemoryReadingSweep>();

        fx.Scheduler.Enqueue(Steps.Fail("the backend is down"));
        (await sweep.SweepAsync(CancellationToken.None)).Should().Be(0);
        fx.Scheduler.Enqueue(Steps.Say("SALA 3\nIt is: a cinema ticket."));
        (await sweep.SweepAsync(CancellationToken.None)).Should().Be(0, "the failed reading waits");

        fx.Clock.Advance(MemoryReadingSweep.Retry);
        (await sweep.SweepAsync(CancellationToken.None)).Should().Be(1);
    }

    private static readonly EmbeddingGpuOptions Budget = new() { BudgetMiB = 544, WaitSeconds = 5 };

    [Fact]
    public async Task An_embedding_holds_a_ticket_while_it_runs()
    {
        var gpu = new FakeGpuClient();
        var leased = new GpuLeasedEmbedder(new PointEmbedder(), _ => Task.FromResult(true), gpu, Budget, NullLogger.Instance);

        var made = await leased.EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);

        made!.Model.Should().Be("point");
        gpu.Acquired.Should().ContainSingle();
        gpu.Completed.Should().Equal(gpu.Acquired);
    }

    [Fact]
    public async Task The_model_is_unloaded_when_the_broker_asks_for_the_card_back()
    {
        var gpu = new FakeGpuClient();
        var unloads = 0;
        var leased = new GpuLeasedEmbedder(new PointEmbedder(), _ => { unloads++; return Task.FromResult(true); }, gpu, Budget, NullLogger.Instance);
        await leased.EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);

        await gpu.YieldAsync();

        unloads.Should().Be(1);
    }

    [Fact]
    public async Task An_embedding_that_waits_past_its_wait_for_the_card_goes_without_and_withdraws_its_ticket()
    {
        var gpu = new FakeGpuClient { HoldGrants = true };
        var clock = new FakeTimeProvider();
        var inner = new PointEmbedder();
        var leased = new GpuLeasedEmbedder(inner, _ => Task.FromResult(true), gpu, Budget, NullLogger.Instance, clock);

        var embedding = leased.EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(Budget.WaitSeconds));

        (await embedding).Should().BeNull();
        inner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Stopping_unloads_the_model()
    {
        var unloads = 0;
        var leased = new GpuLeasedEmbedder(new PointEmbedder(), _ => { unloads++; return Task.FromResult(true); }, new FakeGpuClient(), Budget, NullLogger.Instance);

        await leased.DisposeAsync();

        unloads.Should().Be(1);
    }
}
