namespace LauncherPakcerUploadReceiver.Data;

public sealed class ManagementAudit
{
    public long Id { get; set; }
    public DateTime OccurredUtc { get; set; }
    public string Actor { get; set; } = "";
    public string Role { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Target { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Status { get; set; }
}
