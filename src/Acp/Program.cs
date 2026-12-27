using TheKrystalShip.Acp;
using TheKrystalShip.Assistant.Front.Harness;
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

using var http = LocalAddress.Client(given.GetValueOrDefault("--harness", "unix:/run/tks-assistant/harness.sock"), Timeout.InfiniteTimeSpan);
using var stopping = new CancellationTokenSource();
var harness = new PersonHarness(new HarnessClient(http), agent, person, given.GetValueOrDefault("--name", person));
var client = new Connection(new LineLink(Console.OpenStandardInput(), Console.OpenStandardOutput()));
var served = new AcpAgent(harness, client, agent, Directory.GetCurrentDirectory(), stopping.Token);

var following = served.FollowAsync();
await client.ReadAsync(served, stopping.Token);

// The client went away. The work of its sessions goes on at the harness.
await stopping.CancelAsync();
try
{
    await following;
}
catch (OperationCanceledException)
{
}

return 0;
