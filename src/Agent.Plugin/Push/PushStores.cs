using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>A browser a plugin may push to, as it was registered.</summary>
/// <param name="Subscription">Endpoint and keys, in the shape the sender takes.</param>
/// <param name="Subject">Whose browser it is. A proposal is announced to the person it was staged for and no one else.</param>
internal sealed record StoredSubscription(PushSubscription Subscription, string Subject);

/// <summary>
/// The browsers registered for Web Push, keyed by the person's subject, and the VAPID identity every
/// one of them was registered against.
/// </summary>
/// <remarks>
/// <para>
/// The key pair and the subscriptions are one fact: a subscription is bound at creation to the public
/// key its browser was handed, so a new pair does not rotate anything, it silently orphans every browser
/// already registered. The pair is generated once, on first use, and read from its file forever after.
/// </para>
/// <para>
/// State lives in <see cref="AssistantPluginOptions.DataDirectory"/>; a plugin with none has no
/// subscriptions to keep and <see cref="Available"/> is false. Writes are serialised through a process
/// lock, as SQLite is single-writer.
/// </para>
/// </remarks>
internal sealed class PushStores
{
    private readonly string? _connectionString;
    private readonly string? _keysPath;
    private readonly object _gate = new();
    private VapidKeyPair? _keys;
    private bool _created;

    public PushStores(IOptions<AssistantPluginOptions> options)
    {
        var value = options.Value;
        if (!value.Push.Enabled || string.IsNullOrWhiteSpace(value.DataDirectory))
            return;

        Directory.CreateDirectory(value.DataDirectory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(value.DataDirectory, "push.db"),
            Pooling = false,
        }.ToString();
        _keysPath = string.IsNullOrWhiteSpace(value.Push.VapidKeysPath)
            ? Path.Combine(value.DataDirectory, "vapid.json")
            : value.Push.VapidKeysPath;
    }

    /// <summary>Whether this plugin can keep subscriptions: Web Push is on and there is a directory for them.</summary>
    public bool Available => _connectionString is not null;

    /// <summary>The plugin's VAPID pair, generated on the first call and the same on every call after.</summary>
    public VapidKeyPair Keys()
    {
        if (_keysPath is null)
            throw new InvalidOperationException("Web Push has no data directory to keep its keys in.");

        lock (_gate)
        {
            if (_keys is not null)
                return _keys;

            if (File.Exists(_keysPath) && Read(_keysPath) is { } existing)
                return _keys = existing;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_keysPath))!);
            var generated = VapidKeyPair.Generate();
            var temp = _keysPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            // The private key is readable by the plugin's account alone.
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, fileOptions))
            {
                JsonSerializer.Serialize(stream, generated, BrowserWireJsonContext.Default.VapidKeyPair);
            }

            try
            {
                File.Move(temp, _keysPath, overwrite: false);
                return _keys = generated;
            }
            catch (IOException)
            {
                // Another process wrote its pair first; theirs is the one every browser is bound to.
                File.Delete(temp);
                return _keys = Read(_keysPath) ?? throw new InvalidOperationException($"The VAPID keys file '{_keysPath}' cannot be read.");
            }
        }
    }

    private static VapidKeyPair? Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize(stream, BrowserWireJsonContext.Default.VapidKeyPair);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Records a browser, replacing any previous registration of the same endpoint. Keyed by endpoint
    /// rather than by person: an endpoint is one browser, and one signed into two accounts belongs to
    /// whoever registered it last.
    /// </summary>
    public void Register(string subject, PushSubscription subscription, string? origin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO push_subscriptions (endpoint, subject, p256dh, auth, origin, created_at)
                VALUES ($endpoint, $subject, $p256dh, $auth, $origin, $now)
                ON CONFLICT (endpoint) DO UPDATE SET
                    subject = excluded.subject,
                    p256dh  = excluded.p256dh,
                    auth    = excluded.auth,
                    origin  = excluded.origin;
                """;
            cmd.Parameters.AddWithValue("$endpoint", subscription.Endpoint);
            cmd.Parameters.AddWithValue("$subject", subject);
            cmd.Parameters.AddWithValue("$p256dh", subscription.P256dh);
            cmd.Parameters.AddWithValue("$auth", subscription.Auth);
            cmd.Parameters.AddWithValue("$origin", (object?)origin ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Forgets a browser at its owner's request. Returns whether there was one; an endpoint is not a handle on somebody else's device.</summary>
    public bool Unregister(string subject, string endpoint)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM push_subscriptions WHERE endpoint = $endpoint AND subject = $subject;";
            cmd.Parameters.AddWithValue("$endpoint", endpoint);
            cmd.Parameters.AddWithValue("$subject", subject);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Every browser registered to <paramref name="subject"/>, oldest first.</summary>
    public IReadOnlyList<StoredSubscription> For(string subject)
    {
        if (!Available)
            return [];

        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT endpoint, p256dh, auth FROM push_subscriptions WHERE subject = $subject ORDER BY created_at, endpoint;";
            cmd.Parameters.AddWithValue("$subject", subject);

            var found = new List<StoredSubscription>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                found.Add(new StoredSubscription(
                    new PushSubscription(reader.GetString(0), reader.GetString(1), reader.GetString(2)), subject));
            return found;
        }
    }

    /// <summary>
    /// Forgets a browser because the push service says it is gone (a <c>404</c> or <c>410</c>). Not the
    /// same call as <see cref="Unregister"/> even though it deletes the same row: this is the push
    /// service's verdict rather than a person's choice, and retrying a gone endpoint fails the same way forever.
    /// </summary>
    public void Retire(string endpoint)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM push_subscriptions WHERE endpoint = $endpoint;";
            cmd.Parameters.AddWithValue("$endpoint", endpoint);
            cmd.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString ?? throw new InvalidOperationException("Web Push has no data directory."));
        connection.Open();
        if (!_created)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE IF NOT EXISTS push_subscriptions (
                    endpoint   TEXT PRIMARY KEY,
                    subject    TEXT NOT NULL,
                    p256dh     TEXT NOT NULL,
                    auth       TEXT NOT NULL,
                    origin     TEXT,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_push_subscriptions_subject ON push_subscriptions (subject);
                """;
            cmd.ExecuteNonQuery();
            _created = true;
        }

        return connection;
    }
}

