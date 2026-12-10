using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;

namespace SNM.LoadBench;

public sealed class ProtocolCounters
{
    public long Sent, Received;
    public (long Sent, long Received) Read() => (Interlocked.Read(ref Sent), Interlocked.Read(ref Received));
}

// Counts SignalR protocol frames, not WebSocket/TCP/IP/TLS headers.
public sealed class CountingProtocol(IHubProtocol inner, ProtocolCounters counters) : IHubProtocol
{
    public string Name => inner.Name;
    public int Version => inner.Version;
    public TransferFormat TransferFormat => inner.TransferFormat;
    public bool IsVersionSupported(int version) => inner.IsVersionSupported(version);
    public bool TryParseMessage(ref ReadOnlySequence<byte> input, IInvocationBinder binder, [NotNullWhen(true)] out HubMessage? message)
    {
        long before = input.Length; bool parsed = inner.TryParseMessage(ref input, binder, out message);
        Interlocked.Add(ref counters.Received, before - input.Length); return parsed;
    }
    public void WriteMessage(HubMessage message, IBufferWriter<byte> output) => inner.WriteMessage(message, new CountingWriter(output, counters));
    public ReadOnlyMemory<byte> GetMessageBytes(HubMessage message)
    { var bytes = inner.GetMessageBytes(message); Interlocked.Add(ref counters.Sent, bytes.Length); return bytes; }
    private sealed class CountingWriter(IBufferWriter<byte> inner, ProtocolCounters counters) : IBufferWriter<byte>
    {
        public void Advance(int count) { inner.Advance(count); Interlocked.Add(ref counters.Sent, count); }
        public Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
    }
}
