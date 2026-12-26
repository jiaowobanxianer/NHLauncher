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

public class PublicationTests : IDisposable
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
        string? free = null, string? apiKey = Key, string? user = null, string? projects = null) =>
        _api.HandleCommand(cmd, target, files, apiKey, user, null, projects, free);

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
