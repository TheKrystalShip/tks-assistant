using System.Runtime.CompilerServices;

using TheKrystalShip.Agent.Mcp;

// The settings live in the core package, where a server over stdio declares them too; an assembly built against this one finds them there.
[assembly: TypeForwardedTo(typeof(AgentSettings))]
