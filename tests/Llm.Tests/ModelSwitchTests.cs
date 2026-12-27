using System.Net;
using System.Text;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Tests;

/// <summary>A server that holds one model at a time, and turns that are answered by different ones.</summary>
public class ModelSwitchTests
{
    private const string Small = "small";
    private const string Big = "big";

    /// <summary>The server: what it was told to load, each load over when the test says.</summary>
    private sealed class Loader : IModelLoader
    {
        private readonly Lock _gate = new();
        private readonly List<(string Model, TaskCompletionSource<bool> Over)> _asked = [];
        private TaskCompletionSource _more = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Asked
        {
            get { lock (_gate) return [.. _asked.Select(a => a.Model)]; }
        }

        public Task<bool> LoadAsync(string model, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var over = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _asked.Add((model, over));
                _more.TrySetResult();
                _more = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return over.Task;
            }
        }

        /// <summary>Ends the load that was asked for as number <paramref name="which"/>, once it has been.</summary>
        public async Task EndAsync(int which, bool loaded = true)
        {
            while (true)
            {
                Task more;
                lock (_gate)
                {
                    if (_asked.Count >= which)
                    {
                        _asked[which - 1].Over.SetResult(loaded);
                        return;
                    }

                    more = _more.Task;
                }

                await more;
            }
        }
    }

    private readonly FakePresence _server = new();
    private readonly Loader _loader = new();
    private readonly ModelProfileSource _models = new(
        Options.Create(new LlmBackendOptions
        {
            Model = Small, Family = "gemma4", Variant = "12b", Choices = [new ModelChoiceOptions { Model = Big, Family = "gemma4", Variant = "26b" }],
        }),
        [], NullLogger<ModelProfileSource>.Instance);

    private readonly ModelSwitch _switch;

    public ModelSwitchTests() => _switch = new(_server, _loader, _models, NullLogger<ModelSwitch>.Instance, new FakeTimeProvider());

    private Task<IModelHold> Turn(string? model, bool joins = false, CancellationToken cancellationToken = default) =>
        _switch.AttendAsync(used: true, model, joins, cancellationToken);

    [Fact]
    public async Task A_turn_for_the_model_in_use_goes_on_at_once_and_loads_nothing()
    {
        using var one = await Turn(Small);
        using var two = await Turn(null);
        using var gone = await Turn("one that was taken out of the settings");

        _models.Current.Id.Should().Be(Small);
        _loader.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_model_takes_its_place_once_no_turn_and_no_request_holds_the_one_in_use()
    {
        var turn = await Turn(Small);
        var request = await _switch.EnterAsync();
        var big = Turn(Big);

        turn.Dispose();
        _loader.Asked.Should().BeEmpty("a request is still being answered");
        _switch.Present.Should().BeTrue();
        request.Dispose();

        _switch.Present.Should().BeFalse("the server is away while it changes");
        _switch.TryEnter().Should().BeNull("a question that names the old model would have it loaded again");
        _models.Current.Id.Should().Be(Small);
        await _loader.EndAsync(1);
        using var held = await big;
        _loader.Asked.Should().Equal(Big);
        _models.Current.Id.Should().Be(Big);
        _models.Profile.BasePrompt.Should().Be("base.gemma4-26b.md");
        _switch.Present.Should().BeTrue();
        _switch.CameBackAt.Should().NotBeNull("what the server had cached is gone");
    }

    [Fact]
    public async Task A_request_that_comes_while_the_model_changes_waits_and_is_answered_by_the_new_one()
    {
        var big = Turn(Big);
        var request = _switch.EnterAsync();
        request.IsCompleted.Should().BeFalse();

        await _loader.EndAsync(1);
        using var asked = await request;
        using var held = await big;
        _models.Current.Id.Should().Be(Big);
    }

    [Fact]
    public async Task Turns_for_different_models_are_answered_in_the_order_they_came()
    {
        var first = await Turn(Small);
        var big = Turn(Big);
        var later = Turn(Small);
        later.IsCompleted.Should().BeFalse("it would hold up who came before it");

        first.Dispose();
        await _loader.EndAsync(1);
        (await big).Dispose();
        await _loader.EndAsync(2);
        (await later).Dispose();
        _loader.Asked.Should().Equal(Big, Small);
    }

    [Fact]
    public async Task A_sub_agents_turn_waits_behind_nobody_since_its_parent_waits_for_it()
    {
        var parent = await Turn(Small);
        var big = Turn(Big);

        using (await Turn(Small, joins: true))
            big.IsCompleted.Should().BeFalse();
        parent.Dispose();
        await _loader.EndAsync(1);
        (await big).Dispose();
    }

    [Fact]
    public async Task A_turn_that_waits_for_a_person_steps_aside_and_has_its_model_again_when_they_answered()
    {
        using var asks = await Turn(Small);
        // Two calls of one turn ask at once: it is aside until both are answered.
        asks.StepAside();
        asks.StepAside();
        var big = Turn(Big);
        await _loader.EndAsync(1);
        using (await big)
        {
            await asks.ReturnAsync();
            _models.Current.Id.Should().Be(Big, "the other ask still waits");
        }

        var back = asks.ReturnAsync();
        await _loader.EndAsync(2);
        await back;
        _models.Current.Id.Should().Be(Small);
    }

    [Fact]
    public async Task A_turn_stopped_while_it_waits_is_waited_for_no_longer()
    {
        using var stop = new CancellationTokenSource();
        var first = await Turn(Small);
        var big = Turn(Big, cancellationToken: stop.Token);
        var later = Turn(Small);

        await stop.CancelAsync();
        await FluentActions.Awaiting(() => big).Should().ThrowAsync<OperationCanceledException>();
        (await later).Dispose();
        first.Dispose();
        _loader.Asked.Should().BeEmpty();
        _server.Held.Should().Be(0);
    }

    [Fact]
    public async Task A_model_that_does_not_start_ends_the_turn_with_words_for_the_person_and_the_other_comes_back()
    {
        var big = Turn(Big);
        var small = Turn(Small);
        await _loader.EndAsync(1, loaded: false);
        await _loader.EndAsync(2);

        (await FluentActions.Awaiting(() => big).Should().ThrowAsync<BackendAwayException>()).WithMessage("Gemma 4 26B did not start.*");
        (await small).Dispose();
        _loader.Asked.Should().Equal(Big, Small);
        _models.Current.Id.Should().Be(Small);
        _server.Held.Should().Be(0);
    }

    [Fact]
    public async Task A_server_that_was_stopped_and_is_back_holds_the_model_it_loads_by_itself()
    {
        var big = Turn(Big);
        await _loader.EndAsync(1);
        (await big).Dispose();

        _server.Present = false;
        _server.ComeBack(DateTimeOffset.UnixEpoch.AddDays(40_000));
        using var asked = await _switch.EnterAsync();
        _models.Current.Id.Should().Be(Small);
    }

    // ---- the server's side --------------------------------------------------------------------

    private sealed class Router(params string[] statuses) : HttpMessageHandler
    {
        private readonly Queue<string> _statuses = new(statuses);

        public List<string> Loads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Loads.Add(request.RequestUri!.AbsolutePath + " " + await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"data":[{"id":"gemma4-26b","aliases":["big"],"status":{"value":"{{{_statuses.Dequeue()}}}"}}],"object":"list"}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    [Theory]
    [InlineData(new[] { "unloaded", "loaded" }, true, 1)]
    [InlineData(new[] { "loaded", "loaded" }, true, 0)]
    [InlineData(new[] { "unloaded", "unloaded" }, false, 1)]
    public async Task The_router_is_told_to_load_a_model_that_is_not_and_its_word_says_whether_it_did(string[] statuses, bool loaded, int loads)
    {
        var router = new Router(statuses);
        using var models = new LlamaCppModels(
            Options.Create(new LlmBackendOptions { Endpoint = "http://model.test" }), Options.Create(new LlamaCppOptions()), router, TimeProvider.System);

        (await models.LoadAsync(Big, CancellationToken.None)).Should().Be(loaded);
        router.Loads.Should().Equal(Enumerable.Repeat("""/models/load {"model":"big"}""", loads));
    }

    [Fact]
    public async Task A_model_the_server_does_not_have_is_not_loaded()
    {
        using var models = new LlamaCppModels(
            Options.Create(new LlmBackendOptions { Endpoint = "http://model.test" }), Options.Create(new LlamaCppOptions()), new Router("unloaded"), TimeProvider.System);
        (await models.LoadAsync("neither", CancellationToken.None)).Should().BeFalse();
    }
}
