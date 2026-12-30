namespace Takt.Containers;

/// <summary>Length of an Opus packet from its first two bytes (RFC 6716, section 3.1).</summary>
internal static class OpusPacket
{
    public const int Rate = 48_000;
    private const int Longest = Rate / 1000 * 120;

    /// <summary>Frames at 48 kHz; 0 for a packet that breaks the rules.</summary>
    public static int Frames(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty) return 0;
        var kind = packet[0] >> 3;
        var frame = kind switch
        {
            < 12 => (kind & 3) switch { 0 => 480, 1 => 960, 2 => 1920, _ => 2880 },
            < 16 => (kind & 1) == 0 ? 480 : 960,
            _ => 120 << (kind & 3),
        };
        var count = (packet[0] & 3) switch { 0 => 1, 1 or 2 => 2, _ => packet.Length < 2 ? 0 : packet[1] & 63 };
        var total = frame * count;
        return total <= Longest ? total : 0;
    }

    /// <summary>Reads channels and pre-skip from an OpusHead (RFC 7845, section 5.1).</summary>
    public static bool ReadHead(ReadOnlySpan<byte> head, out int channels, out int preSkip)
    {
        (channels, preSkip) = (0, 0);
        if (head.Length < 19 || !head.StartsWith("OpusHead"u8) || head[8] >> 4 != 0 || head[9] == 0 || (head[18] == 0 && head[9] > 2)) return false;
        // With an unusual arrangement of channels a packet holds many streams, each of which costs as much to decode as a whole recording.
        if (head[18] != 0 && (head.Length < 21 || head[19] is 0 or > 8 || head[9] > 8)) return false;
        (channels, preSkip) = (head[9], head[10] | head[11] << 8);
        return true;
    }
}
