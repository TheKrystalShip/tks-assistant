namespace TheKrystalShip.Llm.Tokenizers;

/// <summary>Why a tokenizer could not be loaded for counting.</summary>
public enum TokenizerRefusal
{
    /// <summary>The tokenizer loaded.</summary>
    None = 0,

    /// <summary>The bytes are not a well-formed model or container.</summary>
    Malformed,

    /// <summary>The model's algorithm is not byte-pair encoding.</summary>
    UnsupportedModelType,

    /// <summary>The model asks for a normalizer other than identity.</summary>
    UnsupportedNormalizer,

    /// <summary>The model's settings combine in a way the encoder does not reproduce exactly.</summary>
    UnsupportedSetting,

    /// <summary>The file carries a HuggingFace tokenizer, which this reader does not interpret.</summary>
    HuggingFaceTokenizer,

    /// <summary>The file declares no tokenizer section.</summary>
    NoTokenizer,
}

/// <summary>
/// The outcome of loading a tokenizer: an encoder, or the reason the tokens of a text cannot be counted
/// exactly. A refused model is never given an approximate encoder.
/// </summary>
public sealed class SentencePieceLoadResult
{
    private SentencePieceLoadResult(SentencePieceEncoder? encoder, TokenizerRefusal refusal, string reason)
    {
        Encoder = encoder;
        Refusal = refusal;
        Reason = reason;
    }

    /// <summary>The encoder, when <see cref="Succeeded"/>.</summary>
    public SentencePieceEncoder? Encoder { get; }

    /// <summary>What stopped the load, or <see cref="TokenizerRefusal.None"/>.</summary>
    public TokenizerRefusal Refusal { get; }

    /// <summary>A sentence saying why the tokens cannot be counted; empty when the load succeeded.</summary>
    public string Reason { get; }

    public bool Succeeded => Encoder is not null;

    internal static SentencePieceLoadResult Loaded(SentencePieceEncoder encoder) =>
        new(encoder, TokenizerRefusal.None, string.Empty);

    internal static SentencePieceLoadResult Refused(TokenizerRefusal refusal, string reason) =>
        new(null, refusal, reason);
}
