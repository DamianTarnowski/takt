namespace Takt.AI;

/// <summary>What happens to a recording before it goes to a speech-to-text service.</summary>
public sealed record TaktOptions
{
    /// <summary>What may come in. A recording outside the limits ends in a <see cref="RecordingRejectedException"/> before anything is sent.</summary>
    public RecordingLimits Limits { get; init; } = RecordingLimits.Default;

    /// <summary>
    /// What the service gets: by default 16 kHz mono WAV without the silence at both ends. FLAC takes half the bytes, where the service
    /// knows it. With <see cref="RecordingOutput.Pcm"/> the rate is passed on in
    /// <see cref="Microsoft.Extensions.AI.SpeechToTextOptions.SpeechSampleRate"/>.
    /// </summary>
    public RecordingRequest Request { get; init; } = new() { TrimSilence = true };

    /// <summary>
    /// A longer recording is cut at pauses into parts of at most this length. Ten minutes by default, which as 16 kHz mono WAV is 19 MB
    /// and fits in the 25 MB that many services accept. At least 5 seconds; null sends every recording whole.
    /// </summary>
    public TimeSpan? LongestPart { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How many parts of one recording are sent at the same time. Set 1 for a server of your own that takes one after another.</summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>
    /// A part whose loudest tenth of a second stays below this many decibels is silence. It is not sent, because it costs money and models
    /// make up words for it. −60 by default; speech usually reaches −30.
    /// </summary>
    public double SilenceDb { get; init; } = -60;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Limits);
        ArgumentNullException.ThrowIfNull(Request);
        if (LongestPart is { } longest) ArgumentOutOfRangeException.ThrowIfLessThan(longest, TimeSpan.FromSeconds(5), nameof(LongestPart));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrency, 1);
        if (!(SilenceDb <= 0)) throw new ArgumentOutOfRangeException(nameof(SilenceDb), SilenceDb, "Decibels below full scale are not above zero.");
    }
}

/// <summary>The recording was turned away before anything was sent to the service.</summary>
/// <param name="reason">Why, for the program.</param>
/// <param name="message">Why, for the log.</param>
public sealed class RecordingRejectedException(RecordingRejection reason, string message) : Exception(message)
{
    /// <summary>Why, for the program.</summary>
    public RecordingRejection Reason { get; } = reason;
}
