using LauncherHotupdate.Core;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json;
using System.Security.Cryptography;

namespace LauncherPackerUploadReceiver.Services;

// 一个项目的内容按摘要存放。只有替换根清单时才切换线上版本。
internal sealed class ReleaseStore(string root, IMemoryCache? cache)
{
    private readonly string _objects = Path.Combine(root, ".nh-releases", "objects");
    private readonly string _history = Path.Combine(root, ".nh-releases", "versions");
    public string Current => Path.Combine(root, "manifest.json");
    private string ListingPath => Path.Combine(root, ".nh-releases", "listing.json");

    public async Task<Launcher.Shared.ProjectListing?> ListingAsync(CancellationToken token)
    {
        if (!File.Exists(ListingPath)) return null;
        try
        {
            using var stream = new FileStream(ListingPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return JsonConvert.DeserializeObject<Launcher.Shared.ProjectListing>(await reader.ReadToEndAsync(token));
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    public async Task SaveListingAsync(Launcher.Shared.ProjectListing listing, CancellationToken token)
    {
        var dir = Path.GetDirectoryName(ListingPath)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(temp, JsonConvert.SerializeObject(listing), token);
            File.Move(temp, ListingPath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
    private string Blob(string hash) => Path.Combine(_objects, hash.ToUpperInvariant());

    public async Task StageAsync(Stream source, CancellationToken token)
    {
        Directory.CreateDirectory(_objects);
        var temp = Path.Combine(_objects, Path.GetRandomFileName());
        try
        {
            string hash;
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[65536];
                int read;
                while ((read = await source.ReadAsync(buffer, token)) != 0)
                {
                    digest.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                }
                hash = Convert.ToHexString(digest.GetHashAndReset());
            }
            var target = Blob(hash);
            try { File.Move(temp, target); }
            catch (IOException) when (File.Exists(target) && new FileInfo(target).Length == new FileInfo(temp).Length) { }
        }
        finally { File.Delete(temp); }
    }

    public static Manifest Parse(string json)
    {
        var manifest = JsonConvert.DeserializeObject<Manifest>(json);
        manifest?.Files?.RemoveAll(f => string.Equals(f?.Path, "manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifest?.IsUsable() != true) throw new InvalidDataException("版本或文件信息无效。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Files)
        {
            entry.Path = entry.Path.Replace('\\', '/');
            if (!seen.Add(entry.Path) ||
                entry.Path.StartsWith(".nh-releases/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"文件名重复或与保留目录冲突：{entry.Path}");
        }
        return manifest;
    }

    public async Task<string> ReadAsync(CancellationToken token)
    {
        using var reader = new StreamReader(new FileStream(Current, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 65536, true));
        return await reader.ReadToEndAsync(token);
    }

    private static bool IsVersion(string? value) => DateTime.TryParseExact(value, "yyyyMMdd-HHmmss",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);

    public string[] ArchivedVersions() => !Directory.Exists(_history) ? [] :
        Directory.EnumerateFiles(_history, "*.json").Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(IsVersion).OrderDescending(StringComparer.Ordinal).ToArray();

    public async Task<string> RollbackAsync(string? version, string? expected, CancellationToken token)
    {
        if (!IsVersion(version) || !IsVersion(expected)) throw new InvalidDataException("请选择历史版本。");
        var history = Path.Combine(_history, version + ".json");
        if (!File.Exists(history)) throw new InvalidDataException("历史版本不存在。");
        var saved = Parse(await File.ReadAllTextAsync(history, token));
        if (saved.Version != version) throw new InvalidDataException("历史清单与版本不符。");
        await PublishAsync(saved, () => Task.CompletedTask, token, expected);
        return saved.Version;
    }

    public async Task<string?> ResolveAsync(string relative, string? version, CancellationToken token)
    {
        if (!File.Exists(Current)) return null;
        if (version != null && !IsVersion(version)) return null;
        var archive = Path.Combine(_history, version + ".json");
        var indexPath = version != null && File.Exists(archive) ? archive : Current;
        var info = new FileInfo(indexPath);
        var key = (indexPath, version, info.LastWriteTimeUtc, info.Length);
        if (cache == null || !cache.TryGetValue(key, out Dictionary<string, string>? index) || index == null)
        {
            var manifest = Parse(indexPath == Current ? await ReadAsync(token) : await File.ReadAllTextAsync(indexPath, token));
            if (version != null && version != manifest.Version)
            {
                // 读取清单期间恰好发生切换，旧版已移入历史记录。
                if (!File.Exists(archive)) return null;
                manifest = Parse(await File.ReadAllTextAsync(archive, token));
                if (version != manifest.Version) return null;
            }
            index = manifest.Files.ToDictionary(f => f.Path, f => f.Hash, StringComparer.OrdinalIgnoreCase);
            cache?.Set(key, index, TimeSpan.FromMinutes(2));
        }
        if (!index.TryGetValue(relative, out var hash)) return null;
        var blob = Blob(hash);
        return File.Exists(blob) ? blob : Path.Combine(root, relative);
    }

    // 旧版本直接存放文件，首次增量发布只导入本次仍需引用的内容。
    private async Task VerifyAsync(Manifest manifest, Manifest? previous, CancellationToken token)
    {
        var legacy = previous?.Files.ToDictionary(f => f.Path, f => f.Hash, StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            var blob = Blob(file.Hash);
            if (!File.Exists(blob) && legacy != null && legacy.TryGetValue(file.Path, out var oldHash)
                && oldHash.Equals(file.Hash, StringComparison.OrdinalIgnoreCase))
            {
                var oldPath = Path.Combine(root, file.Path);
                if (File.Exists(oldPath))
                {
                    await using var source = File.OpenRead(oldPath);
                    await StageAsync(source, token);
                }
            }
            if (!File.Exists(blob) || new FileInfo(blob).Length != file.Size)
                throw new InvalidDataException($"文件未上传或校验不通过：{file.Path}");
        }
    }

    public async Task<Manifest> EditCurrentAsync(string? expected, Action<Manifest> edit, CancellationToken token)
    {
        Directory.CreateDirectory(_history);
        using var gate = File.Open(Path.Combine(_history, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Parse(await ReadAsync(token));
        if (current.Version != expected) throw new InvalidDataException("当前版本已变化，请刷新后重试。");
        edit(current);
        var temp = Path.Combine(_history, Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(temp, JsonConvert.SerializeObject(current), token);
            File.Move(temp, Current, overwrite: true);
            return current;
        }
        finally { File.Delete(temp); }
    }

    public async Task PublishAsync(Manifest manifest, Func<Task> register, CancellationToken token,
        string? rollbackFrom = null, bool required = false)
    {
        Directory.CreateDirectory(_history);
        using var gate = File.Open(Path.Combine(_history, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var old = File.Exists(Current) ? Parse(await ReadAsync(token)) : null;
        if (rollbackFrom != null)
        {
            if (old?.Version != rollbackFrom) throw new InvalidDataException("当前版本已变化，请重新加载版本列表。");
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var previous = DateTime.ParseExact(rollbackFrom, "yyyyMMdd-HHmmss", culture);
            manifest.Version = previous.AddSeconds(1).ToString("yyyyMMdd-HHmmss", culture);
        }
        if (old != null && string.CompareOrdinal(manifest.Version, old.Version) <= 0)
            throw new InvalidDataException("新版本必须晚于当前线上版本，请重新生成清单。");
        // 可选更新沿用上次的最低版本，不能通过跳过一次强制更新绕过它。
        manifest.MinimumVersion = required ? manifest.Version : old?.MinimumVersion;
        await VerifyAsync(manifest, rollbackFrom == null ? old : manifest, token);
        var json = JsonConvert.SerializeObject(manifest);
        var next = Path.Combine(_history, Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(next, json, token);
            if (old != null)
                await File.WriteAllTextAsync(Path.Combine(_history, old.Version + ".json"), JsonConvert.SerializeObject(old), token);
            token.ThrowIfCancellationRequested();
            await register();
            File.Move(next, Current, overwrite: true);
        }
        finally { File.Delete(next); }
    }
}
