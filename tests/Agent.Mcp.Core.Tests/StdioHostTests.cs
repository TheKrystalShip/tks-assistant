using System.IO.Pipelines;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp.Core.Tests;

public sealed class StdioHostTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromMinutes(2));
    private readonly Pipe _toServer = new();
    private readonly Pipe _toClient = new();
    private McpServer? _server;
    private McpClient? _client;
    private Task? _serving;

    private async ValueTask StartAsync(IToolCaller owner, AgentToolSet? tools = null)
    {
        var host = new LocalToolHost(tools ?? new AgentToolSet { Json = NotesJsonContext.Default }.AddGeneratedTools(), owner);
        var services = new ServiceCollection().AddSingleton<IToolHost>(host).BuildServiceProvider();

        var options = new McpServerOptions { ToolCollection = [.. host.Tools] };
        _server = McpServer.Create(
            new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()), options, serviceProvider: services);
        _serving = _server.RunAsync(_stop.Token);
        _client = await McpClient.CreateAsync(
            new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream()), cancellationToken: _stop.Token);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _stop.Cancel();
        if (_client is not null)
            await _client.DisposeAsync();
        if (_server is not null)
            await _server.DisposeAsync();
        try
        {
            if (_serving is not null)
                await _serving;
        }
        catch (OperationCanceledException)
        {
        }
        _stop.Dispose();
    }

    [Fact]
    public async Task A_tool_declared_through_the_generator_answers_the_local_owner()
    {
        await StartAsync(new LocalOwner("owner"));

        var result = await _client!.CallToolAsync(
            "who_am_i", new Dictionary<string, object?> { ["greeting"] = "Hello" }, cancellationToken: _stop.Token);

        Assert.NotEqual(true, result.IsError);
        var greeting = JsonSerializer.Deserialize(result.StructuredContent!.Value, NotesJsonContext.Default.Greeting)!;
        Assert.Equal("Hello, owner", greeting.Text);
        Assert.Equal("owner", greeting.Subject);
    }

    // Storage that says back what it was asked.
    private sealed class Echo : IAgentFiles
    {
        public ValueTask<FilesReadAnswer> ReadAsync(FilesReadRequest request, ToolContext context) =>
            ValueTask.FromResult(new FilesReadAnswer { TotalLines = 1, Lines = [new FileLine { Number = 1, Text = request.Path }] });

        public ValueTask<FilesContentAnswer> ContentAsync(FilesContentRequest request, ToolContext context) => throw new NotSupportedException();

        public ValueTask<FilesWriteAnswer> WriteAsync(FilesWriteRequest request, ToolContext context) => throw new NotSupportedException();

        public ValueTask<FilesGlobAnswer> GlobAsync(FilesGlobRequest request, ToolContext context) => throw new NotSupportedException();

        public ValueTask<FilesGrepAnswer> GrepAsync(FilesGrepRequest request, ToolContext context) => throw new NotSupportedException();
    }

    [Fact]
    public async Task An_agents_files_are_served_by_the_hidden_storage_tools()
    {
        await StartAsync(new LocalOwner("owner"), new AgentToolSet { Json = NotesJsonContext.Default }.AddAgentFiles(new Echo()));

        var tools = await _client!.ListToolsAsync(cancellationToken: _stop.Token);
        var read = await _client.CallToolAsync(AgentFileTools.Read, new Dictionary<string, object?> { ["path"] = "a.txt" }, cancellationToken: _stop.Token);

        Assert.Equal(AgentFileTools.All.Order(StringComparer.Ordinal), tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, t => Assert.True(JsonSerializer.Deserialize(t.ProtocolTool.Meta![McpKeys.Tool]!, AgentMcpCoreJsonContext.Default.ToolSettings)!.Hidden));
        Assert.Equal("a.txt", JsonSerializer.Deserialize(read.StructuredContent!.Value, AgentMcpCoreJsonContext.Default.FilesReadAnswer)!.Lines!.Single().Text);
    }

    [Fact]
    public async Task The_tools_list_carries_the_declarations_with_their_schemas()
    {
        await StartAsync(new LocalOwner("owner"));

        var tools = await _client!.ListToolsAsync(cancellationToken: _stop.Token);

        Assert.Equal(["admin_only", "ask_first", "who_am_i"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        var who = Assert.Single(tools, t => t.Name == "who_am_i");
        Assert.Equal("Greets the caller by their subject.", who.Description);
        Assert.Contains("greeting", who.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task The_local_owner_holds_every_action()
    {
        await StartAsync(new LocalOwner("owner"));

        var result = await _client!.CallToolAsync(
            "admin_only", new Dictionary<string, object?> { ["name"] = "Ana" }, cancellationToken: _stop.Token);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal("Done for Ana.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task A_caller_that_lacks_an_action_is_refused_in_the_result()
    {
        await StartAsync(new Reader());

        var result = await _client!.CallToolAsync(
            "admin_only", new Dictionary<string, object?> { ["name"] = "Ana" }, cancellationToken: _stop.Token);

        Assert.True(result.IsError);
        Assert.Equal("This needs the admin action.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task A_missing_argument_is_named_to_the_caller()
    {
        await StartAsync(new LocalOwner("owner"));

        var result = await _client!.CallToolAsync("who_am_i", new Dictionary<string, object?>(), cancellationToken: _stop.Token);

        Assert.True(result.IsError);
        Assert.StartsWith("The argument 'greeting' is required.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task A_host_that_keeps_no_state_ends_an_ask_with_a_refusal()
    {
        await StartAsync(new LocalOwner("owner"));

        var result = await _client!.CallToolAsync(
            "ask_first", new Dictionary<string, object?> { ["name"] = "Ana" }, cancellationToken: _stop.Token);

        Assert.True(result.IsError);
        Assert.EndsWith("so nothing was done.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public void The_core_names_no_web_host_and_no_person_session()
    {
        var referenced = typeof(IToolHost).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(referenced, name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        Assert.DoesNotContain("TheKrystalShip.Auth.Sessions", referenced);
    }

    private sealed class Reader : IToolCaller
    {
        public string Subject => "reader";

        public bool Holds(string action) => false;
    }
}
