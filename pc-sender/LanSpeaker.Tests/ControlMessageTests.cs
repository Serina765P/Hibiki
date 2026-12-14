using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanSpeaker.Net;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class ControlMessageTests
{
    private static readonly TestVectors Vectors = TestVectors.Load();

    private static readonly string[] HelloRequired = { "protocolVersion", "deviceId", "deviceName", "sessionId", "preferredMode" };
    private static readonly string[] HelloAckRequired =
    {
        "protocolVersion", "deviceId", "deviceName", "sessionId", "mode", "udpAudioPort", "sampleRate", "channels", "format",
    };
    private static readonly string[] SetModeRequired = { "requestId", "mode" };
    private static readonly string[] ModeChangedRequired = { "requestId", "mode", "ok" };
    private static readonly string[] HeartbeatRequired = { "seq", "clientTimeMs" };
    private static readonly string[] StatsRequired =
    {
        "mode", "playing", "bufferMs", "latencyMs", "jitterMs", "packetsReceived", "packetsLost", "packetsRecovered", "nackRequests", "underruns",
    };
    private static readonly string[] ErrorRequired = { "code", "message" };

    private static readonly string[] NonStatsExactVectors =
    {
        "hello_balanced", "hello_ack_balanced", "set_mode_to_music", "mode_changed_ok", "mode_changed_rejected", "heartbeat", "bye", "error_busy",
    };

    // ---- Vector parsing / round-trips -------------------------------------

    [Fact]
    public void AllControlVectors_ParseWithExpectedTypeAndRoundTrip()
    {
        foreach (ControlMessageVector v in Vectors.ControlMessages)
        {
            ControlMessage parsed = ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(v.Line));
            Assert.Equal(v.Type, parsed.Type);

            string serialized = ControlMessageCodec.Serialize(parsed);
            ControlMessage reparsed = ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(serialized));
            Assert.Equal(parsed, reparsed);

            if (v.Name == "stats_music")
            {
                // Utf8JsonWriter emits 348.0 as 348 (semantically identical JSON number);
                // verify semantic equality and field names instead of raw text equality.
                Assert.Equal(parsed, ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(v.Line)));
                using JsonDocument doc = JsonDocument.Parse(serialized);
                Assert.Equal(JsonValueKind.Number, doc.RootElement.GetProperty("latencyMs").ValueKind);
                Assert.Equal(348.0, doc.RootElement.GetProperty("latencyMs").GetDouble());
            }
            else
            {
                Assert.Equal(v.Line, serialized);
            }
        }
    }

    [Fact]
    public void HelloVector_FieldsAndSerializerAreExact()
    {
        ControlMessageVector v = Vectors.Control("hello_balanced");
        HelloMessage hello = Assert.IsType<HelloMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(v.Line)));

        Assert.Equal("hello", hello.Type);
        Assert.Equal(1, hello.ProtocolVersion);
        Assert.Equal("pc-3f2a9c1b7d4e5f60", hello.DeviceId);
        Assert.Equal("DESKTOP-7Q2K9M", hello.DeviceName);
        Assert.Equal(305419896u, hello.SessionId);
        Assert.Equal(AudioMode.Balanced, hello.PreferredMode);
        Assert.Equal(v.Line, ControlMessageCodec.Serialize(hello));

        HelloMessage built = ControlMessageCodec.BuildHello("pc-3f2a9c1b7d4e5f60", "DESKTOP-7Q2K9M", 305419896u, AudioMode.Balanced);
        Assert.Equal(v.Line, ControlMessageCodec.Serialize(built));
        Assert.Equal(hello, built);
        Assert.Equal("{\"type\":\"hello\",\"protocolVersion\":1,\"deviceId\":\"pc-3f2a9c1b7d4e5f60\",\"deviceName\":\"DESKTOP-7Q2K9M\",\"sessionId\":305419896,\"preferredMode\":\"balanced\"}", v.Line);
    }

    [Fact]
    public void HelloAckVector_FieldsAndSerializerAreExact()
    {
        ControlMessageVector v = Vectors.Control("hello_ack_balanced");
        HelloAckMessage ack = Assert.IsType<HelloAckMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(v.Line)));

        Assert.Equal("helloAck", ack.Type);
        Assert.Equal(1, ack.ProtocolVersion);
        Assert.Equal("android-8f3c2a1b4d5e6f70", ack.DeviceId);
        Assert.Equal("Pixel Tablet", ack.DeviceName);
        Assert.Equal(305419896u, ack.SessionId);
        Assert.Equal(AudioMode.Balanced, ack.Mode);
        Assert.Equal(47822, ack.UdpAudioPort);
        Assert.Equal(48000, ack.SampleRate);
        Assert.Equal(2, ack.Channels);
        Assert.Equal(AudioFormat.Pcm16, ack.Format);
        Assert.Equal(v.Line, ControlMessageCodec.Serialize(ack));

        HelloAckMessage built = ControlMessageCodec.BuildHelloAck("android-8f3c2a1b4d5e6f70", "Pixel Tablet", 305419896u, AudioMode.Balanced);
        Assert.Equal(v.Line, ControlMessageCodec.Serialize(built));
        Assert.Equal(ack, built);
    }

    [Fact]
    public void SetModeAndModeChangedVectors_AreExact()
    {
        ControlMessageVector setVector = Vectors.Control("set_mode_to_music");
        SetModeMessage setMode = Assert.IsType<SetModeMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(setVector.Line)));
        Assert.Equal("setMode", setMode.Type);
        Assert.Equal("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", setMode.RequestId);
        Assert.Equal("music", setMode.Mode);
        Assert.Equal(setVector.Line, ControlMessageCodec.Serialize(setMode));
        Assert.Equal(setVector.Line, ControlMessageCodec.Serialize(ControlMessageCodec.BuildSetMode("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", AudioMode.Music)));

        ControlMessageVector okVector = Vectors.Control("mode_changed_ok");
        ModeChangedMessage ok = Assert.IsType<ModeChangedMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(okVector.Line)));
        Assert.Equal("modeChanged", ok.Type);
        Assert.Equal("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", ok.RequestId);
        Assert.Equal(AudioMode.Music, ok.Mode);
        Assert.True(ok.Ok);
        Assert.Null(ok.Error);
        Assert.Equal(okVector.Line, ControlMessageCodec.Serialize(ok));
        Assert.Equal(okVector.Line, ControlMessageCodec.Serialize(ControlMessageCodec.BuildModeChangedOk("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", AudioMode.Music)));
        Assert.DoesNotContain("\"error\"", okVector.Line);

        ControlMessageVector rejectedVector = Vectors.Control("mode_changed_rejected");
        ModeChangedMessage rejected = Assert.IsType<ModeChangedMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(rejectedVector.Line)));
        Assert.Equal(AudioMode.Balanced, rejected.Mode);
        Assert.False(rejected.Ok);
        Assert.Equal("switchInProgress", rejected.Error);
        Assert.Equal(rejectedVector.Line, ControlMessageCodec.Serialize(rejected));
        Assert.Equal(rejectedVector.Line, ControlMessageCodec.Serialize(ControlMessageCodec.BuildModeChangedRejected("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", AudioMode.Balanced, ModeSwitchErrorCodes.SwitchInProgress)));
    }

    [Fact]
    public void HeartbeatVector_FieldsAndSerializerAreExact()
    {
        ControlMessageVector v = Vectors.Control("heartbeat");
        HeartbeatMessage heartbeat = Assert.IsType<HeartbeatMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(v.Line)));

        Assert.Equal("heartbeat", heartbeat.Type);
        Assert.Equal(17L, heartbeat.Seq);
        Assert.Equal(1_767_225_600_000L, heartbeat.ClientTimeMs);
        Assert.Equal(v.Line, ControlMessageCodec.Serialize(heartbeat));
        Assert.Equal(v.Line, ControlMessageCodec.Serialize(ControlMessageCodec.BuildHeartbeat(17, 1_767_225_600_000L)));
        Assert.Equal("{\"type\":\"heartbeat\",\"seq\":17,\"clientTimeMs\":1767225600000}", v.Line);
    }

    [Fact]
    public void StatsVector_FieldsAndSerializationAreCorrect()
    {
        ControlMessageVector v = Vectors.Control("stats_music");
        StatsMessage stats = Assert.IsType<StatsMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(v.Line)));

        Assert.Equal("stats", stats.Type);
        Assert.Equal(AudioMode.Music, stats.Mode);
        Assert.True(stats.Playing);
        Assert.Equal(312.5, stats.BufferMs);
        Assert.Equal(348.0, stats.LatencyMs);
        Assert.Equal(2.4, stats.JitterMs);
        Assert.Equal(1600L, stats.PacketsReceived);
        Assert.Equal(4L, stats.PacketsLost);
        Assert.Equal(3L, stats.PacketsRecovered);
        Assert.Equal(4L, stats.NackRequests);
        Assert.Equal(0L, stats.Underruns);

        StatsMessage built = ControlMessageCodec.BuildStats(AudioMode.Music, true, 312.5, 348.0, 2.4, 1600, 4, 3, 4, 0);
        Assert.Equal(stats, built);

        string serialized = ControlMessageCodec.Serialize(stats);
        using JsonDocument doc = JsonDocument.Parse(serialized);
        string[] expectedProperties =
        {
            "type", "mode", "playing", "bufferMs", "latencyMs", "jitterMs", "packetsReceived", "packetsLost", "packetsRecovered", "nackRequests", "underruns",
        };
        Assert.Equal(expectedProperties, doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("stats", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("music", doc.RootElement.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.True, doc.RootElement.GetProperty("playing").ValueKind);
        Assert.Equal(312.5, doc.RootElement.GetProperty("bufferMs").GetDouble());
        Assert.Equal(348.0, doc.RootElement.GetProperty("latencyMs").GetDouble());
        Assert.Equal(2.4, doc.RootElement.GetProperty("jitterMs").GetDouble());
        Assert.Equal(1600, doc.RootElement.GetProperty("packetsReceived").GetInt64());
        Assert.Equal(4, doc.RootElement.GetProperty("packetsLost").GetInt64());
        Assert.Equal(3, doc.RootElement.GetProperty("packetsRecovered").GetInt64());
        Assert.Equal(4, doc.RootElement.GetProperty("nackRequests").GetInt64());
        Assert.Equal(0, doc.RootElement.GetProperty("underruns").GetInt64());
        Assert.Equal(stats, ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(serialized)));
    }

    [Fact]
    public void ByeAndErrorVectors_AreExact()
    {
        ControlMessageVector byeVector = Vectors.Control("bye");
        ByeMessage bye = Assert.IsType<ByeMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(byeVector.Line)));
        Assert.Equal("bye", bye.Type);
        Assert.Equal("userStopped", bye.Reason);
        Assert.Equal(byeVector.Line, ControlMessageCodec.Serialize(bye));
        Assert.Equal(byeVector.Line, ControlMessageCodec.Serialize(ControlMessageCodec.BuildBye("userStopped")));
        Assert.Equal("{\"type\":\"bye\"}", ControlMessageCodec.Serialize(ControlMessageCodec.BuildBye()));
        Assert.Equal("{\"type\":\"bye\"}", ControlMessageCodec.Serialize(new ByeMessage(null)));

        ControlMessageVector errorVector = Vectors.Control("error_busy");
        ErrorMessage error = Assert.IsType<ErrorMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(errorVector.Line)));
        Assert.Equal("error", error.Type);
        Assert.Equal("busy", error.Code);
        Assert.Equal("A sender is already connected.", error.Message);
        Assert.Null(error.RequestId);
        Assert.Equal(errorVector.Line, ControlMessageCodec.Serialize(error));
        Assert.Equal(errorVector.Line, ControlMessageCodec.Serialize(ControlMessageCodec.BuildError("busy", "A sender is already connected.")));

        ErrorMessage withRequestId = ControlMessageCodec.BuildError("badMessage", "Missing field", "req-1");
        Assert.Equal("{\"type\":\"error\",\"code\":\"badMessage\",\"message\":\"Missing field\",\"requestId\":\"req-1\"}", ControlMessageCodec.Serialize(withRequestId));
        Assert.Equal(withRequestId, ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(ControlMessageCodec.Serialize(withRequestId))));
    }

    [Fact]
    public void AllErrorCodes_SerializeAndParse()
    {
        foreach (string code in new[] { "badJson", "unsupportedVersion", "badMessage", "busy", "invalidMode", "switchInProgress", "timeout", "internalError" })
        {
            ErrorMessage error = ControlMessageCodec.BuildError(code, "detail");
            ErrorMessage parsed = Assert.IsType<ErrorMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(ControlMessageCodec.Serialize(error))));
            Assert.Equal(code, parsed.Code);
            Assert.Equal("detail", parsed.Message);
        }

        foreach (string code in new[] { "invalidMode", "switchInProgress", "internalError" })
        {
            ModeChangedMessage rejected = ControlMessageCodec.BuildModeChangedRejected("r", AudioMode.Balanced, code);
            Assert.False(rejected.Ok);
            Assert.Equal(code, rejected.Error);
            ModeChangedMessage parsed = Assert.IsType<ModeChangedMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(ControlMessageCodec.Serialize(rejected))));
            Assert.Equal(rejected, parsed);
        }
    }

    [Fact]
    public void SerializeUtf8Line_AppendsNewlineAndParses()
    {
        byte[] line = ControlMessageCodec.SerializeUtf8Line(ControlMessageCodec.BuildBye("userStopped"));
        Assert.Equal((byte)'\n', line[^1]);
        Assert.Equal("{\"type\":\"bye\",\"reason\":\"userStopped\"}\n", Encoding.UTF8.GetString(line));
        Assert.Equal("userStopped", Assert.IsType<ByeMessage>(ControlMessageCodec.Parse(line)).Reason);
    }

    [Fact]
    public void UnknownFields_AreIgnoredForEveryMessageType()
    {
        foreach (ControlMessageVector v in Vectors.ControlMessages)
        {
            JsonObject obj = JsonNode.Parse(v.Line)!.AsObject();
            obj["futureField"] = "ignored";
            obj["futureNumber"] = 42;
            obj["futureObject"] = new JsonObject { ["x"] = true };
            string mutated = obj.ToJsonString();

            ControlMessage parsed = ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(mutated));
            ControlMessage original = ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(v.Line));
            Assert.Equal(original, parsed);
        }
    }

    [Fact]
    public void HelloAndHelloAck_AcceptLargeUnsignedSessionIdsAndBoundaryLengths()
    {
        HelloMessage hello = Assert.IsType<HelloMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(
            "{\"type\":\"hello\",\"protocolVersion\":1,\"deviceId\":\"" + new string('d', 64) + "\",\"deviceName\":\"" + new string('n', 80) + "\",\"sessionId\":4294967295,\"preferredMode\":\"music\"}")));
        Assert.Equal(uint.MaxValue, hello.SessionId);
        Assert.Equal(64, hello.DeviceId.Length);
        Assert.Equal(80, hello.DeviceName.Length);

        string ackJson = Vectors.Control("hello_ack_balanced").Line.Replace("305419896", "4294967295");
        HelloAckMessage ack = Assert.IsType<HelloAckMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(ackJson)));
        Assert.Equal(uint.MaxValue, ack.SessionId);
        Assert.Equal(4294967295u, ack.SessionId);
    }

    [Fact]
    public void HelloAck_NonV1ProtocolVersion_ParsesForSessionLevelRejection()
    {
        string json = Vectors.Control("hello_ack_balanced").Line.Replace("\"protocolVersion\":1", "\"protocolVersion\":2");
        HelloAckMessage ack = Assert.IsType<HelloAckMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(2, ack.ProtocolVersion);
    }

    [Fact]
    public void SetMode_UnknownModeString_ParsesSoResponderCanReplyInvalidMode()
    {
        SetModeMessage setMode = Assert.IsType<SetModeMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(
            "{\"type\":\"setMode\",\"requestId\":\"req-1\",\"mode\":\"ultra\"}")));
        Assert.Equal("ultra", setMode.Mode);
        Assert.Equal("req-1", setMode.RequestId);
        Assert.False(ModeSpecs.TryParseName(setMode.Mode, out _));

        SetModeMessage emptyMode = Assert.IsType<SetModeMessage>(ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(
            "{\"type\":\"setMode\",\"requestId\":\"req-2\",\"mode\":\"\"}")));
        Assert.Equal(string.Empty, emptyMode.Mode);
    }

    // ---- JSON syntax / framing --------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("{\"type\":\"hello\"")]
    [InlineData("{\"type\":\"bye\"} trailing")]
    [InlineData("{\"type\":\"bye\"}{\"type\":\"bye\"}")]
    [InlineData("{'type':'bye'}")]
    [InlineData("{\"type\":\"bye\",}")]
    public void MalformedJson_ReportsBadJson(string text)
    {
        AssertRejected(text, ProtocolErrorCodes.BadJson);
    }

    [Fact]
    public void InvalidUtf8AndBom_ReportBadJson()
    {
        byte[] invalidUtf8 = { (byte)'{', (byte)'"', (byte)'t', (byte)'y', (byte)'p', (byte)'e', (byte)'"', (byte)':', (byte)'"', 0xFF, (byte)'"', (byte)'}' };
        Assert.False(ControlMessageCodec.TryParse(invalidUtf8, out ControlMessage? parsed, out ProtocolFormatException? error));
        Assert.Null(parsed);
        Assert.Equal(ProtocolErrorCodes.BadJson, error!.ErrorCode);

        byte[] withBom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"type\":\"bye\"}")).ToArray();
        Assert.False(ControlMessageCodec.TryParse(withBom, out _, out ProtocolFormatException? bomError));
        Assert.Equal(ProtocolErrorCodes.BadJson, bomError!.ErrorCode);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"bye\"")]
    [InlineData("true")]
    public void NonObjectJson_ReportsBadMessage(string text)
    {
        AssertRejected(text, ProtocolErrorCodes.BadMessage);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"type\":1}")]
    [InlineData("{\"type\":\"\"}")]
    [InlineData("{\"type\":\"ping\"}")]
    [InlineData("{\"type\":\"HELLO\"}")]
    [InlineData("{\"type\":\"helloAckExtra\"}")]
    public void MissingUnknownOrInvalidType_ReportsBadMessage(string text)
    {
        AssertRejected(text, ProtocolErrorCodes.BadMessage);
    }

    [Fact]
    public void LineLongerThan4096Bytes_IsRejectedAsBadMessage()
    {
        string line = "{\"type\":\"bye\",\"reason\":\"" + new string('a', 4100) + "\"}";
        Assert.True(Encoding.UTF8.GetByteCount(line) > ProtocolConstants.ControlMaxLineBytes);
        AssertRejected(line, ProtocolErrorCodes.BadMessage, "4096");
    }

    // ---- Missing required fields ------------------------------------------

    [Theory]
    [InlineData("hello_balanced", "protocolVersion")]
    [InlineData("hello_balanced", "deviceId")]
    [InlineData("hello_balanced", "deviceName")]
    [InlineData("hello_balanced", "sessionId")]
    [InlineData("hello_balanced", "preferredMode")]
    public void Hello_MissingRequiredField_IsRejected(string vector, string field) =>
        AssertMissingFieldRejected(vector, field, HelloRequired);

    [Theory]
    [InlineData("hello_ack_balanced", "protocolVersion")]
    [InlineData("hello_ack_balanced", "deviceId")]
    [InlineData("hello_ack_balanced", "deviceName")]
    [InlineData("hello_ack_balanced", "sessionId")]
    [InlineData("hello_ack_balanced", "mode")]
    [InlineData("hello_ack_balanced", "udpAudioPort")]
    [InlineData("hello_ack_balanced", "sampleRate")]
    [InlineData("hello_ack_balanced", "channels")]
    [InlineData("hello_ack_balanced", "format")]
    public void HelloAck_MissingRequiredField_IsRejected(string vector, string field) =>
        AssertMissingFieldRejected(vector, field, HelloAckRequired);

    [Theory]
    [InlineData("set_mode_to_music", "requestId")]
    [InlineData("set_mode_to_music", "mode")]
    public void SetMode_MissingRequiredField_IsRejected(string vector, string field) =>
        AssertMissingFieldRejected(vector, field, SetModeRequired);

    [Theory]
    [InlineData("mode_changed_ok", "requestId")]
    [InlineData("mode_changed_ok", "mode")]
    [InlineData("mode_changed_ok", "ok")]
    public void ModeChanged_MissingRequiredField_IsRejected(string vector, string field) =>
        AssertMissingFieldRejected(vector, field, ModeChangedRequired);

    [Theory]
    [InlineData("heartbeat", "seq")]
    [InlineData("heartbeat", "clientTimeMs")]
    public void Heartbeat_MissingRequiredField_IsRejected(string vector, string field) =>
        AssertMissingFieldRejected(vector, field, HeartbeatRequired);

    [Theory]
    [InlineData("stats_music", "mode")]
    [InlineData("stats_music", "playing")]
    [InlineData("stats_music", "bufferMs")]
    [InlineData("stats_music", "latencyMs")]
    [InlineData("stats_music", "jitterMs")]
    [InlineData("stats_music", "packetsReceived")]
    [InlineData("stats_music", "packetsLost")]
    [InlineData("stats_music", "packetsRecovered")]
    [InlineData("stats_music", "nackRequests")]
    [InlineData("stats_music", "underruns")]
    public void Stats_MissingRequiredField_IsRejected(string vector, string field) =>
        AssertMissingFieldRejected(vector, field, StatsRequired);

    [Theory]
    [InlineData("error_busy", "code")]
    [InlineData("error_busy", "message")]
    public void Error_MissingRequiredField_IsRejected(string vector, string field) =>
        AssertMissingFieldRejected(vector, field, ErrorRequired);

    // ---- Per-type field validation ----------------------------------------

    [Fact]
    public void Hello_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("hello_balanced", o => o["protocolVersion"] = "1", "protocolVersion");
        AssertMutatedRejected("hello_balanced", o => o["protocolVersion"] = 1.5, "protocolVersion");
        AssertMutatedRejected("hello_balanced", o => o["deviceId"] = "", "deviceId");
        AssertMutatedRejected("hello_balanced", o => o["deviceId"] = new string('a', 65), "deviceId");
        AssertMutatedRejected("hello_balanced", o => o["deviceName"] = "", "deviceName");
        AssertMutatedRejected("hello_balanced", o => o["deviceName"] = new string('n', 81), "deviceName");
        AssertMutatedRejected("hello_balanced", o => o["sessionId"] = 0, "sessionId");
        AssertMutatedRejected("hello_balanced", o => o["sessionId"] = -1, "sessionId");
        AssertMutatedRejected("hello_balanced", o => o["sessionId"] = 4294967296UL, "sessionId");
        AssertMutatedRejected("hello_balanced", o => o["sessionId"] = "305419896", "sessionId");
        AssertMutatedRejected("hello_balanced", o => o["sessionId"] = 1.5, "sessionId");
        AssertMutatedRejected("hello_balanced", o => o["preferredMode"] = "ultra", "preferredMode");
        AssertMutatedRejected("hello_balanced", o => o["preferredMode"] = 1, "preferredMode");
    }

    [Fact]
    public void HelloAck_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("hello_ack_balanced", o => o["protocolVersion"] = "1", "protocolVersion");
        AssertMutatedRejected("hello_ack_balanced", o => o["sessionId"] = 0, "sessionId");
        AssertMutatedRejected("hello_ack_balanced", o => o["sessionId"] = 4294967296UL, "sessionId");
        AssertMutatedRejected("hello_ack_balanced", o => o["mode"] = "ultra", "mode");
        AssertMutatedRejected("hello_ack_balanced", o => o["mode"] = 1, "mode");
        AssertMutatedRejected("hello_ack_balanced", o => o["udpAudioPort"] = 0, "udpAudioPort");
        AssertMutatedRejected("hello_ack_balanced", o => o["udpAudioPort"] = 65536, "udpAudioPort");
        AssertMutatedRejected("hello_ack_balanced", o => o["udpAudioPort"] = "47822", "udpAudioPort");
        AssertMutatedRejected("hello_ack_balanced", o => o["sampleRate"] = 44100, "sampleRate");
        AssertMutatedRejected("hello_ack_balanced", o => o["sampleRate"] = 48000.5, "sampleRate");
        AssertMutatedRejected("hello_ack_balanced", o => o["channels"] = 1, "channels");
        AssertMutatedRejected("hello_ack_balanced", o => o["channels"] = 6, "channels");
        AssertMutatedRejected("hello_ack_balanced", o => o["format"] = "pcm24", "format");
        AssertMutatedRejected("hello_ack_balanced", o => o["format"] = 1, "format");
        // Format must match the mode.
        AssertMutatedRejected("hello_ack_balanced", o => o["format"] = "float32", "format");
        AssertMutatedRejected("hello_ack_balanced", o => o["mode"] = "music", "format");

        // Valid alternative: low + pcm16 (the balanced vector already uses pcm16).
        AssertMutatedAccepted("hello_ack_balanced", o => o["mode"] = "low", msg =>
        {
            HelloAckMessage ack = Assert.IsType<HelloAckMessage>(msg);
            Assert.Equal(AudioMode.Low, ack.Mode);
            Assert.Equal(AudioFormat.Pcm16, ack.Format);
        });

        // Valid alternative: music + float32.
        AssertMutatedAccepted("hello_ack_balanced", o =>
        {
            o["mode"] = "music";
            o["format"] = "float32";
        }, msg => Assert.Equal(AudioMode.Music, Assert.IsType<HelloAckMessage>(msg).Mode));

        // A non-default audio port is valid (the sender must use the ack value).
        AssertMutatedAccepted("hello_ack_balanced", o => o["udpAudioPort"] = 50000, msg =>
            Assert.Equal(50000, Assert.IsType<HelloAckMessage>(msg).UdpAudioPort));
    }

    [Fact]
    public void SetMode_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("set_mode_to_music", o => o["requestId"] = "", "requestId");
        AssertMutatedRejected("set_mode_to_music", o => o["requestId"] = new string('r', 65), "requestId");
        AssertMutatedRejected("set_mode_to_music", o => o["requestId"] = 1, "requestId");
        AssertMutatedRejected("set_mode_to_music", o => o["mode"] = 1, "mode");
        AssertMutatedRejected("set_mode_to_music", o => o["mode"] = null, "mode");
    }

    [Fact]
    public void ModeChanged_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("mode_changed_ok", o => o["requestId"] = "", "requestId");
        AssertMutatedRejected("mode_changed_ok", o => o["requestId"] = new string('r', 65), "requestId");
        AssertMutatedRejected("mode_changed_ok", o => o["mode"] = "ultra", "mode");
        AssertMutatedRejected("mode_changed_ok", o => o["ok"] = "true", "ok");
        AssertMutatedRejected("mode_changed_ok", o => o["ok"] = 1, "ok");
        AssertMutatedRejected("mode_changed_ok", o => o["ok"] = false, "error"); // ok:false requires error
        AssertMutatedRejected("mode_changed_ok", o => o["error"] = "invalidMode", "error"); // ok:true must not carry error
        AssertMutatedRejected("mode_changed_ok", o => o["error"] = null, "error");
        AssertMutatedRejected("mode_changed_rejected", o => o.Remove("error"), "error");
        AssertMutatedRejected("mode_changed_rejected", o => o["error"] = "bogus", "error");
        AssertMutatedRejected("mode_changed_rejected", o => o["error"] = "", "error");
        AssertMutatedRejected("mode_changed_rejected", o => o["error"] = 1, "error");
        AssertMutatedRejected("mode_changed_rejected", o => o["ok"] = true, "error");
        AssertMutatedRejected("mode_changed_rejected", o => o["mode"] = "slow", "mode");

        foreach (string errorCode in new[] { "invalidMode", "switchInProgress", "internalError" })
        {
            AssertMutatedAccepted("mode_changed_rejected", o =>
            {
                o["ok"] = false;
                o["error"] = errorCode;
                o["mode"] = "music";
            }, msg =>
            {
                ModeChangedMessage changed = Assert.IsType<ModeChangedMessage>(msg);
                Assert.False(changed.Ok);
                Assert.Equal(errorCode, changed.Error);
                Assert.Equal(AudioMode.Music, changed.Mode);
            });
        }
    }

    [Fact]
    public void Heartbeat_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("heartbeat", o => o["seq"] = 0, "seq");
        AssertMutatedRejected("heartbeat", o => o["seq"] = -5, "seq");
        AssertMutatedRejected("heartbeat", o => o["seq"] = 1.5, "seq");
        AssertMutatedRejected("heartbeat", o => o["seq"] = "17", "seq");
        AssertMutatedRejected("heartbeat", o => o["seq"] = null, "seq");
        AssertMutatedRejected("heartbeat", o => o["clientTimeMs"] = -1, "clientTimeMs");
        AssertMutatedRejected("heartbeat", o => o["clientTimeMs"] = 1.5, "clientTimeMs");
        AssertMutatedRejected("heartbeat", o => o["clientTimeMs"] = "0", "clientTimeMs");

        AssertMutatedAccepted("heartbeat", o =>
        {
            o["seq"] = 1;
            o["clientTimeMs"] = 0;
        }, msg =>
        {
            HeartbeatMessage hb = Assert.IsType<HeartbeatMessage>(msg);
            Assert.Equal(1, hb.Seq);
            Assert.Equal(0, hb.ClientTimeMs);
        });

        AssertMutatedAccepted("heartbeat", o =>
        {
            o["seq"] = long.MaxValue;
            o["clientTimeMs"] = long.MaxValue;
        }, msg =>
        {
            HeartbeatMessage hb = Assert.IsType<HeartbeatMessage>(msg);
            Assert.Equal(long.MaxValue, hb.Seq);
            Assert.Equal(long.MaxValue, hb.ClientTimeMs);
        });
    }

    [Fact]
    public void Stats_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("stats_music", o => o["mode"] = "ultra", "mode");
        AssertMutatedRejected("stats_music", o => o["playing"] = "true", "playing");
        AssertMutatedRejected("stats_music", o => o["playing"] = 1, "playing");
        AssertMutatedRejected("stats_music", o => o["bufferMs"] = -0.1, "bufferMs");
        AssertMutatedRejected("stats_music", o => o["bufferMs"] = "312.5", "bufferMs");
        AssertMutatedRejected("stats_music", o => o["latencyMs"] = -1, "latencyMs");
        AssertMutatedRejected("stats_music", o => o["jitterMs"] = -0.5, "jitterMs");
        AssertMutatedRejected("stats_music", o => o["packetsReceived"] = -1, "packetsReceived");
        AssertMutatedRejected("stats_music", o => o["packetsReceived"] = 1.5, "packetsReceived");
        AssertMutatedRejected("stats_music", o => o["packetsReceived"] = "1600", "packetsReceived");
        AssertMutatedRejected("stats_music", o => o["packetsLost"] = -1, "packetsLost");
        AssertMutatedRejected("stats_music", o => o["packetsRecovered"] = -1, "packetsRecovered");
        AssertMutatedRejected("stats_music", o => o["nackRequests"] = -1, "nackRequests");
        AssertMutatedRejected("stats_music", o => o["underruns"] = -1, "underruns");
        AssertMutatedRejected("stats_music", o => o["underruns"] = 0.5, "underruns");

        // Zero values and large counters are valid; recovered > lost is tolerated.
        AssertMutatedAccepted("stats_music", o =>
        {
            o["mode"] = "low";
            o["playing"] = false;
            o["bufferMs"] = 0;
            o["latencyMs"] = 0;
            o["jitterMs"] = 0;
            o["packetsLost"] = 0;
            o["packetsRecovered"] = 0;
            o["underruns"] = 0;
        }, msg =>
        {
            StatsMessage stats = Assert.IsType<StatsMessage>(msg);
            Assert.Equal(AudioMode.Low, stats.Mode);
            Assert.False(stats.Playing);
            Assert.Equal(0, stats.BufferMs);
        });

        AssertMutatedAccepted("stats_music", o => o["packetsLost"] = 5, msg =>
            Assert.Equal(5, Assert.IsType<StatsMessage>(msg).PacketsLost));
        AssertMutatedAccepted("stats_music", o => o["packetsRecovered"] = 10, msg =>
            Assert.Equal(10, Assert.IsType<StatsMessage>(msg).PacketsRecovered));
        AssertMutatedAccepted("stats_music", o => o["packetsReceived"] = long.MaxValue, msg =>
            Assert.Equal(long.MaxValue, Assert.IsType<StatsMessage>(msg).PacketsReceived));
    }

    [Fact]
    public void Bye_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("bye", o => o["reason"] = "", "reason");
        AssertMutatedRejected("bye", o => o["reason"] = new string('r', 65), "reason");
        AssertMutatedRejected("bye", o => o["reason"] = 1, "reason");
        AssertMutatedRejected("bye", o => o["reason"] = null, "reason");

        AssertMutatedAccepted("bye", o => o.Remove("reason"), msg =>
        {
            ByeMessage bye = Assert.IsType<ByeMessage>(msg);
            Assert.Null(bye.Reason);
        });

        AssertMutatedAccepted("bye", o => o["reason"] = new string('r', 64), msg =>
            Assert.Equal(64, Assert.IsType<ByeMessage>(msg).Reason!.Length));
    }

    [Fact]
    public void Error_InvalidValues_AreRejected()
    {
        AssertMutatedRejected("error_busy", o => o["code"] = "", "code");
        AssertMutatedRejected("error_busy", o => o["code"] = "bogus", "code");
        AssertMutatedRejected("error_busy", o => o["code"] = 1, "code");
        AssertMutatedRejected("error_busy", o => o["message"] = "", "message");
        AssertMutatedRejected("error_busy", o => o["message"] = new string('m', 201), "message");
        AssertMutatedRejected("error_busy", o => o["message"] = 1, "message");
        AssertMutatedRejected("error_busy", o => o["requestId"] = "", "requestId");
        AssertMutatedRejected("error_busy", o => o["requestId"] = new string('r', 65), "requestId");
        AssertMutatedRejected("error_busy", o => o["requestId"] = null, "requestId");

        AssertMutatedAccepted("error_busy", o => o["requestId"] = "req-1", msg =>
            Assert.Equal("req-1", Assert.IsType<ErrorMessage>(msg).RequestId));
        AssertMutatedAccepted("error_busy", o => o["message"] = new string('m', 200), msg =>
            Assert.Equal(200, Assert.IsType<ErrorMessage>(msg).Message.Length));
    }

    // ---- State helper strings ---------------------------------------------

    [Theory]
    [InlineData("busy", "A sender is already connected.", "busy")]
    [InlineData("unsupportedVersion", "version 2", "version")]
    [InlineData("invalidMode", "bad mode", "invalid")]
    [InlineData("switchInProgress", "busy switching", "switch")]
    [InlineData("timeout", "waited too long", "timed out")]
    [InlineData("badJson", "syntax error", "JSON")]
    [InlineData("badMessage", "missing field", "protocol error")]
    [InlineData("internalError", "boom", "internal error")]
    public void DescribePeerError_IsReadableAndKeepsDetail(string code, string detail, string expectedFragment)
    {
        string text = SenderControlState.DescribePeerError(new ErrorMessage(code, detail, null));
        Assert.Contains(expectedFragment, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(detail, text, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribePeerError_HandlesUnknownCodeAndEmptyDetail()
    {
        string text = SenderControlState.DescribePeerError(new ErrorMessage("futureCode", "", null));
        Assert.Contains("futureCode", text, StringComparison.Ordinal);
        Assert.Contains("no details", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NormalizeErrorText_EnforcesLengthAndNonEmpty()
    {
        Assert.Equal("Protocol error.", ControlMessageCodec.NormalizeErrorText(null));
        Assert.Equal("Protocol error.", ControlMessageCodec.NormalizeErrorText(""));
        Assert.Equal("Protocol error.", ControlMessageCodec.NormalizeErrorText("   "));
        Assert.Equal("detail", ControlMessageCodec.NormalizeErrorText("  detail  "));

        string exact = new('x', 200);
        Assert.Equal(exact, ControlMessageCodec.NormalizeErrorText(exact));

        string longText = ControlMessageCodec.NormalizeErrorText(new string('x', 300));
        Assert.Equal(200, longText.Length);
        Assert.EndsWith("...", longText);
        Assert.StartsWith(new string('x', 197), longText);
    }

    // ---- Helpers -----------------------------------------------------------

    private static void AssertMissingFieldRejected(string vectorName, string field, string[] required)
    {
        Assert.Contains(field, required);
        JsonObject obj = JsonNode.Parse(Vectors.Control(vectorName).Line)!.AsObject();
        obj.Remove(field);
        AssertRejected(obj.ToJsonString(), ProtocolErrorCodes.BadMessage, field);
    }

    private static void AssertMutatedRejected(string vectorName, Action<JsonObject> mutate, string expectedFragment)
    {
        JsonObject obj = JsonNode.Parse(Vectors.Control(vectorName).Line)!.AsObject();
        mutate(obj);
        AssertRejected(obj.ToJsonString(), ProtocolErrorCodes.BadMessage, expectedFragment);
    }

    private static void AssertMutatedAccepted(string vectorName, Action<JsonObject> mutate, Action<ControlMessage> assert)
    {
        JsonObject obj = JsonNode.Parse(Vectors.Control(vectorName).Line)!.AsObject();
        mutate(obj);
        string json = obj.ToJsonString();
        Assert.True(ControlMessageCodec.TryParse(Encoding.UTF8.GetBytes(json), out ControlMessage? parsed, out ProtocolFormatException? error), error?.Message);
        assert(parsed!);
    }

    private static void AssertRejected(string text, string expectedCode, string? expectedFragment = null)
    {
        Assert.False(ControlMessageCodec.TryParse(Encoding.UTF8.GetBytes(text), out ControlMessage? parsed, out ProtocolFormatException? error));
        Assert.Null(parsed);
        Assert.NotNull(error);
        Assert.Equal(expectedCode, error!.ErrorCode);
        if (expectedFragment is not null)
        {
            Assert.Contains(expectedFragment, error.Message, StringComparison.OrdinalIgnoreCase);
        }

        ProtocolFormatException thrown = Assert.Throws<ProtocolFormatException>(() => ControlMessageCodec.Parse(Encoding.UTF8.GetBytes(text)));
        Assert.Equal(expectedCode, thrown.ErrorCode);
    }
}
