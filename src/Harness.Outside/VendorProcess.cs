using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Outside.Vendors;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Outside;

/// <summary>The vendor refused a request, or a turn of its failed.</summary>
internal sealed class VendorException(VendorError error) : Exception(error.Message ?? "It gave no reason.")
{
    public VendorException(int code, string message) : this(new VendorError(code, message))
    {
    }

    public VendorError Error { get; } = error;

    public int Code => Error.Code;
}

/// <summary>The vendor's program ended, or could not be started.</summary>
internal sealed class VendorGoneException(string message) : Exception(message);

/// <summary>The vendor's server is not reached from this computer.</summary>
internal sealed class VendorUnreachableException() : Exception("Its server is not reached.");

/// <summary>What a running program is reached by: a line to it, its next line, and its end.</summary>
internal interface IVendorLine : IAsyncDisposable
{
    Task SendAsync(byte[] message, CancellationToken cancellationToken);

    /// <summary>Its next message; null once it has ended.</summary>
    Task<byte[]?> NextAsync(CancellationToken cancellationToken);
}

/// <summary>Starts the vendor's program, and looks whether its server is reached.</summary>
internal interface IVendorStarter
{
    IVendorLine Start(VendorProgram program);

    /// <summary>Runs it to its end, and gives its exit code.</summary>
    Task<int> RunAsync(VendorProgram program, CancellationToken cancellationToken);

    /// <summary>Whether <paramref name="server"/> is reached from here. The program does not say: without a connection it tries again and again, silently.</summary>
    Task<bool> ReachesAsync(string server, CancellationToken cancellationToken);
}

