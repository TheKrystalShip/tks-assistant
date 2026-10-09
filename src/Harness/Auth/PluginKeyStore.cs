using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Harness.Auth;

/// <summary>
/// The plugins the harness serves and the keys that identify them, read from one file.
/// </summary>
/// <remarks>
/// <para>
/// The file holds one <c>&lt;plugin-id&gt; &lt;key&gt;</c> per line. Blank lines and lines starting with
/// <c>#</c> are ignored. A plugin may hold several keys, which is how a key is rotated: the new one is
/// added, the plugin switches, the old one is removed. A key that appears twice belongs to the first
/// line that names it.
/// </para>
/// <para>
/// The file is checked on every lookup (a stat) and read again when its modification time or length
/// differs from the last read, so a key added or revoked takes effect without a restart. A file that
/// cannot be read leaves the keys last read standing; one that does not exist holds no keys.
/// </para>
/// </remarks>
public sealed class PluginKeyStore
{
    private readonly string _path;
    private readonly ILogger<PluginKeyStore> _logger;
    private readonly Lock _gate = new();

    private Dictionary<string, string> _byKeyHash = new(StringComparer.Ordinal);
    private (bool Exists, long Modified, long Length)? _seen;

    public PluginKeyStore(IOptions<HarnessOptions> options, ILogger<PluginKeyStore> logger)
    {
        _path = options.Value.PluginKeysPath;
        _logger = logger;
    }

    /// <summary>The plugin a key belongs to, or null when the key is unknown.</summary>
    public string? Authenticate(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return null;

        Refresh();
        var hash = Hash(key);
        lock (_gate)
            return _byKeyHash.GetValueOrDefault(hash);
    }

    private void Refresh()
    {
        lock (_gate)
        {
            (bool, long, long) stamp;
            try
            {
                var info = new FileInfo(_path);
                stamp = info.Exists ? (true, info.LastWriteTimeUtc.Ticks, info.Length) : (false, 0, 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not stat the plugin key file {Path}", _path);
                return;
            }

            if (_seen is { } seen && seen == stamp)
                return;

            if (!stamp.Item1)
            {
                _byKeyHash = new Dictionary<string, string>(StringComparer.Ordinal);
                _seen = stamp;
                _logger.LogWarning("The plugin key file {Path} does not exist; no plugin can authenticate", _path);
                return;
            }

            try
            {
                _byKeyHash = Parse(File.ReadAllLines(_path), _logger, _path);
                _seen = stamp;
                _logger.LogInformation(
                    "Read {Keys} plugin key(s) for {Plugins} plugin(s) from {Path}",
                    _byKeyHash.Count, _byKeyHash.Values.Distinct(StringComparer.Ordinal).Count(), _path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not marked seen, so the next lookup tries again; the keys last read stay in force.
                _logger.LogWarning(ex, "Could not read the plugin key file {Path}", _path);
            }
        }
    }

    private static Dictionary<string, string> Parse(string[] lines, ILogger logger, string path)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                logger.LogWarning("{Path} line {Line} is not '<plugin-id> <key>'; ignored", path, index + 1);
                continue;
            }

            if (!keys.TryAdd(Hash(parts[1]), parts[0]))
                logger.LogWarning("{Path} line {Line} repeats a key already given to a plugin; ignored", path, index + 1);
        }

        return keys;
    }

    // Keys are looked up by digest, so a lookup's timing depends on the digest of what was sent and not
    // on how much of a real key it matched.
    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
