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
        public enum UpdateRequirement { None, Optional, Required, RestoreStable }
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
            => await CheckUpdateAsync().ConfigureAwait(false) != UpdateRequirement.None;

        public async Task<UpdateRequirement> CheckUpdateAsync(CancellationToken token = default)
        {
            var remote = await GetRemoteManifestAsync(token).ConfigureAwait(false);
            var local = LoadInstalledManifest(_settings.ManifestFile);
            if (remote.NeedsStableRestore(local)) return UpdateRequirement.RestoreStable;
            if (remote.RequiresUpdate(local?.Version)) return UpdateRequirement.Required;
            return HasUpdate(local, remote) ? UpdateRequirement.Optional : UpdateRequirement.None;
        }

        public Manifest? LoadInstalledManifest(string path)
        {
            // 本地清单只是索引。失效时按远程清单逐个校验，保留内容正确的文件。
            try
            {
                var local = _downloader.LoadLocalManifest(path);
                return local?.IsUsable() == true ? local : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public bool HasUpdate(Manifest? local, Manifest? remote)
            => HasUpdate(local, remote, out _);

        public bool HasUpdate(Manifest? local, Manifest? remote, out List<Manifest.FileEntry>? diff)
        {
            diff = GetDiff(local, remote);
            return diff.Count > 0 || remote?.RequiresUpdate(local?.Version) == true || (remote != null && local != null &&
                string.CompareOrdinal(remote.Version, local.Version) > 0 && remote.Files.Count < local.Files.Count);
        }

        public List<Manifest.FileEntry> GetDiff(Manifest? local, Manifest? remote)
            => _downloader.Compare(remote, remote?.NeedsStableRestore(local) == true ? null : local);

        public async Task<Manifest> GetRemoteManifestAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (_manager != null)
            {
                var session = await _manager.GetSessionAsync(token).ConfigureAwait(false);
                if (session.state == LauncherUpdateManager.SessionState.Unreachable)
                    throw new System.Net.Http.HttpRequestException("暂时无法连接登录服务。");
                if (session.state != LauncherUpdateManager.SessionState.Online)
                    throw new InvalidOperationException("请先登录。");
            }
            Manifest? remote;
            try
            {
                remote = await _downloader.LoadRemoteManifestAsync(_settings.API, _settings.RemotePath, token: token)
                    .ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                _manager?.RememberOfflineAccess(_settings, null);
                throw;
            }
            _manager?.RememberOfflineAccess(_settings, remote?.IsUsable() == true ? remote : null);
            if (remote == null) throw new InvalidDataException("未获取到远程清单，请检查项目是否已发布。");
            if (!remote.IsUsable()) throw new InvalidDataException("远程清单缺少有效的版本或文件信息。");
            return remote;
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
            var remote = await GetRemoteManifestAsync(token).ConfigureAwait(false);
            var local = LoadInstalledManifest(_settings.ManifestFile);
            var verifyAll = repair || _settings.InstallationPending || remote.NeedsStableRestore(local);
            var transfersBefore = _downloader.Transfers;
            var diff = GetDiff(verifyAll ? null : local, remote);
            var install = verifyAll || local == null || string.CompareOrdinal(remote.Version, local.Version) > 0;
            var marker = Path.Combine(_settings.LocalPath, LauncherSetting.PendingName);
            if (install)
            {
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(_settings.LocalPath);
                if (!File.Exists(marker)) File.WriteAllText(marker, remote.Version);
            }

            // 下载器的完成信号只覆盖文件传输，更新成功还需要保存清单。
            void ReportFile(string message)
            {
                if (message != "c") callBack?.Invoke(message);
            }

            if (diff.Count > 0)
            {
                // 同一路径的静态文件只能表示一个版本，灰度期间统一按 API 指定版本读取。
                if (_settings.UseCdn && !remote.RolloutActive)
                    await _downloader.DownloadFilesFromStaticAsync(_settings.ServerBaseUrl, _settings.RemotePath,
                        _settings.LocalPath, diff, progress, ReportFile, token);
                else
                    await _downloader.DownloadFilesAsync(_settings.API, _settings.RemotePath,
                        _settings.LocalPath, diff, progress, ReportFile, token, remote.Version);
            }

            token.ThrowIfCancellationRequested();
            if (install)
            {
                if (local != null) RemoveObsoleteFiles(local, remote, token);
                await SaveManifestAsync(remote, token).ConfigureAwait(false);
                File.Delete(marker);
                if (_manager != null && _downloader.Transfers > transfersBefore)
                    _ = _manager.ReportActivityAsync(_settings, "download");
            }
            if (diff.Count == 0) progress?.Report(100);
            callBack?.Invoke("c");
        }

        public int Uninstall()
        {
            var path = _settings.ManifestFile;
            if (!File.Exists(path) || IsLinked(path))
                throw new InvalidDataException("找不到独立的安装清单，已保留全部文件。");
            var local = LoadInstalledManifest(path)
                ?? throw new InvalidDataException("安装清单无效，已保留全部文件。");

            // 中途遇到文件占用或退出时，保留清单供重试，禁止启动不完整的安装。
            var marker = Path.Combine(_settings.LocalPath, LauncherSetting.PendingName);
            if (!File.Exists(marker))
            {
                using var pending = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
            }
            else if (IsLinked(marker))
                throw new InvalidDataException("安装状态文件指向其他位置，已取消卸载。");

            var removed = RemoveObsoleteFiles(local, new Manifest(), CancellationToken.None);
            File.Delete(path);
            // 用户修改过的主程序会保留，下次启动前必须重新完成安装。
            if (!File.Exists(Path.Combine(_settings.LocalPath, _settings.AppName))) File.Delete(marker);
            return removed;
        }

        private int RemoveObsoleteFiles(Manifest local, Manifest remote, CancellationToken token)
        {
            var removed = 0;
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in remote.Files) keep.Add(file.Path.Replace('\\', '/'));
            foreach (var file in local.Files)
            {
                token.ThrowIfCancellationRequested();
                var relative = file.Path.Replace('\\', '/');
                if (keep.Contains(relative) || relative.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                var path = Path.Combine(_settings.LocalPath, relative);
                if (!File.Exists(path) || new FileInfo(path).Length != file.Size) continue;
                // 只清理清单管理的原文件。存档、用户修改和链接指向的内容均保留。
                if (IsLinked(path) || !string.Equals(ManifestGenerator.ComputeHash(path), file.Hash, StringComparison.OrdinalIgnoreCase))
                    continue;
                token.ThrowIfCancellationRequested();
                File.Delete(path);
                removed++;
            }
            return removed;
        }

        private static bool IsLinked(string path)
        {
            for (FileSystemInfo? entry = new FileInfo(path); entry != null; entry =
                entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            }
            return false;
        }

        public void StartLauncherInstall(Action<string> startUpdater)
        {
            var manifest = LoadInstalledManifest(_settings.ManifestFile)
                ?? throw new InvalidDataException("暂存的启动器清单无效。");
            LauncherInstall.Start(_settings.LocalPath, manifest, startUpdater);
        }

        private async Task SaveManifestAsync(Manifest manifest, CancellationToken token)
        {
            var path = _settings.ManifestFile;
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, Path.GetRandomFileName() + ".tmp");
            try
            {
                using (var writer = new StreamWriter(temp, false, Encoding.UTF8))
                    new JsonSerializer { Formatting = Formatting.Indented }.Serialize(writer, manifest);
                await LauncherDownloader.MoveToTargetFileAsync(temp, path, token).ConfigureAwait(false);
            }
            finally
            {
                File.Delete(temp);
            }
        }

        public void Dispose() => _downloader.Dispose();
    }
}
