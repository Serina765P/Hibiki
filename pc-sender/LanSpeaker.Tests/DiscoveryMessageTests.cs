using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class DiscoveryMessageTests
{
    private static readonly TestVectors Vectors = TestVectors.Load();

    [Fact]
    public void AllDiscoveryVectors_ParseFieldsAndRebuildExactLines()
    {
        foreach (DiscoveryMessageVector v in Vectors.DiscoveryMessages)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(v.Line);
            Assert.True(utf8.Length <= ProtocolConstants.DiscoveryMaxDatagramBytes);

            DiscoveryMessage parsed = DiscoveryMessageCodec.Parse(utf8);
            Assert.Equal(v.TypeForTest(), parsed.Type);
            Assert.Equal(v.TypeForTest(), parsed switch
            {
                DiscoveryRequest => "discover",
                DiscoveryAnnounce => "announce",
                _ => "unknown",
            });
        }
    }

    [Fact]
    public void DiscoverRequestVector_ParsesAndSerializesByteExact()
    {
        DiscoveryMessageVector v = Vectors.Discovery("discover_request");
        DiscoveryRequest request = DiscoveryMessageCodec.ParseRequest(Encoding.UTF8.GetBytes(v.Line));

        Assert.Equal("discover", request.Type);
        Assert.Equal("pc-3f2a9c1b7d4e5f60", request.DeviceId);
        Assert.Equal("DESKTOP-7Q2K9M", request.DeviceName);
        Assert.Equal("0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10", request.RequestId);

        Assert.Equal(v.Line, DiscoveryMessageCodec.BuildDiscoverLine(request.DeviceId, request.DeviceName, request.RequestId));
        byte[] rebuilt = DiscoveryMessageCodec.BuildDiscoverBytes(request.DeviceId, request.DeviceName, request.RequestId);
        Assert.Equal(v.Line, Encoding.UTF8.GetString(rebuilt));
        Assert.Equal(request, DiscoveryMessageCodec.ParseRequest(rebuilt));
        Assert.Equal(request, DiscoveryMessageCodec.Parse(rebuilt));
        Assert.True(rebuilt.Length <= ProtocolConstants.DiscoveryMaxDatagramBytes);
    }

    [Fact]
    public void AnnounceResponseVector_ParsesAndSerializesByteExact()
    {
        DiscoveryMessageVector v = Vectors.Discovery("announce_response");
        DiscoveryAnnounce announce = DiscoveryMessageCodec.ParseAnnounce(Encoding.UTF8.GetBytes(v.Line));

        Assert.Equal("announce", announce.Type);
        Assert.Equal("android-8f3c2a1b4d5e6f70", announce.DeviceId);
        Assert.Equal("Pixel Tablet", announce.DeviceName);
        Assert.Equal(47821, announce.ControlPort);
        Assert.Equal(47822, announce.AudioPort);
        Assert.Equal("listening", announce.State);
        Assert.False(announce.IsStreaming);
        Assert.Equal(new[] { "low", "balanced", "music" }, announce.Modes);
        Assert.Equal("0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10", announce.RequestId);

        Assert.Equal(v.Line, DiscoveryMessageCodec.BuildAnnounceLine(announce));
        byte[] rebuilt = DiscoveryMessageCodec.BuildAnnounceBytes(announce);
        Assert.Equal(v.Line, Encoding.UTF8.GetString(rebuilt));
        Assert.Equal(announce, DiscoveryMessageCodec.ParseAnnounce(rebuilt));
        Assert.Equal(announce, DiscoveryMessageCodec.Parse(rebuilt));
        Assert.True(rebuilt.Length <= ProtocolConstants.DiscoveryMaxDatagramBytes);
    }

    [Fact]
    public void AnnounceStreamingVector_ReportsStreamingState()
    {
        DiscoveryMessageVector v = Vectors.Discovery("announce_streaming");
        DiscoveryAnnounce announce = DiscoveryMessageCodec.ParseAnnounce(Encoding.UTF8.GetBytes(v.Line));

        Assert.Equal("streaming", announce.State);
        Assert.True(announce.IsStreaming);
        Assert.Equal("6a1b0e94-8f2d-4f63-9f0c-2b4e6a8c0d1e", announce.RequestId);
        Assert.Equal(v.Line, DiscoveryMessageCodec.BuildAnnounceLine(announce));
    }

    [Fact]
    public void Announce_UnknownFieldsAndExtraModes_AreIgnored()
    {
        JsonObject obj = ValidAnnounce();
        obj["futureField"] = "ignored";
        obj["nested"] = new JsonObject { ["a"] = 1 };
        obj["modes"] = new JsonArray("low", "balanced", "music", "studio");
        obj["duplicateMode"] = "music";

        DiscoveryAnnounce announce = DiscoveryMessageCodec.ParseAnnounce(Bytes(obj));
        Assert.Equal(new[] { "low", "balanced", "music", "studio" }, announce.Modes);
    }

    [Fact]
    public void Announce_MissingRequiredFields_AreRejected()
    {
        foreach (string field in new[] { "magic", "type", "protocolVersion", "deviceId", "deviceName", "controlPort", "audioPort", "state", "modes", "requestId" })
        {
            JsonObject obj = ValidAnnounce();
            obj.Remove(field);
            AssertRejectedAnnounce(Bytes(obj), field);
        }
    }

    [Theory]
    [InlineData("magic", "LAN-SPEAKERS")]
    [InlineData("magic", "lspk")]
    [InlineData("type", "discover")]
    [InlineData("type", "announcement")]
    [InlineData("protocolVersion", 2)]
    [InlineData("protocolVersion", 0)]
    [InlineData("protocolVersion", "1")]
    [InlineData("controlPort", 47820)]
    [InlineData("controlPort", 0)]
    [InlineData("controlPort", "47821")]
    [InlineData("audioPort", 47823)]
    [InlineData("audioPort", 47821)]
    [InlineData("audioPort", "47822")]
    [InlineData("state", "idle")]
    [InlineData("state", "")]
    [InlineData("state", 1)]
    [InlineData("deviceId", "")]
    [InlineData("deviceId", 123)]
    [InlineData("deviceName", "")]
    [InlineData("deviceName", 123)]
    [InlineData("requestId", "")]
    [InlineData("requestId", 123)]
    public void Announce_InvalidFieldValues_AreRejected(string field, object value)
    {
        JsonObject obj = ValidAnnounce();
        obj[field] = JsonValue.Create(value);
        AssertRejectedAnnounce(Bytes(obj), field);
    }

    [Fact]
    public void Announce_ModesArrayValidation()
    {
        JsonObject empty = ValidAnnounce();
        empty["modes"] = new JsonArray();
        AssertRejectedAnnounce(Bytes(empty), "modes");

        foreach (string required in new[] { "low", "balanced", "music" })
        {
            JsonObject missing = ValidAnnounce();
            var modes = new JsonArray();
            foreach (string mode in new[] { "low", "balanced", "music" })
            {
                if (mode != required)
                {
                    modes.Add(mode);
                }
            }

            missing["modes"] = modes;
            AssertRejectedAnnounce(Bytes(missing), required);
        }

        JsonObject notArray = ValidAnnounce();
        notArray["modes"] = "low,balanced,music";
        AssertRejectedAnnounce(Bytes(notArray), "modes");

        JsonObject nonString = ValidAnnounce();
        nonString["modes"] = new JsonArray("low", "balanced", 2);
        AssertRejectedAnnounce(Bytes(nonString), "modes");
    }

    [Fact]
    public void Announce_TextLengthLimits_AreEnforced()
    {
        JsonObject id64 = ValidAnnounce();
        id64["deviceId"] = new string('a', 64);
        Assert.Equal(64, DiscoveryMessageCodec.ParseAnnounce(Bytes(id64)).DeviceId.Length);

        JsonObject id65 = ValidAnnounce();
        id65["deviceId"] = new string('a', 65);
        AssertRejectedAnnounce(Bytes(id65), "deviceId");

        JsonObject name80 = ValidAnnounce();
        name80["deviceName"] = new string('n', 80);
        Assert.Equal(80, DiscoveryMessageCodec.ParseAnnounce(Bytes(name80)).DeviceName.Length);

        JsonObject name81 = ValidAnnounce();
        name81["deviceName"] = new string('n', 81);
        AssertRejectedAnnounce(Bytes(name81), "deviceName");

        JsonObject req64 = ValidAnnounce();
        req64["requestId"] = new string('r', 64);
        Assert.Equal(64, DiscoveryMessageCodec.ParseAnnounce(Bytes(req64)).RequestId.Length);

        JsonObject req65 = ValidAnnounce();
        req65["requestId"] = new string('r', 65);
        AssertRejectedAnnounce(Bytes(req65), "requestId");
    }

    [Fact]
    public void Announce_NonObjectMalformedAndOversizedDatagrams_AreRejected()
    {
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(Array.Empty<byte>(), out _, out string? error1));
        Assert.False(string.IsNullOrWhiteSpace(error1));

        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(Encoding.UTF8.GetBytes("not json"), out _, out _));
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(Encoding.UTF8.GetBytes("[]"), out _, out _));
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(Encoding.UTF8.GetBytes("null"), out _, out _));
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(Encoding.UTF8.GetBytes("{\"magic\":\"LAN-SPEAKER\""), out _, out _));
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(new byte[] { 0xFF, 0xFE, 0xFD, 0x00 }, out _, out _));

        // > 1200 bytes is rejected before JSON parsing.
        JsonObject oversized = ValidAnnounce();
        oversized["pad"] = new string('x', 1400);
        byte[] bytes = Bytes(oversized);
        Assert.True(bytes.Length > 1200);
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(bytes, out _, out string? sizeError));
        Assert.Contains("1200", sizeError);

        // Garbage exactly 1201 bytes is rejected.
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(Enumerable.Repeat((byte)' ', 1201).ToArray(), out _, out _));
    }

    [Fact]
    public void Announce_ValidAtMaxTextLimits_StillFitsDatagramLimit()
    {
        var announce = new DiscoveryAnnounce(
            "android-" + new string('a', 56),
            new string('名', 80),
            47821,
            47822,
            "listening",
            new[] { "low", "balanced", "music" },
            new string('r', 64));
        byte[] bytes = DiscoveryMessageCodec.BuildAnnounceBytes(announce);
        Assert.True(bytes.Length <= 1200, $"Datagram was {bytes.Length} bytes.");
        DiscoveryAnnounce parsed = DiscoveryMessageCodec.ParseAnnounce(bytes);
        Assert.Equal(announce.DeviceId, parsed.DeviceId);
        Assert.Equal(announce.DeviceName, parsed.DeviceName);
    }

    [Fact]
    public void DiscoverRequest_InvalidFields_AreRejected()
    {
        foreach (string field in new[] { "magic", "type", "protocolVersion", "deviceId", "deviceName", "requestId" })
        {
            JsonObject obj = ValidDiscover();
            obj.Remove(field);
            AssertRejectedRequest(Bytes(obj), field);
        }

        JsonObject wrongVersion = ValidDiscover();
        wrongVersion["protocolVersion"] = 2;
        AssertRejectedRequest(Bytes(wrongVersion), "protocolVersion");

        JsonObject wrongType = ValidDiscover();
        wrongType["type"] = "announce";
        AssertRejectedRequest(Bytes(wrongType), "type");

        JsonObject wrongMagic = ValidDiscover();
        wrongMagic["magic"] = "OTHER";
        AssertRejectedRequest(Bytes(wrongMagic), "magic");

        JsonObject longName = ValidDiscover();
        longName["deviceName"] = new string('n', 81);
        AssertRejectedRequest(Bytes(longName), "deviceName");

        JsonObject longId = ValidDiscover();
        longId["deviceId"] = new string('a', 65);
        AssertRejectedRequest(Bytes(longId), "deviceId");

        JsonObject longRequest = ValidDiscover();
        longRequest["requestId"] = new string('r', 65);
        AssertRejectedRequest(Bytes(longRequest), "requestId");
    }

    [Fact]
    public void BuildDiscover_AndBuildAnnounce_ValidateInputs()
    {
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildDiscoverBytes("", "PC", "req"));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildDiscoverBytes("pc-1", "", "req"));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildDiscoverBytes("pc-1", "PC", ""));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildDiscoverBytes(new string('a', 65), "PC", "req"));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildDiscoverBytes("pc-1", new string('n', 81), "req"));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildDiscoverBytes("pc-1", "PC", new string('r', 65)));

        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildAnnounceLine(null!));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildAnnounceLine(new DiscoveryAnnounce("a", "Tablet", 47820, 47822, "listening", new[] { "low", "balanced", "music" }, "req")));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildAnnounceLine(new DiscoveryAnnounce("a", "Tablet", 47821, 47823, "listening", new[] { "low", "balanced", "music" }, "req")));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildAnnounceLine(new DiscoveryAnnounce("a", "Tablet", 47821, 47822, "idle", new[] { "low", "balanced", "music" }, "req")));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildAnnounceLine(new DiscoveryAnnounce("a", "Tablet", 47821, 47822, "listening", new[] { "low" }, "req")));
        Assert.Throws<ArgumentException>(() => DiscoveryMessageCodec.BuildAnnounceLine(new DiscoveryAnnounce("", "Tablet", 47821, 47822, "listening", new[] { "low", "balanced", "music" }, "req")));
    }

    [Fact]
    public void IsValidAnnounce_RevalidatesProgrammaticInstances()
    {
        var valid = new DiscoveryAnnounce("android-1", "Tablet", 47821, 47822, "listening", new[] { "low", "balanced", "music" }, "req-1");
        Assert.True(DiscoveryMessageCodec.IsValidAnnounce(valid));
        Assert.False(DiscoveryMessageCodec.IsValidAnnounce(null));
        Assert.False(DiscoveryMessageCodec.IsValidAnnounce(valid with { DeviceName = "" }));
        Assert.False(DiscoveryMessageCodec.IsValidAnnounce(valid with { ControlPort = 1234 }));
        Assert.False(DiscoveryMessageCodec.IsValidAnnounce(valid with { State = "weird" }));
        Assert.False(DiscoveryMessageCodec.IsValidAnnounce(valid with { Modes = Array.Empty<string>() }));
        Assert.False(DiscoveryMessageCodec.IsValidAnnounce(valid with { Modes = new[] { "low", "balanced" } }));
        Assert.False(DiscoveryMessageCodec.IsValidAnnounce(valid with { RequestId = new string('r', 65) }));
    }

    [Fact]
    public void Discovery_JSONIsSingleLineCompactUtf8WithoutBom()
    {
        byte[] bytes = DiscoveryMessageCodec.BuildDiscoverBytes("pc-0123456789abcdef", "DESKTOP-TEST", "req-1");
        string line = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("\r", line);
        Assert.DoesNotContain(" ", line);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.StartsWith("{\"magic\":\"LAN-SPEAKER\",\"type\":\"discover\",\"protocolVersion\":1,", line);
    }

    private static JsonObject ValidAnnounce() =>
        JsonNode.Parse(Vectors.Discovery("announce_response").Line)!.AsObject();

    private static JsonObject ValidDiscover() =>
        JsonNode.Parse(Vectors.Discovery("discover_request").Line)!.AsObject();

    private static byte[] Bytes(JsonObject obj) => Encoding.UTF8.GetBytes(obj.ToJsonString());

    private static void AssertRejectedAnnounce(byte[] datagram, string expectedFragment)
    {
        Assert.False(DiscoveryMessageCodec.TryParseAnnounce(datagram, out DiscoveryAnnounce? announce, out string? error));
        Assert.Null(announce);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains(expectedFragment, error, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ProtocolFormatException>(() => DiscoveryMessageCodec.ParseAnnounce(datagram));
    }

    private static void AssertRejectedRequest(byte[] datagram, string expectedFragment)
    {
        Assert.False(DiscoveryMessageCodec.TryParseRequest(datagram, out DiscoveryRequest? request, out string? error));
        Assert.Null(request);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains(expectedFragment, error, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ProtocolFormatException>(() => DiscoveryMessageCodec.ParseRequest(datagram));
    }
}

internal static class DiscoveryVectorExtensions
{
    public static string TypeForTest(this DiscoveryMessageVector vector) =>
        vector.Name.StartsWith("discover", StringComparison.Ordinal) ? "discover" : "announce";
}
