using System.Collections.Frozen;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Vendors;

/// <summary>What is one vendor's own. Everything else about an agent of another company is the same for all of them.</summary>
/// <remarks>
/// <b>A vendor is written here only when every tool of its own can be switched off.</b> The person's stop, what is off limits to the
/// agent and its permissions hold for the calls that come through the <see cref="Door"/>, and for no other.
/// </remarks>
internal interface IVendor
{
    /// <summary>What <see cref="OutsideOptions.Vendor"/> names it by.</summary>
    string Id { get; }

    /// <summary>What people call it.</summary>
    string Name { get; }

    /// <summary>The most of a picture it is given: a larger one is made smaller at the door.</summary>
    PictureBudget Picture { get; }

    /// <summary>The version of the Agent Client Protocol its program speaks: 1 or 2.</summary>
    int Protocol => 2;

    /// <summary>Whether its model sees a picture that stands in a tool's result. One that does not is given it as a message beside the result.</summary>
    bool SeesResults => true;

    /// <summary>
    /// The tools of its own that cannot be taken from it and can do nothing: they read what the <see cref="Door"/> has beside its tools, which is nothing, or look
    /// after its own calls. By the name or the title its messages give them.
    /// </summary>
    IReadOnlySet<string> Harmless => FrozenSet<string>.Empty;

    /// <summary>What is set where the settings do not: which of its models answers.</summary>
    IReadOnlyDictionary<string, string> Defaults { get; }

    /// <summary>What it lets be set and does nothing here, by the ids: what is about the tools of its own, which are off.</summary>
    IReadOnlySet<string> Idle { get; }

    /// <summary>The server of its that every answer comes from, by which it is told whether it is reached from here.</summary>
    string Server { get; }

    /// <summary>Writes the files its program reads in <paramref name="home"/>, before each start of it.</summary>
    /// <param name="folder">The folder its sessions stand in.</param>
    void Prepare(string home, string folder)
    {
    }

    /// <summary>Its program, as it is started.</summary>
    /// <param name="home">A folder of its own, for what it keeps and is set to: nothing of what the person set for it elsewhere is read.</param>
    VendorProgram Start(OutsideOptions options, string home);

    /// <summary>What <see cref="Start"/>'s program is started with to delete a session; null when the protocol has a request for it.</summary>
    IReadOnlyList<string>? Forget(string session) => null;

    /// <summary>Deletes what is left of a session in <paramref name="home"/> once the program has deleted it.</summary>
    void Forgotten(string home, string session)
    {
    }

    /// <summary>
    /// The whole request <paramref name="id"/> that opens a session, or takes up <see cref="SessionWish.Session"/>: our instructions in place of its
    /// own, the door as its one source of tools, its own tools off, and nothing read of what the person has set for the vendor elsewhere.
    /// </summary>
    byte[] Open(long id, SessionWish wish);

    /// <summary>Hands over our instructions where <see cref="Open"/> cannot, before a session is opened and before each message to one.</summary>
    void Instruct(string home, string instructions)
    {
    }

    /// <summary>What an error of its means to the person.</summary>
    VendorTrouble Read(VendorError error);
}

/// <summary>A program to start.</summary>
/// <param name="Environment">What it is given beside this process's own environment.</param>
internal sealed record VendorProgram(string File, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>The session a conversation needs.</summary>
/// <param name="Session">The one to take up; null for a new one.</param>
/// <param name="Folder">The folder it stands in, which is empty.</param>
/// <param name="Options">What is set of the vendor's own, the model first.</param>
/// <param name="Aside">Nobody speaks in it: it is opened to be asked what may be set.</param>
internal sealed record SessionWish(string? Session, string Folder, string Instructions, DoorAddress Door, IReadOnlyList<OptionSet> Options, bool Aside = false);

/// <summary>Why the vendor did not answer.</summary>
internal enum VendorTrouble
{
    /// <summary>Anything a person can only try again.</summary>
    Other,

    /// <summary>Nobody is signed in to it.</summary>
    SignedOut,

    /// <summary>The account has nothing left for now.</summary>
    OutOfUsage,

    /// <summary>What costs nothing is used up for now, or is not given to this program. A model that is paid for may answer.</summary>
    OutOfFree,

    /// <summary>The account has no model that can answer here.</summary>
    NoModels,

    /// <summary>Its server is not reached.</summary>
    Unreachable,
}
