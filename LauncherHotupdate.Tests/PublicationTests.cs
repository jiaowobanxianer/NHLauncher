using LauncherHotupdate.Core;
using LauncherPakcerUploadReceiver.Controllers;
using LauncherPakcerUploadReceiver.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.Json;
using Xunit;

namespace LauncherHotupdate.Tests;

public partial class PublicationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly string? _previousRoot = LauncherPakcerUploadReceiver.Program.ContentRootPath;
    private readonly LauncherDbContext _db;
    private readonly HotUpdateController _api;
    private const string Key = "test-key";
    private const string Target = "Game/Win";

    public PublicationTests()
    {
        LauncherPakcerUploadReceiver.Program.ContentRootPath = Path.Combine(_root.FullName, "server");
        _db = new LauncherDbContext(new DbContextOptionsBuilder<LauncherDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        _db.Database.OpenConnection();
        _db.Database.EnsureCreated();
        _api = new HotUpdateController(Options.Create(new UploadSettings { ApiKey = Key }), _db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private Task<IActionResult> Call(string cmd, string target = Target, List<IFormFile>? files = null,
        string? free = null, string? apiKey = Key, string? user = null, string? projects = null,
        string? version = null, string? current = null, int? days = null, string? code = null, bool? required = null,
        int? rollout = null) =>
        _api.HandleCommand(cmd, target, files, apiKey, user, null, projects, free, version, current, days, code, required: required, rollout: rollout);

    [Fact]
    public async Task FirstPublicationRecognizesActualServerResponse()
    {
        var result = Assert.IsType<OkObjectResult>(await Call("getmanifest"));
        var json = JsonSerializer.Serialize(result.Value);
        Assert.False(JsonDocument.Parse(json).RootElement.GetProperty("hasManifest").GetBoolean());
        Assert.Null(await ReadResponse(json));
    }

    [Theory]
    [InlineData("该项目未上传manifest")]
    [InlineData("该项目未上传 manifest")]
    public async Task BothLegacyServersSupportInitialPublication(string text)
        => Assert.Null(await ReadResponse(JsonSerializer.Serialize(new { message = text })));

    [Fact]
    public async Task EmptyOrMalformedResponseCannotTriggerAFullPublish()
        => await Assert.ThrowsAsync<InvalidDataException>(() => ReadResponse("{}"));

    private async Task<Launcher.Shared.UserAccount> SignIn()
    {
        var user = new Launcher.Shared.UserAccount { UserName = "reader" };
        _db.UserSessions.Add(new Launcher.Shared.UserSession
        {
            Token = "fixture", User = user, ExpireUtc = DateTime.UtcNow.AddDays(1)
        });
        await _db.SaveChangesAsync();
        _api.Request.Headers.Cookie = "LauncherAuth=fixture";
        return user;
    }

    private async Task<JsonElement> Catalog()
    {
        var result = Assert.IsType<OkObjectResult>(await Call("getprojects", apiKey: null));
        return JsonSerializer.SerializeToElement(result.Value).GetProperty("projects");
    }

    [Fact]
    public async Task AccessOnlyChangeUpdatesCatalogWithoutReuploadOrChangingManifest()
    {
        var folder = _root.CreateSubdirectory(Target);
        var path = Path.Combine(folder.FullName, "manifest.json");
        const string json = """{"Version":"20260302-010101","Files":[]}""";
        File.WriteAllText(path, json);
        _db.Projects.Add(new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target });
        await SignIn();
        Assert.Equal(0, (await Catalog()).GetArrayLength());
        Assert.IsType<UnauthorizedObjectResult>(await Call("setaccess", free: "true", apiKey: null));
        Assert.IsType<BadRequestObjectResult>(await Call("setaccess", free: "invalid"));
        Assert.IsType<OkObjectResult>(await Call("setaccess", free: "true"));
        Assert.Equal(1, (await Catalog()).GetArrayLength());
        var reply = Assert.IsType<OkObjectResult>(await Call("getmanifest", apiKey: null));
        var remote = await ReadResponse(JsonSerializer.Serialize(reply.Value));
        Assert.True(remote!.PublishedFree);
        Assert.IsType<OkObjectResult>(await Call("setaccess", free: "false"));
        Assert.Equal(0, (await Catalog()).GetArrayLength());
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public async Task GrantsAndRevocationSelectExactChannelAndRejectAmbiguousNames()
    {
        _db.Projects.AddRange(
            new Launcher.Shared.Project { ProjectName = "Game", TargetPath = "Game/Win" },
            new Launcher.Shared.Project { ProjectName = "Game", TargetPath = "Game/Beta" });
        var user = await SignIn();
        Task<IActionResult> Change(string targets, string command = "givepower")
            => Call(command, user: user.UserName, projects: targets);
        Assert.IsType<BadRequestObjectResult>(await Change("Game"));
        Assert.IsType<NotFoundObjectResult>(await Change("Game/Win|Unknown"));
        Assert.Empty(user.AccessibleProjectIds);
        Assert.IsType<OkObjectResult>(await Change("Game/Win|Game/Beta|Game/Win"));
        Assert.Equal(2, (await Catalog()).GetArrayLength());
        Assert.IsType<OkObjectResult>(await Change("Game/Beta", "revokepower"));
        Assert.IsType<OkObjectResult>(await Change("Game/Beta", "revokepower"));
        _db.ChangeTracker.Clear();
        var catalog = await Catalog();
        Assert.Equal(1, catalog.GetArrayLength());
        Assert.Equal("Game/Win", catalog[0].GetProperty("TargetPath").GetString());
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Call("getmanifest", "Game/WinBeta", apiKey: null)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Call("getmanifest", "Game/Beta", apiKey: null)).StatusCode);
    }

    private static IFormFile Upload(string name, string data)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "files", name);
    }

    private static string Index(string version, params (string Path, string Value)[] items)
        => JsonSerializer.Serialize(new Manifest
        {
            Version = version,
            Files = items.Select(item => new Manifest.FileEntry
            {
                Path = item.Path, Size = Encoding.UTF8.GetByteCount(item.Value),
                Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(item.Value)))
            }).ToList()
        });

    private Task<IActionResult> Publish(string json) => Call("upload", files: [Upload("manifest.json", json)]);

    private async Task<string> Download(string name, string? version = null)
    {
        var file = Assert.IsType<FileStreamResult>(await Call("download", Target + "/" + name, apiKey: null, version: version));
        using var reader = new StreamReader(file.FileStream);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task RequiredReleaseStillAppliesAfterAnOptionalUpdateAndCanBeClearedExplicitly()
    {
        const string v1 = "20261001-000001", v2 = "20261001-000002", v3 = "20261001-000003";
        await SignIn();
        await Call("upload", files: [Upload("game.bin", "same")]);
        string Body(string v) => Index(v, ("game.bin", "same"));
        Assert.IsType<OkObjectResult>(await Publish(Body(v1)));
        Assert.IsType<OkObjectResult>(await Call("upload", files: [Upload("manifest.json", Body(v2))], required: true));
        Assert.IsType<OkObjectResult>(await Publish(Body(v3)));
        var reply = Assert.IsType<OkObjectResult>(await Call("getmanifest", apiKey: null));
        var remote = (await ReadResponse(JsonSerializer.Serialize(reply.Value)))!;
        Assert.Equal(v2, remote.MinimumVersion);
        Assert.True(remote.RequiresUpdate(null));
        Assert.True(remote.RequiresUpdate(v1));
        Assert.False(remote.RequiresUpdate(v2));
        using var updater = new LauncherUpdater(LauncherSetting.CreateInstance());
        Assert.True(updater.HasUpdate(JsonSerializer.Deserialize<Manifest>(Body(v1)), remote));
        Assert.IsType<UnauthorizedObjectResult>(await Call("setminimum", current: v3, required: false, apiKey: null));
        Assert.IsType<BadRequestObjectResult>(await Call("setminimum", current: v2, required: false));
        Assert.IsType<OkObjectResult>(await Call("setminimum", current: v3, required: false));
        var history = Assert.IsType<OkObjectResult>(await Call("releases"));
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(history.Value).GetProperty("minimumVersion").ValueKind);
        Assert.IsType<OkObjectResult>(await Call("setminimum", current: v3, required: true));
        Assert.Equal("same", await Download("game.bin"));
    }

    [Fact]
    public async Task MetricsAreChannelScopedAndDeduplicateActiveAccountsAcrossDays()
    {
        Task<IActionResult> Record(string kind) => _api.HandleCommand("activity", Target, null, null, null, null, null, null, activity: kind);
        async Task<JsonElement> Metrics(int days, string channel = Target) =>
            JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await Call("metrics", channel, days: days)).Value);
        Assert.IsType<UnauthorizedObjectResult>(await Record("launch"));
        var user = await SignIn();
        var project = new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target };
        _db.Projects.AddRange(project, new Launcher.Shared.Project { ProjectName = "Game", TargetPath = "Game/Beta" });
        await _db.SaveChangesAsync();
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Record("launch")).StatusCode);
        Assert.IsType<BadRequestObjectResult>(await Record("invalid"));
        Assert.IsType<UnauthorizedObjectResult>(await Call("metrics", apiKey: null));
        Assert.IsType<BadRequestObjectResult>(await Call("metrics", days: 8));
        await Call("setaccess", free: "true");
        Assert.IsType<NoContentResult>(await Record("download"));
        Assert.Equal(0, (await Metrics(1)).GetProperty("active").GetInt32());
        Assert.IsType<NoContentResult>(await Record("launch"));
        Assert.IsType<NoContentResult>(await Record("launch"));
        var other = new Launcher.Shared.UserAccount { UserName = "second" };
        _db.Users.Add(other);
        await _db.SaveChangesAsync();
        _db.ChannelActivities.AddRange(
            new ChannelActivity { ProjectId = project.Id, UserId = user.Id, DayUtc = DateTime.UtcNow.Date.AddDays(-6), Launches = 1 },
            new ChannelActivity { ProjectId = project.Id, UserId = other.Id, DayUtc = DateTime.UtcNow.Date.AddDays(-7), Launches = 1 });
        await _db.SaveChangesAsync();
        var today = await Metrics(1);
        Assert.Equal(1, today.GetProperty("downloads").GetInt32());
        Assert.Equal(2, today.GetProperty("launches").GetInt32());
        var week = await Metrics(7);
        Assert.Equal(3, week.GetProperty("launches").GetInt32());
        Assert.Equal(1, week.GetProperty("active").GetInt32());
        Assert.Equal(2, (await Metrics(30)).GetProperty("active").GetInt32());
        Assert.Equal(0, (await Metrics(30, "Game/Beta")).GetProperty("launches").GetInt32());
        Assert.DoesNotContain(user.UserName, week.GetRawText());
    }

    [Fact]
    public async Task OfflineAccessIsOptInAndCappedByBothTrialAndSession()
    {
        var user = await SignIn();
        await Call("upload", files: [Upload("game.bin", "test")]);
        await Publish(Index("20261001-120000", ("game.bin", "test")));
        Task<IActionResult> Configure(int hours) => _api.HandleCommand("setlisting", Target, null, Key, null,
            null, null, null, listing: JsonSerializer.Serialize(new { OfflineHours = hours }));
        async Task<DateTime?> Read(string? key = null)
        {
            var result = Assert.IsType<OkObjectResult>(await Call("getmanifest", apiKey: key));
            return (await ReadResponse(JsonSerializer.Serialize(result.Value)))!.OfflineUntilUtc;
        }
        Assert.Null(await Read());
        Assert.IsType<BadRequestObjectResult>(await Configure(169));
        Assert.IsType<OkObjectResult>(await Configure(168));
        Assert.Null(await Read(Key));
        Assert.Equal((await _db.UserSessions.SingleAsync()).ExpireUtc, await Read());
        await Call("setaccess", free: "false");
        await Call("givepower", user: user.UserName, projects: Target, days: 1);
        var trial = await _db.ProjectGrants.SingleAsync();
        trial.ExpiresUtc = DateTime.UtcNow.AddMinutes(15);
        await _db.SaveChangesAsync();
        Assert.Equal(trial.ExpiresUtc, await Read());
        await Configure(0);
        Assert.Null(await Read());
        await Call("revokepower", user: user.UserName, projects: Target);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Call("getmanifest", apiKey: null)).StatusCode);
    }

    [Fact]
    public async Task RolloutKeepsManifestAndFilesInTheSameGroupUntilPromotion()
    {
        await SignIn();
        const string old = "20260801-120000", next = "20260802-120000";
        async Task<Manifest> Read(bool admin = false)
        {
            var reply = Assert.IsType<OkObjectResult>(await Call("getmanifest", apiKey: admin ? Key : null));
            return (await ReadResponse(JsonSerializer.Serialize(reply.Value)))!;
        }
        async Task<IActionResult> Release(string version, int percent)
        {
            await Call("upload", files: [Upload("app.bin", version)]);
            return await Call("upload", files: [Upload("manifest.json", Index(version, ("app.bin", version)))],
                required: version == next, rollout: percent);
        }
        Assert.IsType<BadRequestObjectResult>(await Release(old, 50));
        Assert.IsType<OkObjectResult>(await Release(old, 100));
        Assert.IsType<OkObjectResult>(await Release(next, 0));
        var preview = await Read(true);
        Assert.True(preview.SupportsRollout);
        Assert.Equal(next, preview.Version);
        Assert.Equal(old, preview.StableVersion);
        Assert.Equal(next, preview.MinimumVersion);
        Assert.True((await Read()).Stable);
        Assert.True((await Read()).RolloutActive);
        Assert.Equal(old, (await Read()).Version);
        Assert.Null((await Read()).MinimumVersion);
        Assert.Equal(old, await Download("app.bin"));
        Assert.IsType<NotFoundObjectResult>(await Call("download", Target + "/app.bin", version: next, apiKey: null));
        Assert.IsType<BadRequestObjectResult>(await Release("20260803-120000", 100));
        Assert.IsType<UnauthorizedObjectResult>(await Call("rollout", current: next, rollout: 10, apiKey: null));
        Assert.IsType<BadRequestObjectResult>(await Call("rollout", current: old, rollout: 100));
        Assert.IsType<BadRequestObjectResult>(await Call("rollout", current: next, rollout: 101));
        Assert.IsType<OkObjectResult>(await Call("rollout", current: next, rollout: 40));
        var version = (await Read()).Version;
        Assert.Equal(version, await Download("app.bin"));
        Assert.Equal(version, (await Read()).Version);
        Assert.IsType<BadRequestObjectResult>(await Call("rollout", current: next, rollout: 10));
        Assert.IsType<OkObjectResult>(await Call("rollout", current: next, rollout: 100));
        Assert.False((await Read()).RolloutActive);
        Assert.Equal(next, (await Read()).Version);
        Assert.Equal(next, await Download("app.bin", next));
        Assert.Equal(old, await Download("app.bin", old));
    }

    [Fact]
    public async Task OnlyVerifiedCompletePublicationsBecomeVisible()
    {
        await SignIn();
        var first = Index("20260302-010101", ("game.bin", "old"), ("sub/data.dat", "constant"));
        Assert.IsType<OkObjectResult>(await Call("upload", files: [Upload("game.bin", "old"), Upload("sub___data.dat", "constant")]));
        Assert.Equal(0, (await Catalog()).GetArrayLength());
        Assert.IsType<OkObjectResult>(await Publish(first));
        Assert.Equal("old", await Download("game.bin"));

        Assert.IsType<OkObjectResult>(await Call("upload", files: [Upload("game.bin", "new")], free: "123"));
        Assert.Equal("old", await Download("game.bin"));
        var broken = Index("20260302-010102", ("game.bin", "wrong"));
        Assert.IsType<BadRequestObjectResult>(await Publish(broken));
        Assert.Equal("old", await Download("game.bin"));
        var second = Index("20260302-010102", ("game.bin", "new"), ("sub/data.dat", "constant"));
        Assert.IsType<OkObjectResult>(await Publish(second));
        Assert.Equal("constant", await Download("sub/data.dat"));
        Assert.Equal("new", await Download("game.bin"));
        Assert.IsType<BadRequestObjectResult>(await Publish(first));
        Assert.Equal("new", await Download("game.bin"));
        Assert.IsType<OkObjectResult>(await Publish(Index("20260302-010103", ("game.bin", "new"))));
        Assert.IsType<NotFoundObjectResult>(await Call("download", Target + "/sub/data.dat", apiKey: null));
    }

    [Fact]
    public async Task LegacyProjectCanPublishAnIncrementWithoutResendingOldFiles()
    {
        _db.Projects.Add(new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target, IsFreeAccess = true });
        await SignIn();
        var folder = _root.CreateSubdirectory(Target).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), Index("20260101-010101", ("a.dat", "legacy")));
        File.WriteAllText(Path.Combine(folder, "a.dat"), "legacy");
        Assert.Equal("legacy", await Download("a.dat"));
        await Call("upload", files: [Upload("b.dat", "second")]);
        Assert.IsType<OkObjectResult>(await Publish(Index("20260101-010102", ("a.dat", "legacy"), ("b.dat", "second"))));
        File.WriteAllText(Path.Combine(folder, "a.dat"), "later");
        Assert.Equal("legacy", await Download("a.dat"));
        Assert.Equal("second", await Download("b.dat"));
    }

    [Fact]
    public async Task RollbackRepublishesOldContentAsNewVersionWithoutDisruptingDownloads()
    {
        await SignIn();
        const string old = "20260601-140000", current = "20260601-140001";
        foreach (var version in new[] { old, current })
        {
            await Call("upload", files: [Upload("app.bin", version)]);
            Assert.IsType<OkObjectResult>(await Publish(Index(version, ("app.bin", version))));
        }
        var history = Assert.IsType<OkObjectResult>(await Call("releases"));
        Assert.Equal(old, JsonSerializer.SerializeToElement(history.Value).GetProperty("versions")[0].GetString());
        Assert.Equal(old, await Download("app.bin", old));
        Assert.Equal(current, await Download("app.bin"));
        Assert.IsType<UnauthorizedObjectResult>(await Call("rollback", apiKey: null, version: old, current: current));
        Assert.IsType<BadRequestObjectResult>(await Call("rollback", version: old, current: old));
        Assert.IsType<OkObjectResult>(await Call("rollback", version: old, current: current));
        var now = Assert.IsType<OkObjectResult>(await Call("releases"));
        Assert.Equal("20260601-140002", JsonSerializer.SerializeToElement(now.Value).GetProperty("currentVersion").GetString());
        Assert.Equal(old, await Download("app.bin"));
        Assert.Equal(current, await Download("app.bin", current));
        Assert.IsType<NotFoundObjectResult>(await Call("download", Target + "/app.bin", apiKey: null, version: "20260101-010101"));
    }

    [Fact]
    public async Task TrialExpiresForCatalogAndContentAndNeverShortensLegacyAccess()
    {
        var project = new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target };
        _db.Projects.Add(project);
        var user = await SignIn();
        Task<IActionResult> Trial(int days) => Call("givepower", user: user.UserName, projects: Target, days: days);
        Assert.IsType<BadRequestObjectResult>(await Trial(0));
        Assert.IsType<OkObjectResult>(await Trial(7));
        Assert.IsType<OkObjectResult>(await Trial(7));
        Assert.Equal(1, (await Catalog()).GetArrayLength());
        var grant = await _db.ProjectGrants.SingleAsync();
        Assert.Equal(7, (grant.ExpiresUtc!.Value - grant.GrantedUtc!.Value).TotalDays);
        grant.ExpiresUtc = DateTime.UtcNow.AddSeconds(-1);
        await _db.SaveChangesAsync();
        Assert.Equal(0, (await Catalog()).GetArrayLength());
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Call("getmanifest", apiKey: null)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Call("download", Target + "/app.exe", apiKey: null)).StatusCode);
        user.AccessibleProjectIds.Add(project.Id);
        await _db.SaveChangesAsync();
        Assert.IsType<BadRequestObjectResult>(await Trial(2));
        Assert.Equal(1, (await Catalog()).GetArrayLength());
    }

    [Fact]
    public async Task CodeIsSingleUseAndAnExistingGrantDoesNotConsumeAnotherCode()
    {
        _db.Projects.Add(new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target });
        var user = await SignIn();
        Assert.IsType<UnauthorizedObjectResult>(await Call("issuecode", apiKey: null));
        async Task<string> Issue()
        {
            var issued = Assert.IsType<OkObjectResult>(await Call("issuecode", days: 14));
            return JsonSerializer.SerializeToElement(issued.Value).GetProperty("code").GetString()!;
        }
        var code = await Issue();
        Assert.NotEqual(code, (await _db.ProjectGrants.SingleAsync()).CodeDigest);
        Assert.IsType<OkObjectResult>(await Call("redeem", apiKey: null, code: code.ToLowerInvariant()));
        Assert.Equal(1, (await Catalog()).GetArrayLength());
        Assert.IsType<BadRequestObjectResult>(await Call("redeem", apiKey: null, code: code));
        var next = await Issue();
        Assert.IsType<ConflictObjectResult>(await Call("redeem", apiKey: null, code: next));
        _db.ChangeTracker.Clear();
        Assert.IsType<OkObjectResult>(await Call("revokepower", user: user.UserName, projects: Target));
        Assert.Equal(0, (await Catalog()).GetArrayLength());
        Assert.IsType<OkObjectResult>(await Call("redeem", apiKey: null, code: next));
    }

    [Fact]
    public async Task ManagementOverviewRequiresAdminAndDoesNotDiscloseCodesOrUsers()
    {
        _db.Projects.Add(new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target });
        await SignIn();
        Assert.IsType<UnauthorizedObjectResult>(await Call("overview", apiKey: null));
        await Call("issuecode", days: 3);
        var response = Assert.IsType<OkObjectResult>(await Call("overview"));
        var overview = JsonSerializer.SerializeToElement(response.Value);
        Assert.Equal(1, overview.GetProperty("accounts").GetInt32());
        Assert.Equal(1, overview.GetProperty("pending").GetInt32());
        Assert.Equal(1, overview.GetProperty("projects").GetArrayLength());
        Assert.DoesNotContain("reader", overview.GetRawText());
        Assert.DoesNotContain((await _db.ProjectGrants.SingleAsync()).CodeDigest!, overview.GetRawText());
    }

    [Fact]
    public async Task ListingIsIndependentOfReleaseAndVisibleOnlyInPermittedCatalog()
    {
        _db.Projects.Add(new Launcher.Shared.Project { ProjectName = "Game", TargetPath = Target });
        await SignIn();
        var listing = JsonSerializer.Serialize(new { displayName = "My Game", channel = "Beta", notice = "Test notice" });
        Task<IActionResult> Save(string? key) => _api.HandleCommand("setlisting", Target, null, key, null, null, null, null, listing: listing);
        Assert.IsType<UnauthorizedObjectResult>(await Save(null));
        Assert.IsType<OkObjectResult>(await Save(Key));
        Assert.Equal(0, (await Catalog()).GetArrayLength());
        await Call("setaccess", free: "true");
        var project = JsonSerializer.Deserialize<Launcher.Shared.Project>((await Catalog())[0])!;
        var item = Assert.Single(ProjectCatalog.Merge([], [project], "reader", "https://test.invalid"));
        Assert.Equal("Test notice", item.Listing!.Notice);
        Assert.Equal("Game.exe", item.AppName);
        Assert.False(File.Exists(Path.Combine(_root.FullName, Target, "manifest.json")));
    }

    private static async Task<Manifest?> ReadResponse(string json)
    {
        using var client = new HttpClient(new ResponseHandler(json));
        using var downloader = new LauncherDownloader(client);
        return await downloader.LoadRemoteManifestAsync("https://test.invalid/", Target, Key);
    }

    private sealed class ResponseHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    public void Dispose()
    {
        _db.Dispose();
        LauncherPakcerUploadReceiver.Program.ContentRootPath = _previousRoot;
        _root.Delete(true);
    }
}
