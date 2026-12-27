using System.Net.WebSockets;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;

const string Usage =
    """
    tks-acp: an assistant of the harness, for a client of the Agent Client Protocol (version 2) on standard input and output.

      tks-acp --agent <id> --person <subject> [--name <name>] [--harness <address>]

      --agent     the agent of the harness that answers
      --person    the person who writes, by the subject the harness knows them by
      --name      what the person is called (default: the subject)
      --harness   http://host:port or unix:/path (default: unix:/run/tks-assistant/harness.sock)
    """;

var given = new Dictionary<string, string>();
for (var i = 0; i + 1 < args.Length; i += 2)
    given[args[i]] = args[i + 1];
if (args.Length % 2 != 0
    || given.Keys.Except(["--agent", "--person", "--name", "--harness"]).Any()
    || !given.TryGetValue("--agent", out var agent) || !given.TryGetValue("--person", out var person))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var address = given.GetValueOrDefault("--harness", "unix:/run/tks-assistant/harness.sock");
using var http = LocalAddress.Client(address, Timeout.InfiniteTimeSpan);
using var stopping = new CancellationTokenSource();
var ended = false;
try
{
    using var harness = new AcpSocket(await AcpSocket.ConnectAsync(http, agent, stopping.Token));
    await harness.OpenAsync(
        new AcpOpening
        {
            Subject = person,
            DisplayName = given.GetValueOrDefault("--name", person),
            TimeZone = TimeZoneInfo.Local.Id,
            Source = "an ACP client",
            Folder = Directory.GetCurrentDirectory(),
            // Whoever may open the harness's socket runs the host's assistant.
            MayPickModel = true,
        },
        stopping.Token);

    var asking = Task.Run(AskAsync);
    await using var output = Console.OpenStandardOutput();
    while (await harness.ReadAsync(stopping.Token) is { } message)
    {
        // One write a message, so a line is never cut in two.
        await output.WriteAsync((byte[])[.. message, (byte)'\n']);
        await output.FlushAsync();
    }

    // The client goes away first: the work of its sessions goes on at the harness.
    if (ended)
    {
        await asking;
        return 0;
    }

    Console.Error.WriteLine("tks-acp: the harness ended the connection.");
    return 1;

    async Task AskAsync()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8);
        while (await input.ReadLineAsync() is { } line)
            await harness.SendAsync(System.Text.Encoding.UTF8.GetBytes(line), stopping.Token);
        ended = true;
        await harness.CloseAsync(stopping.Token);
    }
}
catch (WebSocketException ex) when (!ended)
{
    Console.Error.WriteLine($"tks-acp: the harness at {address} cannot be used: {ex.Message}");
    return 1;
}
catch (Exception ex) when (ex is WebSocketException or IOException)
{
    return 0;
}
