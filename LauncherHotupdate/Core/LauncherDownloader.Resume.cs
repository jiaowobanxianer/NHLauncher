using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherHotupdate.Core
{
    public partial class LauncherDownloader
    {
        private const string PartialFolder = ".nhlauncher.parts";
        internal static bool IsPartialPath(string relative) =>
            relative.Replace('\\', '/').Split('/')[0].TrimEnd(' ', '.').Equals(PartialFolder, StringComparison.OrdinalIgnoreCase);

        private static string GetPartPath(string root, Manifest.FileEntry file)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, PartialFolder));
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("下载缓存目录不能指向链接。");
            using var hash = SHA256.Create();
            var key = FormattableString.Invariant($"{file.Path}\n{file.Size}\n{file.Hash}");
            var name = ManifestGenerator.FormatHash(hash.ComputeHash(Encoding.UTF8.GetBytes(key)));
            var path = Path.Combine(directory.FullName, name + ".part");
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("下载缓存文件不能指向链接。");
            return path;
        }

        private static async Task<bool> DownloadFileAsync(string root, string target, Manifest.FileEntry file,
            byte[] buffer, Action<long> advance,
            Func<Manifest.FileEntry, long, CancellationToken, Task<HttpResponseMessage>> request, CancellationToken token)
        {
            var part = GetPartPath(root, file);
            long reported = 0;
            void Report(long total)
            {
                if (total <= reported) return;
                advance(total - reported);
                reported = total;
            }

            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var info = new FileInfo(part);
                long offset = info.Exists ? info.Length : 0;
                if (info.Exists && offset >= file.Size)
                {
                    if (ShouldSkipFile(part, file, buffer, token))
                    {
                        await MoveToTargetFileAsync(part, target, token);
                        Report(file.Size);
                        return false;
                    }
                    File.Delete(part);
                    offset = 0;
                }

                using var response = await request(file, offset, token);
                if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && attempt == 0)
                {
                    File.Delete(part);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                try
                {
                    var range = response.Content.Headers.ContentRange;
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        if (range == null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) || range.From != offset || range.To != file.Size - 1 || range.Length != file.Size)
                            throw new InvalidDataException("分段响应与请求的文件范围不一致。");
                    }
                    else if (response.StatusCode == HttpStatusCode.OK)
                    {
                        // 旧版服务和部分静态站点忽略偏移，完整响应必须从头写入。
                        offset = 0;
                    }
                    else throw new InvalidDataException("下载服务没有返回文件内容。");

                    if (response.Content.Headers.ContentLength is long length && length != file.Size - offset)
                        throw new InvalidDataException($"下载文件长度不匹配：{file.Path}");
                    await AppendAndVerifyAsync(response, part, offset, file, buffer, Report, token);
                }
                catch (InvalidDataException)
                {
                    File.Delete(part);
                    // 缓存前缀损坏或服务端返回了错误的分段时，只重新完整下载一次。
                    if (offset > 0 && attempt == 0) continue;
                    throw;
                }
                await MoveToTargetFileAsync(part, target, token);
                return true;
            }
        }

        private static async Task AppendAndVerifyAsync(HttpResponseMessage response, string part, long offset,
            Manifest.FileEntry file, byte[] buffer, Action<long> report, CancellationToken token)
        {
            using var source = await response.Content.ReadAsStreamAsync();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (offset == 0) File.Delete(part);
            await using var output = new FileStream(part, offset == 0 ? FileMode.CreateNew : FileMode.Open,
                FileAccess.ReadWrite, FileShare.None, 4096, true);
            if (output.Length != offset) throw new IOException("缓存长度已变化，请重试。");
            int count;
            while ((count = await output.ReadAsync(buffer.AsMemory(0, BufferSize), token)) > 0)
                hash.AppendData(buffer, 0, count);
            report(offset);
            long size = offset;
            while ((count = await source.ReadAsync(buffer.AsMemory(0, BufferSize), token)) > 0)
            {
                size += count;
                if (size > file.Size) throw new InvalidDataException($"下载文件超过清单大小：{file.Path}");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                report(size);
            }
            token.ThrowIfCancellationRequested();
            if (size < file.Size) throw new EndOfStreamException($"下载文件传输中断：{file.Path}");
            if (!string.Equals(ManifestGenerator.FormatHash(hash.GetHashAndReset()), file.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"下载文件大小或 SHA-256 校验失败：{file.Path}");
        }
    }
}
