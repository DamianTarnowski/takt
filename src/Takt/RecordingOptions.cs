using System.Collections.Frozen;

namespace Takt;

/// <summary>What an uploaded recording may be. Checked before anything is decoded.</summary>
public sealed record RecordingLimits
{
    /// <summary>The defaults: 64 MB, one hour, every format, and a recording that was cut short is accepted.</summary>
    public static RecordingLimits Default { get; } = new();

    /// <summary>Largest accepted file.</summary>
    public int MaxBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>
    /// Longest accepted recording, by the sound that is really there and has to be decoded, also when an edit list leaves a part of it out.
    /// A file of a few megabytes can hold many hours of silence. One hour of 16 kHz mono WAV takes 115 MB.
    /// </summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Accepted formats.</summary>
    public IReadOnlySet<RecordingFormat> Formats { get; init; } = Enum.GetValues<RecordingFormat>().ToFrozenSet();

    /// <summary>
    /// Whether to take what can be read from a damaged or unfinished file, which then has <see cref="RecordingResult.Done.Complete"/>
    /// set to false. On by default: half a voice message is usually worth keeping.
    /// </summary>
    public bool AcceptIncomplete { get; init; } = true;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBytes);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxDuration, TimeSpan.FromHours(24));
        ArgumentNullException.ThrowIfNull(Formats);
    }
}

/// <summary>Format of the finished recording.</summary>
public enum RecordingOutput
{
    /// <summary>16-bit WAV, which every speech-to-text engine takes.</summary>
    Wav,

    /// <summary>16-bit FLAC: the same samples in about half the bytes.</summary>
    Flac,

    /// <summary>Opus in an Ogg file: small, for storing and playing back.</summary>
    Opus,

    /// <summary>
    /// Bare 16-bit little-endian samples without a header, for programs that take samples: realtime voice APIs or a speech model in the
    /// same process. The receiver has to be told the rate and the number of channels.
    /// </summary>
    Pcm,
}

/// <summary>What to make of the recording. Metadata such as titles, device names and places is always removed.</summary>
public sealed record RecordingRequest
{
    /// <summary>16 kHz mono WAV, the input of Whisper and most other speech models.</summary>
    public static RecordingRequest Speech { get; } = new();

    /// <summary>Output format.</summary>
    public RecordingOutput Output { get; init; } = RecordingOutput.Wav;

    /// <summary>
    /// Samples a second, from 8,000 to 192,000; null keeps the rate of the source, or the nearest of these when it lies outside. Opus
    /// ignores it and always uses 48,000. The result says what it is.
    /// </summary>
    public int? SampleRate { get; init; } = 16_000;

    /// <summary>1 for mono, 2 for stereo. Extra channels are mixed together.</summary>
    public int Channels { get; init; } = 1;

    /// <summary>Bits a second for Opus, from 6,000 to 256,000. The other formats ignore it.</summary>
    public int Bitrate { get; init; } = 32_000;

    /// <summary>
    /// Whether to cut off the silence before the first sound and after the last one, except for a quarter of a second. Off by default.
    /// What is silence follows from the recording itself, and in a noisy place nothing is cut. The recording is decoded twice.
    /// </summary>
    public bool TrimSilence { get; init; }

    internal void Validate()
    {
        if (!Enum.IsDefined(Output)) throw new ArgumentOutOfRangeException(nameof(Output), Output, "There is no such output.");
        if (SampleRate is { } rate && Output != RecordingOutput.Opus)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(rate, 8_000, nameof(SampleRate));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(rate, 192_000, nameof(SampleRate));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(Channels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Channels, 2);
        if (Output != RecordingOutput.Opus) return;
        ArgumentOutOfRangeException.ThrowIfLessThan(Bitrate, 6_000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Bitrate, 256_000);
    }
}
