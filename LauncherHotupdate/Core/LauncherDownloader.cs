using Newtonsoft.Json;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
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
        private int _transfers;
        internal int Transfers => Volatile.Read(ref _transfers);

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

        public async Task<Manifest?> LoadRemoteManifestAsync(string api, string projectPath, string apiKey = "",
            CancellationToken token = default)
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
            using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized || response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException("登录已失效或项目未授权。");
            if (!response.IsSuccessStatusCode)
            {
                throw new Exception($"获取 manifest 失败: {await response.Content.ReadAsStringAsync()}");
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var wrapper = JsonConvert.DeserializeObject<MessageWrapper>(json);

            if (wrapper?.hasManifest == false || (wrapper?.hasManifest == null &&
                (wrapper?.message == "该项目未上传manifest" || wrapper?.message == "该项目未上传 manifest")))
            {
                return null;
            }
            if (string.IsNullOrWhiteSpace(wrapper?.message))
                throw new InvalidDataException("服务端没有返回有效的清单状态。");
            var manifest = JsonConvert.DeserializeObject<Manifest>(wrapper.message);
            if (manifest?.Files == null || manifest.Files.Exists(file => file == null))
                throw new InvalidDataException("远程清单的文件列表无效。");
            // 旧发布工具可能把上一次生成的清单也列为下载文件，其摘要与本次清单不符。
            manifest.Files.RemoveAll(file => string.Equals(file.Path, "manifest.json", StringComparison.OrdinalIgnoreCase));
            manifest.PublishedFree = wrapper.isFree;
            manifest.SupportsRollout = wrapper.supportsRollout;
            manifest.RolloutActive = wrapper.rolloutActive;
            manifest.Stable = wrapper.stable;
            manifest.OfflineUntilUtc = wrapper.offlineUntilUtc;
            return manifest;
        }

        public Manifest? LoadLocalManifest(string path)
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenText(path);
            using var reader = new JsonTextReader(stream);
            var serializer = JsonSerializer.CreateDefault();
            serializer.CheckAdditionalContent = true;
            return serializer.Deserialize<Manifest>(reader);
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
            if (Manifest.TryParseVersion(version, out var time))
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
            CancellationToken token = default,
            string? version = null)
        {
            return DownloadInternalAsync(files, localPath, progress, callBack, token, async (file, ct) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, apiUrl)
                {
                    Content = new MultipartFormDataContent
                    {
                        { new StringContent("download"), "cmd" },
                        { new StringContent(version ?? ""), "version" },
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
                        var relative = file.Path?.Replace('\\', '/') ?? "";
                        if (!LauncherSetting.IsRelativePath(relative))
                            throw new InvalidDataException($"清单中的文件路径无效：{file.Path}");
                        var target = Path.Combine(localPath, relative);
                        if (ShouldSkipFile(target, file, buffer, ct))
                        {
                            Advance(file.Size);
                            callBack?.Invoke($"s{file.Path}");
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        callBack?.Invoke($"d{file.Path}");
                        using var response = await getResponseAsync(file, ct);
                        response.EnsureSuccessStatusCode();
                        await WriteFileAsync(response, target, file, buffer, Advance, ct);
                        Interlocked.Increment(ref _transfers);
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

        private static async Task WriteFileAsync(HttpResponseMessage response, string target, Manifest.FileEntry file,
            byte[] buffer, Action<long> advance, CancellationToken token)
        {
            var temp = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName() + ".tmp");
            try
            {
                using var stream = await response.Content.ReadAsStreamAsync();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long size = 0;
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                {
                    int count;
                    while ((count = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), token)) > 0)
                    {
                        size += count;
                        if (size > file.Size)
                            throw new InvalidDataException($"下载文件超过清单大小：{file.Path}");
                        hash.AppendData(buffer, 0, count);
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                        advance(count);
                    }
                }

                token.ThrowIfCancellationRequested();
                if (size != file.Size || !string.Equals(ManifestGenerator.FormatHash(hash.GetHashAndReset()), file.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"下载文件大小或 SHA-256 校验失败：{file.Path}");

                await MoveToTargetFileAsync(temp, target, token).ConfigureAwait(false);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }

        #endregion

        #region 工具方法

        private static bool ShouldSkipFile(string localFile, Manifest.FileEntry file, byte[] buffer, CancellationToken token)
        {
            if (!File.Exists(localFile)) return false;

            try
            {
                using var stream = File.OpenRead(localFile);
                if (stream.Length != file.Size) return false;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int count;
                while ((count = stream.Read(buffer, 0, BufferSize)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, count);
                }
                return string.Equals(ManifestGenerator.FormatHash(hash.GetHashAndReset()), file.Hash, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        internal static async Task MoveToTargetFileAsync(string tempFile, string targetFile, CancellationToken token)
        {
            // Windows 上旧文件可能正由其他进程短暂读取。仅在临时文件和原文件均存在时重试替换。
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    MoveToTargetFile(tempFile, targetFile);
                    return;
                }
                catch (IOException ex) when (attempt < 4 && Path.DirectorySeparatorChar == '\\' &&
                    IsSharingError(ex) && File.Exists(tempFile) && File.Exists(targetFile))
                {
                    await Task.Delay(50 << attempt, token).ConfigureAwait(false);
                }
            }
        }

        private static bool IsSharingError(IOException ex)
        {
            var code = ex.HResult & 0xffff;
            return code == 32 || code == 33 || code == 1175; // sharing violation, lock violation, unable to remove replaced
        }

        private static void MoveToTargetFile(string tempFile, string targetFile)
        {
            if (File.Exists(targetFile))
            {
                var attributes = File.GetAttributes(targetFile);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(targetFile, attributes & ~FileAttributes.ReadOnly);
                try
                {
                    File.Replace(tempFile, targetFile, null);
                }
                catch
                {
                    if ((attributes & FileAttributes.ReadOnly) != 0 && File.Exists(targetFile))
                        File.SetAttributes(targetFile, attributes);
                    throw;
                }
                return;
            }
            File.Move(tempFile, targetFile);
        }

        public class MessageWrapper
        {
            public bool? hasManifest { get; set; }
            public bool? isFree { get; set; }
            public bool supportsRollout { get; set; }
            public bool rolloutActive { get; set; }
            public bool stable { get; set; }
            public DateTime? offlineUntilUtc { get; set; }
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
