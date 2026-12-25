namespace TheKrystalShip.Harness.Shell.Commands;

/// <summary>A piece of a bash command, as <see cref="BashParser"/> reads it. What runs is kept; how it is joined matters only where it changes what a name or a folder is.</summary>
internal abstract record BashNode;

/// <summary>One command with its words: <c>X=1 rm -r "$dir" &gt; log</c>.</summary>
internal sealed record BashCommand(
    IReadOnlyList<BashAssignment> Assignments, IReadOnlyList<BashWord> Words, IReadOnlyList<BashRedirect> Redirects) : BashNode;

/// <summary>Commands one after another, whether joined by a new line, <c>;</c> or <c>&amp;</c>.</summary>
internal sealed record BashSequence(IReadOnlyList<BashNode> Commands) : BashNode;

/// <summary><c>first &amp;&amp; second || third</c>, in one row however long: what stands behind <c>||</c> may not run.</summary>
internal sealed record BashChain(BashNode First, IReadOnlyList<(bool Otherwise, BashNode Command)> Then) : BashNode;

/// <summary>The rest of a text that could not be read, where anything may stand.</summary>
internal sealed record BashUnread : BashNode;

/// <summary>A command behind <c>!</c>, which succeeds where that one fails.</summary>
internal sealed record BashNot(BashNode Command) : BashNode;

/// <summary>Commands whose output is the next one's input.</summary>
internal sealed record BashPipeline(IReadOnlyList<BashNode> Stages) : BashNode;

/// <summary>A group in braces, or with <paramref name="Apart"/> one in parentheses, whose variables and folder end with it.</summary>
internal sealed record BashGroup(BashNode Body, bool Apart, IReadOnlyList<BashRedirect> Redirects) : BashNode;

/// <summary><c>for</c> and <c>select</c>; <paramref name="Words"/> is null for one over the script's own arguments.</summary>
internal sealed record BashFor(string Name, IReadOnlyList<BashWord>? Words, BashNode Body, IReadOnlyList<BashRedirect> Redirects) : BashNode;

/// <summary><c>while</c>, <c>until</c>, which goes on as long as its condition fails, and a <c>for</c> that counts.</summary>
internal sealed record BashWhile(BashNode Condition, bool Until, BashNode Body, IReadOnlyList<BashRedirect> Redirects) : BashNode;

/// <summary>
/// <c>if</c> and <c>case</c>: what always runs first, then branches of which one may run, and with <paramref name="Whole"/> one does.
/// The first branch of an <c>if</c> is the one that runs where <paramref name="First"/> succeeds; those of a <c>case</c> have their
/// <paramref name="Patterns"/>, null for one in which more than one branch may run.
/// </summary>
internal sealed record BashBranches(
    BashNode First, IReadOnlyList<BashNode> Branches, bool Whole, IReadOnlyList<BashRedirect> Redirects, bool IsCase = false, IReadOnlyList<IReadOnlyList<BashWord>>? Patterns = null) : BashNode;

/// <summary>A function; nothing in it runs until it is called.</summary>
internal sealed record BashFunction(string Name, BashNode Body) : BashNode;

/// <summary>What stands in <c>[[ ]]</c>, or with <paramref name="Counts"/> in <c>(( ))</c>, which runs only the commands substituted into it.</summary>
internal sealed record BashTest(IReadOnlyList<BashWord> Words, bool Counts = false) : BashNode;

/// <summary>
/// <c>NAME=value</c>; <paramref name="Value"/> is null for an array, whose parts are <paramref name="Items"/>. <paramref name="Index"/>
/// is what stands in the brackets of <c>NAME[index]=value</c>.
/// </summary>
internal sealed record BashAssignment(string Name, BashWord? Value, IReadOnlyList<BashWord> Items, bool Adds, BashWord? Index);

