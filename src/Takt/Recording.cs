using System.Buffers;

namespace Takt;

/// <summary>Turns an uploaded file into a recording that is safe to store, play and transcribe.</summary>
public static class Recording
{
    /// <summary>Checks the file against the limits, then decodes, mixes, resamples and encodes it.</summary>
    /// <exception cref="ArgumentException">The request itself makes no sense. A bad file never throws.</exception>
    public static RecordingResult Process(ReadOnlyMemory<byte> data, RecordingRequest? request = null, RecordingLimits? limits = null, CancellationToken ct = default) =>
        Process(data, null, request, limits, ct);

    /// <summary>
    /// Does the same as <see cref="Process(ReadOnlyMemory{byte}, RecordingRequest?, RecordingLimits?, CancellationToken)"/>, but returns
    /// files that play no longer than <paramref name="longestPart"/>, as <see cref="RecordingResult.Split"/>. Every cut falls in the
    /// quietest moment of a stretch of up to 30 seconds, which in speech is a pause. The search does not go beyond that stretch.
    /// Services for speech-to-text limit the size of one file, and several parts can be transcribed at once.
    /// </summary>
    /// <exception cref="ArgumentException">The request itself makes no sense, or <paramref name="longestPart"/> is under 5 seconds. A bad file never throws.</exception>
    public static RecordingResult Split(ReadOnlyMemory<byte> data, TimeSpan longestPart, RecordingRequest? request = null, RecordingLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(longestPart, TimeSpan.FromSeconds(5));
        return Process(data, longestPart, request, limits, ct);
    }

    private static RecordingResult Process(ReadOnlyMemory<byte> data, TimeSpan? longestPart, RecordingRequest? request, RecordingLimits? limits, CancellationToken ct)
    {
        request ??= RecordingRequest.Speech;
        request.Validate();
        ct.ThrowIfCancellationRequested();
        limits ??= RecordingLimits.Default;
        limits.Validate();
        if (CheckStart(data.Span, limits) is { } no) return no;
        var track = Track.Read(data.Span, limits.MaxDuration, keepPackets: true);
        return Refusal(track, limits) ?? Engine.Process(data, track, request, limits, longestPart, ct);
    }

    /// <summary>
    /// Reads at most one byte over <see cref="RecordingLimits.MaxBytes"/> from the stream and processes what came. Decoding is CPU work
    /// done without yielding; the caller decides how many recordings run at once.
    /// </summary>
    public static Task<RecordingResult> ProcessAsync(Stream content, RecordingRequest? request = null, RecordingLimits? limits = null, CancellationToken ct = default) =>
        ProcessAsync(content, null, request, limits, ct);

    /// <summary>
    /// Reads the stream as <see cref="ProcessAsync(Stream, RecordingRequest?, RecordingLimits?, CancellationToken)"/> does and cuts the
    /// recording as <see cref="Split"/> does.
    /// </summary>
    /// <exception cref="ArgumentException">The request itself makes no sense, or <paramref name="longestPart"/> is under 5 seconds. A bad file never throws.</exception>
    public static Task<RecordingResult> SplitAsync(Stream content, TimeSpan longestPart, RecordingRequest? request = null, RecordingLimits? limits = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(longestPart, TimeSpan.FromSeconds(5));
        return ProcessAsync(content, longestPart, request, limits, ct);
    }

    private static async Task<RecordingResult> ProcessAsync(Stream content, TimeSpan? longestPart, RecordingRequest? request, RecordingLimits? limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        request ??= RecordingRequest.Speech;
        request.Validate();
        limits ??= RecordingLimits.Default;
        limits.Validate();
        var known = content.CanSeek ? Math.Max(0, content.Length - content.Position) : 0;
        if (known > limits.MaxBytes) return TooManyBytes(limits);
        using var buffer = new MemoryStream((int)known);
        var chunk = ArrayPool<byte>.Shared.Rent(81_920);
        try
        {
            int read;
            var looked = false;
            // One byte over the limit is enough to know, so no more is asked for.
            while ((read = await content.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limits.MaxBytes + 1L - buffer.Length)), ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limits.MaxBytes) return TooManyBytes(limits);
                buffer.Write(chunk, 0, read);
                if (looked || !Track.IsCertain(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))) continue;
                looked = true;
                if (CheckStart(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), limits) is { } no) return no;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return Process(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), longestPart, request, limits, ct);
    }

    private static RecordingResult.Rejected? CheckStart(ReadOnlySpan<byte> data, RecordingLimits limits)
    {
        if (data.IsEmpty) return new(RecordingRejection.Empty, "The file is empty.");
        if (data.Length > limits.MaxBytes) return TooManyBytes(limits);
        if (RecordingInfo.DetectFormat(data) is not { } format) return new(RecordingRejection.UnknownFormat, "Not a WebM, MP4, Ogg, MP3, FLAC or WAV file.");
        return limits.Formats.Contains(format) ? null : new(RecordingRejection.FormatNotAllowed, $"{format} files are not accepted here.");
    }

    private static RecordingResult.Rejected? Refusal(Track track, RecordingLimits limits) => track.Verdict switch
    {
        Verdict.TooLong => TooLong(limits),
        Verdict.Unsupported => new(RecordingRejection.UnsupportedCodec, $"The {track.Format} file has {track.Problem}."),
        Verdict.Damaged => new(RecordingRejection.Damaged, $"The {track.Format} file is damaged: {track.Problem}."),
        _ when !track.Complete && !limits.AcceptIncomplete => Incomplete(track),
        _ => null,
    };

    internal static RecordingResult.Rejected Incomplete(Track track) => new(RecordingRejection.Incomplete, $"The {track.Format} file is cut short or has holes.");

    internal static RecordingResult.Rejected TooLong(RecordingLimits limits) => new(RecordingRejection.TooLong, $"The recording plays longer than the limit of {limits.MaxDuration}.");

    private static RecordingResult.Rejected TooManyBytes(RecordingLimits limits) => new(RecordingRejection.TooManyBytes, $"The file is over {limits.MaxBytes} bytes.");
}
