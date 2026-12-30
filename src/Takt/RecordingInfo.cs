namespace Takt;

/// <summary>File formats Takt recognises.</summary>
public enum RecordingFormat
{
    /// <summary>WebM or Matroska: what Chrome, Edge and Firefox record.</summary>
    WebM,

    /// <summary>MP4, M4A or QuickTime: what iPhones, Safari and most phone recorders write.</summary>
    Mp4,

    /// <summary>Ogg: voice messages from WhatsApp, Telegram and Signal.</summary>
    Ogg,

    /// <summary>MP3.</summary>
    Mp3,

    /// <summary>FLAC.</summary>
    Flac,

    /// <summary>WAV.</summary>
    Wav,
}

/// <summary>Codecs Takt can turn into sound.</summary>
public enum RecordingCodec
{
    /// <summary>Opus.</summary>
    Opus,

    /// <summary>AAC, with or without the HE-AAC extensions.</summary>
    Aac,

    /// <summary>MPEG Layer III.</summary>
    Mp3,

    /// <summary>Vorbis.</summary>
    Vorbis,

    /// <summary>FLAC.</summary>
    Flac,

    /// <summary>Uncompressed samples.</summary>
    Pcm,
}

/// <summary>What a file holds, measured without decoding it.</summary>
/// <param name="Format">Format found in the bytes. The file name and the declared content type play no part.</param>
/// <param name="Codec">Codec of the first audio track.</param>
/// <param name="SampleRate">Samples a second, as the file states.</param>
/// <param name="Channels">Channels, as the file states.</param>
/// <param name="Duration">How long it plays, counted from the audio packets that are really there. The length written in the header is ignored.</param>
/// <param name="Complete">False when the file visibly ends too early or has holes. A recording cut exactly between two packets of a live WebM cannot be told from a whole one.</param>
public readonly record struct RecordingInfo(RecordingFormat Format, RecordingCodec Codec, int SampleRate, int Channels, TimeSpan Duration, bool Complete)
{
    /// <summary>Recognises and measures a file. False when it is not a recording Takt can read.</summary>
    public static bool TryRead(ReadOnlySpan<byte> data, out RecordingInfo info)
    {
        info = default;
        if (Track.Read(data, TimeSpan.MaxValue, keepPackets: false) is not { Verdict: Verdict.Fine } track) return false;
        info = track.Info;
        return true;
    }

    /// <summary>Recognises the format by its first bytes; 8 KB are enough, unless a tag with a picture comes first.</summary>
    public static RecordingFormat? DetectFormat(ReadOnlySpan<byte> data) => Track.Detect(data);
}
