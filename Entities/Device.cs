namespace SRAAS.Api.Entities;

public class Device
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string DeviceKey { get; set; } = null!;
    public string DeviceName { get; set; } = null!;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Navigation properties
    public Organization Organization { get; set; } = null!;
    public ICollection<Channel> Channels { get; set; } = new List<Channel>();
}
