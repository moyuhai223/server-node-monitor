using System.Buffers;
using MessagePack;
using Microsoft.AspNetCore.SignalR;
using SNM.Contracts.Dtos;
using SNM.Contracts.Formatters;
using SNM.Contracts.Protocol;

namespace SNM.Contracts.Tests;

public class P2ProtocolHardeningTests
{
    [Fact]
    public void Probe_formatters_handle_nil_and_null_targets_safely()
    {
        var nil = new ReadOnlyMemory<byte>([0xC0]);

        var r1 = new MessagePackReader(nil);
        Assert.Null(ProbeTargetDtoFormatter.Read(ref r1));
        var r2 = new MessagePackReader(nil);
        Assert.Null(ProbeConfigDtoFormatter.Read(ref r2));
        var r3 = new MessagePackReader(nil);
        Assert.Null(ProbeResultDtoFormatter.Read(ref r3));

        // Write(null) matches official nil byte 0xC0
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        ProbeConfigDtoFormatter.Write(ref w, null);
        w.Flush();
        Assert.Equal(new byte[] { 0xC0 }, buf.WrittenSpan.ToArray());

        // ProbeConfigDto with nil Targets array decodes to empty array instead of throwing
        buf = new ArrayBufferWriter<byte>();
        w = new MessagePackWriter(buf);
        w.WriteArrayHeader(1);
        w.WriteNil();
        w.Flush();
        var r4 = new MessagePackReader(buf.WrittenMemory);
        var cfg = ProbeConfigDtoFormatter.Read(ref r4);
        Assert.NotNull(cfg);
        Assert.Empty(cfg!.Targets);

        // ProbeConfigDto with a nil target element replaces it with default DTO
        buf = new ArrayBufferWriter<byte>();
        w = new MessagePackWriter(buf);
        w.WriteArrayHeader(1);
        w.WriteArrayHeader(1);
        w.WriteNil();
        w.Flush();
        var r5 = new MessagePackReader(buf.WrittenMemory);
        var cfg2 = ProbeConfigDtoFormatter.Read(ref r5);
        Assert.NotNull(cfg2);
        Assert.Single(cfg2!.Targets);
    }

    [Fact]
    public void Oversized_and_high_bit_array_headers_are_rejected()
    {
        // array16 with 257 nil elements (> MaxArrayHeader=256) must throw InvalidDataException.
        var overLimit = new byte[3 + 257];
        overLimit[0] = 0xDC;
        overLimit[1] = 0x01;
        overLimit[2] = 0x01;
        Array.Fill(overLimit, (byte)0xC0, 3, 257);

        Assert.Throws<InvalidDataException>(() =>
        {
            var r = new MessagePackReader(overLimit);
            HeartbeatDtoFormatter.Read(ref r);
        });
        Assert.Throws<InvalidDataException>(() =>
        {
            var r = new MessagePackReader(overLimit);
            ProbeResultDtoFormatter.Read(ref r);
        });

        // MessagePack array32 with length 0xFFFFFFFF (signed int -1) must be rejected (EndOfStreamException / InvalidDataException).
        var overflow = new ReadOnlyMemory<byte>([0xDD, 0xFF, 0xFF, 0xFF, 0xFF]);
        Assert.ThrowsAny<IOException>(() =>
        {
            var r = new MessagePackReader(overflow);
            HeartbeatDtoFormatter.Read(ref r);
        });
        Assert.ThrowsAny<IOException>(() =>
        {
            var r = new MessagePackReader(overflow);
            ProbeResultDtoFormatter.Read(ref r);
        });
    }

    [Fact]
    public void Hub_protocol_rejects_frames_exceeding_max_message_size_before_buffering()
    {
        var protocol = new SnmMessagePackHubProtocol();
        var binder = new DummyBinder();

        // VarInt for 65537 (MaxHubMessageBytes + 1): 0x81 0x80 0x04
        var oversized = new ReadOnlySequence<byte>([0x81, 0x80, 0x04, 0x00]);
        Assert.Throws<InvalidDataException>(() => protocol.TryParseMessage(ref oversized, binder, out _));

        // VarInt for 0x7FFFFFFF (2GB - 1): 0xFF 0xFF 0xFF 0xFF 0x07
        var extreme = new ReadOnlySequence<byte>([0xFF, 0xFF, 0xFF, 0xFF, 0x07]);
        Assert.Throws<InvalidDataException>(() => protocol.TryParseMessage(ref extreme, binder, out _));
    }

    private sealed class DummyBinder : IInvocationBinder
    {
        public IReadOnlyList<Type> GetParameterTypes(string methodName) => [typeof(HeartbeatDto)];
        public Type GetReturnType(string invocationId) => typeof(AgentConfigDto);
        public Type GetStreamItemType(string streamId) => typeof(HeartbeatDto);
    }
}
