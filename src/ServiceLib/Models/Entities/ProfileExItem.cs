namespace ServiceLib.Models.Entities;

[Serializable]
public class ProfileExItem
{
    [PrimaryKey]
    public string IndexId { get; set; }

    public int Delay { get; set; }
    public decimal Speed { get; set; }
    public int Sort { get; set; }
    public string? Message { get; set; }
    public string? IpInfo { get; set; }

    // Existing SQLite rows have no timestamp or batch membership.
    public long? TestedUnixMs { get; set; }
    public bool? PreviousResult { get; set; }

    internal ProfileExItem Snapshot() => (ProfileExItem)MemberwiseClone();
}
