using TheKrystalShip.Auth.Sessions;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>What a tool of the web host knows of its caller.</summary>
public static class ToolContextPersonExtensions
{
    extension(ToolContext context)
    {
        /// <summary>The person the call runs as: their subject and the actions their token lists.</summary>
        public SessionPerson Person => context.Caller is PersonCaller caller
            ? caller.Person
            : throw new InvalidOperationException("The call does not run as a person.");
    }
}
