using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace Takt.AI;

/// <summary>
/// Stands in front of a speech-to-text service. It checks the recording against the limits, turns it into what the service takes, leaves
/// silence out, cuts a long recording at pauses, sends the parts at the same time and joins the text, with times counted from the
/// beginning of the recording that came in.
/// </summary>
/// <remarks>
/// Silence gives an empty text and does not reach the service. A recording that breaks the limits or cannot be read ends in a
/// <see cref="RecordingRejectedException"/>. Do not pass on the content type of the original in the options: the service gets another file.
/// </remarks>
public sealed class TaktSpeechToTextClient : DelegatingSpeechToTextClient
{
    private readonly TaktOptions _options;

    /// <summary>Puts Takt in front of <paramref name="innerClient"/>.</summary>
    /// <param name="innerClient">The client of the service.</param>
    /// <param name="options">Limits, the length of parts and the rest; null for the defaults.</param>
    public TaktSpeechToTextClient(ISpeechToTextClient innerClient, TaktOptions? options = null) : base(innerClient)
    {
        _options = options ?? new();
        _options.Validate();
    }

    /// <summary>Sends the recording and returns the whole text. When one part fails, the others are cancelled and its exception is thrown.</summary>
    /// <exception cref="RecordingRejectedException">The recording breaks the limits or cannot be read. Nothing was sent.</exception>
    public override async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        var work = await PrepareAsync(audioSpeechStream, options, cancellationToken).ConfigureAwait(false);
        await Parallel.ForEachAsync(work.ToSend, new ParallelOptions { MaxDegreeOfParallelism = _options.MaxConcurrency, CancellationToken = cancellationToken }, async (at, ct) =>
        {
            using var sound = work.Take(at);
            var answer = await InnerClient.GetTextAsync(sound, work.Options, ct).ConfigureAwait(false);
            work.Parts[at] = work.Parts[at] with { Response = answer };
        }).ConfigureAwait(false);

