using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A conversation answered by another of the harness's models.</summary>
public class ModelChoiceTests
{
    private const string Una = "user-1";
    private const string Small = "gemma4:12b";
    private const string Big = "gemma4-26b";

    private sealed class Loads : IModelLoader
    {
        public List<string> Asked { get; } = [];

        public Task<bool> LoadAsync(string model, CancellationToken cancellationToken)
        {
            Asked.Add(model);
            return Task.FromResult(true);
        }
    }

    private static HarnessFixture Harness(Loads loads)
    {
        var fx = new HarnessFixture(
            new Dictionary<string, string?>
            {
                ["Llm:Family"] = "gemma4", ["Llm:Variant"] = "12b",
                ["Llm:Choices:0:Model"] = Big, ["Llm:Choices:0:Family"] = "gemma4", ["Llm:Choices:0:Variant"] = "26b",
            },
            model: Small,
            configure: builder =>
            {
                builder.Services.RemoveAll<IBackendPresence>();
                builder.Services.AddSingleton<IBackendPresence>(sp => new ModelSwitch(
                    AlwaysPresent.Instance, loads, sp.GetRequiredService<ModelProfileSource>(), NullLogger<ModelSwitch>.Instance));
            });
        File.WriteAllText(Path.Combine(fx.PromptsDirectory, "base.gemma4-26b.md"), "BASE-BIG");
        return fx;
    }

    [Fact]
    public async Task A_conversation_is_answered_by_the_model_picked_for_it_and_the_others_by_theirs()
    {
        var loads = new Loads();
        await using var fx = Harness(loads);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var set = await fx.Core.SetModelAsync("kgsm", Una, "c1", Big, CancellationToken.None);
        set.Value!.Model.Should().Be(new ConversationModel { Id = Big, Name = "Gemma 4 26B" });
        set.Value!.Models.Select(m => m.Id).Should().Equal(Small, Big);
        loads.Asked.Should().BeEmpty("a pick alone moves nothing");

        await using (var turn = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1"))
            await turn.EndedAsync();
        loads.Asked.Should().Equal(Big);
        fx.Scheduler.Requests.Last().Messages[0].Content.Should().StartWith("BASE-BIG");

        await using (var turn = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2"))
            await turn.EndedAsync();
        loads.Asked.Should().Equal(Big, Small);
        fx.Scheduler.Requests.Last().Messages[0].Content.Should().StartWith("BASE-GEMMA");
    }

    [Fact]
    public async Task A_model_that_is_none_of_the_harnesss_is_refused()
    {
        await using var fx = Harness(new Loads());

        (await fx.Core.SetModelAsync("kgsm", Una, "c1", "another", CancellationToken.None)).Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        (await fx.Core.ReadSettingsAsync("kgsm", Una, "c1", CancellationToken.None)).Model.Id.Should().Be(Small);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_who_may_pick_is_offered_the_choice(bool may)
    {
        await using var fx = Harness(new Loads());
        var harness = new Acp.PersonHarness(fx.Core, "kgsm", new AcpOpening { Subject = Una, MayPickModel = may }, NullLogger.Instance);
        var settings = new Acp.Settings(harness, "c1", "Thinking");

        var model = (await settings.ReadAsync(CancellationToken.None)).OfType<Acp.ListOption>().Single(o => o.ConfigId == "model");
        model.CurrentValue.Should().Be(Small);
        model.Options.Select(o => o.Value).Should().Equal(may ? [Small, Big] : [Small]);

        var set = await settings.SetAsync(new Acp.SetConfigParams("c1", "model", "id", new Acp.SettingValue(null, Big)), CancellationToken.None);
        (set is not null).Should().Be(may);
        (await fx.Core.ReadSettingsAsync("kgsm", Una, "c1", CancellationToken.None)).Model.Id.Should().Be(may ? Big : Small);
    }
}
