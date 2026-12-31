using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Takt.AI;
using Xunit;

namespace Takt.Tests;

/// <summary>Takt in front of a service that listens: every digit is a tone of its own height, half a second of silence after each.</summary>
public sealed class SpeechToTextTests
{
    private const int Rate = 16_000;
    private const double Tone = 0.6, Pause = 0.5, Digit = Tone + Pause;
    private const string Long = "0123456789012345678901234567"; // 30.8 seconds
    private static readonly TaktOptions InShortParts = new() { LongestPart = TimeSpan.FromSeconds(6) };

    /// <summary>The digits as sound, with a pause for every other character.</summary>
    private static byte[] Say(string digits, double before = 0)
    {
        var sound = new float[(int)((before + digits.Length * Digit) * Rate)];
        for (var d = 0; d < digits.Length; d++)
            if (char.IsAsciiDigit(digits[d]))
                for (var i = 0; i < Tone * Rate; i++)
                    sound[(int)((before + d * Digit) * Rate) + i] = 0.3f * MathF.Sin(2 * MathF.PI * Listener.Height(digits[d] - '0') * i / Rate);
        using var writer = new PartWriter(new(), Rate, sound.Length / (double)Rate, null, int.MaxValue);
        writer.Write(sound);
        return Assert.Single(writer.Finish()).Bytes;
    }

    private static string Spaced(string digits) => string.Join(' ', digits.Where(char.IsAsciiDigit));

    private static ISpeechToTextClient Client(Listener listener, TaktOptions? options = null) => listener.AsBuilder().UseTakt(options).Build();

    [Theory, InlineData(1), InlineData(4), InlineData(50)]
    public async Task A_long_recording_comes_back_in_order_and_with_its_times(int atOnce)
    {
        // The earlier a part, the longer it takes, so that the answers come in the wrong order.
        var listener = new Listener { Wait = (call, ct) => Task.Delay(Math.Max(0, 120 - 20 * call), ct) };
        var client = Client(listener, InShortParts with { MaxConcurrency = atOnce });
        var response = await client.GetTextAsync(new MemoryStream(Say(Long, before: 3)));

        Assert.Equal(Spaced(Long), response.Text);
        Assert.Equal(3, response.StartTime!.Value.TotalSeconds, 0.05);
        Assert.Equal(3 + Long.Length * Digit - Pause, response.EndTime!.Value.TotalSeconds, 0.05);
        Assert.InRange(listener.Calls, 6, 9);
        Assert.InRange(listener.MostAtOnce, atOnce == 1 ? 1 : 2, Math.Min(atOnce, listener.Calls));
        Assert.Equal(listener.Calls, response.Usage!.InputTokenCount);
        Assert.Equal("tones", response.ModelId);

        var report = response.GetTaktReport()!;
        Assert.True(report.Complete);
        Assert.False(report.Silent);
        Assert.Equal(RecordingFormat.Wav, report.Source.Format);
        Assert.Equal(listener.Heard.TotalSeconds, report.Sent.TotalSeconds, 0.001);
        Assert.Equal(2.75, report.Parts[0].Start.TotalSeconds, 0.02); // a quarter of a second of the silence stays
        Assert.All(report.Parts, p => Assert.NotNull(p.Response));
        // Every part says what sounds in it.
        foreach (var part in report.Parts)
            Assert.Equal(Spaced(string.Concat(Long.Where((_, i) => 3 + i * Digit >= part.Start.TotalSeconds && 3 + i * Digit < (part.Start + part.Duration).TotalSeconds))), part.Response!.Text);
    }

