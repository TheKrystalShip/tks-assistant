using System.Net.Http.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// An inbox row and a turn's record that hold their one report in the source's own fields are read as a list of one,
/// with how the run ended taken from the block the model reads.
/// </summary>
public class SourceShapeTests
{
    private const string Una = "user-1";
    private const string At = "2026-10-09T14:00:00.0000000+00:00";

    private static async Task WriteAsync(HarnessFixture fx, string sql, params (string Name, string Value)[] values)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(fx.Root, "state.db")}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static string Block(string state, string body) =>
        $"<background-result kind=\"subagent\" sessionID=\"sa_1\" state=\"{state}\" description=\"Backups\">\n{body}\n</background-result>";

    private static Task HoldAsync(HarnessFixture fx, string text, string source) => WriteAsync(
        fx,
        """
        INSERT INTO inbox_entries
            (id, plugin, subject, conversation_key, conversation_id, message_id, delivery, text, display_name, profile_hash,
             attachments, request, created_at, source)
        VALUES ('in_1', 'kgsm', 'user-1', 'user-1:c1', 'c1', 'report_sa_1_1', 'queue', $text, 'Una', 'h', 0, '{}', $at, $source);
        """,
        ("$text", text), ("$at", At), ("$source", source));

    private static SourceReport OnlyReportIn(HarnessFixture fx)
    {
        var source = fx.Services.GetRequiredService<LocalHarness>().InboxOf("kgsm", Una, "c1").Inputs.Should().ContainSingle().Subject.Source!;
        source.Text.Should().BeNull();
        return source.Reports.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task An_inbox_row_with_a_single_report_is_read_as_a_list_of_one()
    {
        await using var fx = new HarnessFixture();
        await HoldAsync(
            fx, Block("completed", "The person wrote to this subagent since its last report:\n- also jessie\n\nAll seven are there."),
            """{"kind":"subagent-report","id":"sa_1","title":"Backups","attended":true,"told":["also jessie"],"text":"All seven are there."}""");

        OnlyReportIn(fx).Should().BeEquivalentTo(new SourceReport
        {
            Id = "sa_1", Title = "Backups", State = SubagentStates.Reported, Text = "All seven are there.", Told = ["also jessie"],
        });
    }

    [Fact]
    public async Task An_inbox_row_with_a_single_failure_reads_its_text_as_the_reason()
    {
        await using var fx = new HarnessFixture();
        await HoldAsync(
            fx, Block("error", "The model server is away."),
            """{"kind":"subagent-report","id":"sa_1","title":"Backups","attended":true,"text":"The model server is away."}""");

        OnlyReportIn(fx).Should().BeEquivalentTo(new SourceReport
        {
            Id = "sa_1", Title = "Backups", State = SubagentStates.Failed, Reason = "The model server is away.",
        });
    }

    [Fact]
    public async Task An_inbox_row_with_a_single_commands_end_is_read_as_a_list_of_one()
    {
        await using var fx = new HarnessFixture();
        await HoldAsync(
            fx, "<background-result kind=\"shell\" id=\"sh_1\" state=\"completed\" command=\"make\">\nbuilt\n</background-result>",
            """{"kind":"shell","id":"sh_1","title":"make","attended":true,"text":"built"}""");

        OnlyReportIn(fx).Should().BeEquivalentTo(new SourceReport { Id = "sh_1", Title = "make", Text = "built" });
    }

    [Fact]
    public async Task A_stored_command_s_end_is_read_without_the_sentence_for_the_model()
    {
        await using var fx = new HarnessFixture();
        await HoldAsync(
            fx, "<background-result kind=\"shell\" id=\"sh_1\" state=\"completed\" command=\"make\">\n...\n</background-result>",
            """{"kind":"shell","id":"sh_1","title":"make","attended":true,"text":"The background command sh_1 has ended. Tell the person the result, or continue the work it was for.\nbuilt"}""");

        OnlyReportIn(fx).Text.Should().Be("built");
    }

    [Fact]
    public async Task A_recorded_turn_with_a_single_report_is_read_as_a_list_of_one()
    {
        await using var fx = new HarnessFixture();
        await WriteAsync(
            fx,
            "INSERT INTO conversation_entries (plugin, conversation_id, kind, created_at, payload) VALUES ('kgsm', 'user-1:c1', 'turn', $at, $payload);",
            ("$at", At),
            ("$payload",
                """
                {"turnKey":"k1","conversationId":"user-1:c1","systemPromptHash":"p","iterations":1,"think":false,"userPrompt":"<background-result kind=\"subagent\" sessionID=\"sa_1\" state=\"cancelled\" description=\"Backups\">\nSubagent cancelled\n</background-result>",
                 "tools":[],"final":"It was stopped.","outcome":"ok","model":"test-model","startedAt":"2026-10-09T14:00:00+00:00","completedAt":"2026-10-09T14:00:05+00:00",
                 "source":{"kind":"subagent-report","id":"sa_1","title":"Backups","told":["stop there"],"text":"Subagent cancelled"}}
                """));

        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(
            HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;

        var source = history.Entries.Should().ContainSingle().Subject.Turn!.Source!;
        (source.Kind, source.Title).Should().Be((InputSources.SubagentReport, "Backups"));
        source.Reports.Should().ContainSingle().Which.Should().BeEquivalentTo(new SourceReport
        {
            Id = "sa_1", Title = "Backups", State = SubagentStates.Stopped, Told = ["stop there"],
        });
    }

    [Fact]
    public void A_source_keeps_every_number_it_has_in_a_turns_record()
    {
        var wake = new InputSource { Kind = InputSources.Monitor, Id = "mon_1", Title = "New recipes", Times = 24, Unread = 14 };
        var report = new InputSource
        {
            Kind = InputSources.SubagentReport, Title = "Backups",
            Reports = [new SourceReport { Id = "sa_1", Title = "Backups", State = SubagentStates.Partial, Limit = SubagentLimits.Steps, Steps = 20, Text = "Four." }],
        };

        SourceShapes.Of(SourceShapes.Stored(wake), "").Should().BeEquivalentTo(wake);
        SourceShapes.Of(SourceShapes.Stored(report), "").Should().BeEquivalentTo(report);
    }
}
