using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>A plugin's verifier: it answers the harness's <c>verify.called</c>, and a person's stream never shows the ask.</summary>
public class VerifierTests
{
    private sealed class ReadBack : ITurnVerifier
    {
        public List<TurnVerificationRequest> Asked { get; } = [];

        public ValueTask<string?> VerifyAsync(TurnVerificationRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return ValueTask.FromResult<string?>(request.Attempt == 0 ? "Read the note back before saying it is saved." : null);
        }
    }

    private static Action<IServiceCollection> Verifying(ReadBack verifier) => services =>
    {
        services.Replace(ServiceDescriptor.Singleton<ITurnVerifier>(verifier));
        ((ProfileDeclarations)services.Single(d => d.ServiceType == typeof(ProfileDeclarations)).ImplementationInstance!).Verifies = true;
    };

    [Fact]
    public async Task The_verifiers_note_sends_the_model_back_and_the_person_never_sees_the_ask()
    {
        var verifier = new ReadBack();
        await using var fx = await new PluginFixture(services: Verifying(verifier)).StartAsync();
        fx.Scheduler.Enqueue(
            Steps.Call(("add_note", """{"text":"buy milk"}""")),
            Steps.Say("Saved it."),
            Steps.Say("Saved it, and it reads back as buy milk."));

        fx.Registration.Profile.Verifies.Should().BeTrue();
        await using var stream = await fx.TurnAsync(fx.Browser(), "note: buy milk");
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Event).Should().NotContain("verify.called");
        frames.Last().Str("text").Should().Be("Saved it.\n\nSaved it, and it reads back as buy milk.");
        verifier.Asked.Should().HaveCount(2);
        var first = verifier.Asked[0];
        first.Person.Subject.Should().Be("u1");
        first.Reply.Should().Be("Saved it.");
        first.Calls.Single().Tool.Should().Be("add_note");
        first.Calls.Single().Arguments.GetProperty("text").GetString().Should().Be("buy milk");
        fx.Scheduler.Requests.ToArray()[2].Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Be("Read the note back before saying it is saved.");
    }

    [Fact]
    public async Task A_plugin_without_a_verifier_does_not_say_it_verifies()
    {
        await using var fx = await new PluginFixture().StartAsync();

        fx.Registration.Profile.Verifies.Should().BeNull();
    }
}
