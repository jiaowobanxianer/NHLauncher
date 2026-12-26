using LauncherHotupdate.Core;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;
using System.Text;

namespace LauncherPackerUploadReceiver.Services;

internal sealed partial class ReleaseStore
{
    private FileStream OpenGate() =>
        File.Open(Path.Combine(_history, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal sealed record CleanupResult(string Version, string[] Versions, int Objects, long Bytes, string Confirmation);

    private static void CheckDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("清理目录包含链接，已取消。");
    }

    public async Task<CleanupResult> CleanupAsync(int keep, bool apply, string? confirmation, CancellationToken token)
    {
        if (keep is < 1 or > 100) throw new InvalidDataException("请保留 1 到 100 个历史版本。");
        CheckDirectory(_history);
        CheckDirectory(_objects);
        if (File.GetAttributes(Current).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("当前版本清单指向链接。");
        Directory.CreateDirectory(_history);
        using var gate = OpenGate();
        var current = Parse(await ReadAsync(token));
        var cutoff = DateTime.UtcNow.AddHours(-24);
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Keep(Manifest index)
        {
            foreach (var entry in index.Files) retained.Add(entry.Hash);
        }
        Keep(current);
        var removals = new List<FileInfo>();
        var versions = new List<string>();
        var archives = ArchivedVersions();
        if (current.RolloutPercent < 100 && !archives.Contains(current.StableVersion))
            throw new InvalidDataException("灰度稳定版缺失，已取消清理。");
        for (int i = 0; i < archives.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var version = archives[i];
            var file = new FileInfo(Path.Combine(_history, version + ".json"));
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("历史清单指向链接，已取消清理。");
            var archive = Parse(await File.ReadAllTextAsync(file.FullName, token));
            if (archive.Version != version) throw new InvalidDataException("历史清单版本不匹配，已取消清理。");
            if (i < keep || version == current.StableVersion || version == current.Version ||
                file.LastWriteTimeUtc >= cutoff || cache?.TryGetValue(("active", file.FullName), out _) == true)
            {
                Keep(archive);
                continue;
            }
            versions.Add(version);
            removals.Add(file);
        }

        if (Directory.Exists(_objects))
        {
            foreach (var blob in new DirectoryInfo(_objects).EnumerateFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (blob.Name.Length != 64 || !blob.Name.All(Uri.IsHexDigit) || retained.Contains(blob.Name) ||
                    blob.LastWriteTimeUtc >= cutoff || (blob.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                removals.Add(blob);
            }
        }
        var entries = removals.Select(f => FormattableString.Invariant($"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        var snapshot = $"{root}|{current.Version}|{current.RolloutPercent}|{keep}|" + string.Join("|", entries);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot)));
        var result = new CleanupResult(current.Version, versions.ToArray(), removals.Count - versions.Count,
            removals.Sum(f => f.Length), fingerprint);
        if (!apply) return result;
        if (confirmation != fingerprint) throw new InvalidDataException("清理范围已变化，请重新预览。");

        // 先移除过期清单，再清理不再使用的对象。中断后仍可安全地重新预览。
        foreach (var file in removals)
        {
            token.ThrowIfCancellationRequested();
            if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0 ||
                cache?.TryGetValue(("active", file.FullName), out _) == true)
                throw new InvalidDataException("文件状态已变化，请重新预览。");
            File.Delete(file.FullName);
        }
        return result;
    }
}