    [Fact]
    public async Task Streaming_gives_the_same_text_in_order_with_times_and_the_report_at_the_end()
    {
        var listener = new Listener { Wait = (call, ct) => Task.Delay(Math.Max(0, 120 - 20 * call), ct) };
        var updates = await Client(listener, InShortParts).GetStreamingTextAsync(new MemoryStream(Say(Long, before: 3))).ToListAsync();

        Assert.Equal(Spaced(Long), string.Concat(updates));
        Assert.InRange(listener.MostAtOnce, 2, 4);
        var digits = updates.Where(u => u.Text.Length > 0).ToList();
        for (var i = 0; i < Long.Length; i++) Assert.Equal(3 + i * Digit, digits[i].StartTime!.Value.TotalSeconds, 0.05);
        Assert.Equal(SpeechToTextResponseUpdateKind.SessionClose, updates[^1].Kind);
        Assert.DoesNotContain(updates[..^1], u => u.Kind == SpeechToTextResponseUpdateKind.SessionClose || u.Kind == SpeechToTextResponseUpdateKind.SessionOpen);
        var report = updates[^1].GetTaktReport()!;
        Assert.Equal(listener.Heard.TotalSeconds, report.Sent.TotalSeconds, 0.001);
        Assert.Equal(Spaced(Long), string.Join(' ', report.Parts.Select(p => p.Response!.Text)));
        Assert.All(report.Parts, p => Assert.InRange(p.Response!.StartTime!.Value, TimeSpan.Zero, p.Duration));
        Assert.All(updates[..^1], u => Assert.Null(u.GetTaktReport()));

        var whole = updates.ToSpeechToTextResponse();
        Assert.Equal(Spaced(Long), whole.Text);
        Assert.NotNull(whole.GetTaktReport());
        Assert.Equal(3, whole.StartTime!.Value.TotalSeconds, 0.05);
        Assert.Equal(3 + Long.Length * Digit - Pause, whole.EndTime!.Value.TotalSeconds, 0.05);
        Assert.Equal(listener.Calls, whole.Usage!.InputTokenCount); // it comes when a session closes
        Assert.Null(whole.ResponseId);
    }

    [Fact]
    public async Task A_service_without_times_gets_those_of_the_parts()
    {
        var listener = new Listener { GivesTimes = false };
        var response = await Client(listener, InShortParts).GetTextAsync(new MemoryStream(Say(Long, before: 3)));
        var report = response.GetTaktReport()!;
        Assert.Equal(report.Parts[0].Start, response.StartTime);
        Assert.Equal(report.Parts[^1].Start + report.Parts[^1].Duration, response.EndTime);

        var streamed = (await Client(listener, InShortParts).GetStreamingTextAsync(new MemoryStream(Say(Long, before: 3))).ToListAsync()).ToSpeechToTextResponse();
        Assert.Equal((response.Text, response.StartTime, response.EndTime), (streamed.Text, streamed.StartTime, streamed.EndTime));
    }

    [Fact]
    public async Task A_time_behind_the_end_is_the_end()
    {
        // Whisper counts in windows of 30 seconds and may say that a sentence ends after the recording does.
        var response = await Client(new() { TimesOff = TimeSpan.FromSeconds(20) }).GetTextAsync(new MemoryStream(Say("12")));
        Assert.Equal(2 * Digit - Pause + 0.25, response.EndTime!.Value.TotalSeconds, 0.02);
    }

    [Theory, InlineData("chrome.webm"), InlineData("firefox.ogg"), InlineData("tone-apple.m4a"), InlineData("tone.mp3")]
    public async Task The_service_gets_wav_whatever_came_in(string name)
    {
        var listener = new Listener();
        var response = await Client(listener, new() { SkipSilence = false }).GetTextAsync(new MemoryStream(Samples.File(name))); // steady tones
        Assert.Equal(1, listener.Calls); // which itself refuses anything but 16 kHz mono WAV
        Assert.True(RecordingInfo.TryRead(Samples.File(name), out var info));
        Assert.Equal(info, response.GetTaktReport()!.Source);
    }

