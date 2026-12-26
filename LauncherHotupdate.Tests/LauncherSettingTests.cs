using LauncherHotupdate.Core;
using Xunit;

namespace LauncherHotupdate.Tests;

public class LauncherSettingTests
{
    [Fact]
    public void EditingACopyPreservesTheOriginalAndTheAppNameMode()
    {
        var original = LauncherSetting.CreateInstance();
        original.ProjectId = "Original";
        original.RemotePath = "Original/Win";
        var draft = original.Copy();
        draft.ProjectId = "Edited";
        draft.RemotePath = "Edited/Win";

        Assert.Equal("Original/Win", original.RemotePath);
        Assert.Equal("Original.exe", original.AppName);
        Assert.Equal("Edited.exe", draft.AppName);

        original.AppName = "Custom.exe";
        var custom = original.Copy();
        custom.ProjectId = "Renamed";
        Assert.Equal("Custom.exe", custom.AppName);
    }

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
