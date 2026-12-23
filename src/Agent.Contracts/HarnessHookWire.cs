namespace TheKrystalShip.Agent.Contracts;

/// <summary>Where a hook comes from: <see cref="HookInfo.Source"/>.</summary>
public static class HookSources
{
    /// <summary>The harness's own.</summary>
    public const string Assistant = "assistant";

    /// <summary>Written by an operator of the host.</summary>
    public const string Operator = "operator";
}

/// <summary>What a hook an operator writes does with a call: <see cref="HookWrite.Does"/>.</summary>
public static class HookActions
{
    /// <summary>Before the call: holds it back once, so that the model reads the text and decides again.</summary>
    public const string Hold = "hold";

    /// <summary>Before the call: it does not run.</summary>
    public const string Refuse = "refuse";

    /// <summary>After the call: the text stands under its result.</summary>
    public const string Note = "note";

    /// <summary>
    /// At the point the hook names: runs a script, which decides. Only on a host that runs them (<see cref="HookList.Scripts"/>).
    /// </summary>
    public const string Script = "script";

    public static IReadOnlyList<string> All { get; } = [Hold, Refuse, Note, Script];
}

/// <summary>One of an agent's hooks: what runs at a fixed point of its turns, whatever the model does.</summary>
public sealed record HookInfo
{
    /// <summary>The hook's stable name, which its routes take.</summary>
    public string Name { get; set; } = "";

    /// <summary>The hook as a person reads it, a short line.</summary>
    public string Title { get; set; } = "";

    /// <summary>What it does, a sentence; empty on an operator's hook, whose <see cref="Text"/> says it.</summary>
    public string Description { get; set; } = "";

    /// <summary>One of <see cref="HookSources"/>.</summary>
    public string Source { get; set; } = HookSources.Assistant;

    /// <summary>Where it runs: <c>before-call</c>, <c>after-call</c> or <c>before-end</c>.</summary>
    public string Point { get; set; } = "";

    /// <summary>Whether it runs.</summary>
    public bool On { get; set; }

    /// <summary>The subject of the operator who switched or wrote it last; absent while it stands at the host's default.</summary>
    public string? By { get; set; }

    /// <summary>When that was; absent while it stands at the host's default.</summary>
    public DateTimeOffset? At { get; set; }

    /// <summary>On an operator's hook, one of <see cref="HookActions"/>.</summary>
    public string? Does { get; set; }

    /// <summary>On an operator's hook, the tools it is for, by the names the model calls.</summary>
    public IReadOnlyList<string>? Tools { get; set; }

    /// <summary>On an operator's hook without a script, what the model is told, before the harness's words around it.</summary>
    public string? Text { get; set; }

    /// <summary>On an operator's script, its text as it stands in its file; absent when the file is not there.</summary>
    public string? Script { get; set; }

    /// <summary>On an operator's script, how long one run may take before the hook counts as broken.</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>How it broke last, while it has not run since; absent on a hook that works.</summary>
    public HookBreak? Broken { get; set; }
}

/// <summary>A hook that broke and stopped a turn.</summary>
public sealed record HookBreak
{
    /// <summary>The hook's name.</summary>
    public string Hook { get; set; } = "";

    /// <summary>The hook as a person reads it.</summary>
    public string Title { get; set; } = "";

    /// <summary>Where it was running: <c>before-call</c>, <c>after-call</c> or <c>before-end</c>.</summary>
    public string Point { get; set; } = "";

    /// <summary>The tool of the call it was asked about; absent at the turn's end.</summary>
    public string? Tool { get; set; }

