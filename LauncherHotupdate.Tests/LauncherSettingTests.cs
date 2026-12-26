using LauncherHotupdate.Core;
using Xunit;

namespace LauncherHotupdate.Tests;

public class LauncherSettingTests
{
    [Theory]
    [InlineData("Game/Win")]
    [InlineData(@"Game\Win\")]
    public void ProjectFilesAreRelativeToTheLauncherDirectory(string remotePath)
    {
        var setting = LauncherSetting.CreateInstance();
        setting.RemotePath = remotePath;
        var folder = Path.Combine(AppContext.BaseDirectory, "Games", "Game", "Win");
        Assert.Equal(folder, setting.LocalPath);
        Assert.Equal(Path.Combine(folder, "manifest.json"), setting.ManifestFile);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("Game/..")]
    [InlineData("/root")]
    [InlineData(@"C:\Games")]
    public void InvalidProjectPathsCannotSelectTheWholeGamesFolderOrAnExternalDirectory(string remotePath)
    {
        var setting = LauncherSetting.CreateInstance();
        setting.RemotePath = remotePath;
        Assert.False(setting.TryGetLocalPath(out _));
        Assert.Throws<InvalidOperationException>(() => setting.LocalPath);
    }
}
