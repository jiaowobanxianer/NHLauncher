namespace LauncherPakcerUploadReceiver.Controllers;

public sealed class Administrator
{
    public string Name { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Role { get; set; } = "";
}

// 仅返回用于展示和审计的身份，不将管理员配置传给前端。
internal sealed record AdminIdentity(string Name, string Role)
{
    public bool Allows(string command) => command switch
    {
        "overview" or "metrics" or "releases" or "getmanifest" => true,
        "upload" or "setminimum" or "rollout" or "rollback" => Role is "Owner" or "Publisher",
        "setaccess" or "givepower" or "revokepower" or "issuecode" or "register" or "setlisting"
            => Role is "Owner" or "Operations",
        _ => Role == "Owner"
    };
}

public partial class UploadSettings
{
    public List<Administrator> Administrators { get; set; } = [];

    internal AdminIdentity? Authenticate(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var matches = Administrators.Where(a => a.ApiKey == key).Take(2).ToArray();
        if (key == ApiKey) return matches.Length == 0 ? new("legacy", "Owner") : null;
        if (matches.Length != 1) return null;
        var admin = matches[0];
        var name = admin.Name.Trim();
        if (name.Length is 0 or > 64 || name.Equals("legacy", StringComparison.OrdinalIgnoreCase) ||
            admin.Role is not ("Owner" or "Publisher" or "Operations" or "Viewer") ||
            Administrators.Count(a => a.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) != 1) return null;
        return new(name, admin.Role);
    }
}