        var whole = new SpeechToTextResponse();
        var seam = new Seam();
        foreach (var part in work.Parts)
        {
            if (part.Response is not { } answer) continue;
            seam.NextPart();
            foreach (var content in answer.Contents) whole.Contents.Add(seam.Pass(content));
            if (answer.Text.Length > 0)
            {
                whole.StartTime ??= Place(part, answer.StartTime, TimeSpan.Zero);
                whole.EndTime = Place(part, answer.EndTime, part.Duration);
            }
            whole.ModelId ??= answer.ModelId;
            whole.ResponseId ??= answer.ResponseId;
            if (answer.Usage is { } usage) (whole.Usage ??= new()).Add(usage);
        }
        if (work.ToSend.Count == 1) whole.RawRepresentation = work.Parts[work.ToSend[0]].Response!.RawRepresentation;
        whole.AdditionalProperties = Common(work.Parts);
        whole.AdditionalProperties[TaktExtensions.Key] = work.Report();
        return whole;
    }

    /// <summary>
    /// Sends the recording and returns the text in order as it comes, so that the beginning of a long recording is there before its end is
    /// done. When a part fails, all the text before it has already been returned. The last update has no text, only the
    /// <see cref="TaktReport"/>.
    /// </summary>
    /// <exception cref="RecordingRejectedException">The recording breaks the limits or cannot be read. Nothing was sent.</exception>
    public override async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
        Stream audioSpeechStream, SpeechToTextOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var work = await PrepareAsync(audioSpeechStream, options, cancellationToken).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ahead = new Queue<(TaktPart Part, ChannelReader<SpeechToTextResponseUpdate> Updates, Task Listening)>();
        var seam = new Seam();
        try
        {
            for (var next = 0; next < work.ToSend.Count || ahead.Count > 0;)
            {
                while (next < work.ToSend.Count && ahead.Count < _options.MaxConcurrency)
                {
                    var at = work.ToSend[next++];
                    var channel = Channel.CreateUnbounded<SpeechToTextResponseUpdate>(new() { SingleReader = true, SingleWriter = true });
                    ahead.Enqueue((work.Parts[at], channel.Reader, ListenAsync(work.Take(at), work.Options, channel.Writer, stop.Token)));
                }
                var (part, updates, _) = ahead.Peek();
                seam.NextPart();
                await foreach (var update in updates.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    // The sessions with the service begin and end with every part, ours only once.
                    if (update.Contents.Count == 0 && (update.Kind == SpeechToTextResponseUpdateKind.SessionOpen || update.Kind == SpeechToTextResponseUpdateKind.SessionClose)) continue;
                    yield return new()
                    {
                        Kind = update.Kind,
                        Contents = [.. update.Contents.Select(seam.Pass)],
                        StartTime = Place(part, update.StartTime, TimeSpan.Zero),
                        EndTime = Place(part, update.EndTime, part.Duration),
                        ModelId = update.ModelId,
                        ResponseId = update.ResponseId,
                        RawRepresentation = update.RawRepresentation,
                        AdditionalProperties = update.AdditionalProperties,
                    };
                }
                ahead.Dequeue();
            }
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionClose, AdditionalProperties = new() { [TaktExtensions.Key] = work.Report() } };
        }
        finally
        {
            // Also when the caller stops reading in the middle: nothing may go on in the background, because it costs money.
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(ahead.Select(a => a.Listening)).ConfigureAwait(false);
        }
    }

    /// <summary>Passes on what the service says about one part. It never throws: an exception comes out where the channel is read.</summary>
    private async Task ListenAsync(MemoryStream sound, SpeechToTextOptions? options, ChannelWriter<SpeechToTextResponseUpdate> updates, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            using (sound)
                await foreach (var update in InnerClient.GetStreamingTextAsync(sound, options, ct).ConfigureAwait(false)) updates.TryWrite(update);
        }
        catch (Exception e)
        {
            failure = e;
        }
        updates.TryComplete(failure);
    }

    private async Task<Work> PrepareAsync(Stream recording, SpeechToTextOptions? options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recording);
        // Decoding an hour of sound takes seconds of a processor, and the caller may be a window.
        var result = await Task.Run(() => _options.LongestPart is { } longest
            ? Recording.SplitAsync(recording, longest, _options.Request, _options.Limits, ct)
            : Recording.ProcessAsync(recording, _options.Request, _options.Limits, ct), ct).ConfigureAwait(false);
        var (parts, info, complete, rate) = result switch
        {
            RecordingResult.Done done => ([new(done.Bytes, done.Start, done.Duration, done.LoudestDb)], done.Source, done.Complete, done.SampleRate),
            RecordingResult.Split split => (split.Parts, split.Source, split.Complete, split.SampleRate),
            RecordingResult.Rejected no => throw new RecordingRejectedException(no.Reason, no.Message),
            _ => throw new InvalidOperationException($"Takt does not know {result.GetType().Name}."),
        };
        if (_options.Request.Output == RecordingOutput.Pcm || options?.SpeechSampleRate is not null)
        {
            options = options?.Clone() ?? new();
            options.SpeechSampleRate = rate;
        }
        return new(parts, _options.SilenceDb, info, complete, options);
    }

    /// <summary>Counts a time from the beginning of the recording. A service that gives none, or one behind the end of the part, gets the bounds of the part.</summary>
    private static TimeSpan Place(TaktPart part, TimeSpan? time, TimeSpan otherwise)
    {
        var inside = time ?? otherwise;
        return part.Start + (inside < TimeSpan.Zero ? TimeSpan.Zero : inside > part.Duration ? part.Duration : inside);
    }

    /// <summary>
    /// What the service says the same about every part, such as the name of the provider. What differs, such as the price of a part, would
    /// be wrong for the whole; it is in <see cref="TaktPart.Response"/>.
    /// </summary>
    private static AdditionalPropertiesDictionary Common(TaktPart[] parts)
    {
        AdditionalPropertiesDictionary? common = null;
        foreach (var part in parts)
        {
            if (part.Response is not { } answer) continue;
            if (common is null) common = answer.AdditionalProperties?.Clone() ?? [];
            else
                foreach (var (key, value) in common.ToArray())
                    if (answer.AdditionalProperties is not { } own || !own.TryGetValue(key, out var other) || !Equals(value, other)) common.Remove(key);
        }
        return common ?? [];
    }

    /// <summary>One recording on its way to the service.</summary>
    private sealed class Work
    {
        private readonly RecordingPart?[] _sounds;
        private readonly RecordingInfo _source;
        private readonly bool _complete;

        public Work(IReadOnlyList<RecordingPart> sounds, double silenceDb, RecordingInfo source, bool complete, SpeechToTextOptions? options)
        {
            (_sounds, _source, _complete, Options) = ([.. sounds], source, complete, options);
            Parts = [.. sounds.Select(s => new TaktPart(s.Start, s.Duration, s.LoudestDb, s.LoudestDb < silenceDb))];
            ToSend = [.. Enumerable.Range(0, Parts.Length).Where(i => !Parts[i].Silent)];
        }

        public TaktPart[] Parts { get; }

        public List<int> ToSend { get; }

        public SpeechToTextOptions? Options { get; }

        /// <summary>Gives the sound of a part away, so that its memory is free as soon as it has been sent.</summary>
        public MemoryStream Take(int at)
        {
            var sound = _sounds[at]!.Bytes;
            _sounds[at] = null;
            return new(sound, writable: false);
        }

        public TaktReport Report() => new(_source, _complete, Parts);
    }

    /// <summary>Puts a space between the text of two parts, where the language has spaces.</summary>
    private sealed class Seam
    {
        private char _last = ' ';
        private bool _open;

        public void NextPart() => _open = true;

        public AIContent Pass(AIContent content)
        {
            if (content is not TextContent { Text.Length: > 0 } text) return content;
            var words = text.Text;
            var tight = !_open || char.IsWhiteSpace(_last) || char.IsWhiteSpace(words[0]) || (HasNoSpaces(_last) && HasNoSpaces(words[0]));
            (_open, _last) = (false, words[^1]);
            return tight ? text : new TextContent(" " + words) { Annotations = text.Annotations, AdditionalProperties = text.AdditionalProperties, RawRepresentation = text.RawRepresentation };
        }

        /// <summary>Chinese and Japanese, with their punctuation.</summary>
        private static bool HasNoSpaces(char c) => c is >= '\u3000' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF';
    }
}
