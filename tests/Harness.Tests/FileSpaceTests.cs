extern alias Sample;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The file tools over a conversation's file space: the person's attachments, the tool results, the agent's skills, and
/// the agent's own mount, read and changed through its hidden storage tools on its server as the person.
/// </summary>
public class FileSpaceTests
{
    private static PluginProfile WithSkill() => Profiles.Kgsm() with
    {
        Skills =
        [
            new ProfileSkill
            {
                Name = "restore-backup", Description = "Restore.", Body = "# Restore\nPick the newest backup.",
                References = new Dictionary<string, string> { ["refs/steps.md"] = "1. stop\n2. restore" },
            },
        ],
    };

    private static string LastResult(HarnessFixture fx) =>
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;

    private static async Task<string> ReadAsync(HarnessFixture fx, string hash, string tool, string arguments, string messageId = "m1")
    {
        fx.Scheduler.Enqueue(Steps.Call((tool, arguments)), Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: messageId);
        await stream.ReadToEndAsync();
        return LastResult(fx);
    }

    // ---- the harness's mounts -------------------------------------------------------------------

    [Fact]
    public async Task The_root_lists_the_conversations_mounts_and_the_skills()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithSkill());

        var listed = await ReadAsync(fx, hash, "read", """{"path":"/"}""");

        listed.Should().Be(
            "/\n/conversation/attachments/  the files the person attached to this conversation (read-only)\n"
            + "/conversation/results/  every tool result of this conversation, whole, by its call id (read-only)\n"
            + "/knowledge/  what you know: the documents of your knowledge, a folder for each source (read-only)\n"
            + "/skills/  your skills: each skill's SKILL.md and the reference files beside it (read-only)");
    }

    [Fact]
    public async Task A_skill_reads_as_its_SKILL_md_and_its_reference_files()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(WithSkill());

        var body = await ReadAsync(fx, hash, "read", """{"path":"/skills/restore-backup/SKILL.md"}""");
        var found = await ReadAsync(fx, hash, "glob", """{"pattern":"**/*.md","path":"/skills"}""", "m2");

        body.Should().Contain("1: # Restore\n2: Pick the newest backup.");
        found.Should().Be("/skills/restore-backup/SKILL.md\n/skills/restore-backup/refs/steps.md");
    }

    [Fact]
    public async Task The_persons_attachments_are_read_by_name()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var file = await UploadAsync(fx, Encoding.UTF8.GetBytes("max-players=29\nmotd=hi\n"), "server.properties");
        fx.Scheduler.Enqueue(
            Steps.Call(("read", """{"path":"/conversation/attachments/server.properties","offset":2}""")),
            Steps.Call(("grep", """{"pattern":"max","path":"/conversation"}""")),
            Steps.Say("29."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "what is set?", shape: r => r.Attachments = [file.Id]))
            await stream.ReadToEndAsync();

        var tools = fx.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        tools[0].Should().Contain("(lines 2-2 of 2)").And.Contain("2: motd=hi");
        tools[1].Should().Contain("/conversation/attachments/server.properties:1:max-players=29");
    }

    [Fact]
    public async Task An_attached_picture_read_is_shown_to_the_model_after_the_round()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var file = await UploadAsync(fx, Picture, "pass.png");
        fx.Scheduler.Enqueue(Steps.Say("Noted."));
        await using (var first = await fx.OpenTurnAsync(hash, prompt: "keep this", shape: r => r.Attachments = [file.Id]))
            await first.ReadToEndAsync();

        var read = await ReadAsync(fx, hash, "read", """{"path":"/conversation/attachments/pass.png"}""", "m2");

        read.Should().StartWith("/conversation/attachments/pass.png is a picture (image/png, ").And.EndWith("), attached below for this turn.");
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Images.Should().ContainSingle()
            .Which.Bytes.Should().Equal(Picture);
    }

    [Fact]
    public async Task An_attachment_of_an_earlier_turn_stays_readable()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var file = await UploadAsync(fx, Encoding.UTF8.GetBytes("seed=42\n"), "world.cfg");
        fx.Scheduler.Enqueue(Steps.Say("Noted."));
        await using (var first = await fx.OpenTurnAsync(hash, prompt: "keep this", shape: r => r.Attachments = [file.Id]))
            await first.ReadToEndAsync();

        var read = await ReadAsync(fx, hash, "read", """{"path":"/conversation/attachments"}""", "m2");

        read.Should().Be("/conversation/attachments/\nworld.cfg  8 B");
    }

    [Fact]
    public async Task A_result_is_read_on_from_the_path_its_cut_marker_names()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status") with { ResultLimit = 20 }));
        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"a"}""")),
            Steps.Call(("read", """{"path":"/conversation/results/tc_0","offset":3,"limit":1}""")),
            Steps.Say("ok"));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        (await fx.PostResultAsync(before.First(f => f.Type == "turn.admitted").Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "row 1\nrow 2\nrow 3\nrow 4" }))
            .EnsureSuccessStatusCode();
        await stream.ReadToEndAsync();

        var tools = fx.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        tools[0].Should().EndWith("[showing lines 1-3 of 4; read on with read, path \"/conversation/results/tc_0\", offset 4]");
        tools[1].Should().Contain("/conversation/results/tc_0 (lines 3-3 of 4)").And.Contain("3: row 3").And.EndWith("[More lines: continue with offset=4]");
    }

    [Fact]
    public async Task A_change_to_a_harness_mount_is_refused_as_read_only()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Mount = new AgentMount { Path = "/servers", Writable = true } });

        var refused = await ReadAsync(fx, hash, "write", """{"path":"/conversation/attachments/a.txt","content":"x"}""");

        refused.Should().Be(
            "Failed: the call did not succeed.\n/conversation/attachments/a.txt is read-only: /conversation/attachments holds the files the person attached "
            + "to this conversation. write changes files under /servers.");
    }

    [Fact]
    public async Task An_agent_mount_its_host_serves_is_read_through_tool_called_frames_and_its_refusal_reaches_the_model()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Mount = new AgentMount { Path = "/servers" } });
        fx.Scheduler.Enqueue(Steps.Call(("read", """{"path":"/servers/a.log"}""")), Steps.Say("ok"));

        var called = new List<string>();
        await using (var stream = await fx.OpenTurnAsync(hash))
        {
            string? turnId = null;
            while (await stream.NextAsync() is { } frame)
            {
                if (frame.Type == "turn.admitted")
                    turnId = frame.Str("turnId");
                if (frame.Type == FrameTypes.ToolCalled)
                {
                    called.Add(frame.Str("tool")!);
                    (await fx.PostResultAsync(turnId!, frame.Str("callId")!, new ToolResultPost { Text = "/servers/a.log is not on this host.", IsError = true }))
                        .EnsureSuccessStatusCode();
                }
                if (frame.Type is FrameTypes.TurnFinal or "turn.error")
                    break;
            }
        }

        called.Should().Equal(AgentFileTools.Read);
        LastResult(fx).Should().Be("Failed: the call did not succeed.\n/servers/a.log is not on this host.");
    }

    [Theory]
    [InlineData("/conversation")]
    [InlineData("/skills/mine")]
    [InlineData("servers")]
    public async Task A_profile_mounting_its_files_where_the_harness_keeps_its_own_or_off_a_plain_path_is_refused(string path)
    {
        await using var fx = new HarnessFixture();

        var registered = fx.Services.GetRequiredService<ProfileRegistry>().Register("kgsm", Profiles.Kgsm() with { Mount = new AgentMount { Path = path } });

        registered.Problems.Should().ContainSingle().Which.Should().StartWith("profile: mount: ");
    }

    // ---- the agent's mount ----------------------------------------------------------------------

    [Fact]
    public async Task The_agents_mount_is_read_through_its_storage_as_the_person_and_its_notes_follow_the_lines()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("read", """{"path":"/"}""")),
            Steps.Call(("read", """{"path":"/notebook/pancakes.md","offset":-2}""")),
            Steps.Call(("grep", """{"pattern":"milk"}""")),
            Steps.Say("Milk."));

        await using var stream = await world.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var tools = world.Harness.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        tools[0].Should().Contain("/notebook/  the person's recipe notebook\n").And.Contain("/skills/  your skills");
        tools[1].Should().Be(
            "/notebook/pancakes.md (lines 3-4 of 4)\n<quoted source=\"/notebook/pancakes.md\">\n3: milk 300 ml\n4: eggs 2\n</quoted>\n"
            + "pancakes.md is the recipe as the book prints it.");
        tools[2].Should().Contain("/notebook/pancakes.md:3:milk 300 ml\n/notebook/shopping/list.txt:2:milk");
        var call = world.Tap.Bodies.Single(b => b.Contains("\"tools/call\"") && b.Contains("files_read"));
        call.Should().Contain("\"offset\":-2").And.Contain("\"conversationId\":\"c1\"");
        world.Tap.Sent.Where(s => s.Body.Contains("files_")).Should().OnlyContain(s => s.Bearer != null && s.Bearer != world.Server.AssistantToken());
    }

    [Fact]
    public async Task The_agents_picture_is_shown_its_document_read_as_text_and_its_video_named_with_the_agents_notes()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        var pdf = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Documents", "two-pages-accented.pdf"));
        world.Recipes.Media["plate.png"] = (FileKinds.Picture, "image/png", Picture);
        world.Recipes.Media["menu.pdf"] = (FileKinds.Document, "application/pdf", pdf);
        world.Recipes.Media["dinner.mp4"] = (FileKinds.Video, "video/mp4", new byte[2048]);
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("read", """{"path":"/notebook/plate.png"}""")),
            Steps.Call(("read", """{"path":"/notebook/menu.pdf"}""")),
            Steps.Call(("read", """{"path":"/notebook/dinner.mp4"}""")),
            Steps.Say("Seen."));

        await using (var stream = await world.OpenTurnAsync(hash))
            await stream.ReadToEndAsync();

        var tools = world.Harness.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        tools[0].Should().StartWith("/notebook/plate.png is a picture (image/png, ").And.EndWith("Kept 2026-11-20, Girona.");
        world.Harness.Scheduler.Requests.ElementAt(1).Messages.Last(m => m.Role == LlmRole.User).Images.Should().ContainSingle()
            .Which.Bytes.Should().Equal(Picture);
        tools[1].Should().Contain("/notebook/menu.pdf (lines 1-").And.Contain("Página dos: año 2026").And.Contain("Kept 2026-11-20, Girona.");
        tools[2].Should().StartWith("/notebook/dinner.mp4 is a video (video/mp4, 2 KB), which you cannot watch.");
    }

    [Fact]
    public async Task An_edit_asks_with_the_diff_writes_what_was_read_and_keeps_an_undo_that_writes_it_back()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("edit", """{"path":"/notebook/pancakes.md","old_string":"eggs 2","new_string":"eggs 3"}""")),
            Steps.Say("Three eggs."));

        await using (var stream = await world.OpenTurnAsync(hash))
        {
            var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
            var request = asked.Data.GetProperty("request");
            request.GetProperty("permission").GetString().Should().Be("edit");
            request.GetProperty("title").GetString().Should().Be("Edit /notebook/pancakes.md");
            request.GetProperty("summary").GetString().Should().Be("In /notebook/pancakes.md, replace \"eggs 2\" with \"eggs 3\".");
            var edit = request.GetProperty("edits")[0];
            (edit.GetProperty("before").GetString(), edit.GetProperty("after").GetString()).Should()
                .Be(("# Pancakes\nflour 200 g\nmilk 300 ml\neggs 2\n", "# Pancakes\nflour 200 g\nmilk 300 ml\neggs 3\n"));
            world.Recipes.Notebook()["pancakes.md"].Text.Should().EndWith("eggs 2\n", "nothing is written before the person answers");

            using var replying = world.Client();
            (await replying.PostAsJsonAsync(
                HarnessRoutes.PermissionReply(McpWorld.Subject, before.First().Str("turnId")!, request.GetProperty("requestId").GetString()!),
                new PermissionReplyPost { Reply = PermissionReplies.Once },
                AgentContractsJsonContext.Default.PermissionReplyPost)).StatusCode.Should().Be(HttpStatusCode.NoContent);
            var rest = await stream.ReadToEndAsync();
            rest.Single(f => f.Type == FrameTypes.ToolSuccess).Str("text").Should()
                .Be("Done: the person can undo it.\nEdited /notebook/pancakes.md (1 replacement).");
            rest.Should().ContainSingle(f => f.Type == FrameTypes.ToolConfirmation);
        }

        world.Recipes.Notebook()["pancakes.md"].Text.Should().EndWith("eggs 3\n");
        world.Tap.Bodies.Single(b => b.Contains("\"tools/call\"") && b.Contains("files_write")).Should().Contain("\"version\":\"v1\"");

        using var client = world.Client();
        var held = (await client.GetFromJsonAsync(HarnessRoutes.Changes(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.HeldChanges))!.Changes
            .Should().ContainSingle().Subject;
        (held.Tool, held.Confirmation.Verb, held.Confirmation.Subject).Should().Be(("edit", "edit", "/notebook/pancakes.md"));
        var undo = JsonSerializer.Deserialize(held.Confirmation.Payload!.Value, AgentContractsJsonContext.Default.FilesUndo)!;
        (undo.Tool, undo.Arguments.Path, undo.Arguments.Version).Should().Be((AgentFileTools.Write, "pancakes.md", null));

        var undone = await client.PostAsJsonAsync(
            HarnessRoutes.Confirmation(McpWorld.Subject, held.ConversationId, held.Confirmation.Handle),
            new ConfirmationOutcomePost { Decision = ConfirmationDecisions.Undo },
            AgentContractsJsonContext.Default.ConfirmationOutcomePost);

        undone.StatusCode.Should().Be(HttpStatusCode.OK);
        (await undone.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConfirmationResolution))!.Status.Should().Be(ConfirmationStatuses.Undone);
        world.Recipes.Notebook()["pancakes.md"].Text.Should().Be("# Pancakes\nflour 200 g\nmilk 300 ml\neggs 2\n");
    }

    [Fact]
    public async Task A_rejected_change_writes_nothing_and_the_model_reads_the_persons_no()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.Call(("write", """{"path":"/notebook/new.md","content":"hello\n"}""")), Steps.Say("Left it."));

        await using var stream = await world.OpenTurnAsync(hash);
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        asked.Data.GetProperty("request").GetProperty("summary").GetString().Should().Be("Make /notebook/new.md, 1 line.");
        using var client = world.Client();
        await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(McpWorld.Subject, before.First().Str("turnId")!, asked.Data.GetProperty("request").GetProperty("requestId").GetString()!),
            new PermissionReplyPost { Reply = PermissionReplies.Reject, Message = "not now" },
            AgentContractsJsonContext.Default.PermissionReplyPost);
        await stream.ReadToEndAsync();

        world.Recipes.Notebook().Should().NotContainKey("new.md");
        world.Tap.Bodies.Should().NotContain(b => b.Contains("\"tools/call\"") && b.Contains("files_write"));
        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content.Should().Contain("not now");
    }

    [Fact]
    public async Task A_file_that_changed_while_the_person_was_asked_is_not_written()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("edit", """{"path":"/notebook/pancakes.md","old_string":"eggs 2","new_string":"eggs 3"}""")),
            Steps.Say("It changed."));

        await using var stream = await world.OpenTurnAsync(hash);
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        world.Recipes.WritePage("pancakes.md", "# Pancakes\neggs 4\n", null);
        using var client = world.Client();
        await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(McpWorld.Subject, before.First().Str("turnId")!, asked.Data.GetProperty("request").GetProperty("requestId").GetString()!),
            new PermissionReplyPost { Reply = PermissionReplies.Once },
            AgentContractsJsonContext.Default.PermissionReplyPost);
        var rest = await stream.ReadToEndAsync();

        rest.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should()
            .Be("Failed: the call did not succeed.\n/notebook/pancakes.md changed since it was read, so nothing was written. Read it again and redo the edit.");
        world.Recipes.Notebook()["pancakes.md"].Text.Should().Be("# Pancakes\neggs 4\n");
    }

    [Fact]
    public async Task The_agents_refusal_of_a_write_is_passed_on_in_its_words()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        using var client = world.Client();
        await client.PostAsJsonAsync(
            HarnessRoutes.ConversationRules(McpWorld.Subject, "c1"), new ConversationRulePost { Permission = "write", Allowed = true },
            AgentContractsJsonContext.Default.ConversationRulePost);
        world.Harness.Scheduler.Enqueue(Steps.Call(("write", """{"path":"/notebook/kitchen.md","content":"mine now"}""")), Steps.Say("No."));

        await using var stream = await world.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should()
            .Be("Failed: the call did not succeed.\nkitchen.md is kept by the kitchen; it is not written.");
    }

    [Fact]
    public async Task A_conversation_offers_to_allow_writing_and_editing_the_agents_files()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        using var client = world.Client();

        var rules = await client.GetFromJsonAsync(HarnessRoutes.ConversationRules(McpWorld.Subject, "c1"), AgentContractsJsonContext.Default.ConversationRuleList);

        rules!.Rules.Select(r => (r.Permission, r.Title)).Should().ContainInOrder(
            ("write", BaseTools.WriteRuleTitle), ("edit", BaseTools.EditRuleTitle));
    }

    private static readonly byte[] Picture =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 3, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 1, 2, 3, 0, 0, 0, 0,
        0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0, 0, 0, 0,
    ];

    private static async Task<AttachmentInfo> UploadAsync(HarnessFixture fx, byte[] bytes, string name)
    {
        var response = await fx.Client("kgsm").PostAsync(
            $"/people/user-1/attachments?name={Uri.EscapeDataString(name)}", new ByteArrayContent(bytes));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AttachmentInfo))!;
    }
}
