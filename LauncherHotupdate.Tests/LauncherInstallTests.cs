using LauncherHotupdate.Core;
using Xunit;

namespace LauncherHotupdate.Tests;

public class LauncherInstallTests : IDisposable
{
    private readonly DirectoryInfo _stage = Directory.CreateTempSubdirectory();

    [Fact]
    public void OnlyCurrentApplicationFilesAreHandedToTheBundledUpdater()
    {
        var manifest = Stage("App.exe", "data/setting.json", "GameSettings.dll",
            "Setting.JSON", "gAMES/demo/user.save", "NHLauncher.Updater.exe", "update_error.log");
        File.WriteAllText(Path.Combine(_stage.FullName, "stale.dll"), "stale");
        string? install = null;
        LauncherInstall.Start(_stage.FullName, manifest, path => install = path);

        Assert.NotNull(install);
        var files = Directory.EnumerateFiles(install, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(install, path).Replace('\\', '/')).Order(StringComparer.Ordinal);
        Assert.Equal(new[] { "App.exe", "GameSettings.dll", "data/setting.json", "manifest.json" }, files);
        Assert.True(File.Exists(Path.Combine(_stage.FullName, "stale.dll")));
        Assert.True(File.Exists(Path.Combine(_stage.FullName, "Setting.JSON")));
    }

    [Fact]
    public void FailureToLaunchReturnsAllFilesAndAllowsRetry()
    {
        var manifest = Stage("App.exe", "data/sub/content.bin");
        Assert.Throws<InvalidOperationException>(() =>
            LauncherInstall.Start(_stage.FullName, manifest, _ => throw new InvalidOperationException()));
        Assert.Empty(_stage.GetDirectories(".install-*"));
        Assert.Equal("App.exe", File.ReadAllText(Path.Combine(_stage.FullName, "App.exe")));
        Assert.True(File.Exists(Path.Combine(_stage.FullName, "manifest.json")));
        LauncherInstall.Start(_stage.FullName, manifest,
            path => Assert.True(File.Exists(Path.Combine(path, "data/sub/content.bin"))));
    }

    [Theory]
    [InlineData("missing.bin", typeof(FileNotFoundException))]
    [InlineData("../outside.bin", typeof(InvalidDataException))]
    public void IncompletePackageNeverStartsAndEarlierMovesAreReverted(string path, Type expected)
    {
        var manifest = Stage("data/keep.dat");
        manifest.Files.Add(new Manifest.FileEntry { Path = path });
        bool started = false;
        Assert.Throws(expected, () => LauncherInstall.Start(_stage.FullName, manifest, _ => started = true));
        Assert.False(started);
        Assert.True(File.Exists(Path.Combine(_stage.FullName, "data/keep.dat")));
        Assert.Empty(_stage.GetDirectories(".install-*"));
    }

    private Manifest Stage(params string[] names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(_stage.FullName, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }
        return ManifestGenerator.GenerateManifest(_stage.FullName, Path.Combine(_stage.FullName, "manifest.json"));
    }

    public void Dispose() => _stage.Delete(true);
}
