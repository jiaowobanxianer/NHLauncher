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
