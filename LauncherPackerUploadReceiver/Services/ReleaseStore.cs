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

    public async Task<string?> ResolveAsync(string relative, CancellationToken token)
    {
        if (!File.Exists(Current)) return null;
        var info = new FileInfo(Current);
        var key = (Current, info.LastWriteTimeUtc, info.Length);
        if (cache == null || !cache.TryGetValue(key, out Dictionary<string, string>? index) || index == null)
        {
            var manifest = Parse(await ReadAsync(token));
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

    public async Task PublishAsync(Manifest manifest, Func<Task> register, CancellationToken token)
    {
        Directory.CreateDirectory(_history);
        using var gate = File.Open(Path.Combine(_history, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var old = File.Exists(Current) ? Parse(await ReadAsync(token)) : null;
        if (old != null && string.CompareOrdinal(manifest.Version, old.Version) <= 0)
            throw new InvalidDataException("新版本必须晚于当前线上版本，请重新生成清单。");
        await VerifyAsync(manifest, old, token);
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
