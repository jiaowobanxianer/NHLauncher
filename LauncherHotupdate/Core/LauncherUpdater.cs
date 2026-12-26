using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherHotupdate.Core
{
    public class LauncherUpdater : IDisposable
    {
        private readonly LauncherSetting _settings;
        private readonly LauncherDownloader _downloader;
        private readonly LauncherUpdateManager? _manager;

        public LauncherUpdater(LauncherSetting settings) : this(settings, new LauncherDownloader()) { }

        public LauncherUpdater(LauncherSetting settings, LauncherUpdateManager updateManager)
            : this(settings, new LauncherDownloader(updateManager.HttpClient))
        {
            _manager = updateManager;
        }

        internal LauncherUpdater(LauncherSetting settings, LauncherDownloader downloader)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _downloader = downloader;
        }

        public async Task<bool> HasUpdateAsync()
        {
            var remote = await GetRemoteManifestAsync();
            if (remote == null) return false;
            var local = _downloader.LoadLocalManifest(_settings.ManifestFile);
            return HasUpdate(local, remote);
        }

        public bool HasUpdate(Manifest? local, Manifest? remote)
            => _downloader.Compare(remote, local).Count > 0;

        public bool HasUpdate(Manifest? local, Manifest? remote, out List<Manifest.FileEntry>? diff)
        {
            diff = _downloader.Compare(remote, local);
            return diff.Count > 0;
        }

        public List<Manifest.FileEntry> GetDiff(Manifest? local, Manifest? remote)
            => _downloader.Compare(remote, local);

        public async Task<Manifest?> GetRemoteManifestAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (_manager != null && !(await _manager.IsLoggedIn()).isLoggedIn)
                throw new InvalidOperationException("请先登录。");

            return await _downloader.LoadRemoteManifestAsync(_settings.API, _settings.RemotePath, token: token);
        }

        public Task UpdateAsync(IProgress<double>? progress = null, Action<string>? callBack = null,
            CancellationToken token = default)
            => UpdateInternalAsync(false, progress, callBack, token);

        public Task UpdateAllAsync(IProgress<double>? progress = null, Action<string>? callBack = null,
            CancellationToken token = default)
            => UpdateInternalAsync(true, progress, callBack, token);

        private async Task UpdateInternalAsync(bool repair, IProgress<double>? progress,
            Action<string>? callBack, CancellationToken token)
        {
            var remote = await GetRemoteManifestAsync(token)
                ?? throw new InvalidDataException("未获取到远程清单，请检查项目是否已发布。");
            var local = repair ? null : _downloader.LoadLocalManifest(_settings.ManifestFile);
            var diff = GetDiff(local, remote);

            // 下载器的完成信号只覆盖文件传输，更新成功还需要保存清单。
            void ReportFile(string message)
            {
                if (message != "c") callBack?.Invoke(message);
            }

            if (diff.Count > 0)
            {
                if (_settings.UseCdn)
                    await _downloader.DownloadFilesFromStaticAsync(_settings.ServerBaseUrl, _settings.RemotePath,
                        _settings.LocalPath, diff, progress, ReportFile, token);
                else
                    await _downloader.DownloadFilesAsync(_settings.API, _settings.RemotePath,
                        _settings.LocalPath, diff, progress, ReportFile, token);
            }

            token.ThrowIfCancellationRequested();
            if (local == null || string.CompareOrdinal(remote.Version, local.Version) > 0)
                SaveManifest(remote);
            if (diff.Count == 0) progress?.Report(100);
            callBack?.Invoke("c");
        }

        private void SaveManifest(Manifest manifest)
        {
            var path = _settings.ManifestFile;
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, Path.GetRandomFileName() + ".tmp");
            try
            {
                using (var writer = new StreamWriter(temp, false, Encoding.UTF8))
                    new JsonSerializer { Formatting = Formatting.Indented }.Serialize(writer, manifest);
                LauncherDownloader.MoveToTargetFile(temp, path);
            }
            finally
            {
                File.Delete(temp);
            }
        }

        public void Dispose() => _downloader.Dispose();
    }
}
