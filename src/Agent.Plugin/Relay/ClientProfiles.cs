namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The profiles a plugin's people registered through it (<c>PUT /profiles</c>), by person and hash. A turn
/// runs under one only when its person registered it here, and the plugin forgets one when the harness no
/// longer holds it, so a person registers it again.
/// </summary>
internal sealed class ClientProfiles
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<string>> _bySubject = new(StringComparer.Ordinal);

    /// <summary>Notes that <paramref name="subject"/> registered <paramref name="hash"/>, forgetting the profile used longest ago beyond <paramref name="most"/>.</summary>
    public void Add(string subject, string hash, int most)
    {
        lock (_gate)
        {
            if (!_bySubject.TryGetValue(subject, out var held))
                _bySubject[subject] = held = [];
            held.Remove(hash);
            held.Add(hash);
            while (held.Count > Math.Max(1, most))
                held.RemoveAt(0);
        }
    }

    /// <summary>Whether <paramref name="subject"/> registered <paramref name="hash"/>; asking counts as using it.</summary>
    public bool Holds(string subject, string hash)
    {
        lock (_gate)
        {
            if (!_bySubject.TryGetValue(subject, out var held) || !held.Remove(hash))
                return false;

            held.Add(hash);
            return true;
        }
    }

    /// <summary>Forgets <paramref name="hash"/> of <paramref name="subject"/>.</summary>
    public void Forget(string subject, string hash)
    {
        lock (_gate)
        {
            if (_bySubject.TryGetValue(subject, out var held) && held.Remove(hash) && held.Count == 0)
                _bySubject.Remove(subject);
        }
    }
}
