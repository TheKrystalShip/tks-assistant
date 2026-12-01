using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What a plugin is configured with.</summary>
public sealed class AssistantPluginOptions
{
    /// <summary>The plugin's id: the id of its profile and the plugin its key belongs to at the harness.</summary>
    public string PluginId { get; set; } = "";

    /// <summary>The plugin's own version string, carried on its profile for information.</summary>
    public string Version { get; set; } = "";

    /// <summary>Where the harness listens, for example <c>http://127.0.0.1:8082</c>.</summary>
    public Uri? HarnessAddress { get; set; }

    /// <summary>The plugin's key at the harness. It is sent as a bearer token and is never logged.</summary>
    public string PluginKey { get; set; } = "";

    /// <summary>
    /// The directory the prompt and skills are read from: <c>prompt.md</c> (the prompt appendix) and
    /// <c>skills/</c> (one directory per Agent Skill). Both are optional.
    /// </summary>
    public string Directory { get; set; } = "";

    /// <summary>
    /// A development run's source directory for <c>prompt.md</c> and <c>skills/</c>: the plugin reads them
    /// from here instead of <see cref="Directory"/> and registers the profile again whenever they change.
    /// Anything declared in code (a tool, its description, a guard) is a build and is not watched. Blank in
    /// production.
    /// </summary>
    public string TuneFrom { get; set; } = "";

    /// <summary>How long a change under <see cref="TuneFrom"/> must stay quiet before the profile is read and registered again.</summary>
    public TimeSpan TuneDebounce { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>The profile to register instead of reading <see cref="Directory"/>; its id is <see cref="PluginId"/>.</summary>
    public PluginProfile? Profile { get; set; }

    /// <summary>
    /// Whether the plugin's people may register a profile of their own through the plugin (<c>PUT /profiles</c>) and
    /// run its tools themselves: for a plugin that fronts an app which runs its own tools. A plugin whose tools
    /// run in its own code leaves this off.
    /// </summary>
    public bool ClientProfiles { get; set; }

    /// <summary>The most profiles the plugin holds registered for one person; registering another forgets the one used longest ago.</summary>
    public int MaxClientProfilesPerPerson { get; set; } = 8;

    /// <summary>The most context blocks a client-profile turn may carry.</summary>
    public int MaxClientContextBlocks { get; set; } = 8;

    /// <summary>The most characters, over every block's name and text, a client-profile turn's context may carry.</summary>
    public int MaxClientContextChars { get; set; } = 16_000;

    /// <summary>The most deny rules a client-profile turn may carry.</summary>
    public int MaxClientRules { get; set; } = 100;

    /// <summary>The wait before the first retry of a registration the harness could not take.</summary>
    public TimeSpan RegistrationRetryInitial { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long startup waits for the harness's answer to the first registration. A harness that
    /// refuses the profile in that time stops the plugin starting; one that does not answer is retried
    /// in the background.
    /// </summary>
    public TimeSpan RegistrationStartupWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The longest wait between registration retries while the harness is unreachable.</summary>
    public TimeSpan RegistrationRetryMax { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often the plugin asks the harness whether it still holds the profile. A harness that restarted
    /// holds none, and the plugin registers it again within this wait.
    /// </summary>
    public TimeSpan RegistrationWatchInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How often the plugin asks the harness for its work besides when it registers and when a turn of its own ends: a
    /// schedule's wake waits in a conversation nothing runs on until the plugin asks.
    /// </summary>
    public TimeSpan WorkPollInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a finished turn stays known to the plugin, so its person can still reattach to it and
    /// read its frames. The harness keeps a turn's log for as long as its own <c>Harness:LogRetention</c>.
    /// </summary>
    public TimeSpan TurnRetention { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How many times the plugin reattaches to a turn's stream that broke before the turn ended.</summary>
    public int ReattachAttempts { get; set; } = 5;

    /// <summary>The wait before the first reattach; it doubles on each attempt.</summary>
    public TimeSpan ReattachDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The directory the plugin keeps its own state in: the notification history, the push subscriptions
    /// and the VAPID keys. Blank keeps none, and with none notifications are off.
    /// </summary>
    public string DataDirectory { get; set; } = "";

    /// <summary>
    /// The absolute address of the plugin's routes as a browser reaches them, route prefix included, for
    /// example <c>https://example.com/assistant</c>. A notification's Allow and Reject buttons post to
    /// <c>{PublicBaseUrl}/push/actions/{handle}</c>. Blank sends notifications without buttons.
    /// </summary>
    public string PublicBaseUrl { get; set; } = "";

    /// <summary>
    /// How long a decided change's handle is still recognised, so a second press is answered as the second
    /// press it is rather than as a handle nobody knows.
    /// </summary>
    public TimeSpan ConfirmationRetention { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The action a person's token must list for the plugin to let the harness draw pictures for them: for the
    /// <c>generate_image</c> tool of their turns, and for the routes that submit a job. Blank lets every
    /// signed-in person draw. A person without it still reads the pictures already in their conversations.
    /// </summary>
    public string ImagesAction { get; set; } = "";

    /// <summary>Notifications for asks waiting on a person who has walked away.</summary>
    public PluginPushOptions Push { get; set; } = new();
}

/// <summary>How the notification for a waiting ask behaves.</summary>
public sealed class PluginPushOptions
{
    /// <summary>Whether a waiting ask is told to its person at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The VAPID <c>sub</c> claim: a stable contact URI identifying who is sending, a <c>mailto:</c> or
    /// <c>https:</c> URI (RFC 8292 §2.1), which a push service uses to reach an operator.
    /// </summary>
    public string Subject { get; set; } = "https://github.com/TheKrystalShip";

    /// <summary>
    /// The file holding the VAPID key pair. Blank keeps <c>vapid.json</c> in <c>DataDirectory</c>. A plugin
    /// beside an API on one site points this at the API's key file, so a browser's one subscription per
    /// site serves both.
    /// </summary>
    public string VapidKeysPath { get; set; } = "";

    /// <summary>
    /// How long after a person's last open stream closes they still count as present, and so are not
    /// notified.
    /// </summary>
    public int PresenceGraceSeconds { get; set; } = 20;

    /// <summary>How often waiting asks are re-examined for telling.</summary>
    public int PollSeconds { get; set; } = 5;

    /// <summary>
    /// Where opening a notification about a conversation takes the person on the site, <c>{conversationId}</c> replaced
    /// by the conversation's id. The site's assistant surface opens the conversation an address names in
    /// <c>?conversation=</c>, so the default serves every site that draws one.
    /// </summary>
    public string ConversationPath { get; set; } = "/?conversation={conversationId}";

    /// <summary>The address on the site that opens a conversation.</summary>
    public string ConversationUrl(string conversationId) =>
        ConversationPath.Replace("{conversationId}", Uri.EscapeDataString(conversationId), StringComparison.Ordinal);

}