/// <summary>
/// The vendor's program: started when it is first needed, kept from then on for every conversation, and started again when it has
/// ended. What it tells of a session goes to who asked for it (<see cref="Follow"/>).
/// </summary>
internal sealed class VendorProcess(IVendor vendor, IVendorStarter starter, IOptions<OutsideOptions> options, HarnessState state, ILogger<VendorProcess> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _starting = new(1, 1);
    private readonly ConcurrentDictionary<string, Action<AcpMessage?>> _followers = new(StringComparer.Ordinal);
    private Running? _running;

    // Above every id the client library gives by itself.
    private long _lastId = 1_000_000;

    /// <summary>One run of the program. <c>Gone</c> is cancelled when it ends.</summary>
    private sealed record Running(IVendorLine Line, AcpClient Client, CancellationTokenSource Gone, int Number)
    {
        public bool SignedIn { get; set; }
    }

    private int _runs;

    /// <summary>The folder its sessions stand in, which is empty.</summary>
    public string Folder => Directory.CreateDirectory(Path.Combine(state.Directory, "outside", vendor.Id)).FullName;

    private string Home => Directory.CreateDirectory(options.Value.Home is { Length: > 0 } named ? named : Path.Combine(state.Directory, "outside", vendor.Id + ".home")).FullName;

    /// <summary>Which run of the program it is: a session opened in an earlier one has to be taken up again. 0 before the first.</summary>
    public int Run => _running is { Gone.IsCancellationRequested: false } running ? running.Number : 0;

    /// <summary>Starts the program if it does not run, and finds out whether somebody is signed in to it.</summary>
    /// <exception cref="VendorException">Nobody is, with the code of the protocol for it.</exception>
    /// <exception cref="VendorGoneException">It does not start.</exception>
    public async Task ReadyAsync(CancellationToken cancellationToken)
    {
        var running = await RunningAsync(cancellationToken);
        // Asked again each time while nobody is, since they may have signed in meanwhile. A session would be opened all the same.
        if (!running.SignedIn && (await AccountAsync(cancellationToken)).State == "unauthenticated")
            throw new VendorException(-32000, "Nobody is signed in.");
        running.SignedIn = true;
    }

    /// <summary>Who is signed in. A vendor that does not say answers with nothing, and its first turn will say.</summary>
    public async Task<AuthStatus> AccountAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await AskAsync("auth/status", new AcpNothing(), VendorJson.Default.AcpCallAcpNothing, VendorJson.Default.AnswerOfAuthStatus, cancellationToken);
        }
        catch (VendorException refused) when (refused.Code == -32601)
        {
            return new AuthStatus(null);
        }
    }

    /// <summary>Whether the vendor's server is reached from here.</summary>
    public Task<bool> ReachesAsync(CancellationToken cancellationToken) => starter.ReachesAsync(vendor.Server, cancellationToken);

    /// <summary>What the vendor is asked from now on, it is asked to say again who is signed in.</summary>
    public void SignedOut()
    {
        if (_running is { } running)
            running.SignedIn = false;
    }

    /// <summary>Opens a session, or takes one up, with what is set in it.</summary>
    public async Task<SessionOpened> OpenAsync(SessionWish wish, CancellationToken cancellationToken)
    {
        // They stand in one place for all its sessions, where those of a conversation have to stay.
        if (!wish.Aside)
            Instruct(wish.Instructions);
        var opened = await AskAsync(id => vendor.Open(id, wish), VendorJson.Default.AnswerOfSessionOpened, cancellationToken);
        if (vendor.Protocol > 1 || (wish.Session ?? opened.SessionId) is not { } session)
            return opened;
        // Version 1 takes no settings along. One it does not have now, with the model that answers, is passed over as in version 2.
        foreach (var set in wish.Options)
        {
            if (opened.ConfigOptions?.FirstOrDefault(o => o.Key == set.ConfigId) is not { } there || there.CurrentValue == set.Value || there.Options?.Any(c => c.Value == set.Value) == false)
                continue;
            try
            {
                var changed = await AskAsync(
                    "session/set_config_option", new OptionChange(session, set.ConfigId, set.Value), VendorJson.Default.AcpCallOptionChange, VendorJson.Default.AnswerOfSessionOpened, cancellationToken);
                opened = opened with { ConfigOptions = changed.ConfigOptions ?? opened.ConfigOptions };
            }
            catch (VendorException refused)
            {
                logger.LogWarning("{Vendor} did not take {Option}={Value}: {Reason}", vendor.Name, set.ConfigId, set.Value, refused.Message);
            }
        }

        return opened;
    }

    /// <summary>A message goes to a session that is open: another one may have had other instructions meanwhile.</summary>
    public void Instruct(string instructions)
    {
        try
        {
            vendor.Instruct(Home, instructions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "{Vendor} was not given its instructions", vendor.Name);
            throw new VendorException(0, "Its instructions could not be written.");
        }
    }

    /// <summary>Has it delete its copy of a session.</summary>
    /// <exception cref="VendorException">It did not.</exception>
    public async Task DeleteAsync(string session, CancellationToken cancellationToken)
    {
        if (vendor.Forget(session) is not { } arguments)
        {
            await AskAsync("session/delete", new OfSession(session), VendorJson.Default.AcpCallOfSession, VendorJson.Default.AnswerOfAnyResult, cancellationToken);
            return;
        }

        var program = vendor.Start(options.Value, Home);
        try
        {
            if (await starter.RunAsync(program with { Arguments = [.. options.Value.Arguments, .. arguments] }, cancellationToken) is not 0 and var code)
                throw new VendorException(0, $"It ended with code {code}.");
            vendor.Forgotten(Home, session);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new VendorException(0, ex.Message);
        }
    }

    /// <summary>Asks the program, and waits for its answer.</summary>
    public Task<TResult> AskAsync<TParams, TResult>(
        string method, TParams parameters, JsonTypeInfo<AcpCall<TParams>> call, JsonTypeInfo<AnswerOf<TResult>> answer, CancellationToken cancellationToken) =>
        AskAsync(id => JsonSerializer.SerializeToUtf8Bytes(new AcpCall<TParams>(method, parameters) { Id = id }, call), answer, cancellationToken);

    /// <summary>The same for a request the vendor writes by itself.</summary>
    public async Task<TResult> AskAsync<TResult>(Func<long, byte[]> request, JsonTypeInfo<AnswerOf<TResult>> answer, CancellationToken cancellationToken)
    {
        var running = await RunningAsync(cancellationToken);
        var id = Interlocked.Increment(ref _lastId);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, running.Gone.Token);
        byte[] said;
        try
        {
            said = await running.Client.AskRawAsync(request(id), id, either.Token);
        }
        catch (Exception ex) when (ex is IOException or AcpRefusedException or ObjectDisposedException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new VendorGoneException("The program ended before it answered.");
        }

        var read = JsonSerializer.Deserialize(said, answer)!;
        return read.Error is { } error ? throw new VendorException(error) : read.Result!;
    }

    /// <summary>Tells the program something it does not answer. One that has ended is told nothing.</summary>
    public async Task TellAsync<TParams>(string method, TParams parameters, JsonTypeInfo<AcpCall<TParams>> call)
    {
        if (_running is not { Gone.IsCancellationRequested: false } running)
            return;
        try
        {
            await running.Client.NotifyAsync(method, parameters, call, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Gives <paramref name="told"/> every update of the session until the answer is disposed, and null when the program ends.</summary>
    public IDisposable Follow(string session, Action<AcpMessage?> told)
    {
        _followers[session] = told;
        return new Followed(() => _followers.TryRemove(new KeyValuePair<string, Action<AcpMessage?>>(session, told)));
    }

    private sealed class Followed(Action over) : IDisposable
    {
        public void Dispose() => over();
    }

    /// <summary>Ends the program: it did not come to rest when it was asked to. What is asked next starts it again.</summary>
    public async Task EndAsync()
    {
        if (Interlocked.Exchange(ref _running, null) is { } running)
            await running.Line.DisposeAsync();
    }

    public async ValueTask DisposeAsync() => await EndAsync();

    private async Task<Running> RunningAsync(CancellationToken cancellationToken)
    {
        if (_running is { Gone.IsCancellationRequested: false } there)
            return there;
        await _starting.WaitAsync(cancellationToken);
        try
        {
            if (_running is { Gone.IsCancellationRequested: false } meanwhile)
                return meanwhile;
            IVendorLine line;
            try
            {
                vendor.Prepare(Home, Folder);
                line = starter.Start(vendor.Start(options.Value, Home));
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning(ex, "{Vendor} does not start", vendor.Name);
                throw new VendorGoneException("Its program does not start.");
            }

            var client = new AcpClient(line.SendAsync, line.NextAsync);
            var running = new Running(line, client, new CancellationTokenSource(), ++_runs);
            _ = ReadAsync(running);
            try
            {
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, running.Gone.Token);
                patience.CancelAfter(TimeSpan.FromSeconds(30));
                if (vendor.Protocol > 1)
                {
                    await client.HelloAsync("tks-assistant", patience.Token);
                }
                else
                {
                    var hello = new AcpCall<HelloOne>("initialize", new HelloOne(1, new AcpProgram("tks-assistant", "1"), new AcpNothing())) { Id = 1 };
                    await client.AskRawAsync(JsonSerializer.SerializeToUtf8Bytes(hello, VendorJson.Default.AcpCallHelloOne), 1, patience.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or AcpRefusedException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                await line.DisposeAsync();
                logger.LogWarning(ex, "{Vendor} did not take the protocol", vendor.Name);
                throw new VendorGoneException("Its program does not answer.");
            }

            logger.LogInformation("{Vendor} is running", vendor.Name);
            return _running = running;
        }
        finally
        {
            _starting.Release();
        }
    }

    private async Task ReadAsync(Running running)
    {
        try
        {
            await running.Client.ReadAsync(message => TakeAsync(running, message), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "What {Vendor} says cannot be read", vendor.Name);
        }
        finally
        {
            await running.Gone.CancelAsync();
            await running.Line.DisposeAsync();
            logger.LogInformation("{Vendor} has ended", vendor.Name);
            foreach (var follower in _followers.Values)
                follower(null);
        }
    }

    private async Task TakeAsync(Running running, AcpMessage message)
    {
        if (message is { Method: "session/update", Id: null })
        {
            if (message.Params(VendorJson.Default.AcpCallUpdateHead).SessionId is { } session && _followers.TryGetValue(session, out var told))
                told(message);
            return;
        }

        if (message.Id is not { } id)
            return;
        // Our own tools ask for no permission of the vendor's, so what it asks for can only be something else.
        if (message.Method == "session/request_permission")
        {
            logger.LogWarning("{Vendor} asked for a permission, and was refused", vendor.Name);
            var no = message.Params(VendorJson.Default.AcpCallPermissionWanted).Options?.FirstOrDefault(o => o.Kind is "reject_once" or "reject_always");
            await running.Client.AnswerAsync(
                id, new PermissionGiven(no is null ? new PermissionOutcome("cancelled") : new PermissionOutcome("selected", no.OptionId)),
                VendorJson.Default.AcpAnswerPermissionGiven, CancellationToken.None);
            return;
        }

        await running.Line.SendAsync(
            JsonSerializer.SerializeToUtf8Bytes(new AcpAnswer<AcpNothing>(id, null, new AcpError(-32601, "Method not found")), VendorJson.Default.AcpAnswerAcpNothing),
            CancellationToken.None);
    }
}

/// <summary>A program of this computer, spoken to over its standard input and output.</summary>
internal sealed class ProgramStarter(ILogger<ProgramStarter> logger) : IVendorStarter
{
    public async Task<bool> ReachesAsync(string server, CancellationToken cancellationToken)
    {
        // Behind a proxy nothing is reached directly, and the program goes by it.
        if (Environment.GetEnvironmentVariable("HTTPS_PROXY") is { Length: > 0 })
            return true;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(server, 443, patience.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<int> RunAsync(VendorProgram program, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program.File, program.Arguments)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false,
        };
        foreach (var (name, value) in program.Environment)
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        // Read so that it is never held up by what it writes.
        var said = Task.WhenAll(process.StandardOutput.ReadToEndAsync(cancellationToken), process.StandardError.ReadToEndAsync(cancellationToken));
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await said;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return process.ExitCode;
    }

    public IVendorLine Start(VendorProgram program)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var start = new ProcessStartInfo(program.File)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        foreach (var argument in program.Arguments)
            start.ArgumentList.Add(argument);
        foreach (var (name, value) in program.Environment)
            start.Environment[name] = value;
        return new Line(Process.Start(start)!, logger);
    }

    private sealed class Line : IVendorLine
    {
        private readonly Process _process;
        private readonly SemaphoreSlim _sending = new(1, 1);
        private int _over;

        public Line(Process process, ILogger logger)
        {
            _process = process;
            process.ErrorDataReceived += (_, said) =>
            {
                if (!string.IsNullOrWhiteSpace(said.Data))
                    logger.LogDebug("{Line}", said.Data);
            };
            process.BeginErrorReadLine();
        }

        public async Task SendAsync(byte[] message, CancellationToken cancellationToken)
        {
            await _sending.WaitAsync(cancellationToken);
            try
            {
                var input = _process.StandardInput.BaseStream;
                await input.WriteAsync(message, CancellationToken.None);
                await input.WriteAsync("\n"u8.ToArray(), CancellationToken.None);
                await input.FlushAsync(CancellationToken.None);
            }
            finally
            {
                _sending.Release();
            }
        }

        public async Task<byte[]?> NextAsync(CancellationToken cancellationToken)
        {
            while (await _process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
                if (line.Length > 0)
                    return Encoding.UTF8.GetBytes(line);
            return null;
        }

        // Its input closes, which ends it and what it started. One that stays is ended.
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _over, 1) == 1)
                return;
            try
            {
                _process.StandardInput.Close();
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _process.WaitForExitAsync(patience.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                }
                catch (Exception gone) when (gone is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }
        }
    }
}
