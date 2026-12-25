using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Text;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>One block of a stream the front writes to a site.</summary>
internal sealed record SiteFrame(string Event, string? Id, string Data);

/// <summary>A site's reader of an event stream of the front's, a block at a time.</summary>
internal sealed class SiteStream : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;

    private SiteStream(HttpResponseMessage response, StreamReader reader) => (_response, _reader) = (response, reader);

    /// <summary>Opens the person's event stream, after the last block the reader has.</summary>
    public static Task<SiteStream> OpenAsync(HttpClient site, string? after = null) =>
        OpenAsync(site, new HttpRequestMessage(HttpMethod.Get, "/events" + (after is null ? "" : "?after=" + after)));

    public static async Task<SiteStream> OpenAsync(HttpClient site, HttpRequestMessage request)
    {
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await site.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        return new SiteStream(response, new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8));
    }

    /// <summary>The next block; null when the stream ended.</summary>
    public async Task<SiteFrame?> NextAsync()
    {
        using var broken = new CancellationTokenSource(Eventually.Ceiling);
        string? name = null, id = null, data = null;
        while (await _reader.ReadLineAsync(broken.Token) is { } line)
        {
            if (line.Length == 0 && name is not null)
                return new SiteFrame(name, id, data ?? "");
            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("id: ", StringComparison.Ordinal)) id = line[4..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
        }

        return null;
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _response.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>What the front does with the streams it has open when it stops, and when the harness does.</summary>
public class StoppingTests
{
    /// <summary>The person's events at the harness as a site's stream reads them, apart from the front's own reader of them.</summary>
    private static PipeWriter SiteEvents(FrontFixture fx)
    {
        var events = new Pipe();
        fx.Harness.Answer("GET", "/people/una/events", call => Streamed(call.Path.Contains("watch=1", StringComparison.Ordinal) ? new Pipe() : events));
        return events.Writer;
    }

    private static HttpResponseMessage Streamed(Pipe pipe) => new()
    {
        Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } },
    };

    [Fact]
    public async Task A_sites_event_stream_ends_cleanly_and_the_front_stops_without_waiting_for_its_reader()
    {
        await using var fx = new FrontFixture(listening: true);
        SiteEvents(fx);
        await using var site = await SiteStream.OpenAsync(fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)));

        var stopped = fx.App.StopAsync();

        (await site.NextAsync()).Should().BeNull("the stream ends, which a reader tells from one that broke");
        await stopped.WaitAsync(Eventually.Ceiling);
    }

    [Fact]
    public async Task A_sites_event_stream_ends_when_the_harness_ends_it()
    {
        await using var fx = new FrontFixture(listening: true);
        var events = SiteEvents(fx);
        await using var site = await SiteStream.OpenAsync(fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)));

        await events.CompleteAsync();

        (await site.NextAsync()).Should().BeNull("nothing more can come on it, so the site is told and opens another");
    }

    [Fact]
    public async Task A_running_turn_reaches_its_reader_to_the_end_before_the_front_stops()
    {
        await using var fx = new FrontFixture(listening: true);
        SiteEvents(fx);
        var turn = new Pipe();
        fx.Harness.Answer("POST", "/turns", _ => Streamed(turn));
        async Task WriteAsync(HarnessFrame frame) => await turn.Writer.WriteAsync(Encoding.UTF8.GetBytes(SurfaceStream.Encode(frame)));
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        await using var asked = await SiteStream.OpenAsync(
            client, new HttpRequestMessage(HttpMethod.Post, "/turn") { Content = RelayTests.Json("""{"prompt":"hello","conversationId":"c1"}""") });
        await WriteAsync(new TextDeltaFrame { Seq = 1, Text = "Done " });
        (await asked.NextAsync())!.Event.Should().Be(FrameTypes.TextDelta);
        await using var events = await SiteStream.OpenAsync(client);

        var stopped = fx.App.StopAsync();
        (await events.NextAsync()).Should().BeNull();

        stopped.IsCompleted.Should().BeFalse("the turn still runs, and its reader is there");
        await WriteAsync(new TurnFinalFrame { Seq = 2, Text = "Done in time." });
        (await asked.NextAsync())!.Data.Should().Contain("Done in time.");
        await stopped.WaitAsync(Eventually.Ceiling);
    }
}
