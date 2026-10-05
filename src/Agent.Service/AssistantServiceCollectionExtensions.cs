using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Commands;
using TheKrystalShip.Agent.Service.Commands;
using TheKrystalShip.Agent.Service.Push;
using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Service;

/// <summary>Registers what the routes in this package stand on.</summary>
/// <remarks>
/// Every route also needs the host's <see cref="IAssistantCallers"/>, and the memory and command routes
/// the conversation and memory stores <c>AddLocalLlm</c> registers. Neither is registered here: the
/// first is what makes a deployment its own, the second is the loop's.
/// </remarks>
public static class AssistantServiceCollectionExtensions
{
    /// <summary>
    /// The command surface over <paramref name="catalog"/>, with the bodies <paramref name="compose"/>
    /// gives it. <c>/tools</c> also needs the host's <see cref="IAssistantToolOffer"/>; a host with an
    /// event stream registers its <see cref="IAssistantConversationEvents"/>, and one without gets
    /// nothing announced.
    /// </summary>
    public static IServiceCollection AddAssistantCommands(
        this IServiceCollection services,
        ChatCommandCatalog catalog,
        Action<AssistantCommandsBuilder> compose)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(compose);

        var builder = new AssistantCommandsBuilder();
        compose(builder);
        services.AddSingleton(new AssistantCommands(catalog, builder.Handlers));
        services.TryAddSingleton<IAssistantConversationEvents, NoConversationEvents>();
        return services;
    }

    /// <summary>
    /// Confirmation notifications for the host's held actions: the device and button stores on the
    /// shared state file, the sender, the worker announcing what waits, and the runner of what is
    /// approved from a notification. The host registers its <see cref="IConfirmationPushHost{TAction}"/>
    /// and configures <see cref="AssistantPushOptions"/>.
    /// </summary>
    public static IServiceCollection AddAssistantPush<TAction>(this IServiceCollection services)
    {
        services.AddOptions<AssistantPushOptions>();
        services.AddSingleton<IPushActionStore, SqlitePushActionStore>();
        services.AddSingleton<IPushSubscriptionStore, SqlitePushSubscriptionStore>();
        // A typed client so the push services' connections are pooled and the handler recycles; the
        // sender itself holds no state and no logger — every failure comes back as a result its caller
        // logs.
        services.AddHttpClient<WebPushSender>(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<ConfirmationPushWorker<TAction>>();
        services.AddSingleton<PushConfirmationRunner<TAction>>();
        return services;
    }
}
