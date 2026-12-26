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
