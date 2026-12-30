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
    /// is nothing to transcribe, and speech models tend to invent words when given silence.
    /// </param>
    /// <param name="Source">What came in.</param>
    public sealed record Done(byte[] Bytes, RecordingOutput Output, TimeSpan Duration, bool Complete, double LoudestDb, RecordingInfo Source) : RecordingResult
    {
        /// <summary>Content type to store and serve the file with.</summary>
        public string ContentType => Output switch
        {
            RecordingOutput.Flac => "audio/flac",
            RecordingOutput.Opus => "audio/ogg",
            _ => "audio/wav",
        };

        /// <summary>File name extension with the dot. Some speech-to-text services go by it.</summary>
        public string Extension => Output switch
        {
            RecordingOutput.Flac => ".flac",
            RecordingOutput.Opus => ".ogg",
            _ => ".wav",
        };
    }

    /// <summary>The file was turned away.</summary>
    /// <param name="Reason">Why, for the program.</param>
    /// <param name="Message">Why, for the log.</param>
    public sealed record Rejected(RecordingRejection Reason, string Message) : RecordingResult;
}
