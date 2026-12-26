using LauncherHotupdate.Core;
using Xunit;

namespace LauncherHotupdate.Tests;

public class ManifestTests
{
    [Fact]
    public void CompareKeepsRemoteOrderAndMatchesBothPathAndHash()
    {
        using var downloader = new LauncherDownloader();
        var local = new Manifest
        {
            Version = "20260101-100000",
            Files = [Entry("same", "1"), Entry("changed", "2"), Entry("removed", "3")]
        };
        var remote = new Manifest
        {
            Version = "20260101-100001",
            Files = [Entry("added", "2"), Entry("same", "1"), Entry("changed", "1"), Entry("Same", "1")]
        };

        var diff = downloader.Compare(remote, local);
        Assert.Equal(new[] { "added", "changed", "Same" }, diff.Select(file => file.Path));
        Assert.Equal(remote.Files, downloader.Compare(remote, null));
        Assert.Empty(downloader.Compare(null, local));
        Assert.Empty(downloader.Compare(local, remote));
        remote.Version = local.Version;
        Assert.Empty(downloader.Compare(remote, local));
        remote.Version = "invalid";
        Assert.Throws<FormatException>(() => downloader.Compare(remote, local));
    }

    [Fact]
    public void RegenerationExcludesOnlyItsOwnOutputFile()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var sub = root.CreateSubdirectory("data");
            var input = Path.Combine(sub.FullName, "manifest.json");
            var output = Path.Combine(root.FullName, "manifest.json");
            File.WriteAllText(input, "abc");
            var first = ManifestGenerator.GenerateManifest(root.FullName, output);
            var second = ManifestGenerator.GenerateManifest(root.FullName, output);

            var file = Assert.Single(second.Files);
            Assert.Equal("data/manifest.json", file.Path);
            Assert.Equal(3, file.Size);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abc"u8)), file.Hash);
            Assert.Empty(second.GetDifferenceFile(first));
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static Manifest.FileEntry Entry(string path, string hash) => new() { Path = path, Hash = hash };
}
