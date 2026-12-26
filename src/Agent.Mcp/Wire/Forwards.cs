using System.Runtime.CompilerServices;

using TheKrystalShip.Agent.Mcp;

// These live in the core package, where a server over stdio uses them too; an assembly built against this one finds them there.
[assembly: TypeForwardedTo(typeof(AgentSettings))]
[assembly: TypeForwardedTo(typeof(IAgentFiles))]
