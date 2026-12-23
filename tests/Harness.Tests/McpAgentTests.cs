extern alias Sample;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The harness as the MCP client of a product's agent, against the sample's server running in process: it reads the
/// definition, calls tools as the person, answers asks and questions, undoes changes, and keeps its own work going under
/// the person's grant.
/// </summary>
public class McpAgentTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // ---- the definition -----------------------------------------------------------------------

    [Fact]
    public async Task The_definition_is_read_into_the_profile_a_turn_runs_on()
    {
        await using var world = new McpWorld();

        var info = await world.Definitions.ReadAsync("sample", CancellationToken.None);

        info.Problem.Should().BeNull();
        var registered = world.Harness.Services.GetRequiredService<ProfileRegistry>().Find("sample", info.ProfileHash!)!;
        var profile = registered.Profile;
        profile.PromptAppendix.Should().Be("You help a person keep their recipe book. Search before you change anything.");
        (profile.Steps, profile.BudgetWarningRatio).Should().Be((12, 0.75));
        profile.Knowledge!.Documents.Should().Be(5);
        world.Harness.Services.GetRequiredService<ProfileRegistry>().Knowledge("sample")!.Floors!.Single().Collection.Should().Be("folder");
        profile.Memory.Should().BeNull();
        profile.Tools.Select(t => (t.Name, t.Class)).Should().BeEquivalentTo(
        [
            ("list_recipes", ToolClasses.Search),
            ("recipe_count", ToolClasses.Read),
            ("cooking_notes", ToolClasses.Read),
            ("delete_recipe", ToolClasses.Write),
            ("rename_recipe", ToolClasses.Reversible),
            ("pick_cuisine", ToolClasses.Read),
            ("import_recipes", ToolClasses.Write),
        ]);
        profile.Tools.Single(t => t.Name == "list_recipes").Title.Should().Be("Recipes about {query}");
        profile.Tools.Select(t => t.Name).Should().NotContain("undo_rename_recipe", "a hidden tool is never offered to the model");
        var skill = profile.Skills.Should().ContainSingle().Subject;
        skill.Name.Should().Be("weeknight-dinners");
        skill.AllowedTools.Should().Equal("list_recipes", "pick_cuisine");
        skill.Body.Should().StartWith("# Weeknight dinners");
        registered.Family.Should().Be($"sample:{info.ProfileHash}");
    }

    // A deferred tool that asks the person, listed by one skill.
    private static string TidyUp(McpWorld world)
    {
        var registry = world.Harness.Services.GetRequiredService<ProfileRegistry>();
        var profile = registry.Current("sample")!.Profile;
        return registry.Register("sample", profile with
        {
            Tools = [.. profile.Tools.Select(t => t.Name == "delete_recipe" ? t with { Deferred = true } : t)],
            Skills = [new ProfileSkill { Name = "tidy-up", Description = "Tidying the book.", Body = "Say what is left in the book.", AllowedTools = ["delete_recipe"] }],
        }).Profile!.Hash;
    }

    [Theory]
    [InlineData(false, "ramen", "Failed: the call did not succeed.\nDeleting a recipe needs the right to edit the book.")]
    [InlineData(true, "none", "Failed: the call did not succeed.\nThere is no recipe 'none'.")]
    public async Task The_first_call_of_a_skills_tool_that_asks_is_answered_by_the_agent_when_there_is_nothing_to_ask(bool mayEdit, string id, string answer)
    {
        await using var world = new McpWorld();
        if (!mayEdit)
            world.Source.Actions[McpWorld.Subject] = [];
        await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", $$"""{"id":"{{id}}"}""")), Steps.Say("No."));

        await using var stream = await world.OpenTurnAsync(TidyUp(world));
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain(FrameTypes.PermissionAsked);
        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Be(answer);
        world.Recipes.Find("ramen").Should().NotBeNull();
    }

    [Theory]
    [InlineData("once", true)]
    [InlineData("reject", false)]
    public async Task The_first_call_of_a_skills_tool_that_asks_goes_on_to_the_ask_and_the_skill_follows_what_it_did(string reply, bool deletes)
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("Done."));

        await using var stream = await world.OpenTurnAsync(TidyUp(world));
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        world.Recipes.Find("ramen").Should().NotBeNull("nothing changes before the person has answered");
        using var client = world.Client();
        (await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(McpWorld.Subject, before.First().Str("turnId")!, asked.Data.GetProperty("request").GetProperty("requestId").GetString()!),
            new PermissionReplyPost { Reply = reply }, AgentContractsJsonContext.Default.PermissionReplyPost)).EnsureSuccessStatusCode();
        await stream.ReadToEndAsync();

        (world.Recipes.Find("ramen") is null).Should().Be(deletes);
        var read = string.Join("\n", world.Harness.Scheduler.Requests.Last().Messages.Select(m => m.Content));
        read.Contains("Say what is left in the book.", StringComparison.Ordinal).Should().Be(deletes);
    }

    [Fact]
    public async Task A_definition_read_again_unchanged_keeps_its_prompt_family_and_a_changed_one_is_a_new_family()
    {
        await using var world = new McpWorld();
        var first = (await world.Definitions.ReadAsync("sample", CancellationToken.None)).ProfileHash;

        var again = (await world.Definitions.ReadAsync("sample", CancellationToken.None)).ProfileHash;
        world.Tap.Respond = text => text.Replace("keep their recipe book", "cook dinner", StringComparison.Ordinal);
        var changed = await world.Definitions.ReadAsync("sample", CancellationToken.None);

        again.Should().Be(first);
        changed.ProfileHash.Should().NotBe(first);
        var registry = world.Harness.Services.GetRequiredService<ProfileRegistry>();
        registry.Find("sample", first!).Should().NotBeNull("the old family stays for the turns still running on it");
        registry.Current("sample")!.Hash.Should().Be(changed.ProfileHash);
        world.Source.Asked.Count(a => a.Subject is null).Should().Be(3, "each read is made with the headers of a call that names no person");
    }

    [Fact]
    public async Task A_definition_that_cannot_be_read_leaves_the_earlier_profile_standing_and_says_why()
    {
        await using var world = new McpWorld();
        var first = (await world.Definitions.ReadAsync("sample", CancellationToken.None)).ProfileHash;
        world.Source.Down = true;

        var failed = await world.Definitions.ReadAsync("sample", CancellationToken.None);

        failed.Problem.Should().NotBeNullOrEmpty();
        failed.ProfileHash.Should().Be(first);
        world.Harness.Services.GetRequiredService<ProfileRegistry>().Current("sample")!.Hash.Should().Be(first);
        (await world.Client().GetFromJsonAsync("/agents", AgentContractsJsonContext.Default.AgentList))!.Agents
            .Should().ContainSingle(a => a.Id == "sample" && a.Problem != null);
    }

    // ---- a call -------------------------------------------------------------------------------

    [Fact]
    public async Task A_call_runs_on_the_server_as_the_person_with_its_provenance_and_the_result_reaches_the_model()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("list_recipes", """{"query":"pan"}""")), Steps.Say("One recipe."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain(FrameTypes.ToolCalled, "the harness runs the call, no host does");
        var success = frames.Single(f => f.Type == FrameTypes.ToolSuccess);
        success.Str("text").Should().Contain("pancakes");
        frames.Last().Str("text").Should().Be("One recipe.");
        world.Harness.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.Tool && m.Content.Contains("pancakes"));

        var call = world.Tap.Bodies.Single(b => b.Contains("\"tools/call\"") && b.Contains("list_recipes"));
        var meta = JsonDocument.Parse(call).RootElement.GetProperty("params").GetProperty("_meta").GetProperty("com.thekrystalship/call");
        (meta.GetProperty("conversationId").GetString(), meta.GetProperty("attended").GetBoolean()).Should().Be(("c1", true));
        meta.GetProperty("turnId").GetString().Should().Be(frames.First().Str("turnId"));
        meta.GetProperty("callId").GetString().Should().NotBeNullOrEmpty();
        var turn = world.Harness.Services.GetRequiredService<Turns.TurnManager>().LatestOn("sample", McpWorld.Subject, "c1")!;
        meta.GetProperty("turnStartedAt").GetDateTimeOffset().Should().Be(turn.StartedAt);
    }

    [Fact]
    public async Task A_result_that_names_a_subject_of_the_reference_notes_is_followed_by_them()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        var written = await world.Harness.Services.GetRequiredService<TheKrystalShip.Harness.Knowledge.AgentKnowledge>().PutDocumentAsync(
            "sample",
            new TheKrystalShip.Harness.Knowledge.KnowledgeDocumentFile(
                "pancakes", "Pancakes cooking", "# Pancakes cooking\n\n## Pancakes: the batter is lumpy\n\n<cook> whisks the flour in slowly.\n",
                "Pancakes", "", null, []),
            createFolder: true, CancellationToken.None);
        written.Refusal.Should().BeNull();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("cooking_notes", """{"dish":"pancakes"}""")), Steps.Call(("cooking_notes", """{"dish":"waffles"}""")), Steps.Say("Done."));

        await using var stream = await world.OpenTurnAsync(hash);
        var texts = (await stream.ReadToEndAsync()).Where(f => f.Type == FrameTypes.ToolSuccess).Select(f => f.Str("text")).ToList();

        texts[0].Should().StartWith("Notes on pancakes:\n\n## ").And.Contain("Pancakes: the batter is lumpy").And.EndWith("Alex whisks the flour in slowly.");
        texts[1].Should().Be("Notes on waffles:\n\nThere are no notes on waffles.");
    }

    [Fact]
    public async Task A_person_the_server_refuses_gets_the_refusal_in_words_and_the_model_reads_it()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("rename_recipe", """{"id":"nope","title":"x"}""")), Steps.Say("There is no such recipe."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var failed = frames.Single(f => f.Type == FrameTypes.ToolFailed);
        failed.Str("text").Should().Contain("There is no recipe 'nope'");
    }

    // ---- an ask -------------------------------------------------------------------------------

    [Fact]
    public async Task An_ask_a_rule_settles_is_answered_without_the_person_and_the_tool_goes_on()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        using var client = world.Client();
        var rules = await client.GetFromJsonAsync(HarnessRoutes.ConversationRules(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.ConversationRuleList);
        var offered = rules!.Rules.Single(r => r.Permission == "delete_recipe");
        (await client.PostAsJsonAsync(
            HarnessRoutes.ConversationRules(McpWorld.Subject, "c1"),
            new ConversationRulePost { Permission = offered.Permission, Allowed = true },
            AgentContractsJsonContext.Default.ConversationRulePost)).EnsureSuccessStatusCode();
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"pancakes"}""")), Steps.Say("Deleted."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain(FrameTypes.PermissionAsked);
        frames.Single(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should().Contain("Deleted Pancakes");
        world.Recipes.Find("pancakes").Should().BeNull();
        frames.Single(f => f.Type == FrameTypes.ToolSuccess).Data.GetProperty("allowedHere").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("once", true)]
    [InlineData("reject", false)]
    public async Task An_ask_no_rule_settles_waits_for_the_person_and_their_answer_goes_back_to_the_tool(string reply, bool deleted)
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"pancakes"}""")), Steps.Say("Done."));

        await using var stream = await world.OpenTurnAsync(hash);
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var turnId = before.First().Str("turnId")!;
        world.Recipes.Find("pancakes").Should().NotBeNull("nothing changes before the person has answered");
        var request = asked.Data.GetProperty("request");
        request.GetProperty("permission").GetString().Should().Be("delete_recipe");
        request.GetProperty("title").GetString().Should().Be("Delete Pancakes");

        using var client = world.Client();
        (await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(McpWorld.Subject, turnId, request.GetProperty("requestId").GetString()!),
            new PermissionReplyPost { Reply = reply },
            AgentContractsJsonContext.Default.PermissionReplyPost)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var rest = await stream.ReadToEndAsync();

        (world.Recipes.Find("pancakes") is null).Should().Be(deleted);
        rest.Select(f => f.Type).Should().Contain(deleted ? FrameTypes.ToolSuccess : FrameTypes.ToolFailed);
    }

    [Fact]
    public async Task An_ask_on_a_turn_nobody_started_waits_for_the_person_however_long_they_take()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("Done."));
        var turns = world.Harness.Services.GetRequiredService<LocalHarness>();
        await using var follower = await SseStream.OpenAsync(
            world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(McpWorld.Subject)));

        // A wake is a turn nobody started: its ask is the person's, wherever they are.
        var started = await turns.StartTurnAsync(
            "sample",
            new TurnRequest
            {
                MessageId = "m-wake", ConversationId = "c1", Prompt = "clean up",
                Person = new TurnPerson { Subject = McpWorld.Subject, DisplayName = "Una" },
            },
            CancellationToken.None);
        started.Refusal.Should().BeNull();

        var (asked, _) = await follower.UntilAsync(FrameTypes.PermissionAsked);
        world.Recipes.Find("ramen").Should().NotBeNull();
        asked.Str("turnId").Should().Be(started.Value!.TurnId);
    }

    [Fact]
    public async Task A_request_state_the_server_no_longer_takes_sends_the_call_again_and_the_tool_asks_again()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        using var client = world.Client();
        var rules = await client.GetFromJsonAsync(HarnessRoutes.ConversationRules(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.ConversationRuleList);
        await client.PostAsJsonAsync(
            HarnessRoutes.ConversationRules(McpWorld.Subject, "c1"),
            new ConversationRulePost { Permission = rules!.Rules.Single(r => r.Permission == "delete_recipe").Permission, Allowed = true },
            AgentContractsJsonContext.Default.ConversationRulePost);
        world.Harness.Scheduler.Enqueue(Steps.Call(("delete_recipe", """{"id":"carbonara"}""")), Steps.Say("Deleted."));

        // The first retry carries a state that is not the server's own.
        var spoiled = false;
        var before = world.Tap.Bodies.Count;
        world.Tap.Rewrite = body =>
        {
            if (spoiled || !body.Contains("\"requestState\"", StringComparison.Ordinal))
                return body;
            spoiled = true;
            return System.Text.RegularExpressions.Regex.Replace(body, "\"requestState\":\"[^\"]*\"", "\"requestState\":\"spoiled\"");
        };

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        spoiled.Should().BeTrue();
        frames.Single(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should().Contain("Deleted Carbonara");
        world.Recipes.Find("carbonara").Should().BeNull();
        world.Tap.Bodies.Skip(before).Count(b => b.Contains("\"tools/call\"") && b.Contains("delete_recipe")).Should().Be(4, "the call, its retry with the spoiled state, the call again with none, and its retry with the state it was given");
    }

    // ---- a question ---------------------------------------------------------------------------

    [Fact]
    public async Task A_question_ends_the_turn_and_the_persons_answers_resume_the_tool_on_their_next_message()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("pick_cuisine", "{}")));

        await using (var first = await world.OpenTurnAsync(hash))
        {
            var frames = await first.ReadToEndAsync();

            var question = frames.Single(f => f.Type == FrameTypes.Question);
            var asked = question.Data.GetProperty("questions").EnumerateArray().ToList();
            asked.Should().HaveCount(2);
            asked[0].GetProperty("question").GetString().Should().Be("Cuisine");
            asked[0].GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetString())
                .Should().Equal("American", "Japanese", "Italian");
            asked[1].GetProperty("custom").GetBoolean().Should().BeTrue();
            frames.Last().Type.Should().Be(FrameTypes.TurnFinal);
        }

        world.Harness.Scheduler.Enqueue(Steps.Say("Ramen it is."));
        await using var second = await world.OpenTurnAsync(
            hash, messageId: "m2", prompt: "", shape: r => r.Answers =
            [
                new QuestionAnswer { Question = "Cuisine", Labels = ["Japanese"] },
                new QuestionAnswer { Question = "Anything it must have?", Text = "no fish" },
            ]);
        var rest = await second.ReadToEndAsync();

        rest.Single(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should().Contain("ramen");
        rest.Last().Str("text").Should().Be("Ramen it is.");
        var again = world.Tap.Bodies.Last(b => b.Contains("\"tools/call\"") && b.Contains("pick_cuisine"));
        again.Should().Contain("requestState").And.Contain("\"japanese\"").And.Contain("no fish");
    }

    [Fact]
    public async Task A_question_is_kept_with_its_call_so_a_reloaded_conversation_draws_the_card()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("pick_cuisine", "{}")));
        await using (var first = await world.OpenTurnAsync(hash))
            await first.ReadToEndAsync();

        using var client = world.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;

        var call = history.Entries.Single(e => e.Kind == HistoryEntryKinds.Turn).Turn!.Tools.Single();
        call.Tool.Should().Be("pick_cuisine");
        var questions = call.Questions.Should().NotBeNull().And.HaveCount(2).And.Subject.ToList();
        questions[0].Question.Should().Be("Cuisine");
        questions[0].Options.Select(o => o.Label).Should().Equal("American", "Japanese", "Italian");
        questions[1].Custom.Should().BeTrue();
    }

    [Fact]
    public async Task A_form_the_chat_cannot_show_ends_the_call_in_words_the_model_reads()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Tap.Respond = text => text.Replace("\"note\":{\"type\":\"string\"", "\"note\":{\"type\":\"number\"", StringComparison.Ordinal);
        world.Harness.Scheduler.Enqueue(Steps.Call(("pick_cuisine", "{}")), Steps.Say("Cannot do that here."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == FrameTypes.Question);
        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text")
            .Should().Contain("Anything it must have?").And.Contain("a number or a yes or no").And.Contain("Nothing was done");
    }

    [Fact]
    public async Task A_form_that_asks_several_things_at_once_is_declined_in_words_not_silently()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Tap.Respond = text => text.Replace(
            "\"inputRequests\":{\"input-0\":",
            "\"inputRequests\":{\"input-1\":{\"method\":\"elicitation/create\",\"params\":{\"mode\":\"form\",\"message\":\"Also?\","
            + "\"requestedSchema\":{\"type\":\"object\",\"properties\":{\"extra\":{\"type\":\"string\"}}}}},\"input-0\":",
            StringComparison.Ordinal);
        world.Harness.Scheduler.Enqueue(Steps.Call(("pick_cuisine", "{}")), Steps.Say("Cannot do that here."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == FrameTypes.Question);
        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("2 questions at once").And.Contain("Nothing was done");
    }

    private static async Task<(HttpClient Client, HeldChange Held)> RenamedAsync(McpWorld world)
    {
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("rename_recipe", """{"id":"ramen","title":"Shoyu Ramen"}""")), Steps.Say("Renamed."));
        await using (var stream = await world.OpenTurnAsync(hash))
            await stream.ReadToEndAsync();
        world.Recipes.UndoAsks = true;
        var client = world.Client();
        var held = (await client.GetFromJsonAsync(HarnessRoutes.Changes(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.HeldChanges))!.Changes.Single();
        return (client, held);
    }

    private static async Task<ConfirmationResolution> UndoAsync(HttpClient client, HeldChange held) =>
        (await (await client.PostAsJsonAsync(
            HarnessRoutes.Confirmation(McpWorld.Subject, held.ConversationId, held.Confirmation.Handle),
            new ConfirmationOutcomePost { Decision = ConfirmationDecisions.Undo, TimeZone = "Asia/Tokyo" },
            AgentContractsJsonContext.Default.ConfirmationOutcomePost)).Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConfirmationResolution))!;

    [Fact]
    public async Task An_ask_an_undo_makes_is_rejected_when_nothing_the_person_saved_allows_it_and_the_change_stands()
    {
        await using var world = new McpWorld();
        var (client, held) = await RenamedAsync(world);
        using var _ = client;

        var refused = await UndoAsync(client, held);

        (refused.Status, refused.Result).Should().Be((ConfirmationStatuses.Failed, "The undo of ramen was not allowed, so nothing was done."));
        world.Recipes.Find("ramen")!.Title.Should().Be("Shoyu Ramen");
    }

    [Fact]
    public async Task An_undo_runs_in_the_deciding_persons_time_zone_and_an_ask_it_makes_is_answered_by_their_approvals()
    {
        await using var world = new McpWorld();
        var (client, held) = await RenamedAsync(world);
        using var _ = client;
        await world.Harness.Services.GetRequiredService<IApprovalStore>().SaveAsync(
            "sample", McpWorld.Subject, "undo_rename_recipe", "ramen", "Restore ramen", world.Harness.Clock.GetUtcNow());

        var undone = await UndoAsync(client, held);

        undone.Status.Should().Be(ConfirmationStatuses.Undone);
        world.Recipes.Find("ramen")!.Title.Should().Be("Ramen");
        var call = world.Tap.Bodies.Last(b => b.Contains("\"tools/call\"") && b.Contains("undo_rename_recipe"));
        JsonDocument.Parse(call).RootElement.GetProperty("params").GetProperty("_meta").GetProperty("com.thekrystalship/call")
            .GetProperty("timeZone").GetString().Should().Be("Asia/Tokyo");
    }

    // ---- undo ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_change_keeps_its_undo_with_the_conversation_and_the_person_undoes_it_over_mcp()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("rename_recipe", """{"id":"ramen","title":"Shoyu Ramen"}""")), Steps.Say("Renamed."));
        await using (var stream = await world.OpenTurnAsync(hash))
        {
            var frames = await stream.ReadToEndAsync();
            frames.Single(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should().Contain("Renamed Ramen to Shoyu Ramen");
            frames.Should().ContainSingle(f => f.Type == FrameTypes.ToolConfirmation);
        }

        world.Recipes.Find("ramen")!.Title.Should().Be("Shoyu Ramen");
        using var client = world.Client();
        var held = (await client.GetFromJsonAsync(HarnessRoutes.Changes(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.HeldChanges))!.Changes
            .Should().ContainSingle().Subject;
        held.Tool.Should().Be("rename_recipe");
        (held.Confirmation.Verb, held.Confirmation.Subject, held.Confirmation.Target).Should().Be(("rename", "Ramen", "Shoyu Ramen"));
        held.Confirmation.Payload!.Value.GetProperty("tool").GetString().Should().Be("undo_rename_recipe");

        var undone = await client.PostAsJsonAsync(
            HarnessRoutes.Confirmation(McpWorld.Subject, held.ConversationId, held.Confirmation.Handle),
            new ConfirmationOutcomePost { Decision = ConfirmationDecisions.Undo },
            AgentContractsJsonContext.Default.ConfirmationOutcomePost);

        undone.StatusCode.Should().Be(HttpStatusCode.OK);
        var resolution = (await undone.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConfirmationResolution))!;
        (resolution.Status, resolution.Result).Should().Be((ConfirmationStatuses.Undone, "Restored the title Ramen."));
        world.Recipes.Find("ramen")!.Title.Should().Be("Ramen");
        (await client.GetFromJsonAsync(HarnessRoutes.Changes(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.HeldChanges))!.Changes
            .Should().BeEmpty("the change is decided");
        var undoCall = world.Tap.Bodies.Last(b => b.Contains("undo_rename_recipe"));
        undoCall.Should().Contain("\"id\":\"ramen\"");
    }

    [Fact]
    public async Task Undoing_a_change_the_source_refuses_fails_in_words_and_changes_nothing()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("rename_recipe", """{"id":"ramen","title":"Shoyu Ramen"}""")), Steps.Say("Renamed."));
        await using (var stream = await world.OpenTurnAsync(hash))
            await stream.ReadToEndAsync();
        using var client = world.Client();
        var held = (await client.GetFromJsonAsync(HarnessRoutes.Changes(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.HeldChanges))!.Changes.Single();
        world.Source.Refused[McpWorld.Subject] = FakeHeaderSource.Ended;

        var undone = await client.PostAsJsonAsync(
            HarnessRoutes.Confirmation(McpWorld.Subject, held.ConversationId, held.Confirmation.Handle),
            new ConfirmationOutcomePost { Decision = ConfirmationDecisions.Undo },
            AgentContractsJsonContext.Default.ConfirmationOutcomePost);

        (await undone.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConfirmationResolution))!.Status
            .Should().Be(ConfirmationStatuses.Failed);
        world.Recipes.Find("ramen")!.Title.Should().Be("Shoyu Ramen");
    }

    // ---- the guard every agent keeps ----------------------------------------------------------

    [Fact]
    public async Task A_figure_no_tool_of_the_turn_reported_is_sent_back_for_an_agent_served_over_mcp_too()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("list_recipes", """{"query":"pan"}""")),
            Steps.Say("The book holds 48213 recipes."),
            Steps.Say("The book holds one pancake recipe."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Last().Str("text").Should().Be("The book holds one pancake recipe.");
        world.Harness.Scheduler.Requests.Should().HaveCount(3);
        world.Harness.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Content.Contains("48213", StringComparison.Ordinal));
    }
}
