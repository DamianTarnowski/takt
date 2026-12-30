# Roadmap and measurements

Goal: a safe front door for recordings that people upload. One call checks the file, measures how long it really plays and returns sound ready for speech-to-text. A bad file is a result, not an exception.

| Part | State |
|---|---|
| WebM, MP4, Ogg, MP3, FLAC and WAV: format, codec, real length, damage | ours |
| Limits, mixing of channels, resampling, WAV writer | ours |
| Decoding of Opus, AAC, MP3, Vorbis and FLAC | [OneAudio](https://github.com/recursive-ai-oss/oneaudio-csharp) |
| Encoding to FLAC and Opus | OneAudio |

We do not plan our own Opus, AAC or MP3 decoder: OneAudio is managed code already, so there is nothing native to get rid of. Its version is pinned and its objects are created in one file, `Codecs.cs`.

## Order

1. First real application, side by side with FFmpeg on real recordings of speech.
2. Splitting long recordings at pauses, and dropping silence. It goes in only if transcription gets better, or stays as good at a lower cost, measured by the share of wrong words.
3. First package on NuGet.
4. More of what phones record: AMR and ALAC, if somebody needs them.

We stop if OneAudio itself starts to measure length before decoding and to limit it in minutes: then this library is not needed.

## Speed

Milliseconds, to 16 kHz mono WAV, on an i7-12700H with Windows. FFmpeg 8.0.1 is started as a process for every file. Short files: a NativeAOT program; 20 minutes: the ordinary runtime. The calmest of several runs; on a busy machine everything took up to 80% longer.

| Recording | Takt | FFmpeg | Agreement before resampling |
|---|---|---|---|
| Chrome, WebM/Opus stereo, 6 s | 52 | 106 | 86 dB (libopus) |
| Firefox, Ogg/Opus, 5 s | 19 | 51 | 99 dB (libopus) |
| Apple, M4A/AAC, 12 s | 35 | 94 | 107 dB |
| Apple, M4A/HE-AAC, 12 s | 147 | 457 | 106 dB |
| MP3, 12 s | 23 | 51 | 103 dB |
| Vorbis, 12 s | 17 | 62 | 109 dB |
| FLAC, 12 s | 16 | 50 | exact |
| WebM/Opus, 20 min | 5700 | 3600 | |
| M4A/AAC, 20 min | 3200 | 1300 | |
| MP3, 20 min | 2600 | 1300 | |

For long recordings FFmpeg is 1.5 to 3 times faster. Nearly all of our time is now decoding: our own resampler took 20 minutes of AAC from 5.1 to 3.1 s.

- **Length** agrees with the original to a millisecond in every sample, also in files of Apple's encoder, where FFmpeg leaves 15 to 101 ms of silence that the encoder added.
- **Ten hours of silence in 5 MB** are refused in 6 ms.
- **Transcription** by a local Whisper: the same text from Takt and FFmpeg for 7 files of 7. That was one synthetic Polish text, so real recordings are still ahead.
- **Memory:** 20 minutes take about 40 MB, which is the size of the finished WAV.
- **NativeAOT:** a program with all of Takt has 3.3 MB and no warnings. Takt and OneAudio alone have 1.06 MB.

FFmpeg's own Opus decoder is the wrong judge: the same file agreed with it to 30 dB and with libopus to 80.

## Broken and hostile files

13.8 million randomly damaged files went through our readers and 160,000 through everything, decoding included, without one exception, on Windows and Linux.

**Random damage missed the worst bugs.** A review of the code found them: an MP4 whose index names the same broken packet billions of times, a million tracks in a `moov`, WebM blocks full of empty packets, and two ways around the limit of length. All are fixed. Most have a file built by hand in `ContainerTests.cs`, checked to fail on the code from before the fix. Without a test of their own: the order of fields in `esds`, the fixed way of numbering FLAC blocks, trimming limited to the length of its Ogg stream, the grace over the limit cut from 1 s to 0.1 s, and samples that are not numbers in anything but WAV.
