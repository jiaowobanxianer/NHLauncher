using Newtonsoft.Json;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherHotupdate.Core
{
    public class LauncherDownloader : IDisposable
    {
        private readonly HttpClient _httpClient;

        private const int BufferSize = 64 * 1024;
        private const int MaxConcurrency = 4;
        private static readonly CancellationTokenSource ProcessExit = new CancellationTokenSource();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly bool _ownsClient;
        private bool _disposed;

        static LauncherDownloader()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, __) => ProcessExit.Cancel();
        }

        public LauncherDownloader()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                MaxConnectionsPerServer = int.MaxValue
            };

            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromHours(2)
            };
            _ownsClient = true;
        }

        public LauncherDownloader(HttpClient httpClient)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        }

        public void CancelDownloads()
        {
            if (!_cts.IsCancellationRequested) _cts.Cancel();
        }

        #region Manifest 加载

        public async Task<Manifest?> LoadRemoteManifestAsync(string api, string projectPath, string apiKey = "")
        {
            MultipartFormDataContent form;
            if (string.IsNullOrEmpty(apiKey))
            {
                form = new MultipartFormDataContent
                {
                    { new StringContent(projectPath), "targetPath" },
                    { new StringContent("getmanifest"), "cmd" },
                };
            }
            else
            {
                form = new MultipartFormDataContent
                {
                    { new StringContent(projectPath), "targetPath" },
                    { new StringContent("getmanifest"), "cmd" },
                    { new StringContent(apiKey), "apiKey" },
                };
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, api) { Content = form };
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                throw new Exception($"获取 manifest 失败: {await response.Content.ReadAsStringAsync()}");
            }

            var json = await response.Content.ReadAsStringAsync();
            var wrapper = JsonConvert.DeserializeObject<MessageWrapper>(json);

            if (string.IsNullOrWhiteSpace(wrapper?.message) ||
                wrapper.message.Contains("该项目未上传manifest"))
            {
                return null;
            }
            try
            {
                return JsonConvert.DeserializeObject<Manifest>(wrapper.message);
            }
            catch (Exception ex)
            {
                return null;
            }
        }

        public Manifest? LoadLocalManifest(string path)
        {
            return File.Exists(path)
                ? JsonConvert.DeserializeObject<Manifest>(File.ReadAllText(path))
                : null;
        }

        #endregion

        #region Manifest 比较

        public List<Manifest.FileEntry> Compare(Manifest? remote, Manifest? local)
        {
            if (remote == null) return new List<Manifest.FileEntry>();
            if (local == null) return remote.Files;

            DateTime remoteTime = ParseVersion(remote.Version, "远程");
            DateTime localTime = ParseVersion(local.Version, "本地");

            if (remoteTime <= localTime)
                return new List<Manifest.FileEntry>();

            return remote.GetDifferenceFile(local);
        }

        private static DateTime ParseVersion(string version, string tag)
        {
            if (DateTime.TryParseExact(version, "yyyyMMdd-HHmmss", null,
                System.Globalization.DateTimeStyles.None, out var time))
                return time;

            throw new FormatException($"{tag} manifest 版本号格式错误: {version}");
        }

        #endregion

        #region 文件下载主流程

        /// <summary>
        /// 使用 API 流下载（POST）
        /// </summary>
        public Task DownloadFilesAsync(
            string apiUrl,
            string projectPath,
            string localPath,
            List<Manifest.FileEntry>? files,
            IProgress<double>? progress = null,
            Action<string>? callBack = null,
            CancellationToken token = default)
        {
            return DownloadInternalAsync(files, localPath, progress, callBack, token, async (file, ct) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, apiUrl)
                {
                    Content = new MultipartFormDataContent
                    {
                        { new StringContent("download"), "cmd" },
                        { new StringContent($"{projectPath}/{file.Path}".Replace("\\", "/")), "targetPath" }
                    }
                };
                return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            });
        }

        /// <summary>使用静态 CDN 下载（GET）</summary>
        public Task DownloadFilesFromStaticAsync(
            string cdnBaseUrl,
            string projectPath,
            string localPath,
            List<Manifest.FileEntry>? files,
            IProgress<double>? progress = null,
            Action<string>? callBack = null,
            CancellationToken token = default)
        {
            var baseUrl = $"{cdnBaseUrl.TrimEnd('/')}/{projectPath.Trim('/')}/";
            return DownloadInternalAsync(files, localPath, progress, callBack, token, (file, ct) =>
                _httpClient.GetAsync(baseUrl + file.Path.Replace('\\', '/'), HttpCompletionOption.ResponseHeadersRead, ct));
        }

        private async Task DownloadInternalAsync(
            List<Manifest.FileEntry>? files,
            string localPath,
            IProgress<double>? progress,
            Action<string>? callBack,
            CancellationToken token,
            Func<Manifest.FileEntry, CancellationToken, Task<HttpResponseMessage>> getResponseAsync)
        {
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(token, _cts.Token, ProcessExit.Token);
            var ct = batch.Token;
            ct.ThrowIfCancellationRequested();
            if (files == null || files.Count == 0)
            {
                progress?.Report(100);
                callBack?.Invoke("c");
                return;
            }

            var totalSize = files.Sum(file => file.Size);
            var progressLock = new object();
            long downloaded = 0;
            int lastPercent = -1;
            int nextIndex = -1;

            void Advance(long bytes)
            {
                if (progress == null || totalSize == 0) return;
                lock (progressLock)
                {
                    downloaded += bytes;
                    // 所有文件替换成功之后才报告 100%。
                    int percent = (int)Math.Min(99, downloaded * 100.0 / totalSize);
                    if (percent <= lastPercent) return;
                    lastPercent = percent;
                    progress.Report(percent);
                }
            }

            async Task RunWorkerAsync()
            {
                var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    int index;
                    while ((index = Interlocked.Increment(ref nextIndex)) < files.Count)
                    {
                        ct.ThrowIfCancellationRequested();
                        var file = files[index];
                        var target = Path.Combine(localPath, file.Path);
                        if (ShouldSkipFile(target, file))
                        {
                            Advance(file.Size);
                            callBack?.Invoke($"s{file.Path}");
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        callBack?.Invoke($"d{file.Path}");
                        using var response = await getResponseAsync(file, ct);
                        response.EnsureSuccessStatusCode();
                        await WriteFileAsync(response, target, buffer, Advance, ct);
                    }
                }
                catch
                {
                    batch.Cancel();
                    throw;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            // 本地校验也会同步读取文件，将它放在固定数量的后台任务中。
            var workers = new Task[Math.Min(MaxConcurrency, files.Count)];
            for (int i = 0; i < workers.Length; i++)
                workers[i] = Task.Run(RunWorkerAsync);

            await Task.WhenAll(workers);
            ct.ThrowIfCancellationRequested();
            progress?.Report(100);
            callBack?.Invoke("c");
        }

        private static async Task WriteFileAsync(HttpResponseMessage response, string target,
            byte[] buffer, Action<long> advance, CancellationToken token)
        {
            var temp = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName() + ".tmp");
            try
            {
                using var stream = await response.Content.ReadAsStreamAsync();
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                {
                    int count;
                    while ((count = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), token)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                        advance(count);
                    }
                }

                token.ThrowIfCancellationRequested();
                MoveToTargetFile(temp, target);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }

        #endregion

        #region 工具方法

        private static bool ShouldSkipFile(string localFile, Manifest.FileEntry file)
        {
            if (!File.Exists(localFile)) return false;

            try
            {
                File.SetAttributes(localFile, FileAttributes.Normal);
                var info = new FileInfo(localFile);

                return info.Length == file.Size &&
                       ManifestGenerator.ComputeHash(localFile) == file.Hash;
            }
            catch
            {
                return false;
            }
        }

        private static void MoveToTargetFile(string tempFile, string targetFile)
        {
            if (File.Exists(targetFile))
            {
                File.SetAttributes(targetFile, FileAttributes.Normal);
                File.Delete(targetFile);
            }
            File.Move(tempFile, targetFile);
        }

        public class MessageWrapper
        {
            public string message { get; set; } = string.Empty;
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CancelDownloads();
            _cts.Dispose();
            if (_ownsClient) _httpClient.Dispose();
        }

        #endregion
    }
}
