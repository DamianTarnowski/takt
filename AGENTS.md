# Rules for contributors and coding agents

Takt is a small library for recordings uploaded by users, written in plain C#. State and order of work: `docs/roadmap.md`.

1. **Write from specifications**: RFC 3533, 6716, 7845 and 9559, ISO/IEC 14496-1, -3, -12 and -14, the Opus mapping for ISO BMFF, RFC 9639 (FLAC), ISO/IEC 11172-3 and 13818-3 (MP3), RIFF/WAVE. If anything comes from someone else's source code, say so in `NOTICE`.
2. **No `unsafe`, `Unsafe.*` or `MemoryMarshal.GetReference`.** A damaged file ends in a refusal, never in an exception.
3. **Every loop and buffer has a bound** that follows from the file size or the limits. Never allocate what a header promises.
4. **Length comes from packets**, not from what the file declares. Sound that is missing means `Complete = false`.
5. **We do not write our own Opus, AAC or MP3 decoder.** OneAudio does it, and its objects are created only in `Codecs.cs`. It gets the packets we measured, not the file, so that nobody understands the file differently than we do.
6. **FFmpeg is the judge**, with `-c:a libopus` for Opus: its built-in Opus decoder differs from the reference one. For AAC encode with `-aac_pns 0`, because that noise is random. In `src` there is no trace of FFmpeg.
7. Write down every measurement, also when it is bad.
8. The scope is narrow: no video, effects, playback, tags, neural models or echo cancellation. Live sound only as bare PCM.
9. No recordings of real people in the repository, synthetic voices of others included.

## Tests

`dotnet run --project tests/Takt.Tests -c Release -f net11.0`

`TAKT_FUZZ=120` lets each of the two tests of broken files run for that many seconds with random damage, and `TAKT_KEEP=<folder>` saves the files that broke something. Do that after every change in a reader. Random damage never found the endless loops and the ways around the limit that a review did, so every new loop also gets a file built against it in `ReaderTests.cs`.

`dotnet run --project bench/Takt.Bench -c Release -f net11.0 -- <folder>` compares every recording in a folder with FFmpeg, which has to be on the path. Add `--native` to compare the decoders without the resampler.

The files in `tests/Takt.Tests/Files` come from real encoders fed with a synthetic sound: Chromium 149, Firefox 151, Apple's `afconvert` and FFmpeg.
