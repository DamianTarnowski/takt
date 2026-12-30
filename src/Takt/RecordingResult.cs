namespace Takt;

/// <summary>Why a file was turned away.</summary>
public enum RecordingRejection
{
    /// <summary>No bytes.</summary>
    Empty,

    /// <summary>More bytes than <see cref="RecordingLimits.MaxBytes"/>.</summary>
    TooManyBytes,

    /// <summary>Not one of the formats Takt knows.</summary>
    UnknownFormat,

    /// <summary>A known format that <see cref="RecordingLimits.Formats"/> leaves out.</summary>
    FormatNotAllowed,

    /// <summary>A known format with a codec Takt cannot decode, or without any audio track.</summary>
    UnsupportedCodec,

    /// <summary>Plays longer than <see cref="RecordingLimits.MaxDuration"/>.</summary>
    TooLong,

    /// <summary>Nothing can be read from it.</summary>
    Damaged,

    /// <summary>Cut short or with holes, while <see cref="RecordingLimits.AcceptIncomplete"/> is off.</summary>
    Incomplete,
}

/// <summary>A finished recording or the reason there is none. A bad file is an ordinary outcome here, not an exception.</summary>
public abstract record RecordingResult
{
    private RecordingResult() { }

    /// <summary>The finished recording.</summary>
    /// <param name="Bytes">The encoded file, without metadata.</param>
    /// <param name="Output">Its format.</param>
    /// <param name="Duration">How long it plays.</param>
    /// <param name="Complete">False when the source was cut short or damaged and this is what could be read.</param>
    /// <param name="LoudestDb">
    /// Level of the loudest tenth of a second, in decibels below full scale. Speech usually reaches −30 or more. Below about −60 there
    /// is nothing to transcribe. See <see cref="MayHoldSpeech"/>.
    /// </param>
    /// <param name="Source">What came in.</param>
    public sealed record Done(byte[] Bytes, RecordingOutput Output, TimeSpan Duration, bool Complete, double LoudestDb, RecordingInfo Source) : RecordingResult
    {
        /// <summary>Samples a second in <see cref="Bytes"/>. Whoever gets <see cref="RecordingOutput.Pcm"/> has to be told.</summary>
        public int SampleRate { get; init; }

        /// <summary>Where it begins in the source: more than zero when <see cref="RecordingRequest.TrimSilence"/> cut something off.</summary>
        public TimeSpan Start { get; init; }

        /// <summary>
        /// How many decibels the loud moments stand above the quiet ones, in the band of speech. Steady noise, such as a fan, has 1 or 2,
        /// speech usually more than 10, and about 7 in noise as loud as itself. Null below one second, which is too short to tell.
        /// </summary>
        public double? VariationDb { get; init; }

        /// <summary>
        /// False when there is surely nothing to transcribe: silence, or a noise that never changes. Whisper makes up words for both. True does
        /// not mean that somebody speaks: a door or a passing car is enough.
        /// </summary>
        public bool MayHoldSpeech => Speech.Possible(LoudestDb, VariationDb);

        /// <summary>Content type to store and serve the file with.</summary>
        public string ContentType => TypeOf(Output);

        /// <summary>File name extension with the dot. Some speech-to-text services go by it.</summary>
        public string Extension => ExtensionOf(Output);
    }

    /// <summary>The finished recording in several files, cut in quiet moments. Only <see cref="Recording.Split"/> returns it.</summary>
    /// <param name="Parts">The files in order, at least one, without gaps and repetitions.</param>
    /// <param name="Output">Their format.</param>
    /// <param name="Duration">How long all of them play.</param>
    /// <param name="Complete">False when the source was cut short or damaged and this is what could be read.</param>
    /// <param name="Source">What came in.</param>
    public sealed record Split(IReadOnlyList<RecordingPart> Parts, RecordingOutput Output, TimeSpan Duration, bool Complete, RecordingInfo Source) : RecordingResult
    {
        /// <summary>Samples a second in every part. Whoever gets <see cref="RecordingOutput.Pcm"/> has to be told.</summary>
        public int SampleRate { get; init; }

        /// <summary>Content type to store and serve the files with.</summary>
        public string ContentType => TypeOf(Output);

        /// <summary>File name extension with the dot. Some speech-to-text services go by it.</summary>
        public string Extension => ExtensionOf(Output);
    }

    /// <summary>The file was turned away.</summary>
    /// <param name="Reason">Why, for the program.</param>
    /// <param name="Message">Why, for the log.</param>
    public sealed record Rejected(RecordingRejection Reason, string Message) : RecordingResult;

    private static string TypeOf(RecordingOutput output) => output switch
    {
        RecordingOutput.Flac => "audio/flac",
        RecordingOutput.Opus => "audio/ogg",
        RecordingOutput.Pcm => "audio/pcm",
        _ => "audio/wav",
    };

    private static string ExtensionOf(RecordingOutput output) => output switch
    {
        RecordingOutput.Flac => ".flac",
        RecordingOutput.Opus => ".ogg",
        RecordingOutput.Pcm => ".pcm",
        _ => ".wav",
    };
}

/// <summary>One file of a recording cut in several.</summary>
/// <param name="Bytes">The encoded file, without metadata.</param>
/// <param name="Start">Where it begins in the source. Add it to the times that speech-to-text gives.</param>
/// <param name="Duration">How long it plays.</param>
/// <param name="LoudestDb">As in <see cref="RecordingResult.Done.LoudestDb"/>.</param>
public sealed record RecordingPart(byte[] Bytes, TimeSpan Start, TimeSpan Duration, double LoudestDb)
{
    /// <summary>As in <see cref="RecordingResult.Done.VariationDb"/>.</summary>
    public double? VariationDb { get; init; }

    /// <summary>As in <see cref="RecordingResult.Done.MayHoldSpeech"/>. A part for which it is false need not be transcribed.</summary>
    public bool MayHoldSpeech => Speech.Possible(LoudestDb, VariationDb);
}

internal static class Speech
{
    private const double Silence = -60, Steady = 3; // decibels; measured in docs/roadmap.md

    public static bool Possible(double loudest, double? variation) => loudest >= Silence && !(variation < Steady);
}
