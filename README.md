# Takt

Safe handling of user-uploaded recordings for .NET 10 and 11, without FFmpeg. *Takt* is Polish for a bar of music.

```csharp
var result = Recording.Process(bytes);   // from a browser, a phone or a messenger

if (result is RecordingResult.Done audio) await Transcribe(audio.Bytes);   // 16 kHz mono WAV, what Whisper wants
else if (result is RecordingResult.Rejected no) log.LogWarning("{Reason}: {Message}", no.Reason, no.Message);
```

- **Knows how long a file plays before decoding it.** The length is counted from the packets, not taken from the header, which browsers leave empty. A 5 MB file with ten hours of silence is refused in 6 ms.
- **A bad file is a result, not an exception.** Half a voice message is kept and marked with `Complete = false`, or refused if you prefer.
- **Tells silence from speech** by `LoudestDb`, before you pay for a transcription and get invented words back.
- **No process to start, nothing to install.** Plain C#, no `unsafe`, works with NativeAOT. Takt and the decoders together take 1 MB.

## What it reads

| File | Sound inside | Where it comes from |
|---|---|---|
| WebM, Matroska | Opus | Chrome, Edge, Firefox |
| MP4, M4A, fragmented or not | AAC-LC, HE-AAC, Opus | iPhone, Safari, Chrome, Android |
| Ogg | Opus, Vorbis, FLAC | Firefox, WhatsApp, Telegram |
| MP3, FLAC, WAV | | everything else |

It writes 16-bit WAV, FLAC or Opus, at any rate from 8 to 192 kHz, mono or stereo.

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

Before resampling the sound agrees with FFmpeg to 99–113 dB for AAC, MP3, Vorbis and mono Opus (libopus), 86 dB for stereo Opus, and exactly for FLAC. Whisper wrote the same words from the output of both, for seven files with one Polish text.

## How much of it is ours

Format detection, all container readers, length measurement, limits, the resampler and the WAV writer. Decoding, and encoding to FLAC and Opus, is done by [OneAudio](https://github.com/recursive-ai-oss/oneaudio-csharp) (MIT or Apache-2.0), also plain C#. If you want playback, effects, streaming or more codecs, use it directly. The order of work and all measurements, good and bad, are in [docs/roadmap.md](https://github.com/DamianTarnowski/takt/blob/main/docs/roadmap.md).

## Status

Early development. No package on NuGet yet, and the API may change.

AAC is covered by patents in some countries. If you distribute a product that decodes it, check whether you need a licence.