    [Fact]
    public async Task Silence_is_not_sent()
    {
        var listener = new Listener();
        var client = Client(listener);
        var response = await client.GetTextAsync(new MemoryStream(Say("....")));
        Assert.Equal("", response.Text);
        Assert.Null(response.StartTime);
        Assert.True(response.GetTaktReport()!.Silent);
        Assert.Equal(TimeSpan.Zero, response.GetTaktReport()!.Sent);

        var updates = await client.GetStreamingTextAsync(new MemoryStream(Say("...."))).ToListAsync();
        Assert.True(Assert.Single(updates).GetTaktReport()!.Silent);
        Assert.Equal(0, listener.Calls);

        Assert.Equal("", (await Client(listener, new() { SkipSilence = false }).GetTextAsync(new MemoryStream(Say("....")))).Text);
        Assert.Equal(1, listener.Calls);
    }

    [Fact]
    public async Task Silent_parts_in_the_middle_are_not_sent()
    {
        var listener = new Listener();
        var response = await Client(listener, InShortParts).GetTextAsync(new MemoryStream(Say("123...................456")));
        Assert.Equal("1 2 3 4 5 6", response.Text);
        var report = response.GetTaktReport()!;
        Assert.Contains(report.Parts, p => p.Silent && p.Response is null);
        Assert.Equal(report.Parts.Count(p => !p.Silent), listener.Calls);
        Assert.Equal(25 * Digit - Pause, response.EndTime!.Value.TotalSeconds, 0.05);
    }

    [Theory, InlineData(RecordingRejection.Empty), InlineData(RecordingRejection.UnknownFormat), InlineData(RecordingRejection.TooLong), InlineData(RecordingRejection.TooManyBytes)]
    public async Task What_breaks_the_limits_is_not_sent(RecordingRejection reason)
    {
        var bytes = reason switch { RecordingRejection.Empty => [], RecordingRejection.UnknownFormat => "Hello, this is a text and not a sound."u8.ToArray(), _ => Say("1234") };
        var limits = reason == RecordingRejection.TooManyBytes ? new RecordingLimits { MaxBytes = 1000 } : new() { MaxDuration = TimeSpan.FromSeconds(2) };
        var listener = new Listener();
        var client = Client(listener, new() { Limits = limits });
        Assert.Equal(reason, (await Assert.ThrowsAsync<RecordingRejectedException>(() => client.GetTextAsync(new MemoryStream(bytes)))).Reason);
        Assert.Equal(reason, (await Assert.ThrowsAsync<RecordingRejectedException>(async () => await client.GetStreamingTextAsync(new MemoryStream(bytes)).ToListAsync())).Reason);
        Assert.Equal(0, listener.Calls);
    }

    [Fact]
    public async Task When_a_part_fails_the_others_stop_and_its_exception_comes_out()
    {
        var listener = new Listener { Wait = (call, ct) => call == 2 ? throw new HttpRequestException("busy") : Task.Delay(Timeout.Infinite, ct) };
        var client = Client(listener, InShortParts);
        Assert.Equal("busy", (await Assert.ThrowsAsync<HttpRequestException>(() => client.GetTextAsync(new MemoryStream(Say(Long))))).Message);
        Assert.Equal(0, listener.Now);
        Assert.InRange(listener.Calls, 3, 4);
    }