    /// <summary>What went wrong; in the operators' list alone, and absent on <c>turn.error</c>, which everyone reads.</summary>
    public string? Reason { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>The answer to every hook route: the agent's hooks, the harness's in the order they run and then the operators'.</summary>
public sealed record HookList
{
    public IReadOnlyList<HookInfo> Hooks { get; set; } = [];

    /// <summary>Whether this host runs scripts, so that an operator may write one.</summary>
    public bool Scripts { get; set; }

    /// <summary>The tools a written hook may be for.</summary>
    public IReadOnlyList<HookTool> Tools { get; set; } = [];
}

/// <summary>A tool a written hook may be for.</summary>
public sealed record HookTool
{
    /// <summary>The name the model calls.</summary>
    public string Name { get; set; } = "";

    /// <summary>Arguments of the shape the tool takes, as JSON: what a script is given to read, and a start for trying one.</summary>
    public string Sample { get; set; } = "{}";
}

/// <summary>The body of <c>PUT /hooks/{name}</c>.</summary>
public sealed record HookSet
{
    /// <summary>Whether the hook is to run.</summary>
    public bool On { get; set; }
}

/// <summary>A hook as an operator writes it: the body of <c>POST /hooks</c> and <c>PUT /hooks/{name}/text</c>.</summary>
public sealed record HookWrite
{
    /// <summary>The most characters of <see cref="Title"/>.</summary>
    public const int MaxTitle = 80;

    /// <summary>The most characters of <see cref="Text"/>.</summary>
    public const int MaxText = 1000;

    /// <summary>The most characters of <see cref="Script"/>.</summary>
    public const int MaxScript = 20_000;

    /// <summary>The longest a script may be given, in seconds.</summary>
    public const int MaxTimeoutSeconds = 600;

    /// <summary>How long a script is given when nothing is said, in seconds.</summary>
    public const int DefaultTimeoutSeconds = 10;

    /// <summary>The most tools one hook is for.</summary>
    public const int MaxTools = 20;

    /// <summary>What it is called.</summary>
    public string Title { get; set; } = "";

    /// <summary>One of <see cref="HookActions"/>.</summary>
    public string Does { get; set; } = "";

    /// <summary>The tools it is for, by the names the model calls; none on a script that runs before the end.</summary>
    public IReadOnlyList<string> Tools { get; set; } = [];

    /// <summary>What the model is told; not on a script.</summary>
    public string Text { get; set; } = "";

    /// <summary>On a script, where it runs: <c>before-call</c>, <c>after-call</c> or <c>before-end</c>.</summary>
    public string? Point { get; set; }

    /// <summary>On a script, its text: bash, or what its <c>#!</c> line names.</summary>
    public string? Script { get; set; }

    /// <summary>On a script, how long one run may take, in seconds; absent is <see cref="DefaultTimeoutSeconds"/>.</summary>
    public int? TimeoutSeconds { get; set; }
}

/// <summary>A hook tried on a call or an answer that never happened: the body of <c>POST /hooks/try</c>. A script does run.</summary>
public sealed record HookTry
{
    /// <summary>The hook as it stands in the form; it is not kept.</summary>
    public HookWrite Hook { get; set; } = new();

    /// <summary>The tool of the call; absent at the turn's end.</summary>
    public string? Tool { get; set; }

    /// <summary>The call's arguments, a JSON object as text.</summary>
    public string? Arguments { get; set; }

    /// <summary>What the call answered, after a call, or the assistant's answer, before the end.</summary>
    public string? Text { get; set; }
}

/// <summary>What trying a hook came to.</summary>
public sealed record HookTried
{
    /// <summary>The hook had nothing to say: the call runs, the answer stands.</summary>
    public const string Passed = "passed";

    /// <summary>The hook spoke: the call does not run, a note is added, or the answer is taken back.</summary>
    public const string Spoke = "spoke";

    /// <summary>The hook broke; in a conversation that stops the work.</summary>
    public const string Broke = "broke";

    /// <summary><see cref="Passed"/>, <see cref="Spoke"/> or <see cref="Broke"/>.</summary>
    public string Outcome { get; set; } = "";

    /// <summary>On <see cref="Spoke"/>, what the model reads, whole.</summary>
    public string? Reads { get; set; }

    /// <summary>On <see cref="Broke"/>, what went wrong.</summary>
    public string? Reason { get; set; }

    public long DurationMs { get; set; }
}

/// <summary>One time a hook of a recorded turn had something to say.</summary>
public sealed record HistoryHook
{
    public string Hook { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary><c>before-call</c>, <c>after-call</c> or <c>before-end</c>.</summary>
    public string Point { get; set; } = "";

    /// <summary><c>held</c>, <c>refused</c>, <c>noted</c>, <c>continued</c>, <c>taken-back</c>, <c>amended</c> or <c>broke</c>.</summary>
    public string Answer { get; set; } = "";

    public string? Tool { get; set; }

    public string? CallId { get; set; }

    /// <summary>At the turn's end, how many of its calls had answered: where it stands among them.</summary>
    public int? After { get; set; }

    public DateTimeOffset At { get; set; }
}
