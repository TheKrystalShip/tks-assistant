namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// What came of an operation on a voice connection: it worked, or it did not and here is why.
/// </summary>
/// <remarks>
/// <para>
/// A voice operation fails for reasons that are nobody's mistake — the bot is in no channel, the
/// connection went away mid-write, somebody cut the answer off — and each of those is something a
/// surface says out loud to the person who asked. That is why the failure carries a sentence rather
/// than a code: the caller's job is to repeat it, not to interpret it.
/// </para>
/// <para>
/// <b>An exception is the wrong shape for these.</b> None of them is exceptional and all of them are
/// expected, so throwing would put the ordinary case in a catch block and cost a stack trace for a
/// thing that is going to be turned into one line of chat.
/// </para>
/// </remarks>
public class VoiceResult
{
    public bool IsSuccess { get; }
    public string? Error { get; }
    public bool IsFailure => !IsSuccess;

    private protected VoiceResult(bool isSuccess, string? error)
    {
        if (isSuccess && error is not null)
            throw new InvalidOperationException("A successful result cannot carry an error.");

        if (!isSuccess && error is null)
            throw new InvalidOperationException("A failed result must say why.");

        IsSuccess = isSuccess;
        Error = error;
    }

    public static VoiceResult Success() => new(true, null);

    public static VoiceResult Failure(string error) => new(false, error);

    public static VoiceResult<T> Success<T>(T value) => VoiceResult<T>.Success(value);

    public static VoiceResult<T> Failure<T>(string error) => VoiceResult<T>.Failure(error);
}

/// <inheritdoc cref="VoiceResult"/>
/// <typeparam name="T">What a successful operation produced.</typeparam>
public sealed class VoiceResult<T> : VoiceResult
{
    public T? Value { get; }

    private VoiceResult(bool isSuccess, T? value, string? error) : base(isSuccess, error)
    {
        if (isSuccess && value is null)
            throw new InvalidOperationException("A successful result must have a value.");

        Value = value;
    }

    public static VoiceResult<T> Success(T value) => new(true, value, null);

    public static new VoiceResult<T> Failure(string error) => new(false, default, error);
}
