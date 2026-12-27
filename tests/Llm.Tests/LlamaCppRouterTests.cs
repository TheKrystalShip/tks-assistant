using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>A llama-server that holds several models refuses a request that names none, so every one of ours names it.</summary>
public class LlamaCppRouterTests
{
    private const string Model = "gemma4:12b";

    /// <summary>The router: it knows one model, by the query of a request with no body and by the body of any other.</summary>
    private sealed class Router : HttpMessageHandler
    {
        public List<string> Refused { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var named = body is null ? HttpUtility.ParseQueryString(request.RequestUri.Query)["model"] : ModelOf(body);
            if (named != Model)
            {
                lock (Refused)
                    Refused.Add(path);
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(path switch
                {
                    "/props" => """{"model_path":"/models/gemma.gguf","total_slots":2,"default_generation_settings":{"n_ctx":34816},"modalities":{"vision":true}}""",
                    "/slots" => """[{"id":0,"is_processing":false},{"id":1,"is_processing":true}]""",
                    "/apply-template" => """{"prompt":"<|turn>user"}""",
                    "/tokenize" => """{"tokens":[7]}""",
                    _ => body!.Contains("image_url") ? """{"usage":{"prompt_tokens":300}}""" : """{"usage":{"prompt_tokens":20}}""",
                }, Encoding.UTF8, "application/json"),
            };
        }

        private static string? ModelOf(string body)
        {
            using var read = JsonDocument.Parse(body);
            return read.RootElement.TryGetProperty("model", out var model) ? model.GetString() : null;
        }
    }

    private readonly Router _router = new();
    private readonly IOptions<LlmBackendOptions> _backend =
        Options.Create(new LlmBackendOptions { Endpoint = "http://model.test:8081", Model = Model, ContextWindow = 1024 });
    private readonly IOptions<LlamaCppOptions> _llamaCpp = Options.Create(new LlamaCppOptions());

    private LlamaCppContextWindow Window() =>
        new(_backend, _llamaCpp, NullLogger<LlamaCppContextWindow>.Instance, _router, TimeProvider.System);

    [Fact]
    public async Task The_window_the_slots_and_the_family_are_asked_of_the_model()
    {
        using var window = Window();
        using var slots = new LlamaCppSlots(_backend, _llamaCpp, _router);
        using var detector = new LlamaCppModelDetector(_backend, _llamaCpp, NullLogger<LlamaCppModelDetector>.Instance, _router);

        (await window.GetAsync()).Should().Be(34816);
        (await slots.BusyAsync()).Should().BeTrue();
        (await detector.DetectAsync(CancellationToken.None)).Probed.Should().BeTrue();
        _router.Refused.Should().BeEmpty();
    }

    [Fact]
    public async Task What_a_picture_costs_is_measured_on_the_model()
    {
        using var window = Window();
        using var images = new LlamaCppImageInput(window, _backend, _llamaCpp, NullLogger<LlamaCppImageInput>.Instance, _router);

        (await images.GetAsync()).Should().Be(new ImageInput(true, 280));
        _router.Refused.Should().BeEmpty();
    }

    [Fact]
    public async Task Tokens_are_counted_by_the_model()
    {
        using var window = Window();
        using var counter = new LlamaCppTokenCounter(
            window, _backend, _llamaCpp, NullLogger<LlamaCppTokenCounter>.Instance, model: null, _router);

        (await counter.CountAsync(new TokenCountRequest([LlmMessage.User("Hello")], null)))!.Total.Should().Be(1);
        _router.Refused.Should().BeEmpty();
    }
}
