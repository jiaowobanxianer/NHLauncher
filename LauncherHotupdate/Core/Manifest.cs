using System;
using System.Collections.Generic;

namespace LauncherHotupdate.Core
{
    public class Manifest
    {
        public string Version { get; set; } = string.Empty;
        public List<FileEntry> Files { get; set; } = new List<FileEntry>();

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
