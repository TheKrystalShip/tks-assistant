using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Service.Push;

/// <summary>Registering a browser for confirmation notifications, and the route a notification's buttons reach.</summary>
public static class PushEndpoints
{
    /// <summary>
    /// Maps <c>GET /push/key</c>, <c>POST</c>/<c>DELETE /push/subscribe</c> and <c>GET /push/devices</c>
    /// on <paramref name="routes"/>, and the anonymous <c>POST /push/actions/{handle}</c> on
    /// <paramref name="open"/> — a route a host's own authentication must not stand in front of.
    /// </summary>
    public static IEndpointRouteBuilder MapAssistantPush<TAction>(
        this IEndpointRouteBuilder routes, IEndpointRouteBuilder open)
    {
        // The application server key a browser subscribes against. Public by definition — it is handed
        // to every subscriber and is what a push service verifies this host's tokens with.
        routes.MapGet("/push/key", (
            HttpContext http, IAssistantCallers callers,
            IPushSubscriptionStore subscriptions, IOptions<AssistantPushOptions> options) =>
            callers.Caller(http) is null
                ? Results.Unauthorized()
                : Results.Ok(new PushKeyResponse(subscriptions.Keys().PublicKey, options.Value.Enabled)));

        // Register this browser. The subscription's keys come from the browser and mean nothing to anyone
        // else: they are what the payload is encrypted to, so this host can send to that device and the
        // push service routing it cannot read what it carries.
        routes.MapPost("/push/subscribe", (
            PushSubscribeRequest request, HttpContext http,
            IAssistantCallers callers, IPushSubscriptionStore subscriptions) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(request.Endpoint)
                || string.IsNullOrWhiteSpace(request.P256dh)
                || string.IsNullOrWhiteSpace(request.Auth))
                return Results.BadRequest(new { error = "A subscription needs an endpoint and both keys." });

            if (!Uri.TryCreate(request.Endpoint, UriKind.Absolute, out var endpoint)
                || endpoint.Scheme != Uri.UriSchemeHttps)
                return Results.BadRequest(new { error = "A push endpoint must be an absolute https URL." });

            // The page origin is recorded, never trusted and never branched on: it is here so that a
            // second surface registering against this same assistant needs no schema change, not as a
            // check.
            subscriptions.Register(
                caller.OwnerKey,
                new PushSubscription(request.Endpoint, request.P256dh, request.Auth),
                http.Request.Headers.Origin.FirstOrDefault());

            return Results.NoContent();
        });

        // Forget this browser, at its owner's request. Scoped to them: an endpoint is not a handle on
        // somebody else's device.
        // [FromBody] is required, not decorative: a DELETE never infers one, and without it the route
        // fails to build — which takes the whole endpoint graph with it rather than just this route.
        routes.MapDelete("/push/subscribe", (
            [FromBody] PushUnsubscribeRequest request, HttpContext http,
            IAssistantCallers callers, IPushSubscriptionStore subscriptions) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            subscriptions.Unregister(caller.OwnerKey, request.Endpoint ?? string.Empty);
            // Idempotent: a browser that unsubscribed locally and then told us is the ordinary sequence,
            // and there being no row to delete is that sequence completing rather than an error.
            return Results.NoContent();
        });

        // Whether THIS browser is registered, which is the only question its settings screen can ask —
        // it knows its own endpoint and nothing about the others.
        routes.MapGet("/push/devices", (HttpContext http, IAssistantCallers callers, IPushSubscriptionStore subscriptions) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var endpoints = subscriptions.For(caller.OwnerKey)
                .Select(d => d.Subscription.Endpoint)
                .ToArray();
            return Results.Ok(new PushDevicesResponse(endpoints));
        });

        // Redeem a notification's button.
        //
        // ANONYMOUS, and deliberately so: a service worker wakes on an OS push with no page, no bearer
        // and nothing it could sign with. The handle is the whole credential — unguessable, single-use,
        // and dead with the action it points at. What it is NOT is a way to act without authority: the
        // person comes off the handle and what they may do is asked of the host HERE, at the tap, and
        // again when the action runs. A handle minted while somebody held a grant does not keep it.
        open.MapPost("/push/actions/{handle}", async (
            string handle,
            IPushActionStore pushActions,
            IAssistantCallers callers,
            IConfirmationPushHost<TAction> host,
            PushConfirmationRunner<TAction> runner,
            IOptions<AssistantPushOptions> options,
            CancellationToken ct) =>
        {
            if (!pushActions.TryTake(handle, out var pushed))
                return Results.Ok(new PushActionResponse(false, "That notification is no longer valid."));

            // The identity was recorded when the action was staged; who it is now is resolved HERE, by the
            // host. So the session this tap does not have is the only thing missing, and somebody who may
            // no longer act at all acts for nobody.
            if (await callers.ResolveRecordedAsync(pushed.Stager, ct) is not { } stager)
                return Results.Ok(new PushActionResponse(false, "You are no longer allowed to run that action."));

            if (pushed.Verb == PushActionVerb.Cancel)
            {
                // Cancelling is taking the handle and doing nothing with it: the staged action is consumed
                // and can never run. It needs no authority — declining to act is not an action.
                host.TryTake(pushed.ConfirmationHandle, stager, out _);
                return Results.Ok(new PushActionResponse(true, "Cancelled."));
            }

            // A host that cannot carry an action out from here says why, and the action stays where it
            // was staged rather than being spent on a tap that could not run it.
            if (options.Value.ConfirmUnavailable is { Length: > 0 } unavailable)
                return Results.Ok(new PushActionResponse(false, unavailable));

            if (!host.TryTake(pushed.ConfirmationHandle, stager, out var action))
                return Results.Ok(new PushActionResponse(false, "That action has already been handled or has expired."));

            // Asked now so the tap can say no at once; asked again when the action runs, which is the
            // answer that decides it.
            if (!await host.AllowedAsync(action, stager, ct))
                return Results.Ok(new PushActionResponse(false, "You are no longer allowed to run that action."));

            // Started, NOT awaited. The caller is a service worker the browser will terminate long before
            // a slow action finishes, and holding the request open means the tap appears to do nothing at
            // all while the work runs. The verdict comes back as a second push, to the device that
            // approved it.
            runner.Start(action, pushed, stager);

            // What is claimed here is only what is known here: it was approved and it has been started.
            return Results.Ok(new PushActionResponse(
                true, $"Confirmed — running the {host.Describe(action).Verb} now. I'll let you know how it goes."));
        });

        return routes;
    }
}
