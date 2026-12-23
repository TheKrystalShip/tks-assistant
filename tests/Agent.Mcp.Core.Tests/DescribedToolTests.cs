using System.IO.Pipelines;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TheKrystalShip.Agent.Mcp.Core.Tests;

/// <summary>
/// A tool made from values when the server starts: what it serves, what it reads of a call, and what stops the start. It is
/// called through a server, as a generated tool is in <see cref="StdioHostTests"/>.
/// </summary>
public sealed class DescribedToolTests
{
    private static readonly ToolArgument[] Cut =
    [
        new() { Name = "file", Description = "The file's id.", Required = true },
        new() { Name = "gives", Description = "One file or each.", Choices = ["one", "each"] },
        new() { Name = "seconds", Description = "How long.", Kind = ToolArgumentKind.Number },
        new() { Name = "quietly", Description = "Whether to say nothing.", Kind = ToolArgumentKind.YesNo },
        new() { Name = "others", Description = "More files, in order.", Kind = ToolArgumentKind.Texts },
    ];

    private static AgentToolDeclaration Declared(string name = "cut", string words = "Cuts a file.", string? title = null) =>
        new() { Name = name, Description = words, Class = ToolClass.Write, Title = title };

    /// <summary>Answers with what it read.</summary>
    private sealed class Echo(AgentJson json, AgentToolDeclaration declaration, IReadOnlyList<ToolArgument> arguments, Func<SentArguments, string>? say = null)
        : DescribedTool(json, declaration, arguments)
    {
        protected override ValueTask<ToolOutcome> RunAsync(SentArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text(
            say?.Invoke(args) ?? $"{args.Text("file")}|{args.Text("gives")}|{args.Number("seconds")}|{args.YesNo("quietly")}|{string.Join("+", args.Texts("others"))}|{args.Sent.Count}"));
    }

    private static AgentTool Make(AgentToolDeclaration declaration, params ToolArgument[] arguments) =>
        new Echo(new AgentJson(NotesJsonContext.Default), declaration, arguments);

