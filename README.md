# Takt

[![NuGet](https://img.shields.io/nuget/vpre/Takt)](https://www.nuget.org/packages/Takt) [![Downloads](https://img.shields.io/nuget/dt/Takt)](https://www.nuget.org/packages/Takt) [![License](https://img.shields.io/badge/license-Apache--2.0-blue)](https://github.com/DamianTarnowski/takt/blob/main/LICENSE)

**Safe handling of user-uploaded recordings for .NET 10 and 11, without FFmpeg.** *Takt* is Polish for a bar of music.

```
dotnet add package Takt --prerelease
dotnet add package Takt.AI --prerelease    # in front of ISpeechToTextClient, brings Takt with it
```

```csharp
var result = Recording.Process(bytes);   // from a browser, a phone or a messenger

if (result is RecordingResult.Done { MayHoldSpeech: true } audio) await Transcribe(audio.Bytes);   // 16 kHz mono WAV, what Whisper wants
else if (result is RecordingResult.Rejected no) log.LogWarning("{Reason}: {Message}", no.Reason, no.Message);
```

- **Knows how long a file plays before decoding it.** The length is counted from the packets, not taken from the header, which browsers leave empty. A 5 MB file with ten hours of silence is refused in 6 ms.
- **A bad file is a result, not an exception.** Half a voice message is kept and marked with `Complete = false`, or refused if you prefer.
- **Knows when nobody speaks.** Whisper made up words for every one of 72 recordings of steady noise we gave it ("Thank you.", "Look."). `MayHoldSpeech` is false for silence and for noise that never changes, such as a fan, and was never false for 338 recordings of real speech. It cannot tell speech from the small sounds of a room where people move about; there [look at how sure Whisper is of its words](https://github.com/DamianTarnowski/takt/blob/main/docs/roadmap.md#when-nobody-speaks).
- **No process to start, nothing to install.** Plain C#, no `unsafe`, works with NativeAOT. Takt and the decoders together take 1 MB.

## What it reads

| File | Sound inside | Where it comes from |
|---|---|---|
| WebM, Matroska | Opus | Chrome, Edge, Firefox |
| MP4, M4A, fragmented or not | AAC-LC, HE-AAC, Opus | iPhone, Safari, Chrome, Android |
| Ogg | Opus, Vorbis, FLAC | Firefox, WhatsApp, Telegram |
| MP3, FLAC, WAV | | everything else |

It writes 16-bit WAV, FLAC, Opus or bare PCM samples, at any rate from 8 to 192 kHz, mono or stereo.

Not supported: ALAC, AMR, WMA, bare AAC without a container, A-law and other compressed WAV, AAC with more than two channels, video.

## Limits and options

```csharp
var result = await Recording.ProcessAsync(request.Body,
    new RecordingRequest { Output = RecordingOutput.Opus, Bitrate = 24_000 },
    new RecordingLimits { MaxBytes = 20_000_000, MaxDuration = TimeSpan.FromMinutes(10) });
```

`ProcessAsync` stops reading as soon as the limit is passed or the first bytes are not a recording. To look at a file without decoding it:

```csharp
if (RecordingInfo.TryRead(bytes, out var info)) Console.WriteLine($"{info.Codec}, {info.Duration}, complete: {info.Complete}");
```

## Long recordings

Services for speech-to-text limit the size of a file; 25 MB of 16 kHz WAV is 13 minutes. `Split` returns parts no longer than you ask for. It cuts them in the quietest moment of the last 30 seconds or less, which in speech is a pause and not the middle of a word:

```csharp
if (Recording.Split(bytes, longestPart: TimeSpan.FromMinutes(10)) is RecordingResult.Split split)
    foreach (var part in split.Parts)
        if (part.MayHoldSpeech) await Transcribe(part.Bytes, startsAt: part.Start);
```

The parts are about equally long and together they are the whole recording, sample by sample. In our test on 22 minutes of Polish speech Whisper wrote them down as well as the whole recording (6.1 to 6.9% of wrong words against 6.6 to 7.5%). Cutting every 25 or 50 seconds without looking gave between 6.4 and 13.1%.

## With Microsoft.Extensions.AI

The package `Takt.AI` puts all of this in front of any speech-to-text service behind `ISpeechToTextClient`, with one line. Here it is OpenAI, which needs the package `Microsoft.Extensions.AI.OpenAI` as well:

```csharp
using Microsoft.Extensions.AI;
using OpenAI;
using Takt.AI;

ISpeechToTextClient client = new OpenAIClient(key).GetAudioClient("gpt-transcribe").AsISpeechToTextClient()
    .AsBuilder()
    .UseTakt(new() { Limits = new() { MaxDuration = TimeSpan.FromHours(2) } })
    .Build();

var response = await client.GetTextAsync(request.Body, new() { SpeechLanguage = "pl" });
```

- **What browsers and phones record goes straight in.** The service gets 16 kHz mono WAV without the silence at both ends.
- **Nothing is paid for silence or steady noise.** A recording of nothing else gives an empty text, and such parts of a long one are left out. Nothing is sent for a recording that is too long or cannot be read either: that ends in a `RecordingRejectedException` with the reason.
- **A long recording goes in parts,** cut at pauses, by default at most 10 minutes long and four at a time. The text comes back in order, with times counted from the beginning of the recording that came in.
- **`GetStreamingTextAsync` gives the beginning before the end is done.** When a part fails, all the text before it is already there.
- **`response.GetTaktReport()`** tells how much sound was sent, which is what services charge for, whether the recording was complete or cut short, and what the service answered for every part, with all that it adds, such as the price.

A recording of 9.6 minutes from a browser, through `gpt-transcribe`: 18 s whole, 15 s in parts of a minute four at a time, 7 s ten at a time, with 3.7, 4.6 and 4.4% of wrong words. So cut short only when you are in a hurry.

`ISpeechToTextClient` is still marked as experimental, and a project that uses it does not compile without `<NoWarn>$(NoWarn);MEAI001</NoWarn>`. Do not pass on the content type of the original, because the service gets another file.

## Voice messages and voice assistants

People press the button before they speak and let it go after. `TrimSilence` cuts that off, down to a quarter of a second, and `Start` says how much went:

```csharp
var result = Recording.Process(bytes, new() { TrimSilence = true, Output = RecordingOutput.Pcm, SampleRate = 24_000 });
```

What counts as silence follows from the recording itself, because people are recorded at levels that differ by 30 dB. In a noisy place nothing is cut. The recording is decoded twice, once to find the silence and once to write the rest. `RecordingOutput.Pcm` gives samples without a header, for realtime APIs and models in the same process.

Live sound does not come as a file but in pieces of 20 to 100 ms. `PcmResampler` changes their rate on the way to a speech model and back. It adds 2.5 ms when the lower of the two rates is 16 kHz and 1.7 ms when it is 24 kHz, allocates nothing after the first pieces and does not mind a piece that ends in the middle of a sample:

```csharp
var toModel = new PcmResampler(48_000, 24_000);      // one for each direction of each conversation
await socket.SendAsync(toModel.Process(piece).ToArray(), ...);
if (toModel.LevelDb > -45) StopTalking();            // the user cuts in
await socket.SendAsync(toModel.Finish().ToArray(), ...);  // when the conversation ends: the last milliseconds
```

Takt has no neural voice detection and no echo cancellation. Both would bring native libraries or models with them.

## Measurements

Laptop with an i7-12700H, to 16 kHz mono WAV. FFmpeg 8.0.1 is started as a process, as applications usually do it.

| Recording | Takt | FFmpeg |
|---|---|---|
| Chrome, WebM/Opus, 6 s | 52 ms | 106 ms |
| Firefox, Ogg/Opus, 5 s | 19 ms | 51 ms |
| Apple, M4A/AAC, 12 s | 35 ms | 94 ms |
| MP3, 12 s | 23 ms | 51 ms |
| WebM/Opus, 20 min | 5.7 s | 3.6 s |
| M4A/AAC, 20 min | 3.2 s | 1.3 s |
| MP3, 20 min | 2.6 s | 1.3 s |

Short files as a NativeAOT program, long ones on the ordinary runtime. Times vary with the load of the machine. **For long recordings FFmpeg is 1.5 to 3 times faster**; for voice messages starting it costs more than the work.

Before resampling the sound agrees with FFmpeg to 99–113 dB for AAC, MP3, Vorbis and mono Opus (libopus), 86 dB for stereo Opus, and exactly for FLAC. Whisper wrote exactly the same text from the output of both for 60 of 60 recordings of real Polish speech.

## How much of it is ours

Format detection, all container readers, length measurement, limits, the resampler and the WAV writer. Decoding, and encoding to FLAC and Opus, is done by [OneAudio](https://github.com/recursive-ai-oss/oneaudio-csharp) (MIT or Apache-2.0), also plain C#. If you want playback, effects, streaming or more codecs, use it directly. The order of work and all measurements, good and bad, are in [docs/roadmap.md](https://github.com/DamianTarnowski/takt/blob/main/docs/roadmap.md).

## Status

Early development: the API may still change between previews. A file that makes Takt throw, hang or use memory out of proportion to the limits is a security bug, see [SECURITY.md](https://github.com/DamianTarnowski/takt/blob/main/SECURITY.md).

AAC is covered by patents in some countries. If you distribute a product that decodes it, check whether you need a licence.
