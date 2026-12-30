using Xunit;

namespace Takt.Tests;

public sealed class ResamplerTests
{
    /// <summary>The last pair has no common divisor, so the table would be too large and the other resampler does it.</summary>
    [Theory]
    [InlineData(48_000, 16_000), InlineData(44_100, 16_000), InlineData(22_050, 16_000), InlineData(8_000, 16_000), InlineData(24_000, 16_000)]
    [InlineData(96_000, 16_000), InlineData(16_000, 48_000), InlineData(11_025, 192_000), InlineData(383_999, 16_000)]
    public void A_tone_stays_what_it_was(int from, int to)
    {
        const double pitch = 1000;
        var output = Convert(Tone(from, pitch, from), from, to, 1);
        Assert.InRange(output.Length, to - 1, to + 1);
        double error = 0, signal = 0;
        for (var i = to / 10; i < to * 9 / 10; i++)
        {
            var expected = 0.5 * Math.Sin(2 * Math.PI * pitch * i / to);
            signal += expected * expected;
            error += Math.Pow(output[i] - expected, 2);
        }
        Assert.True(10 * Math.Log10(signal / error) > 80, $"{10 * Math.Log10(signal / error):F1} dB");
    }

    [Theory, InlineData(48_000), InlineData(44_100)]
    public void What_does_not_fit_in_the_new_rate_is_gone(int from)
    {
        var output = Convert(Tone(from, 9_000, from), from, 16_000, 1);
        Assert.True(output[2_000..14_000].Max(Math.Abs) < 0.5 * 1e-4);
    }

    [Fact]
    public void Block_size_does_not_matter_and_channels_do_not_mix()
    {
        var left = Tone(44_100, 440, 20_000);
        var right = Tone(44_100, 3_000, 20_000);
        var both = new float[40_000];
        for (var i = 0; i < 20_000; i++) (both[2 * i], both[2 * i + 1]) = (left[i], right[i]);
        var whole = Convert(both, 44_100, 16_000, 2);
        Assert.Equal(whole, Convert(both, 44_100, 16_000, 2, 1));
        Assert.Equal(Convert(left, 44_100, 16_000, 1), whole.Where((_, i) => i % 2 == 0));
        Assert.Equal(Convert(right, 44_100, 16_000, 1), whole.Where((_, i) => i % 2 == 1));
    }

    private static float[] Tone(int rate, double pitch, int length) => [.. Enumerable.Range(0, length).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * pitch * i / rate)))];

    private static float[] Convert(float[] input, int from, int to, int channels, int block = 4096)
    {
        var resampler = new Resampler(from, to, channels);
        var output = new List<float>();
        for (var i = 0; i < input.Length; i += block * channels) output.AddRange(resampler.Process(input.AsSpan(i, Math.Min(block * channels, input.Length - i))));
        for (var rest = resampler.Flush(); !rest.IsEmpty; rest = resampler.Flush()) output.AddRange(rest);
        return [.. output];
    }
}
