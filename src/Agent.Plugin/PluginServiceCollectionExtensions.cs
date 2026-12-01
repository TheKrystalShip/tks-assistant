using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Registers what a plugin supplies: its tools, its sign-in and its per-turn context.</summary>
public interface IAssistantPluginBuilder
{
    IServiceCollection Services { get; }

    /// <summary>Registers a tool handler; its <see cref="IPluginTool.Name"/> must be in the catalog.</summary>
    IAssistantPluginBuilder AddTool<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTool>()
        where TTool : class, IPluginTool;

    /// <summary>Registers a tool handler as a delegate; <paramref name="name"/> must be in the catalog.</summary>
    IAssistantPluginBuilder AddTool(string name, Func<JsonElement, PluginToolContext, ValueTask<PluginToolResult>> run);

    /// <summary>Registers the plugin's own sign-in, which the relayed routes resolve their caller with.</summary>
    IAssistantPluginBuilder AddPeople<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPeople>()
        where TPeople : class, IPluginPeople;

    /// <summary>
    /// Registers the person's name as the context block sent with each turn (<see cref="PersonTurnContext"/>). A plugin with more to say
    /// about the person writes its own <see cref="IPluginTurnContext"/> and starts from
    /// <see cref="PersonTurnContext.Blocks"/>.
    /// </summary>
    IAssistantPluginBuilder AddPersonContext();

    /// <summary>
    /// Registers the hook asked, when the model stops on a turn that changed something, whether the work needs
    /// verifying first (Hermes Agent's <c>pre_verify</c>). The profile then says the plugin verifies.
    /// </summary>
    IAssistantPluginBuilder AddVerifier<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TVerifier>()
        where TVerifier : class, ITurnVerifier;

    /// <summary>Registers the live context blocks sent with each turn.</summary>
    IAssistantPluginBuilder AddTurnContext<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContext>()
        where TContext : class, IPluginTurnContext;

    /// <summary>Registers the live terms a recording of each person is primed with.</summary>
    IAssistantPluginBuilder AddSpeechVocabulary<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TVocabulary>()
        where TVocabulary : class, ISpeechVocabulary;

    /// <summary>
    /// Registers who may review conversations across people. Without one the review routes answer
    /// <c>403</c> to everybody.
    /// </summary>
    IAssistantPluginBuilder AddReviewAccess<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAccess>()
        where TAccess : class, IPluginReviewAccess;

    /// <summary>
    /// Registers who may review conversations across people as whoever holds <paramref name="action"/>: a
    /// person signed in by <c>AddTksAuthPeople</c> whose token lists it.
    /// </summary>
    IAssistantPluginBuilder AddReviewAccess(string action);

    /// <summary>
    /// Registers a tool handler together with its catalog entry. Written by the generator's
    /// <c>AddGeneratedTools()</c>; a plugin does not call it.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    IAssistantPluginBuilder AddGeneratedTool<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTool>(ProfileTool definition)
        where TTool : class, IPluginTool;

    /// <summary>
    /// Declares the reply-guard data of the profile: the claims a reply must back, the words an act is
    /// claimed in and the calls a message may make.
    /// </summary>
    IAssistantPluginBuilder Guard(Action<GuardBuilder> configure);

    /// <summary>
    /// Declares the speech of the profile: the voice replies are spoken in and the fixed vocabulary its
    /// people say.
    /// </summary>
    IAssistantPluginBuilder Speech(Action<SpeechBuilder> configure);

    /// <summary>
    /// Limits a turn to <paramref name="limit"/> model requests, the last of them with tools disabled, as an
    /// OpenCode agent's <c>steps</c>. With <paramref name="warnAt"/>, a share strictly between 0 and 1, the
    /// model is told once per turn how many it has used when it reaches that share. Without this a turn is
    /// unlimited and the loop guard ends a turn that makes no progress.
    /// </summary>
    IAssistantPluginBuilder Steps(int limit, double? warnAt = null);

