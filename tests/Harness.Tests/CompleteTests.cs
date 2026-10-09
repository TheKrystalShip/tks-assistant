using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

public class CompleteTests
{
    private static async Task<HttpResponseMessage> PostAsync(HarnessFixture fx, CompleteRequest request)
    {
        using var client = fx.Client();
        return await client.PostAsync(
            HarnessRoutes.Complete, JsonContent.Create(request, AgentContractsJsonContext.Default.CompleteRequest));
    }

    [Fact]
    public async Task A_completion_runs_with_no_tools_on_the_profiles_family()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.CompletionText = "A short summary.";

        var response = await PostAsync(fx, new CompleteRequest
        {
            ProfileHash = hash,
            Messages =
            [
                new CompleteMessage { Role = "system", Content = "Summarise." },
                new CompleteMessage { Role = "user", Content = "Long text." },
            ],
            MaxTokens = 64,
            Temperature = 0.2,
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.CompleteResponse);
        body!.Text.Should().Be("A short summary.");
        body.Usage!.PromptTokens.Should().Be(12);
        body.Usage.ResponseTokens.Should().Be(3);

        var request = fx.Scheduler.Completions.Should().ContainSingle().Subject;
        request.Family.Should().Be($"kgsm:{hash}");
        request.Tools.Should().BeNull();
        request.Messages.Select(m => (m.Role, m.Content)).Should().Equal(
            (LlmRole.System, "Summarise."), (LlmRole.User, "Long text."));
        request.Options!.MaxTokens.Should().Be(64);
        request.Options.Temperature.Should().Be(0.2);
    }

    [Fact]
    public async Task A_completion_of_an_unknown_profile_is_refused()
    {
        await using var fx = new HarnessFixture();

        var response = await PostAsync(fx, new CompleteRequest
        {
            ProfileHash = "nope",
            Messages = [new CompleteMessage { Role = "user", Content = "hi" }],
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.ProfileUnknown);
        fx.Scheduler.Completions.Should().BeEmpty();
    }

    [Fact]
    public async Task A_completion_needs_messages_with_known_roles()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var none = await PostAsync(fx, new CompleteRequest { ProfileHash = hash });
        var odd = await PostAsync(fx, new CompleteRequest
        {
            ProfileHash = hash,
            Messages = [new CompleteMessage { Role = "tool", Content = "x" }],
        });

        none.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        odd.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await odd.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Problems
            .Should().Contain(p => p.Contains("tool"));
    }

    [Fact]
    public async Task A_backend_that_cannot_answer_is_unavailable()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.CompletionFailure = "The model server is busy.";

        var response = await PostAsync(fx, new CompleteRequest
        {
            ProfileHash = hash,
            Messages = [new CompleteMessage { Role = "user", Content = "hi" }],
        });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.BackendUnavailable);
    }
}
