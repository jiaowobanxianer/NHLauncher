using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using LauncherHotupdate.Core;
using Xunit;

namespace LauncherHotupdate.Tests;

public class DownloadTests : IDisposable
{
    private const string Endpoint = "https://test.invalid/api";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

    [Fact]
    public async Task DownloadsUseBoundedConcurrencyAndReportCompletionOnce()
    {
        var data = new byte[128 * 1024 + 3];
        var files = Enumerable.Range(0, 16).Select(i => Entry($"{i}.dat", data)).ToList();
        var reports = new Recorder();
        var events = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var requests = 0;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Interlocked.Increment(ref requests);
            var current = Interlocked.Increment(ref active);
            Assert.InRange(current, 1, 4);
            if (current == 4) release.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Interlocked.Decrement(ref active);
            return Response(data);
        }));
        using var downloader = new LauncherDownloader(client);

        await downloader.DownloadFilesFromStaticAsync(Endpoint, "app", _root.FullName, files, reports, events.Enqueue);

        Assert.Equal(files.Count, requests);
        Assert.Equal(files.Count, _root.GetFiles().Length);
        Assert.Equal("c", events.Last());
        Assert.Single(events, value => value == "c");
        Assert.Equal(100, reports.Values.Last());
        Assert.Equal(reports.Values.Distinct().Order(), reports.Values);
        Assert.All(files, file => Assert.Equal(file.Hash, ManifestGenerator.ComputeHash(Path.Combine(_root.FullName, file.Path))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDownloadsInterruptsPendingRequestsAndLeavesSharedClientUsable(bool useCdn)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/ping") return Response([]);
            Assert.Equal(useCdn ? HttpMethod.Get : HttpMethod.Post, request.Method);
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(15), token);
            return Response([]);
        }));
        using var downloader = new LauncherDownloader(client);
        var files = Enumerable.Range(0, 8).Select(i => Entry($"{i}.dat", [])).ToList();
        var task = useCdn
            ? downloader.DownloadFilesFromStaticAsync(Endpoint, "app", _root.FullName, files)
            : downloader.DownloadFilesAsync(Endpoint, "app", _root.FullName, files);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        downloader.CancelDownloads();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(_root.GetFiles());
        downloader.Dispose();
        using var response = await client.GetAsync("https://test.invalid/ping");
        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task SkippingAnEmptyFileReportsFiniteProgressWithoutMakingARequest()
    {
        using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
        using var downloader = new LauncherDownloader(client);
        var reports = new Recorder();
        File.WriteAllBytes(Path.Combine(_root.FullName, "empty"), []);

        await downloader.DownloadFilesAsync(Endpoint, "app", _root.FullName, [Entry("empty", [])], reports);

        Assert.Equal(new double[] { 100 }, reports.Values);
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("no")]
    [InlineData("longer")]
    public async Task InvalidContentKeepsOriginalAndNeverReportsSuccess(string body)
    {
        var path = Path.Combine(_root.FullName, "app.exe");
        File.WriteAllText(path, "old");
        using var client = new HttpClient(new Handler((_, _) =>
            Task.FromResult(Response(System.Text.Encoding.UTF8.GetBytes(body)))));
        using var downloader = new LauncherDownloader(client);
        var reports = new Recorder();
        var events = new ConcurrentQueue<string>();

        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadFilesAsync(
            Endpoint, "app", _root.FullName, [Entry("app.exe", "new"u8.ToArray())], reports, events.Enqueue));

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(_root.GetFiles());
        Assert.DoesNotContain(100, reports.Values);
        Assert.DoesNotContain("c", events);
    }

    [Fact]
    public async Task LegacyManifestsIgnoreOnlyTheStaleRootManifest()
    {
        var manifest = new Manifest { Files = [Entry("manifest.json", []), Entry("data/manifest.json", [])] };
        var json = System.Text.Json.JsonSerializer.Serialize(new { message = System.Text.Json.JsonSerializer.Serialize(manifest) });
        using var client = new HttpClient(new Handler((_, _) =>
            Task.FromResult(Response(System.Text.Encoding.UTF8.GetBytes(json)))));
        using var downloader = new LauncherDownloader(client);
        var result = await downloader.LoadRemoteManifestAsync(Endpoint, "app");
        Assert.Equal("data/manifest.json", Assert.Single(result!.Files).Path);
    }

    [Fact]
    public async Task ReplacementWaitsForTransientWindowsReadLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Path.Combine(_root.FullName, "verified.tmp");
        var path = Path.Combine(_root.FullName, "manifest.json");
        File.WriteAllText(temp, "new");
        File.WriteAllText(path, "old");
        Task replacement;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            replacement = LauncherDownloader.MoveToTargetFileAsync(temp, path, CancellationToken.None);
            Assert.False(replacement.IsCompleted);
            Assert.Equal("old", File.ReadAllText(path));
        }
        await replacement;
        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public async Task CancellationWhileWaitingForWindowsReadLockPreservesOriginal()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Path.Combine(_root.FullName, "verified.tmp");
        var path = Path.Combine(_root.FullName, "game.dll");
        File.WriteAllText(temp, "new");
        File.WriteAllText(path, "old");
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var cancel = new CancellationTokenSource();
        var replacement = LauncherDownloader.MoveToTargetFileAsync(temp, path, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);
        Assert.Equal("old", File.ReadAllText(path));
    }

    [Fact]
    public async Task AValidFileReplacesTheOldFileAndIsSkippedOnRepair()
    {
        var path = Path.Combine(_root.FullName, "app.exe");
        File.WriteAllText(path, "old");
        var requests = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(Response("new"u8.ToArray()));
        }));
        using var downloader = new LauncherDownloader(client);
        var file = Entry("app.exe", "new"u8.ToArray());
        file.Hash = file.Hash.ToLowerInvariant();
        await downloader.DownloadFilesAsync(Endpoint, "app", _root.FullName, [file]);
        Assert.Equal(1, downloader.Transfers);
        await downloader.DownloadFilesAsync(Endpoint, "app", _root.FullName, [file]);
        Assert.Equal(1, downloader.Transfers);
        Assert.Equal(1, requests);
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData("good", true)]
    [InlineData("oops", false)]
    public async Task UpdaterOnlySignalsSuccessAfterSavingVerifiedFiles(string payload, bool valid)
    {
        var settings = LauncherSetting.CreateInstance();
        settings.RemotePath = "test-" + Guid.NewGuid().ToString("N");
        settings.API = Endpoint;
        settings.UseCdn = true;
        settings.ServerBaseUrl = "https://test.invalid";
        var remote = new Manifest { Version = "20260102-100000", Files = [Entry("app.exe", "good"u8.ToArray())] };
        var json = System.Text.Json.JsonSerializer.Serialize(new { message = System.Text.Json.JsonSerializer.Serialize(remote) });
        using var client = new HttpClient(new Handler((request, _) => Task.FromResult(Response(
            System.Text.Encoding.UTF8.GetBytes(request.Method == HttpMethod.Post ? json : payload)))));
        using var updater = new LauncherUpdater(settings, new LauncherDownloader(client));
        var completions = 0;
        void Report(string message)
        {
            if (message != "c") return;
            Assert.True(File.Exists(settings.ManifestFile));
            Interlocked.Increment(ref completions);
        }

        try
        {
            if (valid)
            {
                await updater.UpdateAsync(callBack: Report);
                Assert.Equal(1, completions);
                Assert.False(await updater.HasUpdateAsync());
                await updater.UpdateAllAsync(callBack: Report);
                Assert.Equal(2, completions);
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => updater.UpdateAsync(callBack: Report));
                Assert.Equal(0, completions);
                Assert.False(File.Exists(settings.ManifestFile));
            }
        }
        finally
        {
            if (Directory.Exists(settings.LocalPath)) Directory.Delete(settings.LocalPath, true);
        }
    }

    [Theory]
    [InlineData("../other/game.exe")]
    [InlineData(@"..\other\game.exe")]
    [InlineData("/game.exe")]
    public async Task InvalidManifestPathsAreRejectedBeforeFileRequests(string path)
    {
        using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
        using var downloader = new LauncherDownloader(client);
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadFilesAsync(
            Endpoint, "app", _root.FullName, [Entry(path, [])]));
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Version\":\"invalid\", \"Files\":[]}")]
    [InlineData("{\"Version\":\"20270101-010101\", \"Files\":null}")]
    public async Task BrokenLocalIndexIsRebuiltWithoutDownloadingValidFiles(string damaged)
    {
        var settings = TestProject();
        Directory.CreateDirectory(settings.LocalPath);
        try
        {
            File.WriteAllText(settings.ManifestFile, damaged);
            File.WriteAllText(Path.Combine(settings.LocalPath, "ok.bin"), "ok");
            var remote = new Manifest
            {
                Version = "20260302-010101",
                Files = [Entry("ok.bin", "ok"u8.ToArray()), Entry("new.bin", "new"u8.ToArray())]
            };
            var downloads = new ConcurrentQueue<string>();
            using var client = new HttpClient(new Handler((request, _) =>
            {
                if (request.Method == HttpMethod.Post)
                    return Task.FromResult(ManifestResponse(System.Text.Json.JsonSerializer.Serialize(remote)));
                downloads.Enqueue(request.RequestUri!.Segments.Last());
                return Task.FromResult(Response("new"u8.ToArray()));
            }));
            using var updater = new LauncherUpdater(settings, new LauncherDownloader(client));
            Assert.True(await updater.HasUpdateAsync());
            Assert.Equal(damaged, File.ReadAllText(settings.ManifestFile));
            await updater.UpdateAsync();
            Assert.Equal(new[] { "new.bin" }, downloads);
            Assert.Equal("new", File.ReadAllText(Path.Combine(settings.LocalPath, "new.bin")));
            Assert.False(await updater.HasUpdateAsync());
        }
        finally
        {
            Directory.Delete(settings.LocalPath, true);
        }
    }

    [Theory]
    [InlineData("该项目未上传manifest")]
    [InlineData("{}")]
    [InlineData("{\"Version\":\"20260302-010101\",\"Files\":[null]}")]
    [InlineData("{\"Version\":\"20260302-010101\",\"Files\":null}")]
    public async Task UnusableRemoteIndexCannotBeReportedAsUpToDateOrInstalled(string message)
    {
        var settings = TestProject();
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(ManifestResponse(message))));
        using var updater = new LauncherUpdater(settings, new LauncherDownloader(client));
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => updater.HasUpdateAsync());
            await Assert.ThrowsAsync<InvalidDataException>(() => updater.UpdateAllAsync());
            Assert.False(File.Exists(settings.ManifestFile));
        }
        finally
        {
            if (Directory.Exists(settings.LocalPath)) Directory.Delete(settings.LocalPath, true);
        }
    }

    [Fact]
    public async Task CancelledVerificationIsNotReportedAsLoggedOut()
    {
        using var manager = new LauncherUpdateManager(new Uri(Endpoint), _root.FullName);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.IsLoggedIn(cancel.Token));
        Assert.False((await manager.IsLoggedIn()).isLoggedIn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingAnUpdateKeepsOldFilesAndAllowsRetry(bool repair)
    {
        var settings = TestProject();
        Directory.CreateDirectory(settings.LocalPath);
        try
        {
            var target = Path.Combine(settings.LocalPath, "game.bin");
            File.WriteAllText(target, "old");
            var remote = new Manifest { Version = "20260302-010101", Files = [Entry("game.bin", "new"u8.ToArray())] };
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                if (request.Method == HttpMethod.Post)
                    return ManifestResponse(System.Text.Json.JsonSerializer.Serialize(remote));
                if (pending.TrySetResult()) await Task.Delay(Timeout.Infinite, token);
                return Response("new"u8.ToArray());
            }));
            using var updater = new LauncherUpdater(settings, new LauncherDownloader(client));
            using var cancel = new CancellationTokenSource();
            var messages = new ConcurrentQueue<string>();
            var update = repair
                ? updater.UpdateAllAsync(callBack: messages.Enqueue, token: cancel.Token)
                : updater.UpdateAsync(callBack: messages.Enqueue, token: cancel.Token);
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.DoesNotContain("c", messages);
            Assert.False(File.Exists(settings.ManifestFile));
            Assert.Equal("old", File.ReadAllText(target));
            await updater.UpdateAsync();
            Assert.Equal("new", File.ReadAllText(target));
            Assert.True(File.Exists(settings.ManifestFile));
        }
        finally
        {
            Directory.Delete(settings.LocalPath, true);
        }
    }

    [Fact]
    public async Task RemovalOnlyUpdatePreservesModifiedFilesAndUntrackedSaves()
    {
        var settings = TestProject();
        var folder = Directory.CreateDirectory(settings.LocalPath);
        try
        {
            foreach (var name in new[] { "kept.txt", "obsolete.dll", "custom.ini" })
                File.WriteAllText(Path.Combine(folder.FullName, name), "old");
            var local = ManifestGenerator.GenerateManifest(folder.FullName, settings.ManifestFile);
            local.Version = "20260101-000000";
            File.WriteAllText(settings.ManifestFile, System.Text.Json.JsonSerializer.Serialize(local));
            File.WriteAllText(Path.Combine(folder.FullName, "custom.ini"), "new");
            File.WriteAllText(Path.Combine(folder.FullName, "player.save"), "save");
            var remote = new Manifest { Version = "20260201-000000", Files = [Entry("kept.txt", "old"u8.ToArray())] };
            using var client = new HttpClient(new Handler((request, _) =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                return Task.FromResult(ManifestResponse(System.Text.Json.JsonSerializer.Serialize(remote)));
            }));
            using var updater = new LauncherUpdater(settings, new LauncherDownloader(client));
            Assert.True(await updater.HasUpdateAsync());
            await updater.UpdateAsync();
            Assert.False(File.Exists(Path.Combine(folder.FullName, "obsolete.dll")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(folder.FullName, "custom.ini")));
            Assert.Equal("save", File.ReadAllText(Path.Combine(folder.FullName, "player.save")));
            Assert.False(await updater.HasUpdateAsync());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task AccountOutsideRolloutRestoresStableFilesEvenWhenLocalPreviewIsNewer()
    {
        var settings = TestProject();
        var folder = Directory.CreateDirectory(settings.LocalPath);
        try
        {
            var exe = Path.Combine(folder.FullName, settings.AppName);
            File.WriteAllText(exe, "preview");
            var local = ManifestGenerator.GenerateManifest(folder.FullName, settings.ManifestFile);
            local.Version = "20261201-000002";
            File.WriteAllText(settings.ManifestFile, System.Text.Json.JsonSerializer.Serialize(local));
            var stable = new Manifest { Version = "20261201-000001", Files = [Entry(settings.AppName, "stable"u8.ToArray())] };
            using var client = new HttpClient(new Handler(async (request, ct) =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (body.Contains("getmanifest"))
                    return Response(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        message = System.Text.Json.JsonSerializer.Serialize(stable), stable = true, rolloutActive = true
                    }));
                Assert.Contains(stable.Version, body);
                return Response("stable"u8.ToArray());
            }));
            using var updater = new LauncherUpdater(settings, new LauncherDownloader(client));
            Assert.False(updater.HasUpdate(local, stable));
            Assert.Equal(LauncherUpdater.UpdateRequirement.RestoreStable, await updater.CheckUpdateAsync());
            await updater.UpdateAsync();
            Assert.Equal("stable", File.ReadAllText(exe));
            Assert.Equal(stable.Version, updater.LoadInstalledManifest(settings.ManifestFile)!.Version);
            Assert.Equal(LauncherUpdater.UpdateRequirement.None, await updater.CheckUpdateAsync());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void OfflineAccessIsBoundToSessionChannelProgramAndInstalledVersion()
    {
        if (!OperatingSystem.IsWindows()) return;
        var auth = Path.Combine(_root.FullName, "auth.json");
        File.WriteAllText(auth, """{"UserName":"demo","Token":"first"}""");
        using var manager = new LauncherUpdateManager(new Uri(Endpoint), _root.FullName);
        var settings = TestProject();
        settings.API = manager.Endpoint;
        settings.CatalogId = 7;
        settings.CatalogAccount = "demo";
        var folder = Directory.CreateDirectory(settings.LocalPath);
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, settings.AppName), "sample");
            var local = ManifestGenerator.GenerateManifest(folder.FullName, settings.ManifestFile);
            local.OfflineUntilUtc = DateTime.UtcNow.AddHours(1);
            local.MinimumVersion = local.Version;
            manager.RememberOfflineAccess(settings, local);
            using var again = new LauncherUpdateManager(new Uri(Endpoint), _root.FullName);
            Assert.Equal(local.OfflineUntilUtc, again.OfflineExpiry(settings));
            var approvedVersion = local.Version;
            local.Version = "20000101-000000";
            local.MinimumVersion = null;
            manager.RememberOfflineAccess(settings, local);
            Assert.Null(again.OfflineExpiry(settings));
            local.Version = approvedVersion;
            manager.RememberOfflineAccess(settings, local);
            settings.CatalogAccount = "other";
            Assert.Null(manager.OfflineExpiry(settings));
            settings.CatalogAccount = "demo";
            settings.CatalogId = 8;
            Assert.Null(manager.OfflineExpiry(settings));
            settings.CatalogId = 7;
            var other = settings.Copy();
            other.AppName = "changed.exe";
            File.WriteAllText(Path.Combine(folder.FullName, other.AppName), "other");
            Assert.Null(manager.OfflineExpiry(other));
            File.WriteAllText(Path.Combine(folder.FullName, LauncherSetting.PendingName), "");
            Assert.Null(manager.OfflineExpiry(settings));
            File.Delete(Path.Combine(folder.FullName, LauncherSetting.PendingName));
            local.MinimumVersion = "20991231-235959";
            manager.RememberOfflineAccess(settings, local);
            Assert.Null(manager.OfflineExpiry(settings));
            local.MinimumVersion = null;
            local.OfflineUntilUtc = DateTime.UtcNow.AddMinutes(-1);
            manager.RememberOfflineAccess(settings, local);
            Assert.Null(manager.OfflineExpiry(settings));
            local.OfflineUntilUtc = DateTime.UtcNow.AddMinutes(1);
            manager.RememberOfflineAccess(settings, local);
            Assert.NotNull(manager.OfflineExpiry(settings));
            manager.RememberOfflineAccess(settings, null);
            Assert.Null(manager.OfflineExpiry(settings));
            manager.RememberOfflineAccess(settings, local);
            File.WriteAllText(auth, """{"UserName":"demo","Token":"second"}""");
            Assert.Null(manager.OfflineExpiry(settings));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void UninstallRemovesOnlyUnchangedFilesAndLeavesUserFiles()
    {
        var settings = TestProject();
        var folder = Directory.CreateDirectory(settings.LocalPath);
        try
        {
            var exe = Path.Combine(folder.FullName, settings.AppName);
            var custom = Path.Combine(folder.FullName, "options.ini");
            var save = Path.Combine(folder.FullName, "player.save");
            File.WriteAllText(exe, "app");
            File.WriteAllText(custom, "old");
            ManifestGenerator.GenerateManifest(folder.FullName, settings.ManifestFile);
            File.WriteAllText(custom, "new");
            File.WriteAllText(save, "save");
            using var updater = new LauncherUpdater(settings);
            Assert.Equal(1, updater.Uninstall());
            Assert.False(File.Exists(exe));
            Assert.False(File.Exists(settings.ManifestFile));
            Assert.False(settings.InstallationPending);
            Assert.Equal("new", File.ReadAllText(custom));
            Assert.Equal("save", File.ReadAllText(save));
            Assert.Throws<InvalidDataException>(() => updater.Uninstall());
            Assert.Equal("save", File.ReadAllText(save));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void UninstallRequiresValidManifestAndDoesNotLaunchAModifiedExecutable()
    {
        var settings = TestProject();
        var folder = Directory.CreateDirectory(settings.LocalPath);
        try
        {
            var exe = Path.Combine(folder.FullName, settings.AppName);
            File.WriteAllText(exe, "app");
            File.WriteAllText(settings.ManifestFile, "{");
            using var updater = new LauncherUpdater(settings);
            Assert.Throws<InvalidDataException>(() => updater.Uninstall());
            Assert.False(settings.InstallationPending);
            Assert.Equal("app", File.ReadAllText(exe));
            ManifestGenerator.GenerateManifest(folder.FullName, settings.ManifestFile);
            File.WriteAllText(exe, "mod");
            Assert.Equal(0, updater.Uninstall());
            Assert.True(settings.InstallationPending);
            Assert.Equal("mod", File.ReadAllText(exe));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void FailedUninstallRetainsManifestAndCanBeRetried()
    {
        var settings = TestProject();
        var folder = Directory.CreateDirectory(settings.LocalPath);
        try
        {
            var path = Path.Combine(folder.FullName, "busy.dll");
            File.WriteAllText(path, "locked");
            ManifestGenerator.GenerateManifest(folder.FullName, settings.ManifestFile);
            using var updater = new LauncherUpdater(settings);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<IOException>(() => updater.Uninstall());
            Assert.True(settings.InstallationPending);
            Assert.True(File.Exists(settings.ManifestFile));
            Assert.Equal(1, updater.Uninstall());
            Assert.False(settings.InstallationPending);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("Game", "game/", true)]
    [InlineData("Game", "Game/Win", true)]
    [InlineData(@"Game\Win", "game", true)]
    [InlineData("Game", "Game2", false)]
    [InlineData("Game/Win", "Game/Beta", false)]
    public void InstallationFoldersCheckDirectoryBoundaries(string left, string right, bool overlap)
    {
        var a = TestProject();
        var b = TestProject();
        a.RemotePath = left;
        b.RemotePath = right;
        Assert.Equal(overlap, a.SharesInstallationFolderWith(b));
    }

    [Fact]
    public async Task InterruptedInstallRechecksAllFilesEvenIfVersionIsCurrent()
    {
        var settings = TestProject();
        var folder = Directory.CreateDirectory(settings.LocalPath);
        try
        {
            var path = Path.Combine(folder.FullName, "app.bin");
            File.WriteAllText(path, "correct");
            var manifest = ManifestGenerator.GenerateManifest(folder.FullName, settings.ManifestFile);
            File.WriteAllText(path, "damaged");
            var valid = false;
            using var client = new HttpClient(new Handler((request, _) => Task.FromResult(
                request.Method == HttpMethod.Post ? ManifestResponse(System.Text.Json.JsonSerializer.Serialize(manifest))
                : Response(valid ? "correct"u8.ToArray() : "invalid"u8.ToArray()))));
            using var updater = new LauncherUpdater(settings, new LauncherDownloader(client));
            await Assert.ThrowsAsync<InvalidDataException>(() => updater.UpdateAllAsync());
            Assert.True(settings.InstallationPending);
            valid = true;
            await updater.UpdateAsync();
            Assert.Equal("correct", File.ReadAllText(path));
            Assert.False(settings.InstallationPending);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(false, "resume")]
    [InlineData(true, "resume")]
    [InlineData(true, "legacy")]
    [InlineData(false, "bad-range")]
    [InlineData(true, "416")]
    [InlineData(false, "corrupt")]
    [InlineData(true, "changed")]
    public async Task InterruptedDownloadResumesOnlyMatchingContent(bool useCdn, string mode)
    {
        var data = "updated contents"u8.ToArray();
        var file = Entry("app.exe", data);
        var target = Path.Combine(_root.FullName, file.Path);
        File.WriteAllText(target, "old");
        var calls = 0;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            calls++;
            long start = calls == 2 && mode != "changed" ? 4 : 0;
            if (useCdn)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                if (start == 0) Assert.Null(request.Headers.Range);
                else Assert.Equal(start, Assert.Single(request.Headers.Range!.Ranges).From);
            }
            else
            {
                var body = await request.Content!.ReadAsStringAsync(token);
                Assert.Contains($"name=offset\r\n\r\n{start}\r\n", body);
                Assert.Contains("name=version\r\n\r\n20261225-120000", body);
            }

            if (calls == 1)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream(data)) };
            if (start == 0 || mode == "legacy") return Response(data);
            if (mode == "416") return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            var response = Response(data[4..]);
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(
                mode == "bad-range" ? 3 : start, data.Length - 1, data.Length);
            return response;
        }));

        async Task Download(Recorder reports)
        {
            using var downloader = new LauncherDownloader(client);
            if (useCdn)
                await downloader.DownloadFilesFromStaticAsync(Endpoint, "app", _root.FullName, [file], reports);
            else
                await downloader.DownloadFilesAsync(Endpoint, "app", _root.FullName, [file], reports, version: "20261225-120000");
        }

        await Assert.ThrowsAsync<IOException>(() => Download(new Recorder()));
        Assert.Equal("old", File.ReadAllText(target));
        var part = Assert.Single(_root.GetFiles("*.part", SearchOption.AllDirectories));
        Assert.Equal(data[..4], File.ReadAllBytes(part.FullName));
        if (mode == "corrupt") File.WriteAllText(part.FullName, "xxxx");
        if (mode == "changed")
        {
            data[0]++;
            file = Entry("app.exe", data);
        }

        var reports = new Recorder();
        await Download(reports);
        Assert.Equal(mode is "bad-range" or "416" or "corrupt" ? 3 : 2, calls);
        Assert.Equal(data, File.ReadAllBytes(target));
        Assert.Equal(100, reports.Values.Last());
        Assert.Equal(reports.Values.Distinct().Order(), reports.Values);
        if (mode != "changed") Assert.False(File.Exists(part.FullName));
    }

    private sealed class InterruptedStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position == 0 ? base.ReadAsync(buffer[..4], cancellationToken) : throw new IOException("Interrupted");
    }

    [Fact]
    public void PartialDownloadCacheIsExcludedFromPublishedFiles()
    {
        var cache = _root.CreateSubdirectory(".nhlauncher.parts");
        File.WriteAllText(Path.Combine(cache.FullName, "cache.part"), "unfinished");
        File.WriteAllText(Path.Combine(_root.FullName, "app.exe"), "ok");
        var manifest = ManifestGenerator.GenerateManifest(_root.FullName, Path.Combine(_root.FullName, "manifest.json"));
        Assert.Equal("app.exe", Assert.Single(manifest.Files).Path);
        manifest.Files.Add(Entry(".NHLauncher.parts/cache.part", []));
        Assert.False(manifest.IsUsable());
    }

    private static LauncherSetting TestProject()
    {
        var settings = LauncherSetting.CreateInstance();
        settings.RemotePath = "test-" + Guid.NewGuid().ToString("N");
        settings.API = Endpoint;
        settings.UseCdn = true;
        settings.ServerBaseUrl = "https://test.invalid";
        return settings;
    }

    private static HttpResponseMessage ManifestResponse(string message) =>
        Response(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { message }));

    private static Manifest.FileEntry Entry(string name, byte[] data)
        => new() { Path = name, Size = data.Length, Hash = Convert.ToHexString(SHA256.HashData(data)) };

    private static HttpResponseMessage Response(byte[] data)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    private sealed class Recorder : IProgress<double>
    {
        public ConcurrentQueue<double> Values { get; } = new();
        public void Report(double value) => Values.Enqueue(value);
    }

    public void Dispose() => _root.Delete(true);
}