    /// <summary>
    /// Declares a default permission rule of the profile (OpenCode's agent permission): what an ask for
    /// <paramref name="permission"/> on what matches <paramref name="pattern"/> comes to when the plugin's rules
    /// for the person and their saved approvals say nothing. <paramref name="action"/> is <c>allow</c>,
    /// <c>ask</c> or <c>deny</c>; a tool's <see cref="AssistantToolAttribute.Permission"/> declares one for it. A rule
    /// that asks and has a <paramref name="title"/> is offered among the rules of every conversation, under that title
    /// (<see cref="AssistantToolAttribute.RuleTitle"/>).
    /// </summary>
    IAssistantPluginBuilder Permission(string permission, string action, string pattern = "*", string? title = null);

    /// <summary>
    /// Declares a rule of the unattended set, evaluated after the person's saved approvals on a turn nobody started (a
    /// schedule's wake, an event): what its asks may come to. An ask the set leaves to the person asks them, by
    /// notification when nobody follows the turn; a deny here holds against every rule a conversation allows.
    /// </summary>
    IAssistantPluginBuilder Unattended(string permission, string action, string pattern = "*");

    /// <summary>
    /// Registers the rules sent with each turn: what the person may do, written as permission rules from the
    /// plugin's own authorization (<see cref="ITurnRules"/>).
    /// </summary>
    IAssistantPluginBuilder AddTurnRules<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRules>()
        where TRules : class, ITurnRules;

    /// <summary>
    /// Registers the source-generated JSON context that writes the plugin's typed cards
    /// (<see cref="ToolResult.Card"/>). A plugin may register several.
    /// </summary>
    IAssistantPluginBuilder Cards(JsonSerializerContext context);
}

public static class PluginServiceCollectionExtensions
{
    /// <summary>The configuration section <see cref="AddAssistantPlugin(IServiceCollection, IConfiguration, string)"/> reads.</summary>
    public const string DefaultSection = "Assistant";

    /// <summary>
    /// Adds the plugin package: the harness client, the profile and its registration (started with the
    /// host), the tool host and the relay. The host fails to start when the catalog and the registered
    /// tools disagree.
    /// </summary>
    public static IAssistantPluginBuilder AddAssistantPlugin(
        this IServiceCollection services, Action<AssistantPluginOptions> configure)
    {
        services.Configure(configure);
        services.TryAddSingleton(TimeProvider.System);

        var declarations = new ProfileDeclarations();
        services.AddSingleton(declarations);

        services
            .AddHttpClient<HarnessClient>((provider, http) =>
            {
                var options = provider.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;
                http.BaseAddress = options.HarnessAddress
                    ?? throw new InvalidOperationException("The plugin has no harness address; set AssistantPluginOptions.HarnessAddress.");
                // A turn's stream stays open for the whole turn.
                http.Timeout = Timeout.InfiniteTimeSpan;
            });

        services.TryAddSingleton<PluginRegistration>();
        services.TryAddSingleton<ConfirmationBook>();
        services.TryAddSingleton<PluginPresence>();
        services.TryAddSingleton<PluginEventHub>();
        services.TryAddSingleton<ClientProfiles>();
        services.TryAddSingleton<PluginAsks>();
        services.TryAddSingleton<AskNotifier>();
        services.TryAddSingleton<ConfirmationService>();
        services.TryAddSingleton<INotificationActionHandler, AskActions>();
        services.TryAddSingleton<AskPushWorker>();
        services.TryAddSingleton<TurnEndNotifier>();
        services.TryAddSingleton<IPersonCredentials, NoPersonCredentials>();
        services.TryAddSingleton<PluginTurns>();
        services.TryAddSingleton<PluginSpeech>();
        services.TryAddSingleton<AssistantRelay>();
        services.TryAddSingleton<IPluginTurnContext, NoTurnContext>();
        services.TryAddSingleton<ITurnRules, NoTurnRules>();
        AddNotifications(services);
        services.AddHostedService<PluginRegistrationService>();
        // After registration: each registration the harness takes is a moment to pick up the work it holds.
        services.AddHostedService<WorkPickup>();
        services.AddHostedService<ProfileTuner>();
        services.AddHostedService(provider => provider.GetRequiredService<AskPushWorker>());
        return new Builder(services, declarations);
    }

