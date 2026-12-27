namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// Which local inference engine serves the chat model. The value selects the
/// <see cref="Interfaces.ILlmClient"/> implementation registered by
/// <c>AddLocalLlm</c>; everything above that interface is identical either way.
/// </summary>
public enum LlmProvider
{
    /// <summary>Ollama's native <c>/api/chat</c> — NDJSON streaming, tool calls parsed by Ollama itself.</summary>
    Ollama,

    /// <summary>llama.cpp's <c>llama-server</c> — OpenAI-compatible <c>/v1/chat/completions</c>, SSE streaming.</summary>
    LlamaCpp,

    /// <summary>
    /// A LiteRT-LM engine in the host's own process, which the host registers as
    /// <see cref="LiteRtLm.ILiteRtLmEngine"/>; tool calls are parsed by the engine.
    /// </summary>
    LiteRtLm,
}

/// <summary>
/// Backend-independent configuration for the chat model. Every knob here means the same thing to
/// every provider, so a host describes the model once and picks the server separately.
/// <para>
/// Provider-specific knobs live on their own options type (<see cref="LlamaCpp.LlamaCppOptions"/>),
/// bound from a nested section. A setting belongs here only when both providers honour it.
/// </para>
/// </summary>
public class LlmBackendOptions
{
    public const string Section = "Llm";

    /// <summary>
    /// Which inference server to talk to. llama.cpp is the default: it runs the same model at the
    /// same speed, exposes the KV-cache, batching and speculative-decoding controls Ollama chooses
    /// for you, and with a draft head reaches roughly 1.8x on the structured output tool arguments
    /// and file bodies are made of.
    /// </summary>
    public LlmProvider Provider { get; set; } = LlmProvider.LlamaCpp;

    /// <summary>Base URL of the inference server — llama-server on 8081, or Ollama on 11434.</summary>
    public string Endpoint { get; set; } = "http://127.0.0.1:8081";

    /// <summary>
    /// Model identifier. Ollama resolves it as a pulled tag (<c>gemma4:12b</c>) and loads it on
    /// demand; llama-server takes whatever name it was launched serving, and the field is only
    /// echoed back in responses.
    /// </summary>
    public string Model { get; set; } = "gemma4:12b";

    /// <summary>
    /// Context window in tokens: what one request has, which token usage is reported against and
    /// compaction decides from (<see cref="Interfaces.ILlmContextWindow"/>).
    /// <para>
    /// Ollama accepts it per request (<c>num_ctx</c>), so for Ollama this is the window. llama-server
    /// fixes its context at launch and divides it between its slots; the window it gives a request is
    /// read from the server's <c>GET /props</c>, and this value stands only until the server has
    /// answered once.
    /// </para>
    /// </summary>
    public int ContextWindow { get; set; } = 32768;

    /// <summary>
    /// How long a connection may take to open. A server that is down or unreachable fails the request
    /// after this, not after the time a generation is allowed.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a streamed request may go without receiving a byte, counted from sending the request
    /// (the server reads the whole prompt before the first token) and again from every line. A stream
    /// that keeps producing never times out however long it runs. The default clears a cold read of a
    /// full window with room to spare.
    /// </summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The longest a buffered request (<see cref="Interfaces.ILlmClient.ChatAsync"/>) may take, in
    /// seconds. A buffered response sends nothing until it is complete, so there is no idle signal to
    /// time and the whole call is capped instead.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// The model family the server runs, as registered (<c>gemma4</c>, <c>qwen3.5</c>). It selects the model profile:
    /// the base prompt, sampling and how the backend renders the family. Unset runs the generic profile. The family is
    /// declared here and never read from <see cref="Model"/>.
    /// </summary>
    public string? Family { get; set; }

    /// <summary>The variant of <see cref="Family"/> the server runs, as registered (<c>12b</c>, <c>e2b</c>).</summary>
    public string? Variant { get; set; }

    /// <summary>The host's own values for the model profile, each one replacing the family's.</summary>
    public Profiles.ModelProfileSettings Profile { get; set; } = new();

    /// <summary>
    /// The models a conversation may be answered by beside <see cref="Model"/>, which every conversation begins with. The
    /// server holds one at a time and loads another when it is asked to (llama-server as a router, a preset for each). llama.cpp
    /// only.
    /// </summary>
    public List<ModelChoiceOptions> Choices { get; set; } = [];

    /// <summary>
    /// Optional RNG seed for sampling. When set, a backend produces reproducible output for an
    /// identical request (same model/options/prompt) — used by the eval harness to isolate a
    /// prompt change's effect from sampling noise. Null (the default) leaves sampling unseeded,
    /// which is the right choice for normal use.
    /// </summary>
    public int? Seed { get; set; }

    /// <summary>
    /// When true, enables the model's thinking/reasoning mode: it generates an internal
    /// chain-of-thought before producing its final answer. Thinking content streams as
    /// <see cref="Models.LlmStreamChunk.ThinkingDelta"/> and is never persisted to conversation
    /// history. Off by default — thinking adds latency and token cost.
    /// <para>
    /// This is the default for a request that does not say (<see cref="Models.LlmRequestOptions.Think"/>).
    /// The value is sent to the backend on every request, in both states. A backend left to its own
    /// default enables reasoning, so "off" has to be said rather than left unsaid.
    /// </para>
    /// </summary>
    public bool Think { get; set; }
}

/// <summary>A model beside the one conversations begin with. Bound from <c>Llm:Choices</c>.</summary>
public sealed class ModelChoiceOptions
{
    /// <summary>The name the server knows it by.</summary>
    public string Model { get; set; } = "";

    /// <summary>Its family, as <see cref="LlmBackendOptions.Family"/>.</summary>
    public string? Family { get; set; }

    /// <summary>Its variant, as <see cref="LlmBackendOptions.Variant"/>.</summary>
    public string? Variant { get; set; }

    /// <summary>The host's own values for its profile, as <see cref="LlmBackendOptions.Profile"/>.</summary>
    public Profiles.ModelProfileSettings Profile { get; set; } = new();
}
