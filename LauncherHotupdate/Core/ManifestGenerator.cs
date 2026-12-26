using Newtonsoft.Json;
using System;
using System.IO;
using System.Security.Cryptography;

namespace LauncherHotupdate.Core
{
    public static class ManifestGenerator
    {
        public static Manifest GenerateManifest(string folderPath, string outputFile)
        {
            if (!Directory.Exists(folderPath))
                throw new DirectoryNotFoundException(folderPath);

            var manifest = new Manifest
            {
                Version = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)
            };

            var outputPath = Path.GetFullPath(outputFile);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var file in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(Path.GetFullPath(file), outputPath, comparison)) continue;
                var relativePath = Path.GetRelativePath(folderPath, file).Replace("\\", "/");
                if (LauncherDownloader.IsPartialPath(relativePath)) continue;

                manifest.Files.Add(new Manifest.FileEntry
                {
                    Path = relativePath,
                    Size = new FileInfo(file).Length,
                    Hash = ComputeHash(file)
                });
            }

            var json = JsonConvert.SerializeObject(manifest);

            File.WriteAllText(outputFile, json);
            return manifest;
        }

        public static string ComputeHash(string filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            return FormatHash(sha256.ComputeHash(stream));
        }

        internal static string FormatHash(byte[] hash) => BitConverter.ToString(hash).Replace("-", "");
    }
}
