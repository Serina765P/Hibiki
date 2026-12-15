using System;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class UiTextTests
{
    [Theory]
    [InlineData(AudioMode.Low, "低延迟")]
    [InlineData(AudioMode.Balanced, "均衡")]
    [InlineData(AudioMode.Music, "音乐")]
    public void ModeName_UsesSimplifiedChineseLabels(AudioMode mode, string expected)
    {
        Assert.Equal(expected, UiText.ModeName(mode));
    }

    [Theory]
    [InlineData(false, "可用")]
    [InlineData(true, "占用中")]
    public void DeviceState_UsesSimplifiedChineseLabels(bool busy, string expected)
    {
        Assert.Equal(expected, UiText.DeviceState(busy));
    }

    [Theory]
    [InlineData(0.0, "0.00 Mbps")]
    [InlineData(500_000.0, "500 kbps")]
    [InlineData(1_536_000.0, "1.54 Mbps")]
    [InlineData(3_072_000.0, "3.07 Mbps")]
    public void FormatBitrate_MatchesHumanReadableUnits(double bitsPerSecond, string expected)
    {
        Assert.Equal(expected, UiText.FormatBitrate(bitsPerSecond));
    }

    [Fact]
    public void FormatMilliseconds_UsesOneDecimal()
    {
        Assert.Equal("60.0 ms", UiText.FormatMilliseconds(60.04));
        Assert.Equal("320.0 ms", UiText.FormatMilliseconds(320.0));
    }

    [Fact]
    public void FormatCount_UsesInvariantThousandsSeparators()
    {
        Assert.Equal("1,234,567", UiText.FormatCount(1_234_567));
    }

    [Theory]
    [InlineData(999, "999 B")]
    [InlineData(1_500, "1.5 KB")]
    [InlineData(1_500_000, "1.50 MB")]
    public void FormatBytes_UsesHumanReadableUnits(long bytes, string expected)
    {
        Assert.Equal(expected, UiText.FormatBytes(bytes));
    }

    [Fact]
    public void FormatAge_HandlesFreshAndExpiredSamples()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.Equal("刚刚", UiText.FormatAge(now + 5_000));
        Assert.Contains("秒前（已过期）", UiText.FormatAge(now - 6_000));
    }
}
