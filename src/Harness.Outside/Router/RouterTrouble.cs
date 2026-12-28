namespace TheKrystalShip.Harness.Outside.Router;

/// <summary>Why OpenRouter did not answer.</summary>
internal enum RouterTrouble
{
    /// <summary>Anything a person can only try again.</summary>
    Other,

    /// <summary>The key is none, or was taken back.</summary>
    SignedOut,

    /// <summary>The account has no money left for a model that costs some.</summary>
    NoCredits,

    /// <summary>The free requests of the day are used.</summary>
    NoFreeRequests,

    /// <summary>Whoever runs the model turns it away for now.</summary>
    Busy,

    /// <summary>OpenRouter is not reached from here.</summary>
    Unreachable,
}

/// <summary>A request that was not answered. Its message is for the person.</summary>
internal sealed class RouterException(RouterTrouble trouble, string message) : Exception(message)
{
    public RouterTrouble Trouble => trouble;

    /// <summary>What a refusal means.</summary>
    /// <param name="model">The model asked, as people call it.</param>
    public static RouterException Of(int status, RouterError? error, string model)
    {
        var why = error?.Message ?? "";
        var byMaker = error?.Metadata?.ProviderName is not null;
        return (error?.Code ?? status) switch
        {
            401 when !byMaker => new(RouterTrouble.SignedOut, "OpenRouter is not signed in, so it cannot answer. Sign in to it and ask again."),
            402 => new(RouterTrouble.NoCredits, "OpenRouter has no credits left for this model. Pick another one, or add credits to your account."),
            429 when !byMaker && why.Contains("per-day", StringComparison.OrdinalIgnoreCase) => new(RouterTrouble.NoFreeRequests, "The free requests of today are used. Pick a model that is not free, or wait for tomorrow."),
            408 or 429 or 500 or 502 or 503 or 504 or 524 or 529 => new(RouterTrouble.Busy, $"{model} is overloaded. Ask again in a moment, or pick another model."),
            _ => new(RouterTrouble.Other, $"OpenRouter could not answer: {(why.Length > 0 ? why : $"status {status}")}"),
        };
    }
}
