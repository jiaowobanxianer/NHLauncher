using LauncherPakcerUploadReceiver.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Xunit;

namespace LauncherHotupdate.Tests;

public partial class PublicationTests
{
    private static UploadSettings Staff() => new()
    {
        ApiKey = Key,
        Administrators =
        [
            new() { Name = "reader", Role = "Viewer", ApiKey = "reader-key" },
            new() { Name = "release", Role = "Publisher", ApiKey = "publisher-key" },
            new() { Name = "support", Role = "Operations", ApiKey = "support-key" },
            new() { Name = "manager", Role = "Owner", ApiKey = "owner-key" }
        ]
    };

    private HotUpdateController AsStaff(UploadSettings settings) => new(Options.Create(settings), _db)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    [Fact]
    public async Task RolesAreEnforcedByTheApiWithNoSharedOrBlankKeys()
    {
        var settings = Staff();
        var api = AsStaff(settings);
        Task<IActionResult> Command(string? key, string cmd = "overview") =>
            api.HandleCommand(cmd, Target, null, key, null, null, null, "true");
        var view = Assert.IsType<OkObjectResult>(await Command("reader-key"));
        var data = JsonSerializer.SerializeToElement(view.Value);
        Assert.Equal("Viewer", data.GetProperty("admin").GetProperty("Role").GetString());
        Assert.DoesNotContain("-key", data.GetRawText());
        Assert.IsType<OkObjectResult>(await Command("owner-key"));
        Assert.IsType<OkObjectResult>(await Command(Key));
        foreach (var cmd in new[] { "upload", "setminimum", "givepower", "register", "rollback", "setlisting" })
            Assert.Equal(403, Assert.IsType<ObjectResult>(await Command("reader-key", cmd)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Command("publisher-key", "givepower")).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Command("support-key", "rollback")).StatusCode);
        Assert.IsType<NotFoundObjectResult>(await Command("support-key", "setaccess"));
        settings.ApiKey = "";
        Assert.IsType<UnauthorizedObjectResult>(await Command("", "register"));
        Assert.IsType<UnauthorizedObjectResult>(await Command(null, "releases"));
        Assert.IsType<OkObjectResult>(await Command("owner-key"));
        settings.Administrators[0].ApiKey = "owner-key";
        Assert.IsType<UnauthorizedObjectResult>(await Command("owner-key"));
    }

    [Fact]
    public async Task PublishingCannotChangeAccessThroughTheUploadFlag()
    {
        var api = AsStaff(Staff());
        Task<IActionResult> Send(string name, string body, string free) => api.HandleCommand("upload",
            Target, [Upload(name, body)], "publisher-key", null, null, null, free);
        await Send("app.bin", "data", "123");
        var manifest = Index("20261226-110000", ("app.bin", "data"));
        Assert.IsType<BadRequestObjectResult>(await Send("manifest.json", manifest, "true"));
        Assert.Empty(_db.Projects);
        Assert.IsType<OkObjectResult>(await Send("manifest.json", manifest, "123"));
        Assert.False(_db.Projects.Single().IsFreeAccess);

        // 已有项目在校验发布者权限时被拒绝，不应把当前版本加入历史。
        var next = Index("20261226-120000", ("app.bin", "data"));
        Assert.IsType<BadRequestObjectResult>(await Send("manifest.json", next, "true"));
        var history = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await Call("releases")).Value);
        Assert.Equal("20261226-110000", history.GetProperty("currentVersion").GetString());
        Assert.Equal(0, history.GetProperty("versions").GetArrayLength());
        Assert.IsType<OkObjectResult>(await Send("manifest.json", next, "false"));
        var retry = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await Call("releases")).Value);
        Assert.Equal("20261226-120000", retry.GetProperty("currentVersion").GetString());
        Assert.Equal("20261226-110000", Assert.Single(retry.GetProperty("versions").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task AuditCapturesResultsAndDeniedOperationsWithoutSecrets()
    {
        var api = AsStaff(Staff());
        Task<IActionResult> Act(string cmd, string key, string? user = null, long? before = null) =>
            api.HandleCommand(cmd, Target, null, key, user, "private-password", Target, "false",
                days: 3, code: "private-code", before: before);
        _db.Projects.Add(new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target });
        await _db.SaveChangesAsync();
        Assert.IsType<OkObjectResult>(await Act("register", "support-key", "member"));
        Assert.IsType<OkObjectResult>(await Act("givepower", "support-key", "member"));
        Assert.IsType<NotFoundObjectResult>(await Act("revokepower", "support-key", "missing"));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Act("audit", "reader-key")).StatusCode);
        var logs = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await Act("audit", Key)).Value);
        var rows = logs.GetProperty("entries");
        Assert.Equal(4, rows.GetArrayLength());
        Assert.Equal(403, rows[0].GetProperty("Status").GetInt32());
        Assert.Equal(404, rows[1].GetProperty("Status").GetInt32());
        Assert.Equal("support", rows[2].GetProperty("Actor").GetString());
        Assert.Equal("member", rows[2].GetProperty("Subject").GetString());
        Assert.Equal("3 天", rows[2].GetProperty("Detail").GetString());
        Assert.DoesNotContain("private-", logs.GetRawText());
        Assert.DoesNotContain("-key", logs.GetRawText());
        var page = await Act("audit", Key, before: rows[2].GetProperty("Id").GetInt64());
        Assert.Equal(1, JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(page).Value).GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task CleanupRechecksPreviewAndPreservesSharedRecentAndPinnedFiles()
    {
        await SignIn();
        var root = Path.Combine(_root.FullName, Target);
        var objects = Path.Combine(root, ".nh-releases", "objects");
        var versions = Path.Combine(root, ".nh-releases", "versions");
        var old = DateTime.UtcNow.AddDays(-3);
        Task<IActionResult> Plan(string? confirmation = null, string key = Key, int keep = 1) =>
            _api.HandleCommand(confirmation == null ? "previewcleanup" : "cleanup", Target, null, key,
                null, null, null, null, keep: keep, confirmation: confirmation);
        async Task<JsonElement> Preview() => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await Plan()).Value);
        string Blob(string value) => Path.Combine(objects, Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))));
        await Call("upload", files: [Upload("common", "shared")]);
        string[] ids = ["20260101-000001", "20260102-000001", "20260103-000001", "20260104-000001"];
        foreach (var id in ids)
        {
            await Call("upload", files: [Upload("game", id)]);
            await Publish(Index(id, ("game", id), ("common", "shared")));
        }
        foreach (var item in Directory.GetFiles(objects)) File.SetLastWriteTimeUtc(item, old);
        foreach (var item in Directory.GetFiles(versions, "*.json")) File.SetLastWriteTimeUtc(item, old);
        await Call("upload", files: [Upload("next", "staged")]);
        var other = Path.Combine(objects, "manual.txt");
        File.WriteAllText(other, "keep");
        File.SetLastWriteTimeUtc(other, old);
        Assert.IsType<UnauthorizedObjectResult>(await Plan(key:"wrong"));
        Assert.IsType<BadRequestObjectResult>(await Plan(keep:0));
        var plan = await Preview();
        Assert.Equal(2, plan.GetProperty("Versions").GetArrayLength());
        Assert.True(File.Exists(Blob(ids[0])));
        await Call("upload", files: [Upload("restaged", ids[1])]);
        var stale = plan.GetProperty("Confirmation").GetString();
        Assert.IsType<BadRequestObjectResult>(await Plan(stale));
        Assert.True(File.Exists(Blob(ids[0])));
        plan = await Preview();
        Assert.Equal(1, plan.GetProperty("Objects").GetInt32());
        Assert.IsType<OkObjectResult>(await Plan(plan.GetProperty("Confirmation").GetString()));
        Assert.False(File.Exists(Blob(ids[0])));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(Blob("staged")));
        Assert.True(File.Exists(Blob(ids[1])));
        Assert.Equal("shared", await Download("common"));
        Assert.Equal(ids[3], await Download("game"));
        Assert.Equal(ids[2], await Download("game", ids[2]));
        Assert.Equal(0, (await Preview()).GetProperty("Objects").GetInt32());
    }

    [Fact]
    public async Task CleanupStopsOnDamagedHistoryAndCannotBeDelegatedToAPublisher()
    {
        var api = AsStaff(Staff());
        Task<IActionResult> Preview(string key) =>
            api.HandleCommand("previewcleanup", Target, null, key, null, null, null, null, keep: 1);
        await Call("upload", files: [Upload("app", "data")]);
        await Publish(Index("20261001-010101", ("app", "data")));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Preview("publisher-key")).StatusCode);
        var path = Path.Combine(_root.FullName, Target, ".nh-releases", "versions", "20260901-010101.json");
        File.WriteAllText(path, "{");
        Assert.IsType<BadRequestObjectResult>(await Preview(Key));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task PartialPostDownloadRespectsAccessAndPinnedVersion()
    {
        const string v1 = "20261217-110001", v2 = "20261217-110002";
        foreach (var v in new[] { v1, v2 })
        {
            await Call("upload", files: [Upload("app", v)]);
            await Publish(Index(v, ("app", v)));
        }
        Task<IActionResult> Resume(long offset) => _api.HandleCommand("download", Target + "/app",
            null, null, null, null, null, null, version: v1, offset: offset);
        Assert.IsType<UnauthorizedObjectResult>(await Resume(4));
        await SignIn();
        Assert.Equal(416, Assert.IsType<StatusCodeResult>(await Resume(v1.Length)).StatusCode);
        Assert.Equal(416, Assert.IsType<StatusCodeResult>(await Resume(-1)).StatusCode);
        using var output = new MemoryStream();
        _api.Response.Body = output;
        await (await Resume(4)).ExecuteResultAsync(_api.ControllerContext);
        Assert.Equal(206, _api.Response.StatusCode);
        Assert.Equal($"bytes 4-{v1.Length - 1}/{v1.Length}", _api.Response.Headers.ContentRange.ToString());
        Assert.Equal(v1[4..], System.Text.Encoding.UTF8.GetString(output.ToArray()));
        await Call("setaccess", free:"false");
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Resume(4)).StatusCode);
    }
}
