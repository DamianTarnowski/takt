# Roadmap and measurements

Goal: a safe front door for recordings that people upload. One call checks the file, measures how long it really plays and returns sound ready for speech-to-text. A bad file is a result, not an exception.

| Part | State |
|---|---|
| WebM, MP4, Ogg, MP3, FLAC and WAV: format, codec, real length, damage | ours |
| Limits, mixing of channels, resampling, WAV writer | ours |
| `Takt.AI`: the same in front of `ISpeechToTextClient`, with long recordings in parts | ours |
| Decoding of Opus, AAC, MP3, Vorbis and FLAC | [OneAudio](https://github.com/recursive-ai-oss/oneaudio-csharp) |
| Encoding to FLAC and Opus | OneAudio |

We do not plan our own Opus, AAC or MP3 decoder: OneAudio is managed code already, so there is nothing native to get rid of. Its version is pinned and its objects are created in one file, `Codecs.cs`.

## Order

1. First real application, with FFmpeg beside it for the formats Takt does not know. The code is written; what real phones send it is still to be seen.
2. More of what phones record: AMR and ALAC, if somebody needs them.

**Silence in the middle stays.** Three sentences of FLEURS with pauses of 5 and 10 s between them and 5 s at the end, 30 recordings with five backgrounds, 1460 words, Whisper, one run each:

| | Wrong words | Of them made up |
|---|---|---|
| As it is | 9.5% | 66 |
| Ends cut, which is `TrimSilence` | 8.4% | 51 |
| Ends cut and every pause over 2 s shortened to 1 s | 7.6% | 42 |

The last two differ by one sentence that Whisper wrote twice, so nothing is proved. Shortening saved 40% of the sound where the pauses were quiet, 6% in an office and nothing in a cafeteria. For that every time in the answer would have to be counted back to the recording, and how often recordings have such pauses we have not measured. `Split` already leaves out parts without speech.

**The end of an utterance in live sound** we leave to others: [WebRtcVad.NET](https://www.nuget.org/packages/WebRtcVad.NET) is a managed port of the detector that browsers use. We have not measured it.

Splitting long recordings at pauses met the same condition and is in.

`Takt.AI` through `gpt-transcribe`, 9.6 minutes made of 62 sentences of FLEURS, as WebM from a browser, one run each: whole 18.4 s and 3.7% of wrong words, parts of a minute four at a time 15.4 s and 4.6%, ten at a time 7.4 s and 4.4%. No passage was lost in any of them. The differences are single words and endings that need the sentence before.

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
- **Memory:** 20 minutes take about 40 MB, which is the size of the finished WAV.
- **NativeAOT:** a program with all of Takt has 3.3 MB and no warnings. Takt and OneAudio alone have 1.06 MB.

## Transcription

Whisper (whisper.cpp) on the Polish part of [FLEURS](https://huggingface.co/datasets/google/fleurs), CC BY 4.0: sentences read by people. The recordings are not in this repository. Encoded with FFmpeg to WebM, Ogg, M4A and MP3, so real phones and browsers are still ahead.

- **60 short recordings:** the same text from Takt and FFmpeg 60 times of 60, with 6.2% of wrong words in both.
- **Two recordings of 11 minutes**, made of sentences with the silence around them, wrong words:

| | First | Second |
|---|---|---|
| Whole, original WAV | 7.5% | 6.6% |
| Whole, WebM through FFmpeg | 7.9% | 6.7% |
| Whole, WebM through Takt | 8.0% | 8.9% |
| `Split`, parts up to 30 s | 6.8% | 6.1% |
| `Split`, parts up to 60 s | 6.9% | 6.8% |
| Cut every 25 s without looking | 13.1% | 6.9% |
| Cut every 50 s without looking | 10.1% | 6.4% |

In the whole second recording Whisper left out one passage of 25 words, though the sound there is the same as FFmpeg's to 47 dB. We did not find out why. Every number is one run, so differences below one point mean nothing: `Split` is as good as the whole recording, not better. Blind cutting did no harm in the second recording and lost whole passages in the first. In the first `Split` put 2 cuts of 27 inside a sentence, at a pause; blind cutting 25 of 26.

**Loudness does not matter to Whisper,** so Takt does not even it out. The same 60 recordings, wrong words: 6.4% as they were, 6.1% brought to one level, 7.3% made 30 dB quieter. The first two differ by 3 words of 1069.

**`TrimSilence`** made these 60 recordings 9.8% shorter. What it cut was silence and single clicks of 10 ms. Whisper then got 6.5% of the words wrong instead of 6.4%, which again is chance.

**A simple way of reducing the sampling rate does no harm** to speech models. Browser code often takes the mean of every two or three samples to get from 44.1 to 16 kHz, which lets high frequencies through as noise. 194 Polish recordings from [the MC speech dataset](https://huggingface.co/datasets/czyzi0/the-mc-speech-dataset) and [PWr AZON](https://huggingface.co/datasets/czyzi0/pwr-azon-speech-dataset), clean and with white noise 10 dB below the voice, 3,846 words, one run: `gemini-3.5-transcribe` got 11.3% of the words wrong after the mean and 10.9% after a proper filter, `gpt-transcribe` 5.1% and 5.2%. Both differences are within chance. So a recording made that way does not have to be made again; a good filter still costs nothing, and Takt has one.

FFmpeg's own Opus decoder is the wrong judge: the same file agreed with it to 30 dB and with libopus to 80.

### When nobody speaks

People press the button and say nothing, and a speech model answers anyway. We sent 72 recordings of 8 seconds without speech: white noise, pink noise and the hum of the mains, from −75 to −30 dB.

| | Words made up |
|---|---|
| Whisper (whisper.cpp) | 72 of 72: "Dziękuję." (thank you), "Zobaczcie." (look), "..." |
| `gpt-transcribe` | 0 of 72 |

So a limit of loudness does not help: the noise of an ordinary room is louder than quiet speech. What differs is how much the loudness changes. `VariationDb` compares the loudest moment with the quiet tenths of a second between 300 and 3400 Hz, because below that every room rumbles up and down. The loudest moment is the fifth loudest of ten neighbouring hundredths of a second, so that a click does not count.

| | Smallest | Half of them | Largest |
|---|---|---|---|
| Pink noise, 1 s to 2 min, 872 | 0.6 | 1.1 | 1.9 |
| Speech, 338 whole recordings of FLEURS | 28.7 | 50.8 | |
| The same without silence at the ends | 17.6 | 45 | |
| Pieces of 2 s in which somebody speaks, 695 | 8.6 | 22 | |
| Pieces of 1 s, 1,334 | 4.5 | 16 | |
| Speech in pink noise as loud as itself, 150 | 10.5 | 15.3 | |
| Imitated whisper, 40 | 25.7 | 38.1 | |
| Echo of 2 s and noise as loud as speech, 40 | 6.5 | 8.6 | |
| Compressed 10:1, 40 | 7.3 | 9.8 | |

`MayHoldSpeech` says no below 3 dB of variation, which nobody can measure in less than a second, and for silence below −60 dB of any length. It lost none of the 338 recordings, at 16 and 8 kHz and as Opus. It would lose speech 10 dB quieter than the noise around it, and now and then one word of a quarter of a second in half a minute of noise as loud as the word (1 of 60). The hard cases were made from FLEURS by calculation, not recorded.

**It does not help in most real rooms.** Of six rooms recorded for DEMAND (living room, laundry, corridor, office, cafeteria, car; 12 pieces of 5 s each) Whisper made up words for all 72. Cut whole into 444 such pieces, `MayHoldSpeech` stops 27: from the laundry, the corridor, the car and the office, and none from the living room and the cafeteria. Steps, cups and voices behind a wall change as much as speech does (1.7 to 26 dB), so no limit on this number can tell them apart without losing speech in noise. What is left is the certainty that the speech model reports itself.

Other models differ a lot in this. 91 pieces of 2 to 8 s of the same rooms, asked in Polish with a list of words the application expects, one run each:

| | Words made up |
|---|---|
| `gemini-3.5-transcribe` | 0 of 91 |
| `gemini-3.8-flash`, a chat model asked to transcribe | 89 of 91, often whole sentences built from the list of words |
| the same, answering in JSON what it hears, whether anybody speaks, and only then the text | 10 of 91 |

The JSON lost none of 60 recordings with speech and got as many words wrong as before (3.9%); one recording was blocked by the safety filter. A sentence in the instruction ("if nobody speaks, answer [no speech]") helped less: 35 instead of 69 of 91, measured with more thinking. So use a model made for transcription, and a chat model only as a spare.

Plain noise is harder for it than rooms, and the wording matters. The same chat model again, one run: 46 pieces of rooms and silence, 24 of white and 24 of pink noise from −70 to −40 dB, and 40 sentences and 20 short commands in noise 30 to 8 dB below the voice.

| | Rooms, silence | White noise | Pink noise | Wrong words in sentences |
|---|---|---|---|---|
| Only asked to transcribe | 46 of 46 | 24 of 24 | 24 of 24 | 2.7% |
| JSON as above | 4 | 4 | 8 | 4.1% |
| "Speech" described more strictly | 4 | 2 | 5 | 3.2% |
| The same, and told that recordings often hold no speech | 1 | 4 | 1 | 4.2% |

Every version with JSON took the one-word command "Muzyka" (music) for no speech. Whether the wrong words in sentences rose by chance we do not know: in the run before they did not.

With `response_format=verbose_json` whisper.cpp says how sure it is of every word, and **that does help**. The mean over the words was below 0.45 for 109 of 120 recordings of those rooms (2 to 15 s) and for none of 202 with speech: sentences from FLEURS, pieces of 1.5 s, speech in a room as loud as itself, and short commands of a synthetic voice, the least certain of which had 0.48. One command or sentence in 28 s of room noise had at least 0.61. `no_speech_prob` is next to zero for everything. None of this is in Takt, because only the client of the service sees the answer. Two things stay open: 11 of the 120 were made up with a certainty of 0.51 to 0.86, and in long noise Whisper may write a real command twice. All of it is one model (large-v3-turbo) and one language, Polish.

Two channels that move against each other, as from a microphone with crossed wires, cancel out when they are mixed to mono, in FFmpeg too. Such a recording comes out as silence. Ask for two channels to keep it.

## Broken and hostile files

15 million randomly damaged files went through our readers and 160,000 through everything, decoding included, without one exception, on Windows and Linux.

**A second reader is a second opinion.** In the first version OneAudio read Ogg, MP3 and FLAC files again by itself after we had measured them. Built files showed 40 cases in which that went wrong: 1,951 bytes of Ogg were measured as 3.6 seconds and came out as 58 minutes, because the decoder filled holes with silence; an MP3 whose encoder had been killed was refused; two MP3 files put together ended after the first; one broken byte took the rest of the recording with it. Now the decoder gets exactly the packets that were measured, except for Vorbis and FLAC in Ogg, and a broken packet takes only itself. The files are in `ReaderTests.cs`.

The worst one was in the edit list of MP4. Some editors only mark the middle of a recording as cut out and leave the sound in the file, and Takt gave it back. It no longer does, and when packets are missing or the time table disagrees with them, so that nobody can tell what was cut out, the file is refused. `What_was_cut_out_stays_out_whatever_breaks` damages one to three bytes of the index of such files at random and listens for what was cut out. It found five ways back and reviews found more. For a while it was partly deaf, because the sound it listened for began with a pause, so now a test first makes sure that the sound is heard when nothing is cut out. `One_fault_never_brings_back_what_was_cut_out` goes through the index byte by byte, with ten wrong values for each, and loses every fragment once: 34,000 files, none. At random none in 107,000. It cannot help when the list itself or the time scales are damaged, because then nobody can know. Nor can it when the fragments of a file do not say when they begin (`tfdt`) and the number that shows a lost one is damaged too, or the lost one had the number 0. A clock that differs from the packets by up to 1% is taken for the clock of a phone, so with one wrong bit in just the wrong place up to 1% of a recording can still come back from behind the cut. We also know of a file made by hand, with the name of a track inside an empty box, that hides its edit list behind one wrong bit. Both are left as they are: no program we know writes the second, and the first would cost the ends of ordinary recordings. None of 48 files that FFmpeg cut, joined and fragmented without encoding them again was refused, and all have the length that FFmpeg gives them, to the padding of the encoder.

What we know and leave as it is:

- A pause in the times of WebM blocks or of MP4 fragments does not make a recording incomplete, because browsers write it when somebody pauses. Only when the number of an MP4 fragment is missing as well, one is lost. The pause itself does not come out, and neither does an empty edit in the middle of an MP4: what follows then comes earlier than in a player.
- Ogg with Vorbis or FLAC that goes on with another number of channels, another rate or other bits is read up to there and marked as not complete.
- `RecordingInfo` can say up to one page too little for a piece cut out of a longer Vorbis stream, because its packets do not say how long they are. What comes out is whole.
- An MP4 with AAC over 48 kHz or more than two channels, and WAV with 12 or 20 bits, is refused as unsupported.
- In fragmented MP4 with several tracks and without any places in `tfhd` and `trun` the sound cannot be found, and the file is refused. We have not seen a program that writes this.
- Only the first sound track that is switched on is read, or the first of all when none is. When we cannot read it, the file is refused, because another one may be a comment or another language, unless the file itself names it as the fallback of the first.
- At every join of MP3 files put together, some 25 to 50 ms of silence stay that the encoder of the next one put in front. FFmpeg plays them too.
- The limit of length counts all that has to be decoded, also what an edit list leaves out.

**Random damage missed the worst bugs.** A review of the code found them: an MP4 whose index names the same broken packet billions of times, a million tracks in a `moov`, WebM blocks full of empty packets, and two ways around the limit of length. All are fixed. Most have a file built by hand in `ContainerTests.cs`, checked to fail on the code from before the fix. Without a test of their own: the order of fields in `esds`, the fixed way of numbering FLAC blocks, trimming limited to the length of its Ogg stream, the grace over the limit cut from 1 s to 0.1 s, and samples that are not numbers in anything but WAV. Later it did find one endless loop, in the search for the next cluster of a damaged WebM, on the day it was written.

**Whole files can be read wrongly too.** A review of preview.6 against the specifications found a Matroska whose first track is switched off, which we played all the same, a lost MP4 fragment that nobody was told about, AAC with its channels listed one by one and packet sizes in `stz2`, which we refused, and FLAC in Ogg that does not begin at zero, which seemed longer than it was. We had not met such a file; FFmpeg made most of them for the tests.
