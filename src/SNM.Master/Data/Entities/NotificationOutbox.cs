namespace SNM.Master.Data.Entities;

/// <summary>Durable per-channel delivery. Payload contains a sanitized node snapshot, never channel credentials.</summary>
public sealed class NotificationOutbox
{
    public long Id { get; set; }
    public long? EventId { get; set; }
    public int ChannelId { get; set; }
    public int Kind { get; set; }
    public string DeliveryId { get; set; } = Guid.NewGuid().ToString("N");
    public string Payload { get; set; } = "";
    public int Attempts { get; set; }
    /// <summary>0 pending, 2 exhausted, 3 suppressed by maintenance. Successful rows are removed.</summary>
    public int Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
}
