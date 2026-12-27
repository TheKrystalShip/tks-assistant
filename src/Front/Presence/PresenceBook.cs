namespace TheKrystalShip.Assistant.Front.Presence;

/// <summary>
/// Which people have a page open, per agent, so an ask or a finished turn is announced to a phone only when its person has walked
/// away from every surface that would have shown it.
/// </summary>
internal sealed class PresenceBook(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Agent, string Subject), (int Open, DateTimeOffset LastClosed)> _people = [];

    /// <summary>Marks the person present until the returned scope is disposed.</summary>
    public IDisposable Enter(string agent, string subject)
    {
        lock (_gate)
        {
            var (open, last) = _people.GetValueOrDefault((agent, subject));
            _people[(agent, subject)] = (open + 1, last);
        }

        return new Scope(this, agent, subject);
    }

    /// <summary>Whether the person has a page open, or had within <paramref name="grace"/>.</summary>
    public bool PresentWithin(string agent, string subject, TimeSpan grace)
    {
        lock (_gate)
        {
            if (!_people.TryGetValue((agent, subject), out var state))
                return false;

            return state.Open > 0 || clock.GetUtcNow() - state.LastClosed < grace;
        }
    }

    private void Leave(string agent, string subject)
    {
        lock (_gate)
        {
            var (open, _) = _people.GetValueOrDefault((agent, subject));
            _people[(agent, subject)] = (Math.Max(0, open - 1), clock.GetUtcNow());
        }
    }

    private sealed class Scope(PresenceBook book, string agent, string subject) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                book.Leave(agent, subject);
        }
    }
}