    /// <summary>
    /// Adds the plugin package with its options read from <paramref name="section"/>: <c>PluginId</c>,
    /// <c>Version</c>, <c>HarnessAddress</c>, <c>PluginKey</c>, <c>Directory</c>, <c>TuneFrom</c>,
    /// <c>DataDirectory</c>, <c>PublicBaseUrl</c>, <c>ImagesAction</c>, <c>ClientProfiles</c> and the <c>Push</c>
    /// subsection (<see cref="PluginPushOptions"/>).
    /// </summary>
    public static IAssistantPluginBuilder AddAssistantPlugin(
        this IServiceCollection services, IConfiguration configuration, string section = DefaultSection) =>
        services.AddAssistantPlugin(options =>
        {
            var settings = configuration.GetSection(section);
            options.PluginId = settings["PluginId"] ?? options.PluginId;
            options.Version = settings["Version"] ?? options.Version;
            options.PluginKey = settings["PluginKey"] ?? options.PluginKey;
            options.Directory = settings["Directory"] ?? options.Directory;
            options.DataDirectory = settings["DataDirectory"] ?? options.DataDirectory;
            options.PublicBaseUrl = settings["PublicBaseUrl"] ?? options.PublicBaseUrl;
            options.TuneFrom = settings["TuneFrom"] ?? options.TuneFrom;
            options.ImagesAction = settings["ImagesAction"] ?? options.ImagesAction;
            if (settings["HarnessAddress"] is { Length: > 0 } address)
                options.HarnessAddress = new Uri(address);

            if (bool.TryParse(settings["ClientProfiles"], out var clientProfiles))
                options.ClientProfiles = clientProfiles;

            var push = settings.GetSection("Push");
            if (bool.TryParse(push["Enabled"], out var enabled))
                options.Push.Enabled = enabled;
            options.Push.Subject = push["Subject"] ?? options.Push.Subject;
            if (int.TryParse(push["PresenceGraceSeconds"], out var grace))
                options.Push.PresenceGraceSeconds = grace;
            if (int.TryParse(push["PollSeconds"], out var poll))
                options.Push.PollSeconds = poll;
            options.Push.VapidKeysPath = push["VapidKeysPath"] ?? options.Push.VapidKeysPath;
        });

    /// <summary>
    /// Maps the routes a plugin's people call under <paramref name="prefix"/>: the turn (streamed or
    /// buffered) and its attachments (<c>/attachments</c>), cancel and reattach, conversations, memory,
    /// commands, the tool catalog, answering an ask (<c>/turns/{turnId}/permissions/{requestId}</c>), the saved
    /// approvals (<c>/permissions</c>), keeping or undoing a change (<c>/confirm</c>), the person's event stream (<c>/events</c>), notifications (<c>/notifications</c> and <c>/push/*</c>) and speech
    /// (<c>/speech</c>, <c>/speech/wake</c>, <c>/speech/transcribe</c>, <c>/speech/scan</c>, <c>/speech/say</c>). Every
    /// route resolves its caller with the registered <see cref="IPluginPeople"/> and answers <c>401</c>
    /// without one, except <c>POST /push/actions/{handle}</c>, which a notification's button calls with no
    /// session and which the handle alone authorises: a plugin that puts its own authentication in front
    /// of the group exempts that path. The group is returned so the plugin can add its own conventions
    /// (CORS, rate limits) to it.
    /// </summary>
    public static RouteGroupBuilder MapAssistant(this IEndpointRouteBuilder routes, string prefix = "")
    {
        var services = routes.ServiceProvider;
        if (services.GetService<IPluginPeople>() is null)
            throw new InvalidOperationException(
                "The plugin has no sign-in; register one with AddAssistantPlugin(...).AddPeople<T>().");

        return services.GetRequiredService<AssistantRelay>().Map(routes, prefix);
    }

    // The shared notification library, configured from the plugin's options: the history and the push
    // subscriptions live in DataDirectory, and the buttons post to the plugin's own anonymous route.
    private static void AddNotifications(IServiceCollection services)
    {
        services.AddNotifications(o =>
        {
            o.PushTitle = AskNotice.PushTitle;
        });
        services.AddOptions<NotificationsOptions>().Configure<IOptions<AssistantPluginOptions>>((o, plugin) =>
        {
            var value = plugin.Value;
            o.StateDirectory = value.Push.Enabled ? value.DataDirectory : "";

            // A plugin that keeps nothing tells nothing, so it declares no kind and a client offers no
            // notification settings.
            o.Kinds = string.IsNullOrWhiteSpace(o.StateDirectory) ? [] : [AskNotice.Kind, TurnEndNotice.Kind];
            o.VapidKeysPath = value.Push.VapidKeysPath;
            o.PushSubject = value.Push.Subject;
            o.ActionBaseUrl = string.IsNullOrWhiteSpace(value.PublicBaseUrl) ? null : value.PublicBaseUrl.TrimEnd('/') + "/push/actions";
        });
    }

