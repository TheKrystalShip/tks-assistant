using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp.Testing;

namespace TheKrystalShip.Agent.Mcp.Sample.Tests;

/// <summary>An agent's files as the package serves them: the mount in the definition, and the hidden storage tools behind it.</summary>
public sealed class SampleFilesBehaviour
{
    private static AgentMcpHost<Program> Host(params string[] actions) =>
        new("sample", "sample", "person-1", actions);

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    [Fact]
    public async Task The_definition_declares_the_mount_and_the_storage_tools_are_hidden()
    {
        using var host = Host();
        await using var assistant = await host.ConnectAssistantAsync();

        var settings = await assistant.AgentSettingsAsync();
        var tools = await assistant.ListToolsAsync();

        var mount = settings!.Mount!;
        Assert.Equal(("/notebook", true, "the person's recipe notebook", true), (mount.Path, mount.Writable, mount.Description, mount.Indexed));
        foreach (var name in AgentFileTools.All)
        {
            var tool = Assert.Single(tools, t => t.Name == name);
            Assert.True(HarnessClient.SettingsOf(tool)!.Hidden, $"{name} is never offered to the model");
        }
        Assert.Equal(ToolClasses.Write, HarnessClient.SettingsOf(tools.Single(t => t.Name == AgentFileTools.Write))!.Class);
        Assert.Equal("list_recipes", tools[0].Name);
    }

    [Fact]
    public async Task A_read_answers_the_lines_asked_for_with_the_agents_notes()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();

        var result = await person.CallAsync(AgentFileTools.Read, ToolArguments.Of(("path", "pancakes.md"), ("offset", -2), ("limit", 2)));

