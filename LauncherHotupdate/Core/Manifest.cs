using System;
using System.Collections.Generic;
using System.Globalization;

namespace LauncherHotupdate.Core
{
    public class Manifest
    {
        public string Version { get; set; } = string.Empty;
        public string? MinimumVersion { get; set; }
        public int RolloutPercent { get; set; } = 100;
        public string? StableVersion { get; set; }
        [Newtonsoft.Json.JsonIgnore]
        public bool SupportsRollout { get; internal set; }
        [Newtonsoft.Json.JsonIgnore]
        public bool RolloutActive { get; internal set; }
        [Newtonsoft.Json.JsonIgnore]
        public bool Stable { get; internal set; }
        internal bool NeedsStableRestore(Manifest? installed) => Stable &&
            (installed == null || string.CompareOrdinal(installed.Version, Version) > 0);
        [Newtonsoft.Json.JsonIgnore]
        public DateTime? OfflineUntilUtc { get; internal set; }
        public bool RequiresUpdate(string? installedVersion) => MinimumVersion != null &&
            (!TryParseVersion(installedVersion ?? "", out _) || string.CompareOrdinal(installedVersion, MinimumVersion) < 0);
        [Newtonsoft.Json.JsonIgnore]
        public bool? PublishedFree { get; internal set; }
        public List<FileEntry> Files { get; set; } = new List<FileEntry>();

        internal static bool TryParseVersion(string version, out DateTime parsed)
            => DateTime.TryParseExact(version, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed);

        public bool IsUsable()
            => TryParseVersion(Version, out _) && (MinimumVersion == null ||
               (TryParseVersion(MinimumVersion, out _) && string.CompareOrdinal(MinimumVersion, Version) <= 0)) &&
               Files != null && Files.Count > 0 &&
               Files.TrueForAll(file => file != null && LauncherSetting.IsRelativePath(file.Path?.Replace('\\', '/') ?? "") &&
                   !LauncherDownloader.IsPartialPath(file.Path!) &&
                   !string.Equals(file.Path, LauncherSetting.PendingName, StringComparison.OrdinalIgnoreCase) &&
                   file.Size >= 0 && file.Hash?.Length == 64 && IsDigest(file.Hash));

        private static bool IsDigest(string hash)
        {
            foreach (var c in hash)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        public class FileEntry
        {
            public string Path { get; set; } = string.Empty;
            public long Size { get; set; }
            public string Hash { get; set; } = string.Empty;
        }
        public List<FileEntry> GetDifferenceFile(Manifest? other)
        {
            if (other == null)
            {
                return new List<FileEntry>(Files);
            }
            var diff = new List<FileEntry>();
            var existing = new HashSet<(string Path, string Hash)>(other.Files.Count);
            foreach (var file in other.Files)
            {
                existing.Add((file.Path, file.Hash));
            }
            foreach (var file in Files)
            {
                if (!existing.Contains((file.Path, file.Hash)))
                {
                    diff.Add(file);
                }
            }
            return diff;
        }
        public List<string> GetDifferenceFilePath(Manifest? other)
        {
            return GetDifferenceFile(other).ConvertAll(x => x.Path);
        }
    }
}
