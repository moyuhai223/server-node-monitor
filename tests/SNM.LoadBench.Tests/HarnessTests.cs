using System.Buffers;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.AspNetCore.SignalR;
using SNM.Contracts.Dtos;
using SNM.Contracts.Protocol;
using SNM.LoadBench;

namespace SNM.LoadBench.Tests;

public class HarnessTests
{
    [Theory]
    [InlineData("--url", "https://example.invalid")]
    [InlineData("--host", "192.0.2.1")]
    [InlineData("--agents", "0")]
    [InlineData("--agents", "1001")]
    [InlineData("--agents", "-1")]
    [InlineData("--viewers", "51")]
    [InlineData("--viewers", "0")]
    [InlineData("--seconds", "9")]
    [InlineData("--seconds", "121")]
    [InlineData("--seconds", "NaN")]
    public void UnsafeOrUnboundedInputsRejected(string key, string value)
        => Assert.Throws<ArgumentException>(() => BenchOptions.Parse([key, value]));
    [Fact]
    public void DefaultsAndBoundaryInputsAreBoundedAndLocal()
    {
        var defaults = BenchOptions.Parse([]); Assert.Equal(100, defaults.Agents); Assert.Equal(70, defaults.Seconds);
        var max = BenchOptions.Parse(["--agents","1000","--viewers","50","--seconds","120"]);
        Assert.Equal(1000,max.Agents); Assert.Equal(50,max.Viewers);
        Assert.Equal("127.0.0.1",BenchOptions.LoopbackUri(12345).Host);Assert.True(BenchOptions.LoopbackUri(12345).IsLoopback);
        Assert.Throws<ArgumentException>(() => BenchOptions.Parse(["--agents"]));
        Assert.Throws<ArgumentException>(() => BenchOptions.Parse(["--agents","1","--agents","2"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => BenchOptions.LoopbackUri(0));
    }
    [Fact]
    public void HistogramRejectsInvalidSamplesAndTracksOverflow()
    {
        var h=new LatencyHistogram();Assert.Null(h.Percentile(.95));
        h.Record(double.NaN);h.Record(-1);h.Record(double.PositiveInfinity);Assert.Equal(0,h.Count);
        foreach(int n in Enumerable.Range(1,100))h.Record(n);
        Assert.Equal(50,h.Percentile(.5));Assert.Equal(95,h.Percentile(.95));Assert.Equal(99,h.Percentile(.99));
        h.Record(60001);Assert.Equal(1,h.Overflow);Assert.Equal(60000,h.Percentile(1));
        Assert.Throws<ArgumentOutOfRangeException>(()=>h.Percentile(double.NaN));
    }
    [Fact]
    public void CountingProtocolPreservesStaticHeartbeatBytes()
    {
        var inner=new SnmMessagePackHubProtocol();var c=new ProtocolCounters();var counted=new CountingProtocol(inner,c);
        var message=new InvocationMessage("heartbeat",[new HeartbeatDto { Seq=1,Cpu=101,DiskUsedMb=[2048] }]);
        var expected=inner.GetMessageBytes(message).ToArray();Assert.Equal(expected,counted.GetMessageBytes(message).ToArray());
        Assert.Equal(expected.Length,c.Read().Sent);
        var buffer=new ArrayBufferWriter<byte>();counted.WriteMessage(message,buffer);
        Assert.Equal(expected,buffer.WrittenSpan.ToArray());Assert.Equal(expected.Length*2,c.Read().Sent);
        Assert.Equal(inner.Name,counted.Name);Assert.Equal(inner.TransferFormat,counted.TransferFormat);
    }
    [Fact]
    public void InboundCounterOnlyCountsConsumedCompleteFrames()
    {
        var protocol=new MessagePackHubProtocol();var counters=new ProtocolCounters();var counted=new CountingProtocol(protocol,counters);
        var bytes=protocol.GetMessageBytes(PingMessage.Instance).ToArray();
        var partial=new ReadOnlySequence<byte>(bytes.AsMemory(0,bytes.Length-1));
        Assert.False(counted.TryParseMessage(ref partial,new Binder(),out _));Assert.Equal(0,counters.Read().Received);
        var full=new ReadOnlySequence<byte>(bytes);
        Assert.True(counted.TryParseMessage(ref full,new Binder(),out var message));Assert.IsType<PingMessage>(message);
        Assert.Equal(bytes.Length,counters.Read().Received);Assert.True(full.IsEmpty);
    }
    private sealed class Binder : IInvocationBinder
    {
        public Type GetReturnType(string id)=>typeof(object);
        public IReadOnlyList<Type> GetParameterTypes(string method)=>Array.Empty<Type>();
        public Type GetStreamItemType(string id)=>typeof(object);
    }

}