    [Fact]
    public async Task Streaming_gives_all_the_text_before_the_part_that_failed()
    {
        var parts = (await Client(new(), InShortParts).GetTextAsync(new MemoryStream(Say(Long)))).GetTaktReport()!.Parts;
        var listener = new Listener { Wait = (call, ct) => call == 2 ? throw new HttpRequestException("busy") : Task.Delay(50, ct) };
        var text = "";
        Assert.Equal("busy", (await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var update in Client(listener, InShortParts).GetStreamingTextAsync(new MemoryStream(Say(Long)))) text += update;
        })).Message);
        Assert.Equal(parts[0].Response!.Text + " " + parts[1].Response!.Text, text);
        Assert.Equal(0, listener.Now);
        Assert.InRange(listener.Calls, 3, 4); // those that were on their way when the third failed, and none after
    }

    [Fact]
    public async Task Nothing_goes_on_after_the_caller_stops_reading()
    {
        var listener = new Listener { Wait = (call, ct) => call == 0 ? Task.CompletedTask : Task.Delay(Timeout.Infinite, ct) };
        await foreach (var update in Client(listener, InShortParts).GetStreamingTextAsync(new MemoryStream(Say(Long)))) break;
        Assert.Equal(0, listener.Now);
        Assert.InRange(listener.Calls, 1, 4);

        using var stop = new CancellationTokenSource(200);
        listener = new() { Wait = (_, ct) => Task.Delay(Timeout.Infinite, ct) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(listener, InShortParts).GetTextAsync(new MemoryStream(Say(Long)), cancellationToken: stop.Token));
        Assert.Equal(0, listener.Now);
    }

    [Fact]
    public async Task What_the_caller_asks_for_reaches_the_service_unchanged_but_for_the_rate()
    {
        var listener = new Listener();
        var asked = new SpeechToTextOptions { SpeechLanguage = "pl", ModelId = "small" };
        await Client(listener).GetTextAsync(new MemoryStream(Say("1")), asked);
        Assert.NotSame(asked, listener.Asked); // a client may change its options, and several work at once
        Assert.Equal(("pl", "small", null), (listener.Asked!.SpeechLanguage, listener.Asked.ModelId, listener.Asked.SpeechSampleRate));

        asked.SpeechSampleRate = 48_000; // what the browser recorded with
        await Client(listener).GetTextAsync(new MemoryStream(Say("1")), asked);
        Assert.Equal((16_000, "pl", 48_000), (listener.Asked!.SpeechSampleRate, listener.Asked.SpeechLanguage, asked.SpeechSampleRate));
    }

    [Fact]
    public async Task The_price_of_a_part_does_not_pass_for_the_price_of_the_whole()
    {
        var client = Client(new() { Says = _ => new() { ["cost"] = 0.01m } }, InShortParts);
        foreach (var response in new[] { await client.GetTextAsync(new MemoryStream(Say(Long))), (await client.GetStreamingTextAsync(new MemoryStream(Say(Long))).ToListAsync()).ToSpeechToTextResponse() })
        {
            Assert.False(response.AdditionalProperties!.ContainsKey("cost"));
            Assert.All(response.GetTaktReport()!.Parts, p => Assert.Equal(0.01m, p.Response!.AdditionalProperties!["cost"]));
        }
        Assert.Equal(0.01m, (await client.GetTextAsync(new MemoryStream(Say("12")))).AdditionalProperties!["cost"]);
        Assert.Equal(0.01m, (await client.GetStreamingTextAsync(new MemoryStream(Say("12"))).ToListAsync()).ToSpeechToTextResponse().AdditionalProperties!["cost"]);
    }

    [Fact]
    public async Task Another_model_in_the_middle_leaves_the_name_of_the_model_open()
    {
        foreach (var (spare, name) in ((int, string?)[])[(1, null), (-1, "tones")])
        {
            var client = Client(new() { Model = call => call == spare ? "spare" : "tones" }, InShortParts);
            Assert.Equal(name, (await client.GetTextAsync(new MemoryStream(Say(Long)))).ModelId);
            var streamed = (await Client(new() { Model = call => call == spare ? "spare" : "tones" }, InShortParts).GetStreamingTextAsync(new MemoryStream(Say(Long))).ToListAsync()).ToSpeechToTextResponse();
            Assert.Equal(name, streamed.ModelId);
            Assert.Contains(streamed.GetTaktReport()!.Parts, p => p.Response!.ModelId == "tones");
        }
    }

    [Fact]
    public async Task Parts_that_share_one_connection_do_not_wait_for_each_other_for_ever()
    {
        // The second part holds the only connection until it has said everything, and the first one waits for it.
        using var connection = new SemaphoreSlim(0, 1);
        var client = new Scripted(Speak).AsBuilder().UseTakt(InShortParts with { MaxConcurrency = 2 }).Build();
        var said = 0;
        await foreach (var update in client.GetStreamingTextAsync(new MemoryStream(Say("01234567"))).WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token))
            if (update.Text.Trim().Length > 0) said++;
        Assert.Equal(1 + 40_000, said);

        async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak(int call, [EnumeratorCancellation] CancellationToken ct)
        {
            if (call == 0) await connection.WaitAsync(ct);
            for (var i = 0; i < (call == 0 ? 1 : 40_000); i++) yield return new("a");
            if (call == 1) connection.Release();
        }
    }

    [Fact]
    public async Task A_service_that_never_stops_is_stopped()
    {
        var running = 0;
        var client = new Scripted(Speak).AsBuilder().UseTakt(InShortParts).Build();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await foreach (var _ in client.GetStreamingTextAsync(new MemoryStream(Say("0123456789")))) { } });
        Assert.Equal(0, running);

        async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak(int call, [EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref running);
            try { while (true) { await Task.CompletedTask; yield return new("a"); } }
            finally { Interlocked.Decrement(ref running); }
        }
    }

    [Theory, InlineData(true, false), InlineData(false, true), InlineData(true, true), InlineData(false, false)]
    public async Task Half_of_the_times_is_filled_with_those_of_the_part(bool firstBegins, bool firstEnds)
    {
        // One part gives what the other leaves out.
        var client = new Scripted((call, _) => Speak(call)).AsBuilder().UseTakt(InShortParts with { MaxConcurrency = 1 }).Build();
        var whole = (await client.GetStreamingTextAsync(new MemoryStream(Say("01234567"))).ToListAsync()).ToSpeechToTextResponse();
        var parts = whole.GetTaktReport()!.Parts;
        Assert.Equal(2, parts.Count);
        Assert.Equal(parts[0].Start + (firstBegins ? TimeSpan.FromSeconds(1) : TimeSpan.Zero), whole.StartTime);
        Assert.Equal(parts[1].Start + (firstEnds ? parts[1].Duration : TimeSpan.FromSeconds(2)), whole.EndTime);

        async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak(int call)
        {
            await Task.CompletedTask;
            yield return new("a") { StartTime = firstBegins == (call == 0) ? TimeSpan.FromSeconds(1) : null, EndTime = firstEnds == (call == 0) ? TimeSpan.FromSeconds(2) : null };
        }
    }

    [Fact]
    public async Task Times_of_different_pieces_do_not_end_before_they_begin()
    {
        var client = new Scripted((_, _) => Speak()).AsBuilder().UseTakt().Build();
        var whole = (await client.GetStreamingTextAsync(new MemoryStream(Say("0123"))).ToListAsync()).ToSpeechToTextResponse();
        var part = Assert.Single(whole.GetTaktReport()!.Parts);
        Assert.Equal((part.Start, part.Start + part.Duration), (whole.StartTime, whole.EndTime));

        static async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak()
        {
            await Task.CompletedTask;
            yield return new("one") { EndTime = TimeSpan.FromSeconds(1) };
            yield return new(" two") { StartTime = TimeSpan.FromSeconds(2) };
        }
    }

    [Fact]
    public async Task Times_that_come_before_the_first_word_belong_to_it()
    {
        var client = new Scripted((_, _) => Speak()).AsBuilder().UseTakt().Build();
        var whole = (await client.GetStreamingTextAsync(new MemoryStream(Say("0123"))).ToListAsync()).ToSpeechToTextResponse();
        var part = Assert.Single(whole.GetTaktReport()!.Parts);
        Assert.Equal((part.Start + part.Response!.StartTime, part.Start + part.Response.EndTime), (whole.StartTime, whole.EndTime));
        Assert.Equal(TimeSpan.FromSeconds(0.5), whole.EndTime - whole.StartTime);

        static async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak()
        {
            await Task.CompletedTask;
            yield return new() { Kind = SpeechToTextResponseUpdateKind.TextUpdated, StartTime = TimeSpan.FromSeconds(0.25), EndTime = TimeSpan.FromSeconds(0.75) };
            yield return new("Hello");
        }
    }

    [Theory, InlineData(1.0, 2.0, 3.0), InlineData(1.0, null, null), InlineData(1.0, 2.0, null), InlineData(null, 2.0, null), InlineData(2.0, 1.0, null)]
    public async Task No_piece_of_the_text_ends_before_it_begins(double? endBefore, double? begin, double? endAfter)
    {
        var client = new Scripted((_, _) => Speak()).AsBuilder().UseTakt().Build();
        var updates = await client.GetStreamingTextAsync(new MemoryStream(Say("0123"))).ToListAsync();
        Assert.All(updates, u => Assert.False(u.EndTime < u.StartTime, $"{u.StartTime} - {u.EndTime}"));
        var whole = updates.ToSpeechToTextResponse();
        var part = Assert.Single(whole.GetTaktReport()!.Parts);
        var (from, to) = (begin ?? 0, endAfter ?? endBefore ?? double.MaxValue);
        Assert.Equal(from <= to ? part.Start + TimeSpan.FromSeconds(from) : part.Start, whole.StartTime);
        Assert.Equal(from <= to && to < 100 ? part.Start + TimeSpan.FromSeconds(to) : part.Start + part.Duration, whole.EndTime);

        async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak()
        {
            await Task.CompletedTask;
            yield return new() { Kind = SpeechToTextResponseUpdateKind.TextUpdated, EndTime = Seconds(endBefore) };
            yield return new("Hello") { StartTime = Seconds(begin) };
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionClose, EndTime = Seconds(endAfter) };
        }
        static TimeSpan? Seconds(double? value) => value is { } v ? TimeSpan.FromSeconds(v) : null;
    }

    [Fact]
    public async Task A_part_without_words_does_not_move_the_beginning_of_the_text()
    {
        var client = new Scripted((call, _) => Speak(call)).AsBuilder().UseTakt(InShortParts with { MaxConcurrency = 1 }).Build();
        var whole = (await client.GetStreamingTextAsync(new MemoryStream(Say("01234567"))).ToListAsync()).ToSpeechToTextResponse();
        var parts = whole.GetTaktReport()!.Parts;
        Assert.Equal(2, parts.Count);
        Assert.Equal((parts[1].Start + TimeSpan.FromSeconds(1), parts[1].Start + TimeSpan.FromSeconds(2)), (whole.StartTime, whole.EndTime));

        static async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak(int call)
        {
            await Task.CompletedTask;
            if (call == 1)
            {
                yield return new("a") { StartTime = TimeSpan.FromSeconds(1), EndTime = TimeSpan.FromSeconds(2) };
                yield break;
            }
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionOpen, StartTime = TimeSpan.Zero };
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionClose, EndTime = TimeSpan.FromSeconds(5) };
        }
    }

    [Fact]
    public async Task What_comes_with_the_end_of_a_session_without_text_is_kept()
    {
        var client = new Scripted((_, _) => Speak()).AsBuilder().UseTakt().Build();
        var whole = (await client.GetStreamingTextAsync(new MemoryStream(Say("12"))).ToListAsync()).ToSpeechToTextResponse();
        Assert.Equal(("a", "small", "answer"), (whole.Text, whole.ModelId, whole.ResponseId));
        Assert.Equal((TimeSpan.FromSeconds(0.1), TimeSpan.FromSeconds(1.7)), (whole.StartTime, whole.EndTime));
        Assert.Equal(0.01m, whole.AdditionalProperties!["cost"]);
        var raw = Assert.IsAssignableFrom<IReadOnlyList<SpeechToTextResponseUpdate>>(whole.GetTaktReport()!.Parts[0].Response!.RawRepresentation);
        Assert.Equal(3, raw.Count);

        static async IAsyncEnumerable<SpeechToTextResponseUpdate> Speak()
        {
            await Task.CompletedTask;
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionOpen, StartTime = TimeSpan.FromSeconds(0.1) };
            yield return new("a");
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionClose, EndTime = TimeSpan.FromSeconds(1.7), ModelId = "small", ResponseId = "answer", AdditionalProperties = new() { ["cost"] = 0.01m } };
        }
    }

    [Fact]
    public async Task A_recording_cut_short_is_written_down_and_the_report_says_so()
    {
        var half = Say(Long)[..400_000];
        var response = await Client(new()).GetTextAsync(new MemoryStream(half));
        Assert.False(response.GetTaktReport()!.Complete);
        Assert.StartsWith("0 1 2 3 4 5 6 7 8 9", response.Text);
        var strict = Client(new(), new() { Limits = new() { AcceptIncomplete = false } });
        Assert.Equal(RecordingRejection.Incomplete, (await Assert.ThrowsAsync<RecordingRejectedException>(() => strict.GetTextAsync(new MemoryStream(half)))).Reason);
    }

    [Theory, InlineData("Dzień dobry.", "Co słychać?", "Dzień dobry. Co słychać?"), InlineData("One ", "two", "One two"), InlineData("one", " two", "one two"),
     InlineData("你好。", "谢谢", "你好。谢谢"), InlineData("こんにちは", "さようなら", "こんにちはさようなら"), InlineData("你好", "Takt", "你好 Takt"), InlineData("안녕", "하세요", "안녕 하세요"), InlineData("𠮷", "田", "𠮷田"), InlineData("田", "𠮷", "田𠮷"), InlineData("😀", "ok", "😀 ok")]
    public async Task Parts_are_joined_as_the_language_wants(string first, string second, string together)
    {
        var listener = new Listener { Words = call => call == 0 ? first : call == 1 ? second : "" };
        var options = InShortParts with { MaxConcurrency = 1 };
        Assert.Equal(together, (await Client(listener, options).GetTextAsync(new MemoryStream(Say(Long)))).Text);
        listener = new() { Words = call => call == 0 ? first : call == 1 ? second : "" };
        Assert.Equal(together, string.Concat(await Client(listener, options).GetStreamingTextAsync(new MemoryStream(Say(Long))).ToListAsync()));
    }

    [Fact]
    public void Options_that_make_no_sense_are_refused_at_once()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Client(new(), new() { MaxConcurrency = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Client(new(), new() { LongestPart = TimeSpan.FromSeconds(1) }));
        Assert.Throws<ArgumentNullException>(() => Client(new(), new() { Limits = null! }));
    }

    /// <summary>Says what the test wants, without listening.</summary>
    private sealed class Scripted(Func<int, CancellationToken, IAsyncEnumerable<SpeechToTextResponseUpdate>> speak) : ISpeechToTextClient
    {
        private int _calls;

        public IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(Stream audio, SpeechToTextOptions? options = null, CancellationToken ct = default) => speak(Interlocked.Increment(ref _calls) - 1, ct);

        public Task<SpeechToTextResponse> GetTextAsync(Stream audio, SpeechToTextOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>Hears tones and writes them down as digits. Takes only what Whisper takes: 16 kHz mono WAV.</summary>
    private sealed class Listener : ISpeechToTextClient
    {
        private readonly Lock _lock = new();
        private const int Window = Rate / 50;
        private static readonly (double Sin, double Cos)[][] Waves = [.. Enumerable.Range(0, 10).Select(d => Enumerable.Range(0, Window).Select(i => Math.SinCos(2 * Math.PI * Height(d) * i / Rate)).ToArray())];

        public Func<int, CancellationToken, Task> Wait { get; init; } = (_, _) => Task.CompletedTask;
        public Func<int, string>? Words { get; init; }
        public Func<int, AdditionalPropertiesDictionary>? Says { get; init; }
        public Func<int, string> Model { get; init; } = _ => "tones";
        public bool GivesTimes { get; init; } = true;
        public TimeSpan TimesOff { get; init; }
        public int Calls { get; private set; }
        public int Now { get; private set; }
        public int MostAtOnce { get; private set; }
        public TimeSpan Heard { get; private set; }
        public SpeechToTextOptions? Asked { get; private set; }

        public static float Height(int digit) => 500 + 150 * digit;

        public async Task<SpeechToTextResponse> GetTextAsync(Stream audio, SpeechToTextOptions? options = null, CancellationToken ct = default)
        {
            var (call, digits) = await ListenAsync(audio, options, ct);
            return new(Words?.Invoke(call) ?? string.Join(' ', digits.Select(d => d.Digit)))
            {
                ModelId = Model(call),
                ResponseId = "answer " + call,
                StartTime = GivesTimes && digits.Count > 0 ? digits[0].From + TimesOff : null,
                EndTime = GivesTimes && digits.Count > 0 ? digits[^1].To + TimesOff : null,
                Usage = new() { InputTokenCount = 1 },
                AdditionalProperties = Says?.Invoke(call),
            };
        }

        public async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(Stream audio, SpeechToTextOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new() { Kind = SpeechToTextResponseUpdateKind.SessionOpen };
            var (call, digits) = await ListenAsync(audio, options, ct);
            if (Words is not null) yield return new(Words(call)) { Kind = SpeechToTextResponseUpdateKind.TextUpdated, ModelId = Model(call) };
            else
                foreach (var (digit, from, to) in digits)
                    yield return new((from == digits[0].From ? "" : " ") + digit) { Kind = SpeechToTextResponseUpdateKind.TextUpdating, ModelId = Model(call), StartTime = GivesTimes ? from : null, EndTime = GivesTimes ? to : null };
            // As the client of OpenAI does it: the usage comes with the end of the session and without times.
            yield return new([new UsageContent(new() { InputTokenCount = 1 })]) { Kind = SpeechToTextResponseUpdateKind.SessionClose, ResponseId = "answer " + call, AdditionalProperties = Says?.Invoke(call) };
        }

        private async Task<(int Call, List<(int Digit, TimeSpan From, TimeSpan To)>)> ListenAsync(Stream audio, SpeechToTextOptions? options, CancellationToken ct)
        {
            int call;
            lock (_lock) (call, Asked, MostAtOnce) = (Calls++, options, Math.Max(MostAtOnce, ++Now));
            try
            {
                await Wait(call, ct);
                var file = new MemoryStream();
                await audio.CopyToAsync(file, ct);
                Assert.True(RecordingInfo.TryRead(file.ToArray(), out var info));
                Assert.Equal((RecordingFormat.Wav, 16_000, 1), (info.Format, info.SampleRate, info.Channels));
                lock (_lock) Heard += info.Duration;
                return (call, Digits(Samples.Sound(RecordingTests.Done(file.ToArray()))));
            }
            finally
            {
                lock (_lock) Now--;
            }
        }

        private static List<(int, TimeSpan, TimeSpan)> Digits(short[] sound)
        {
            List<(int Digit, TimeSpan From, TimeSpan To)> digits = [];
            var before = -1;
            for (var at = 0; at + Window <= sound.Length; at += Window)
            {
                var now = -1;
                for (var digit = 0; digit < 10; digit++)
                {
                    double x = 0, y = 0;
                    for (var i = 0; i < Window; i++)
                    {
                        var (sin, cos) = Waves[digit][i];
                        (x, y) = (x + cos * sound[at + i], y + sin * sound[at + i]);
                    }
                    if (Math.Sqrt(x * x + y * y) / Window > 0.3 * 32768 / 4) now = digit;
                }
                var end = TimeSpan.FromSeconds((at + Window) / (double)Rate);
                if (now >= 0 && now != before) digits.Add((now, end - TimeSpan.FromSeconds(Window / (double)Rate), end));
                else if (now >= 0) digits[^1] = digits[^1] with { To = end };
                before = now;
            }
            return digits;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
