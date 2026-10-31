using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>A refusal of a sign-in, as the plugin answers it on every route: a status, a sentence and a code.</summary>
internal sealed record SignInRefusal(int Status, string Error, string Code, bool Challenge)
{
    public Task WriteAsync(HttpResponse response)
    {
        if (Challenge)
            response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";

        return Refusals.WriteAsync(response, Status, Error, Code);
    }
}

internal static class SignInRefusals
{
    /// <summary>
    /// Resolves the caller with the plugin's sign-in. Exactly one of the two is set: the person, or the
    /// refusal every route answers with (<c>401</c> nobody, <c>403</c> known and refused, <c>502</c> the sign-in's
    /// own upstream could not answer).
    /// </summary>
    public static async Task<(PluginPerson? Person, SignInRefusal? Refusal)> ResolveAsync(
        HttpContext http, IPluginPeople people, ILogger logger)
    {
        PluginPerson? person;
        try
        {
            person = await people.ResolveAsync(http);
        }
        catch (PluginSignInException ex)
        {
            if (ex.Failure == PluginSignInFailure.Forbidden)
                return (null, new SignInRefusal(StatusCodes.Status403Forbidden, ex.Message, HarnessErrors.Forbidden, false));

            logger.LogWarning("The plugin's sign-in could not vouch for {Path}: {Reason}", http.Request.Path.Value, ex.Message);
            return (null, new SignInRefusal(StatusCodes.Status502BadGateway, ex.Message, "upstream-unavailable", false));
        }

        return person is null || string.IsNullOrWhiteSpace(person.Subject)
            ? (null, new SignInRefusal(StatusCodes.Status401Unauthorized, "Sign in to use the assistant.", "unauthorized", true))
            : (person, null);
    }
}

/// <summary>The action a route of the plugin's own requires, declared on the route by <see cref="SignedInRoutes.RequireSignedIn"/>.</summary>
/// <param name="Action">The action a person's token must list.</param>
public sealed record RequiredActionMetadata(string Action);

/// <summary>
/// Puts the plugin's sign-in in front of a route the plugin maps itself, so it answers as the relayed
/// routes do (<c>401</c>, <c>403</c>, <c>502</c>) and its handler reads the person with
/// <see cref="SignedInPerson"/>.
/// </summary>
public static class SignedInRoutes
{
    private const string PersonKey = "assistant.person";

    /// <summary>
    /// Answers only a signed-in person. With <paramref name="action"/>, a person whose principal is a
    /// <see cref="TksPrincipal"/> must also list it; the route carries <see cref="RequiredActionMetadata"/> so
    /// a manifest of the plugin's gated routes can be read from the endpoints.
    /// </summary>
    public static RouteHandlerBuilder RequireSignedIn(this RouteHandlerBuilder route, string? action = null)
    {
        if (action is not null)
            route.WithMetadata(new RequiredActionMetadata(action));

        return route.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var services = http.RequestServices;
            var (person, refusal) = await SignInRefusals.ResolveAsync(
                http, services.GetRequiredService<IPluginPeople>(), services.GetRequiredService<ILoggerFactory>().CreateLogger("TheKrystalShip.Agent.Plugin.SignIn"));
            if (refusal is not null)
                return new RefusalResult(refusal);

            if (action is not null && (person!.Principal is not TksPrincipal principal || !principal.Holds(action)))
            {
                var message = services.GetService<IOptions<TksAuthPeopleOptions>>()?.Value.RefusedMessage ?? "You may not do that.";
                return new RefusalResult(new SignInRefusal(StatusCodes.Status403Forbidden, message, HarnessErrors.Forbidden, false));
            }

            http.Items[PersonKey] = person;
            return await next(context);
        });
    }

    /// <summary>The person a route behind <see cref="RequireSignedIn"/> answers.</summary>
    public static PluginPerson SignedInPerson(this HttpContext http) =>
        http.Items[PersonKey] as PluginPerson
        ?? throw new InvalidOperationException("The route is not behind RequireSignedIn(), so no person was resolved for it.");

    private sealed class RefusalResult(SignInRefusal refusal) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => refusal.WriteAsync(httpContext.Response);
    }
}

/// <summary>Who may read other people's conversations: whoever lists one action.</summary>
internal sealed class ActionReviewAccess(string action) : IPluginReviewAccess
{
    public ValueTask<bool> MayReviewAsync(PluginPerson person, HttpContext http) =>
        ValueTask.FromResult(person.Principal is TksPrincipal principal && principal.Holds(action));
}
