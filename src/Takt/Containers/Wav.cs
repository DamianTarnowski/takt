using System.Buffers.Binary;

namespace Takt.Containers;

internal static class Wav
{
    public const int LowestRate = 4_000;      // below this a few bytes could claim hours
    public const int HighestRate = 384_000;

    public static void Read(ReadOnlySpan<byte> data, Track track)
    {
        track.Codec = RecordingCodec.Pcm;
        var frame = 0;
        long bigSize = -1;
        for (var at = 12; at + 8 <= data.Length;)
        {
            var name = data.Slice(at, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 4)..]);
            var body = data[(at + 8)..];
            if (name.SequenceEqual("ds64"u8) && size >= 16 && body.Length >= 16) bigSize = BinaryPrimitives.ReadInt64LittleEndian(body[8..]);
            else if (name.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body.Length < 16) { track.Damaged("the format block is cut"); return; }
                int kind = BinaryPrimitives.ReadUInt16LittleEndian(body);
                if (kind == 0xFFFE && size >= 26 && body.Length >= 26) kind = BinaryPrimitives.ReadUInt16LittleEndian(body[24..]);
                track.Channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                var rate = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                frame = BinaryPrimitives.ReadUInt16LittleEndian(body[12..]);
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
                if (kind is not (1 or 3)) { track.Unsupported($"WAV codec {kind}"); return; }
                if (rate is < LowestRate or > HighestRate || track.Channels == 0 || bits is < 8 or > 64 || frame < track.Channels * (bits / 8))
                {
                    track.Damaged("the format block makes no sense");
                    return;
                }
                if (bits % 8 != 0) { track.Unsupported($"WAV with {bits} bits"); return; }
                track.SampleRate = (int)rate;
            }
            else if (name.SequenceEqual("data"u8))
            {
                if (frame == 0) { track.Damaged("sound comes before its format"); return; }
                // A program that writes to a pipe cannot know the size and leaves the highest value of 32 or 31 bits, sometimes rounded down,
                // and one that was killed leaves zero; the sound then goes on to the end. When the size of the whole file is right, a zero means that there is no sound.
                var whole = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) == data.Length - 8;
                var wanted = size == uint.MaxValue ? bigSize > 0 ? bigSize : body.Length : (size == 0 && !whole) || size is >= 0x7FFF_F000 and <= int.MaxValue ? Math.Min(body.Length, (long)int.MaxValue) : size;
                if (wanted > body.Length) track.Complete = false;
                track.Add(Math.Min(wanted, body.Length) / frame / (double)track.SampleRate);
                return;
            }
            if (size > body.Length) break;
            at += 8 + (int)size + (int)(size & 1);
            if (at < 0) break;
        }
        track.Damaged("there is no sound in it");
    }
}