    // One server over the tools, one client, one use of it.
    private static async Task<T> ServedAsync<T>(AgentToolSet set, Func<McpClient, Task<T>> use)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var (toServer, toClient) = (new Pipe(), new Pipe());
        var host = new LocalToolHost(set, new LocalOwner("owner"));
        await using var services = new ServiceCollection().AddSingleton<IToolHost>(host).BuildServiceProvider();
        await using var server = McpServer.Create(
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), new McpServerOptions { ToolCollection = [.. host.Tools] }, serviceProvider: services);
        var serving = server.RunAsync(stop.Token);
        T used;
        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), cancellationToken: stop.Token))
            used = await use(client);
        await stop.CancelAsync();
        await serving.ContinueWith(_ => { }, TaskScheduler.Default);
        return used;
    }

    private static AgentToolSet Set(Func<SentArguments, string>? say = null) =>
        new AgentToolSet { Json = NotesJsonContext.Default }.AddTool(json => new Echo(json, Declared(title: "Cut {file}"), Cut, say));

    private static Task<CallToolResult> CallAsync(Dictionary<string, object?> arguments, Func<SentArguments, string>? say = null) =>
        ServedAsync(Set(say), client => client.CallToolAsync("cut", arguments).AsTask());

    private static string TextOf(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    [Fact]
    public async Task It_is_listed_with_its_words_its_class_and_a_schema_in_the_order_described()
    {
        var tool = Assert.Single(await ServedAsync(Set(), client => client.ListToolsAsync().AsTask()));

        Assert.Equal("Cuts a file.", tool.Description);
        Assert.True(tool.ProtocolTool.Annotations!.DestructiveHint);
        Assert.Equal("Cut {file}", JsonSerializer.Deserialize(tool.ProtocolTool.Meta![McpKeys.Tool], AgentMcpCoreJsonContext.Default.ToolSettings)!.CallTitle);
        Assert.Equal(
            """{"type":"object","properties":{"file":{"description":"The file's id.","type":"string"},"gives":{"description":"One file or each.","type":"string","enum":["one","each"]},"seconds":{"description":"How long.","type":"number"},"quietly":{"description":"Whether to say nothing.","type":"boolean"},"others":{"description":"More files, in order.","type":"array","items":{"type":"string"}}},"required":["file"]}""".Replace("'", "\\u0027"),
            tool.JsonSchema.GetRawText());
    }

    [Fact]
    public async Task It_reads_each_kind_and_what_is_left_out_or_null_is_nothing()
    {
        Assert.Equal("f1|each|1.5|True|f2+f3|5", TextOf(await CallAsync(new() { ["file"] = "f1", ["gives"] = "each", ["seconds"] = 1.5, ["quietly"] = true, ["others"] = new[] { "f2", "f3" } })));
        Assert.Equal("f1|||||1", TextOf(await CallAsync(new() { ["file"] = "f1", ["gives"] = null })));
    }

    [Fact]
    public async Task It_reads_what_a_model_writes_nearly_right()
    {
        var read = await CallAsync(new() { ["file"] = 7, ["GIVES"] = "Each", ["seconds"] = "2.5", ["quietly"] = "true", ["others"] = "f2", ["loud"] = "what" });

        Assert.Equal("7|each|2.5|True|f2|5", TextOf(read));
    }

    [Theory]
    [InlineData("gives", "both", "'gives' takes one of: one, each. You sent: \"both\"")]
    [InlineData("seconds", "long", "'seconds' takes a number. You sent: \"long\"")]
    [InlineData("quietly", "maybe", "'quietly' takes true or false.")]
    public async Task A_value_it_does_not_take_is_answered_with_what_it_takes(string name, string value, string said)
    {
        var result = await CallAsync(new() { ["file"] = "f1", [name] = value });

        Assert.True(result.IsError);
        Assert.Contains(said, TextOf(result));
    }

    [Fact]
    public async Task A_missing_argument_is_answered_naming_it()
    {
        var result = await CallAsync(new() { ["gives"] = "one" });

        Assert.True(result.IsError);
        Assert.Contains("The argument 'file' is required", TextOf(result));
    }

    [Fact]
    public async Task Asking_for_an_argument_nobody_described_is_the_products_fault_and_never_a_silent_nothing()
    {
        Assert.Equal("cut could not finish.", TextOf(await CallAsync(new() { ["file"] = "f1" }, args => args.Text("fiel") ?? "nothing")));
        Assert.Equal("cut could not finish.", TextOf(await CallAsync(new() { ["file"] = "f1" }, args => args.Number("file")?.ToString() ?? "nothing")));
    }

    [Theory]
    [InlineData("Cut")]
    [InlineData("cut-it")]
    [InlineData("1cut")]
    [InlineData("")]
    public void A_name_the_model_cannot_call_stops_the_start(string name) =>
        Assert.Contains("must be named in lowercase letters", Assert.Throws<InvalidOperationException>(() => Make(Declared(name))).Message);

    [Fact]
    public void What_the_build_refuses_of_a_declared_tool_stops_the_start()
    {
        static string Why(Func<AgentTool> make) => Assert.Throws<InvalidOperationException>(make).Message;
        var file = new ToolArgument { Name = "file", Description = "The file." };

        Assert.Contains("has no description", Why(() => Make(Declared(words: " "))));
        Assert.Contains("the harness reserves", Why(() => Make(Declared("monitor"))));
        Assert.Contains("names 'fiel'", Why(() => Make(Declared(title: "Cut {fiel}"), file)));
        Assert.Contains("'file' with no description", Why(() => Make(Declared(), file with { Description = "" })));
        Assert.Contains("two arguments of one name", Why(() => Make(Declared(), file, file with { Name = "File".ToLowerInvariant() })));
        Assert.Contains("'The file'", Why(() => Make(Declared(), file with { Name = "The file" })));
        Assert.Contains("choices that is no text", Why(() => Make(Declared(), file with { Kind = ToolArgumentKind.Number, Choices = ["1"] })));
        Assert.Contains("a choice twice", Why(() => Make(Declared(), file with { Choices = ["a", "A"] })));
        Assert.Contains("of no kind there is", Why(() => Make(Declared(), file with { Kind = (ToolArgumentKind)99 })));
    }

    [Fact]
    public void A_name_a_generated_tool_has_stops_the_start()
    {
        var set = new AgentToolSet { Json = NotesJsonContext.Default }.AddGeneratedTools();
        set.AddTool(json => new Echo(json, Declared("who_am_i"), Cut));

        Assert.Contains("'who_am_i' is declared twice", Assert.Throws<InvalidOperationException>(() => new LocalToolHost((AgentToolSet)set, new LocalOwner("owner"))).Message);
    }

    [Fact]
    public void Every_kind_there_is_has_a_schema_and_a_reading()
    {
        foreach (var kind in Enum.GetValues<ToolArgumentKind>())
        {
            var argument = new ToolArgument { Name = "it", Description = "It.", Kind = kind };
            Assert.True(Make(Declared(), argument).ProtocolTool.InputSchema.GetProperty("properties").GetProperty("it").TryGetProperty("type", out _));
            // An object is a value of no kind, so each says what it takes.
            using var sent = JsonDocument.Parse("""{"it":{}}""");
            Assert.Contains("'it' takes ", Assert.Throws<ToolRefusal>(() => SentArguments.Read([argument], sent.RootElement)).Message);
        }
    }
}