        Assert.NotEqual(true, result.IsError);
        var answer = JsonSerializer.Deserialize(Text(result), AgentContractsJsonContext.Default.FilesReadAnswer)!;
        Assert.Equal((FileKinds.File, 4), (answer.Kind, answer.TotalLines));
        Assert.Equal([(3, "milk 300 ml"), (4, "eggs 2")], answer.Lines!.Select(l => (l.Number, l.Text)));
        Assert.Equal(["pancakes.md is the recipe as the book prints it."], answer.Notes);
        Assert.NotNull(result.StructuredContent);
    }

    [Fact]
    public async Task A_folder_answers_its_entries()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();

        var result = await person.CallAsync(AgentFileTools.Read, ToolArguments.Of(("path", "")));

        var answer = JsonSerializer.Deserialize(Text(result), AgentContractsJsonContext.Default.FilesReadAnswer)!;
        Assert.Equal(FileKinds.Folder, answer.Kind);
        Assert.Contains(answer.Entries!, e => e is { Name: "shopping", Folder: true });
        Assert.Contains(answer.Entries!, e => e is { Name: "pancakes.md", Folder: false, Size: > 0 });
    }

    [Fact]
    public async Task A_write_is_made_as_the_person_and_refused_when_they_lack_the_right()
    {
        using var lacking = Host();
        await using (var person = await lacking.ConnectPersonAsync())
        {
            var refused = await person.CallAsync(AgentFileTools.Write, ToolArguments.Of(("path", "pancakes.md"), ("content", "x")));
            Assert.True(refused.IsError);
            Assert.Equal("Changing the notebook needs the right to edit the book.", Text(refused));
        }

        using var host = Host(SampleActions.Edit);
        await using var editor = await host.ConnectPersonAsync();
        var content = JsonSerializer.Deserialize(
            Text(await editor.CallAsync(AgentFileTools.Content, ToolArguments.Of(("path", "pancakes.md")))),
            AgentContractsJsonContext.Default.FilesContentAnswer)!;

        var written = await editor.CallAsync(AgentFileTools.Write, ToolArguments.Of(("path", "pancakes.md"), ("content", "# Crepes\n"), ("version", content.Version)));

        var answer = JsonSerializer.Deserialize(Text(written), AgentContractsJsonContext.Default.FilesWriteAnswer)!;
        Assert.False(answer.Conflict);
        Assert.Equal("v2", answer.Version);
        Assert.Equal("# Crepes\n", host.Services.GetRequiredService<SampleWorld>().Notebook()["pancakes.md"].Text);
    }

    [Fact]
    public async Task A_write_against_a_version_the_file_no_longer_is_answers_a_conflict_and_writes_nothing()
    {
        using var host = Host(SampleActions.Edit);
        await using var editor = await host.ConnectPersonAsync();

        var written = await editor.CallAsync(AgentFileTools.Write, ToolArguments.Of(("path", "pancakes.md"), ("content", "x"), ("version", "v7")));

        Assert.True(JsonSerializer.Deserialize(Text(written), AgentContractsJsonContext.Default.FilesWriteAnswer)!.Conflict);
        Assert.StartsWith("# Pancakes", host.Services.GetRequiredService<SampleWorld>().Notebook()["pancakes.md"].Text);
    }

    [Fact]
    public async Task Glob_and_grep_answer_paths_relative_to_the_mount()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();

        var glob = JsonSerializer.Deserialize(
            Text(await person.CallAsync(AgentFileTools.Glob, ToolArguments.Of(("pattern", "*.md")))), AgentContractsJsonContext.Default.FilesGlobAnswer)!;
        var grep = JsonSerializer.Deserialize(
            Text(await person.CallAsync(AgentFileTools.Grep, ToolArguments.Of(("pattern", "milk")))), AgentContractsJsonContext.Default.FilesGrepAnswer)!;

        Assert.Equal(["kitchen.md", "pancakes.md"], glob.Paths.Select(p => p.Path).Order(StringComparer.Ordinal));
        Assert.Equal("kept by the kitchen", glob.Paths.Single(p => p.Path == "kitchen.md").Label);
        Assert.Equal([("pancakes.md", 3), ("shopping/list.txt", 2)], grep.Matches.Select(m => (m.Path, m.Line)).Order());
    }

    [Fact]
    public async Task Changes_answer_every_file_with_its_version_in_pages_and_the_paths_that_went_since_the_cursor()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();

        var first = JsonSerializer.Deserialize(
            Text(await person.CallAsync(AgentFileTools.Changes, ToolArguments.Of(("limit", 2)))), AgentContractsJsonContext.Default.FilesChangesAnswer)!;
        host.Services.GetRequiredService<SampleWorld>().Media["photo.png"] = (FileKinds.Picture, "image/png", [1, 2, 3]);
        var rest = JsonSerializer.Deserialize(
            Text(await person.CallAsync(AgentFileTools.Changes, ToolArguments.Of(("since", first.Cursor), ("limit", 5)))), AgentContractsJsonContext.Default.FilesChangesAnswer)!;

        Assert.True(first.More);
        Assert.Equal(["kitchen.md", "pancakes.md"], first.Changed.Select(c => c.Path));
        Assert.False(rest.More);
        Assert.Equal(["photo.png", "shopping/list.txt"], rest.Changed.Select(c => c.Path));
        Assert.Equal("v1", first.Changed[0].Version);
        Assert.Equal((FileKinds.Picture, "2026-11-20", "Girona"), (rest.Changed[0].Kind, rest.Changed[0].Day, rest.Changed[0].Place));

        var done = JsonSerializer.Deserialize(
            Text(await person.CallAsync(AgentFileTools.Changes, ToolArguments.Of(("since", rest.Cursor)))), AgentContractsJsonContext.Default.FilesChangesAnswer)!;
        host.Services.GetRequiredService<SampleWorld>().Media.Remove("photo.png");
        var gone = JsonSerializer.Deserialize(
            Text(await person.CallAsync(AgentFileTools.Changes, ToolArguments.Of(("since", done.Cursor)))), AgentContractsJsonContext.Default.FilesChangesAnswer)!;
        Assert.Equal(["photo.png"], gone.Removed);
    }

    [Theory]
    [InlineData("/conversation/files")]
    [InlineData("/skills")]
    [InlineData("/")]
    [InlineData("notebook")]
    [InlineData("/note/")]
    [InlineData("/a/../b")]
    public void A_mount_the_harness_keeps_or_that_is_not_a_plain_path_is_refused(string mount)
    {
        var options = new AgentMcpOptions();

        Assert.Throws<InvalidOperationException>(() => options.AddAgentFiles<SampleFiles>(mount, writable: false));
    }

    [Fact]
    public void An_agent_mounts_its_files_once()
    {
        var options = new AgentMcpOptions().AddAgentFiles<SampleFiles>("/notebook", writable: false);

        var twice = Assert.Throws<InvalidOperationException>(() => options.AddAgentFiles<SampleFiles>("/other", writable: false));
        Assert.Contains("/notebook", twice.Message);
    }
}