    private sealed class Builder(IServiceCollection services, ProfileDeclarations declarations) : IAssistantPluginBuilder
    {
        public IServiceCollection Services => services;

        public IAssistantPluginBuilder AddGeneratedTool<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTool>(ProfileTool definition)
            where TTool : class, IPluginTool
        {
            services.AddSingleton<IPluginTool, TTool>();
            declarations.Tools.Add(definition);
            return this;
        }

        public IAssistantPluginBuilder Guard(Action<GuardBuilder> configure)
        {
            var builder = new GuardBuilder();
            configure(builder);
            declarations.Guards = builder.Build();
            return this;
        }

        public IAssistantPluginBuilder Speech(Action<SpeechBuilder> configure)
        {
            var builder = new SpeechBuilder();
            configure(builder);
            declarations.Speech = builder.Build();
            return this;
        }

        public IAssistantPluginBuilder Steps(int limit, double? warnAt = null)
        {
            declarations.Steps = limit;
            declarations.BudgetWarningRatio = warnAt;
            return this;
        }

        public IAssistantPluginBuilder Permission(string permission, string action, string pattern = "*", string? title = null)
        {
            declarations.Permissions.Add(new PermissionRule
            {
                Permission = permission, Pattern = pattern, Action = action,
                Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            });
            return this;
        }

        public IAssistantPluginBuilder Unattended(string permission, string action, string pattern = "*")
        {
            declarations.Unattended.Add(new PermissionRule { Permission = permission, Pattern = pattern, Action = action });
            return this;
        }

        public IAssistantPluginBuilder AddTurnRules<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRules>()
            where TRules : class, ITurnRules
        {
            services.Replace(ServiceDescriptor.Singleton<ITurnRules, TRules>());
            return this;
        }

        public IAssistantPluginBuilder Cards(JsonSerializerContext context)
        {
            services.AddSingleton(new CardContext(context));
            return this;
        }

        public IAssistantPluginBuilder AddTool<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTool>()
            where TTool : class, IPluginTool
        {
            services.AddSingleton<IPluginTool, TTool>();
            return this;
        }

        public IAssistantPluginBuilder AddTool(string name, Func<JsonElement, PluginToolContext, ValueTask<PluginToolResult>> run)
        {
            services.AddSingleton<IPluginTool>(new DelegatePluginTool(name, run));
            return this;
        }

        public IAssistantPluginBuilder AddPersonContext()
        {
            services.AddSingleton<IPluginTurnContext, PersonTurnContext>();
            return this;
        }

        public IAssistantPluginBuilder AddReviewAccess(string action)
        {
            services.AddSingleton<IPluginReviewAccess>(new ActionReviewAccess(action));
            return this;
        }

        public IAssistantPluginBuilder AddPeople<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPeople>()
            where TPeople : class, IPluginPeople
        {
            services.AddSingleton<IPluginPeople, TPeople>();
            return this;
        }

        public IAssistantPluginBuilder AddVerifier<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TVerifier>()
            where TVerifier : class, ITurnVerifier
        {
            services.Replace(ServiceDescriptor.Singleton<ITurnVerifier, TVerifier>());
            declarations.Verifies = true;
            return this;
        }

        public IAssistantPluginBuilder AddTurnContext<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContext>()
            where TContext : class, IPluginTurnContext
        {
            services.Replace(ServiceDescriptor.Singleton<IPluginTurnContext, TContext>());
            return this;
        }

        public IAssistantPluginBuilder AddSpeechVocabulary<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TVocabulary>()
            where TVocabulary : class, ISpeechVocabulary
        {
            services.Replace(ServiceDescriptor.Singleton<ISpeechVocabulary, TVocabulary>());
            return this;
        }

        public IAssistantPluginBuilder AddReviewAccess<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAccess>()
            where TAccess : class, IPluginReviewAccess
        {
            services.Replace(ServiceDescriptor.Singleton<IPluginReviewAccess, TAccess>());
            return this;
        }
    }
}
