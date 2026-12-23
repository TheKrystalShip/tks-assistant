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

    public static IReadOnlyList<string> All { get; } = [Hold, Refuse, Note];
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

    /// <summary>On an operator's hook, what the model is told, before the harness's words around it.</summary>
    public string? Text { get; set; }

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

    /// <summary>What went wrong.</summary>
    public string Reason { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>The answer to every hook route: the agent's hooks, the harness's in the order they run and then the operators'.</summary>
public sealed record HookList
{
    public IReadOnlyList<HookInfo> Hooks { get; set; } = [];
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

    /// <summary>The most tools one hook is for.</summary>
    public const int MaxTools = 20;

    /// <summary>What it is called.</summary>
    public string Title { get; set; } = "";

    /// <summary>One of <see cref="HookActions"/>.</summary>
    public string Does { get; set; } = "";

    /// <summary>The tools it is for, by the names the model calls.</summary>
    public IReadOnlyList<string> Tools { get; set; } = [];

    /// <summary>What the model is told.</summary>
    public string Text { get; set; } = "";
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

    /// <summary>On <c>broke</c>, what went wrong.</summary>
    public string? Reason { get; set; }

    public DateTimeOffset At { get; set; }
}
