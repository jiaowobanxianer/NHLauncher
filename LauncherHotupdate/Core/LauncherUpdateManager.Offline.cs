using Launcher.Shared;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LauncherHotupdate.Core
{
    public partial class LauncherUpdateManager
    {
        private readonly object _offlineLock = new object();
        private string OfflinePath => Path.Combine(Path.GetDirectoryName(_authFilePath)!, "offline.dat");

        private sealed class Permit
        {
            public string Endpoint = "";
            public string Account = "";
            public string Path = "";
            public string Program = "";
            public string? MinimumVersion;
            public string Version = "";
            public DateTime StartUtc;
            public DateTime EndUtc;
        }

        private void ClearOfflineAccess()
        {
            lock (_offlineLock)
            {
                try { File.Delete(OfflinePath); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }

        // 仅在 Windows 当前系统用户、当前登录会话内复用。不支持系统保护时只允许在线校验。
        private void WithPermits(Func<AuthData, Dictionary<int, Permit>, bool> change)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            lock (_offlineLock)
            {
                var auth = LoadAuthData();
                if (auth == null || string.IsNullOrEmpty(auth.Token)) return;
                var temp = OfflinePath + "." + Path.GetRandomFileName();
                try
                {
                    var session = Encoding.UTF8.GetBytes(auth.Token);
                    var permits = new Dictionary<int, Permit>();
                    if (File.Exists(OfflinePath))
                    {
                        try
                        {
                            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(OfflinePath), session, DataProtectionScope.CurrentUser);
                            permits = JsonConvert.DeserializeObject<Dictionary<int, Permit>>(Encoding.UTF8.GetString(bytes)) ?? permits;
                        }
                        catch (Exception ex) when (ex is CryptographicException || ex is JsonException)
                        {
                            ClearOfflineAccess();
                        }
                    }
                    if (!change(auth, permits)) return;
                    if (permits.Count == 0) { ClearOfflineAccess(); return; }
                    var payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(permits));
                    File.WriteAllBytes(temp, ProtectedData.Protect(payload, session, DataProtectionScope.CurrentUser));
                    if (File.Exists(OfflinePath)) File.Replace(temp, OfflinePath, null);
                    else File.Move(temp, OfflinePath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                    ex is CryptographicException || ex is PlatformNotSupportedException)
                {
                    ClearOfflineAccess();
                }
                finally
                {
                    try { File.Delete(temp); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                }
            }
        }

        internal void RememberOfflineAccess(LauncherSetting setting, Manifest? remote)
        {
            if (!(setting.CatalogId is int id) || id <= 0 || setting.API != Endpoint) return;
            WithPermits((auth, permits) =>
            {
                if (auth.UserName != setting.CatalogAccount) return false;
                var now = DateTime.UtcNow;
                if (!(remote?.OfflineUntilUtc is DateTime end) || end <= now || end > now.AddDays(7))
                    return permits.Remove(id);
                permits[id] = new Permit
                {
                    Account = auth.UserName, Endpoint = Endpoint, Path = setting.RemotePath,
                    Program = setting.AppName, StartUtc = now, EndUtc = end,
                    MinimumVersion = remote.MinimumVersion, Version = remote.Version
                };
                return true;
            });
        }

        private void PruneOfflineAccess(List<Project> projects)
        {
            if (!File.Exists(OfflinePath)) return;
            WithPermits((auth, permits) =>
            {
                var removed = permits.Where(pair => !projects.Any(p => p != null && p.Id == pair.Key &&
                    p.TargetPath == pair.Value.Path && p.Listing?.OfflineHours > 0 &&
                    pair.Value.EndUtc <= pair.Value.StartUtc.AddHours(p.Listing.OfflineHours)))
                    .Select(pair => pair.Key).ToArray();
                foreach (var key in removed) permits.Remove(key);
                return removed.Length > 0;
            });
        }

        public DateTime? OfflineExpiry(LauncherSetting setting)
        {
            if (!(setting.CatalogId is int id) || setting.API != Endpoint || !File.Exists(OfflinePath) ||
                !setting.TryGetLocalPath(out var folder) || setting.InstallationPending) return null;
            DateTime? expiry = null;
            WithPermits((auth, permits) =>
            {
                var now = DateTime.UtcNow;
                if (!permits.TryGetValue(id, out var p) || auth.UserName != p.Account || p.Account != setting.CatalogAccount ||
                    p.Endpoint != Endpoint || p.Path != setting.RemotePath || p.Program != setting.AppName ||
                    now < p.StartUtc || now >= p.EndUtc || !File.Exists(Path.Combine(folder, setting.AppName))) return false;
                using var updater = new LauncherUpdater(setting, this);
                var installed = updater.LoadInstalledManifest(setting.ManifestFile);
                if (installed != null && string.CompareOrdinal(installed.Version, p.Version) <= 0 &&
                    (p.MinimumVersion == null || string.CompareOrdinal(installed.Version, p.MinimumVersion) >= 0))
                    expiry = p.EndUtc;
                return false;
            });
            return expiry;
        }
    }
}
