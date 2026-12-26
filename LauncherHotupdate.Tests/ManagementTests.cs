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
}
