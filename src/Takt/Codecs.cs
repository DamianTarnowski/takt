using System.Runtime.InteropServices;
using OneAudio;
using OneAudio.Aac;
using OneAudio.Flac;
using OneAudio.Opus;

namespace Takt;

/// <summary>Everything we take from OneAudio, the library that decodes and encodes for us, is created here.</summary>
internal static class Codecs
{
    private static readonly AudioLimits Limits = AudioLimits.Default with { MaxChannels = 16, MaxSampleRate = Containers.Wav.HighestRate };

    // Written out one by one so that a trimmed program carries nothing else.
    private static readonly AudioCodecRegistry Registry = new AudioCodecRegistry().AddWav().AddFlac().AddMp3().AddOgg().AddOpus().AddVorbis().AddAac();

    public static IAudioDecoder Open(ReadOnlyMemory<byte> data, Track track) => track.Format is RecordingFormat.WebM or RecordingFormat.Mp4
        ? Registry.GetCodec(track.Codec == RecordingCodec.Opus ? CodecId.Opus : CodecId.Aac).CreateDecoder(new PacketSource(data, track), Limits)
        : AudioDecoder.Open(AsStream(data), Registry, Limits);

    public static IResampler Resampler(int from, int to, int channels)
    {
        var ratio = (double)to / from;
        return AudioResampler.Create(from, to, channels, ResamplerQuality.Polyphase, new ResamplerOptions { MinRatio = Math.Min(ratio, 0.25), MaxRatio = Math.Max(ratio, 16) });
    }

    private static MemoryStream AsStream(ReadOnlyMemory<byte> data) =>
        MemoryMarshal.TryGetArray(data, out var array) ? new(array.Array!, array.Offset, array.Count, writable: false) : new(data.ToArray(), writable: false);

    /// <summary>Hands over the packets found while measuring, so there is no second reader that could understand the file differently.</summary>
    private sealed class PacketSource(ReadOnlyMemory<byte> data, Track track) : IPacketSource
    {
        private static readonly byte[] NoTags = [.. "OpusTags"u8, 0, 0, 0, 0, 0, 0, 0, 0];
        private readonly bool _opus = track.Codec == RecordingCodec.Opus;
        private int _next = track.Codec == RecordingCodec.Opus ? -2 : 0;

        public CodecId Codec => _opus ? CodecId.Opus : CodecId.Aac;
        public long LengthFrames => _opus ? -1 : track.Frames;
        public bool CanSeek => false;
        public ReadOnlyMemory<byte> CodecConfig => _opus ? default : track.Setup;
        public int SampleRate => track.SampleRate;
        public int Channels => track.Channels;
        public int PrimingFrames => _opus ? 0 : track.Priming;

        public bool TryReadPacket(out PacketView packet)
        {
            packet = default;
            if (_next < 0)
            {
                packet = new(_next == -2 ? track.Setup : NoTags, -1, true);
                _next++;
                return true;
            }
            if (_next >= track.Packets.Count) return false;
            var (offset, length, drop) = track.Packets[_next++];
            packet = new(data.Span.Slice(offset, length), -1, false, 0, 0, drop);
            return true;
        }

        public void SeekToFrame(long frame, out long startFrame) => throw new NotSupportedException();

        public void Dispose() { }
    }

    public sealed class Flac(MemoryStream file, int channels, int rate) : Sink
    {
        private readonly FlacEncoder _encoder = new(file, new AudioFormat(rate, channels, AudioFormat.DefaultMask(channels), NativeSampleType.PcmSigned16, 16),
            new FlacEncoderSettings { BitsPerSample = 16, SeekPoints = 0, Vendor = "Takt" }, leaveOpen: true);

        public override void Write(ReadOnlySpan<float> samples) => _encoder.Write(samples);

        public override void Finish() => _encoder.Finish();

        public override void Dispose() => _encoder.Dispose();
    }

    public sealed class Opus(MemoryStream file, RecordingRequest request) : Sink
    {
        private readonly OpusFileWriter _writer = new(file, new OpusFileWriterSettings
        {
            Channels = request.Channels,
            Vendor = "Takt",
            Encoder = new OpusEncoderSettings { Channels = request.Channels, BitrateBps = request.Bitrate, Application = request.Bitrate < 48_000 ? OpusApplication.Voip : OpusApplication.Audio },
        }, leaveOpen: true);

        public override void Write(ReadOnlySpan<float> samples) => _writer.Write(samples);

        public override void Finish() => _writer.Finish();

        public override void Dispose() => _writer.Dispose();
    }
}