/// <summary>Which button a tap handle is.</summary>
internal enum TapVerb
{
    /// <summary>Approve the staged action.</summary>
    Confirm,

    /// <summary>Discard it deliberately and now, rather than letting it lapse.</summary>
    Cancel,
}

/// <summary>What a redeemed tap handle authorises.</summary>
internal sealed record TapAction(TapVerb Verb, string ActionHandle, string Endpoint);

/// <summary>
/// The second handle that lets a notification's button act, held only by the device the notification
/// reached.
/// </summary>
/// <remarks>
/// <para>
/// A service worker wakes on an OS push with no page, no bearer and nothing it could sign with, so the
/// capability travels in the notification: one handle per device per button, unguessable, single-use,
/// and dead with the proposal it points at. A handle never outlives the proposal's own expiry, which
/// would be a second lifetime nobody declared.
/// </para>
/// <para>
/// Taking either button of a notification takes both: pressing Confirm settles the question Cancel was
/// asking. In memory, like the proposals themselves.
/// </para>
/// </remarks>
internal sealed class PushTaps(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (TapAction Action, DateTimeOffset Expiry)> _taps = new(StringComparer.Ordinal);

    /// <summary>Mints a handle for <paramref name="verb"/> on the proposal <paramref name="actionHandle"/>, from <paramref name="endpoint"/>, until <paramref name="expiry"/>.</summary>
    public string Mint(TapVerb verb, string actionHandle, string endpoint, DateTimeOffset expiry)
    {
        var handle = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var stale in _taps.Where(t => t.Value.Expiry <= now).Select(t => t.Key).ToList())
                _taps.Remove(stale);
            _taps[handle] = (new TapAction(verb, actionHandle, endpoint), expiry);
        }

        return handle;
    }

    /// <summary>
    /// Redeems <paramref name="handle"/>. Single-use and unconditional: both buttons of its notification
    /// are consumed whatever the caller does next. An unknown handle and an expired one are the same answer.
    /// </summary>
    public bool TryTake(string? handle, out TapAction action)
    {
        action = null!;
        lock (_gate)
        {
            if (handle is null || !_taps.Remove(handle, out var tap))
                return false;

            foreach (var sibling in _taps.Where(t => t.Value.Action.ActionHandle == tap.Action.ActionHandle).Select(t => t.Key).ToList())
                _taps.Remove(sibling);

            if (tap.Expiry <= clock.GetUtcNow())
                return false;

            action = tap.Action;
            return true;
        }
    }

    /// <summary>Voids every handle staged for <paramref name="endpoint"/>, because that device is gone.</summary>
    public void VoidForEndpoint(string endpoint)
    {
        lock (_gate)
            foreach (var key in _taps.Where(t => t.Value.Action.Endpoint == endpoint).Select(t => t.Key).ToList())
                _taps.Remove(key);
    }

    /// <summary>Voids every handle pointing at <paramref name="actionHandle"/>, because the proposal was settled elsewhere.</summary>
    public void VoidForAction(string actionHandle)
    {
        lock (_gate)
            foreach (var key in _taps.Where(t => t.Value.Action.ActionHandle == actionHandle).Select(t => t.Key).ToList())
                _taps.Remove(key);
    }
}
