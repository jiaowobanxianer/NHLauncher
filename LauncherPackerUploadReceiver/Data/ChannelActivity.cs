namespace LauncherPakcerUploadReceiver.Data;

// 每个账号、渠道每天只有一行。只保留计数，不采集设备、文件名和启动参数。
public sealed class ChannelActivity
{
    public int ProjectId { get; set; }
    public int UserId { get; set; }
    public DateTime DayUtc { get; set; }
    public int Downloads { get; set; }
    public int Launches { get; set; }
}
