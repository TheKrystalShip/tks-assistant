namespace TheKrystalShip.Llm.Models;

/// <summary>An operator's switch of one of the harness's hooks for one agent.</summary>
/// <param name="Plugin">The agent the switch is for.</param>
/// <param name="Hook">The hook's name.</param>
/// <param name="On">Whether it runs.</param>
/// <param name="By">The subject of the operator who set it.</param>
/// <param name="At">When it was set.</param>
public sealed record HookSwitchRecord(string Plugin, string Hook, bool On, string By, DateTimeOffset At);

/// <summary>A hook an operator wrote for one agent.</summary>
/// <param name="Plugin">The agent it is for.</param>
/// <param name="Name">Its name, unique for the agent.</param>
/// <param name="Title">What the operator calls it.</param>
/// <param name="Does"><c>hold</c>, <c>refuse</c>, <c>note</c> or <c>script</c>.</param>
/// <param name="Point">Where it runs, one of <see cref="HookPoints"/>.</param>
/// <param name="Tools">The tools it is for.</param>
/// <param name="Text">What the model is told; empty on a script, whose text is its file.</param>
/// <param name="TimeoutSeconds">How long a script may run; 0 on a hook that has none.</param>
/// <param name="On">Whether it runs.</param>
/// <param name="By">The subject of the operator who wrote or switched it last.</param>
/// <param name="At">When that was.</param>
/// <param name="CreatedAt">When it was first written, which orders the hooks.</param>
public sealed record WrittenHook(
    string Plugin, string Name, string Title, string Does, string Point, IReadOnlyList<string> Tools, string Text, int TimeoutSeconds, bool On, string By,
    DateTimeOffset At, DateTimeOffset CreatedAt);
