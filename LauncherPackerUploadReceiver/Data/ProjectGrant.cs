namespace LauncherPakcerUploadReceiver.Data;

// 直接授权与兑换码共用同一份记录。未兑换的记录没有用户，自兑换时开始计时。
public sealed class ProjectGrant
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int? UserId { get; set; }
    public string? CodeDigest { get; set; }
    public int? DurationDays { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? GrantedUtc { get; set; }
    public DateTime? ExpiresUtc { get; set; }
    public DateTime? RevokedUtc { get; set; }
}