/// <summary>A redirection. <paramref name="Body"/> is the text of a here-document, in place of <paramref name="Target"/>.</summary>
internal sealed record BashRedirect(string Operator, BashWord? Target)
{
    public BashWord? Body { get; set; }
}

/// <summary>One word, in parts.</summary>
internal sealed record BashWord(IReadOnlyList<BashPart> Parts)
{
    /// <summary>The word's text when it is nothing but unquoted text, as a keyword or a name is; else null.</summary>
    public string? Bare => Parts is [BashText { Quoted: false } only] ? only.Text : null;
}

internal abstract record BashPart(bool Quoted);

/// <summary>Text. In an unquoted one, a pattern's and a brace's characters are those of <see cref="BashMarks"/>.</summary>
internal sealed record BashText(string Text, bool Quoted) : BashPart(Quoted);

/// <summary><c>~</c> or <c>~name</c> at the start of a word.</summary>
internal sealed record BashTilde(string User) : BashPart(false);

/// <summary>
/// <c>$NAME</c> or <c>${NAME…}</c>; <paramref name="Operator"/> is what follows the name in braces, empty for none, and
/// <paramref name="Index"/> what stands in the brackets of an array's part.
/// </summary>
internal sealed record BashVariable(string Name, string Operator, BashWord? Operand, bool Quoted, BashWord? Index = null) : BashPart(Quoted);

/// <summary><c>$( )</c> or backquotes.</summary>
internal sealed record BashSubstitution(BashNode Script, bool Quoted) : BashPart(Quoted);

/// <summary><c>&lt;( )</c> and <c>&gt;( )</c>.</summary>
internal sealed record BashProcess(BashNode Script, bool Reads) : BashPart(false);

/// <summary><c>$(( ))</c>, with what is substituted into it.</summary>
internal sealed record BashArithmetic(BashWord Inside, bool Quoted) : BashPart(Quoted);

/// <summary>
/// Characters of a private range that stand in text for what it is not: a value that is known only when the command runs, and
/// the characters of a pattern or a brace that bash acts on, which a quoted <c>*</c> is not.
/// </summary>
internal static class BashMarks
{
    /// <summary>Text only the run of the command makes known.</summary>
    public const char Unknown = '\uE000';

    /// <summary>Text that comes from the network.</summary>
    public const char Fetched = '\uE001';

    /// <summary>What a file of this machine holds or a program of it prints, which is not looked into.</summary>
    public const char OfMachine = '\uE002';

    public const char Star = '\uE010';
    public const char Any = '\uE011';
    public const char Bracket = '\uE012';
    public const char Open = '\uE013';
    public const char Comma = '\uE014';
    public const char Close = '\uE015';

    /// <summary>Behind <see cref="Open"/>: braces that are chosen from even where they hold one choice alone.</summary>
    public const char Group = '\uE016';

    private const string Acting = "*?[{,}";

    /// <summary>The mark of an unquoted character, or the character itself.</summary>
    public static char Of(char c) => Acting.IndexOf(c) is >= 0 and var i ? (char)(Star + i) : c;

    /// <summary><paramref name="text"/> as it is written, which a script made of it is read from.</summary>
    public static string Written(string text) => text.AsSpan().IndexOfAnyInRange(Star, Group) < 0
        ? text
        : string.Create(text.Length, text, static (written, from) =>
        {
            for (var i = 0; i < from.Length; i++)
                written[i] = from[i] is >= Star and <= Close ? Acting[from[i] - Star] : from[i];
        }).Replace(Group.ToString(), "", StringComparison.Ordinal);

    /// <summary>Whether part of <paramref name="text"/> is not known.</summary>
    public static bool Unsure(string text) => text.AsSpan().IndexOfAnyInRange(Unknown, OfMachine) >= 0;
}

/// <summary>The text is not bash as this reads it; bash itself may read more of it.</summary>
/// <param name="message">What is wrong, and where.</param>
internal sealed class BashSyntaxException(string message) : Exception(message);
