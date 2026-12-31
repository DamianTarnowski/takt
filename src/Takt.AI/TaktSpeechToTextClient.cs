using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace Takt.AI;

/// <summary>
/// Stands in front of a speech-to-text service. It checks the recording against the limits, turns it into what the service takes, leaves
/// silence out, cuts a long recording at pauses, sends the parts at the same time and joins the text, with times counted from the
/// beginning of the recording that came in.
/// </summary>
/// <remarks>
/// Silence and steady noise give an empty text and do not reach the service. A recording that breaks the limits or cannot be read ends in a
/// <see cref="RecordingRejectedException"/>. Do not pass on the content type of the original in the options: the service gets another file.
/// </remarks>
public sealed class TaktSpeechToTextClient : DelegatingSpeechToTextClient
{
    private const int MostUpdates = 100_000; // for one part; an hour of speech has some ten thousand words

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
            var answer = await InnerClient.GetTextAsync(sound, work.OptionsForOne(), ct).ConfigureAwait(false);
            work.Parts[at] = work.Parts[at] with { Response = answer };
        }).ConfigureAwait(false);

        var whole = new SpeechToTextResponse();
        var seam = new Seam();
        foreach (var part in work.Parts)
        {
            if (part.Response is not { } answer) continue;
            seam.NextPart();
            foreach (var content in answer.Contents)
            {
                if (seam.Before(content) is { } space) whole.Contents.Add(space);
                whole.Contents.Add(content);
            }
            if (answer.Text.Length > 0)
            {
                whole.StartTime ??= Place(part, answer.StartTime ?? TimeSpan.Zero);
                whole.EndTime = Place(part, answer.EndTime ?? part.Duration);
            }
            if (answer.Usage is { } usage) (whole.Usage ??= new()).Add(usage);
        }
        if (work.ToSend.Count > 0 && work.Parts[work.ToSend[0]].Response is { } first)
        {
            whole.ModelId = work.Model;
            // The rest belongs to one answer. The price of one of ten parts would pass for the price of the whole.
            if (work.ToSend.Count == 1) (whole.ResponseId, whole.RawRepresentation, whole.AdditionalProperties) = (first.ResponseId, first.RawRepresentation, first.AdditionalProperties?.Clone());
        }
        (whole.AdditionalProperties ??= [])[TaktExtensions.Key] = work.Report();
        return whole;
    }

    /// <summary>
    /// Sends the recording and returns the text in order as it comes, so that the beginning of a long recording is there before its end is
    /// done. When a part fails, all the text before it has already been returned. When the service gives no times, those of the part come
    /// after its text. The last update has no text, only the <see cref="TaktReport"/> and the name of the model, when it was the same for all.
    /// </summary>
    /// <exception cref="RecordingRejectedException">The recording breaks the limits or cannot be read. Nothing was sent.</exception>
    public override async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
        Stream audioSpeechStream, SpeechToTextOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var work = await PrepareAsync(audioSpeechStream, options, cancellationToken).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ahead = new Queue<(int At, ChannelReader<SpeechToTextResponseUpdate> Updates, Task<bool> Listening)>();
        var seam = new Seam();
        try
        {
            for (var next = 0; next < work.ToSend.Count || ahead.Count > 0;)
            {
                // Once a part has failed, there is no use in paying for those behind it.
                while (next < work.ToSend.Count && ahead.Count < _options.MaxConcurrency)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var asked = work.OptionsForOne();
                    if (ahead.Any(a => a.Listening is { IsCompleted: true, Result: false })) break;
                    // The later parts never wait for the first one to be read: they may hold the connection that it needs.
                    var channel = Channel.CreateUnbounded<SpeechToTextResponseUpdate>(new() { SingleReader = true, SingleWriter = true });
                    ahead.Enqueue((work.ToSend[next], channel.Reader, ListenAsync(work.Take(work.ToSend[next]), asked, channel.Writer, stop.Token)));
                    next++;
                }
                var (at, updates, _) = ahead.Peek();
                var part = work.Parts[at];
                List<SpeechToTextResponseUpdate> said = [];
                var words = false;
                TimeSpan? begin = null, end = null;
                seam.NextPart();
                await foreach (var update in updates.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested(); // the channel does not look while it has something to give
                    said.Add(update);
                    // The sessions with the service begin and end with every part, ours only once. What they carry, such as the usage, stays.
                    var session = update.Kind == SpeechToTextResponseUpdateKind.SessionOpen || update.Kind == SpeechToTextResponseUpdateKind.SessionClose;
                    if (session && update is { Contents.Count: 0, StartTime: null, EndTime: null, ModelId: null, ResponseId: null, AdditionalProperties: null, RawRepresentation: null }) continue;
                    List<AIContent> contents = [];
                    foreach (var content in update.Contents)
                    {
                        if (seam.Before(content) is { } space) contents.Add(space);
                        contents.Add(content);
                    }
                    var first = !words && update.Text.Length > 0;
                    words |= first;
                    TimeSpan? from = update.StartTime is { } s ? Place(part, s) : null, to = update.EndTime is { } e ? Place(part, e) : null;
                    begin ??= from;
                    end = to ?? end;
                    if (first) (from, to) = (begin, begin > end ? null : end);
                    // What comes before the first word may be all there is, and a part without words has no say in where the text begins or ends.
                    if (!words) (from, to) = (null, null);
                    yield return new()
                    {
                        Kind = session ? SpeechToTextResponseUpdateKind.TextUpdated : update.Kind,
                        Contents = contents,
                        StartTime = from,
                        EndTime = to,
                        // Whoever joins the updates takes the last name for the model of the whole.
                        ModelId = work.ToSend.Count == 1 ? update.ModelId : null,
                        ResponseId = work.ToSend.Count == 1 ? update.ResponseId : null,
                        RawRepresentation = update.RawRepresentation,
                        AdditionalProperties = work.ToSend.Count == 1 ? update.AdditionalProperties : null,
                    };
                }
                if (words && !(begin <= end)) // one is missing, or they belong to different pieces of the text
                    yield return new() { Kind = SpeechToTextResponseUpdateKind.TextUpdated, StartTime = begin is null || begin > end ? part.Start : null, EndTime = end is null || begin > end ? part.Start + part.Duration : null };
                var response = said.ToSpeechToTextResponse();
                response.RawRepresentation = said; // joining the updates drops what the service itself said in each
                work.Parts[at] = part with { Response = response };
                ahead.Dequeue();
            }
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionClose, ModelId = work.Model, AdditionalProperties = new() { [TaktExtensions.Key] = work.Report() } };
        }
        finally
        {
            // Also when the caller stops reading in the middle: nothing may go on in the background, because it costs money.
            await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.WhenAll(ahead.Select(a => a.Listening)).ConfigureAwait(false);
        }
    }

    /// <summary>Passes on what the service says about one part. It never throws: an exception comes out where the channel is read.</summary>
    /// <returns>Whether the part went well.</returns>
    private async Task<bool> ListenAsync(MemoryStream sound, SpeechToTextOptions? options, ChannelWriter<SpeechToTextResponseUpdate> updates, CancellationToken ct)
    {
        Exception? failure = null;
        var count = 0;
        try
        {
            using (sound)
                await foreach (var update in InnerClient.GetStreamingTextAsync(sound, options, ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++count > MostUpdates) throw new InvalidOperationException($"The service sent more than {MostUpdates} updates for one part of the recording.");
                    updates.TryWrite(update);
                }
        }
        catch (Exception e)
        {
            failure = e;
        }
        updates.TryComplete(failure);
        return failure is null;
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
            RecordingResult.Done done => ([new(done.Bytes, done.Start, done.Duration, done.LoudestDb) { VariationDb = done.VariationDb }], done.Source, done.Complete, done.SampleRate),
            RecordingResult.Split split => (split.Parts, split.Source, split.Complete, split.SampleRate),
            RecordingResult.Rejected no => throw new RecordingRejectedException(no.Reason, no.Message),
            _ => throw new InvalidOperationException($"Takt does not know {result.GetType().Name}."),
        };
        if (_options.Request.Output == RecordingOutput.Pcm || options?.SpeechSampleRate is not null)
        {
            options = options?.Clone() ?? new();
            options.SpeechSampleRate = rate;
        }
        return new(parts, _options.SkipSilence, info, complete, options);
    }

    /// <summary>Counts a time from the beginning of the recording. Whisper may give one that lies behind the end of the part.</summary>
    private static TimeSpan Place(TaktPart part, TimeSpan inside) => part.Start + (inside < TimeSpan.Zero ? TimeSpan.Zero : inside > part.Duration ? part.Duration : inside);

    /// <summary>One recording on its way to the service.</summary>
    private sealed class Work
    {
        private readonly byte[]?[] _sounds;
        private readonly RecordingInfo _source;
        private readonly bool _complete;
        private readonly SpeechToTextOptions? _options;

        public Work(IReadOnlyList<RecordingPart> sounds, bool skipSilence, RecordingInfo source, bool complete, SpeechToTextOptions? options)
        {
            (_source, _complete, _options) = (source, complete, options);
            Parts = [.. sounds.Select(s => new TaktPart(s.Start, s.Duration, Silent: skipSilence && !s.MayHoldSpeech))];
            ToSend = [.. Enumerable.Range(0, Parts.Length).Where(i => !Parts[i].Silent)];
            _sounds = [.. sounds.Select((s, i) => Parts[i].Silent ? null : s.Bytes)];
        }

        public TaktPart[] Parts { get; }

        public List<int> ToSend { get; }

        /// <summary>Null when another model answered for another part, which happens when the first is busy.</summary>
        public string? Model => ToSend.Select(at => Parts[at].Response?.ModelId).Distinct().Take(2).ToArray() is [var one] ? one : null;

        /// <summary>A client may change what it gets, and several work at the same time.</summary>
        public SpeechToTextOptions? OptionsForOne() => _options?.Clone();

        /// <summary>Gives the sound of a part away, so that its memory is free as soon as it has been sent.</summary>
        public MemoryStream Take(int at)
        {
            var sound = _sounds[at]!;
            _sounds[at] = null;
            return new(sound, writable: false);
        }

        public TaktReport Report() => new(_source, _complete, Parts);
    }

    /// <summary>Puts a space between the text of two parts, where the language has spaces.</summary>
    private sealed class Seam
    {
        private Rune _last = new(' ');
        private bool _open;

        public void NextPart() => _open = true;

        /// <summary>The space to put before this content, by itself, because the notes to a text count its letters.</summary>
        public TextContent? Before(AIContent content)
        {
            if (content is not TextContent { Text: { Length: > 0 } words }) return null;
            Rune.DecodeFromUtf16(words, out var first, out _); // some names are written with characters that take two chars
            var tight = !_open || Rune.IsWhiteSpace(_last) || Rune.IsWhiteSpace(first) || (HasNoSpaces(_last) && HasNoSpaces(first));
            Rune.DecodeLastFromUtf16(words, out _last, out _);
            _open = false;
            return tight ? null : new(" ");
        }

        /// <summary>Chinese and Japanese, with their punctuation.</summary>
        private static bool HasNoSpaces(Rune c) => c.Value is >= 0x3000 and <= 0x30FF or >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF or >= 0x20000 and <= 0x3FFFF;
    }
}
