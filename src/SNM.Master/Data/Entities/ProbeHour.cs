namespace SNM.Master.Data.Entities;

/// <summary>One UTC hour of accepted samples for a single node and target definition.</summary>
public sealed class ProbeHour
{
    public int NodeId { get; set; }
    public int TargetId { get; set; }
    public long Hour { get; set; }
    public string Revision { get; set; } = "";
    public string Name { get; set; } = "";
    public byte Kind { get; set; }
    public int Success { get; set; }
    public int Timeout { get; set; }
    public int Error { get; set; }
    public int Unsupported { get; set; }
    public long TotalUs { get; set; }
    public static long FirstHour(long unix, int days) => unix / 3600 * 3600 - (days * 24L - 1) * 3600;
    public void MergeCounts(ProbeHour h)
    {
        Success += h.Success; Timeout += h.Timeout; Error += h.Error; Unsupported += h.Unsupported; TotalUs += h.TotalUs;
    }
}
