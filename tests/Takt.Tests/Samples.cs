using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Takt.Tests;

/// <summary>Recordings made by real browsers from a synthetic sound, the same sound in other formats, and files built by hand.</summary>
internal static class Samples
{
    /// <summary>Three seconds of one sound in every format.</summary>
    public static readonly string[] Tones = ["tone.flac", "tone.wav", "tone.mp3", "tone.m4a", "tone-fragments.mp4", "tone-vorbis.ogg", "tone-opus.ogg", "tone-opus.mp4", "tone-flac.ogg", "tone-apple.m4a", "tone-apple-he.m4a"];

    public static readonly string[] Browsers = ["chrome.webm", "chrome.mp4", "firefox.ogg", "firefox.webm"];

    public static byte[] File(string name)
    {
        using var stream = typeof(Samples).Assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static short[] Sound(RecordingResult.Done wav) => MemoryMarshal.Cast<byte, short>(wav.Bytes.AsSpan(44)).ToArray();

    /// <summary>Fills in the first 44 bytes of a WAV with 16-bit samples.</summary>
    public static void WavHeader(byte[] file, int rate, int channels = 1)
    {
        "RIFF"u8.CopyTo(file); "WAVEfmt "u8.CopyTo(file.AsSpan(8)); "data"u8.CopyTo(file.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(28), rate * 2 * channels);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(32), (short)(2 * channels));
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(34), 16);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(40), file.Length - 44);
    }

    /// <summary>A WebM as browsers write it, live and without a length, with the given Opus packet repeated.</summary>
    public static byte[] WebM(ReadOnlySpan<byte> packet, int count)
    {
        byte[] block = [0xA3, (byte)(0x80 | packet.Length + 4), 0x81, 0, 0, 0x80, .. packet];
        return WebM(block, [.. Enumerable.Repeat(block, count - 1).SelectMany(b => b)]);
    }

    /// <summary>The same with these elements in its only cluster.</summary>
    public static byte[] WebM(ReadOnlySpan<byte> first, ReadOnlySpan<byte> more)
    {
        using var file = new MemoryStream();
        file.Write([0x1A, 0x45, 0xDF, 0xA3, 0x87, 0x42, 0x82, 0x84, .. "webm"u8]);
        file.Write([0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
        byte[] head = [.. "OpusHead"u8, 1, 1, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 0];
        byte[] entry = [0xD7, 0x81, 1, 0x83, 0x81, 2, 0x86, 0x86, .. "A_OPUS"u8, 0x63, 0xA2, (byte)(0x80 | head.Length), .. head];
        file.Write([0x16, 0x54, 0xAE, 0x6B, (byte)(0x80 | entry.Length + 2), 0xAE, (byte)(0x80 | entry.Length), .. entry]);
        file.Write([0x1F, 0x43, 0xB6, 0x75, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xE7, 0x81, 0]);
        file.Write(first);
        file.Write(more);
        return file.ToArray();
    }

    /// <summary>A FLAC whose every block of a dozen bytes is 65,535 equal samples.</summary>
    public static byte[] SilentFlac(int blocks)
    {
        using var file = new MemoryStream();
        var info = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(info, 65_535);
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(2), 65_535);
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10), 8_000UL << 44 | 15UL << 36);
        file.Write([.. "fLaC"u8, 0x80, 0, 0, 34, .. info]);
        for (var i = 0; i < blocks; i++)
        {
            byte[] number = i < 0x80 ? [(byte)i] : i < 0x800 ? [(byte)(0xC0 | i >> 6), (byte)(0x80 | i & 63)] : [(byte)(0xE0 | i >> 12), (byte)(0x80 | i >> 6 & 63), (byte)(0x80 | i & 63)];
            byte[] block = [0xFF, 0xF8, 0x70, 0x08, .. number, 0xFF, 0xFE];
            block = [.. block, (byte)Sum(block, 8, 0x07), 0, 0, 0];
            var sum = Sum(block, 16, 0x8005);
            file.Write([.. block, (byte)(sum >> 8), (byte)sum]);
        }
        return file.ToArray();
    }

    private static int Sum(byte[] data, int width, int polynomial)
    {
        var sum = 0;
        foreach (var value in data)
        {
            sum ^= value << width - 8;
            for (var bit = 0; bit < 8; bit++) sum = (sum & 1 << width - 1) != 0 ? sum << 1 ^ polynomial : sum << 1;
            sum &= (1 << width) - 1;
        }
        return sum;
    }

    /// <summary>Gives a little at a time and counts how much was taken.</summary>
    public sealed class Trickle(byte[] data) : Stream
    {
        public int Given { get; private set; }
        public int Most { get; init; } = 1000;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var size = Math.Min(Math.Min(count, Most), data.Length - Given);
            data.AsSpan(Given, size).CopyTo(buffer.AsSpan(offset));
            Given += size;
            return size;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
