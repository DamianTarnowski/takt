using Microsoft.Extensions.AI;

namespace Takt.AI;

/// <summary>What Takt found in a recording and what it sent. <see cref="TaktExtensions.GetTaktReport(SpeechToTextResponse)"/> gives it back.</summary>
/// <param name="Source">What came in.</param>
/// <param name="Complete">False when the recording was cut short or damaged and only what could be read was sent.</param>
/// <param name="Parts">The recording in order, silent parts included.</param>
public sealed record TaktReport(RecordingInfo Source, bool Complete, IReadOnlyList<TaktPart> Parts)
{
    /// <summary>True when there was nothing but silence. Nothing was sent then, and the text is empty.</summary>
    public bool Silent => Parts.All(p => p.Silent);

    /// <summary>How much sound was sent, which is what most services charge for.</summary>
    public TimeSpan Sent => Parts.Where(p => !p.Silent).Aggregate(TimeSpan.Zero, (sum, p) => sum + p.Duration);
}

/// <summary>One part of a recording.</summary>
/// <param name="Start">Where it begins in the recording.</param>
/// <param name="Duration">How long it plays.</param>
/// <param name="LoudestDb">Level of its loudest tenth of a second, in decibels below full scale.</param>
/// <param name="Silent">True when it was not sent, because it is silence.</param>
/// <param name="Response">
/// What the service answered, with times counted from the beginning of this part. Null for silence and when the text was streamed.
/// </param>
public sealed record TaktPart(TimeSpan Start, TimeSpan Duration, double LoudestDb, bool Silent, SpeechToTextResponse? Response = null);
