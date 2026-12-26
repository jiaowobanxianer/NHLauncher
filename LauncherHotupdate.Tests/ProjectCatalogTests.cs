using Launcher.Shared;
using LauncherHotupdate.Core;
using Xunit;

namespace LauncherHotupdate.Tests;

public class ProjectCatalogTests
{
    private const string Endpoint = "https://test.invalid/";
    private static Project Channel(int id, string name) =>
        new() { Id = id, ProjectName = "Game", TargetPath = "Game/" + name };

    [Fact]
    public void SameTitleCanHaveTwoChannelsWithIndependentSettings()
    {
        var win = Channel(1, "Win");
        var beta = Channel(2, "Beta");
        var list = ProjectCatalog.Merge([], [win, beta, win], "A", Endpoint);
        Assert.Equal(2, list.Count);
        Assert.NotEqual(list[0].ProjectId, list[1].ProjectId);
        Assert.All(list, item => Assert.Equal("Game.exe", item.AppName));
        list[1].AppName = "Preview.exe";
        var refreshed = ProjectCatalog.Merge(list, [Channel(2, "Preview")], "A", Endpoint);
        var item = Assert.Single(refreshed);
        Assert.Equal("Preview.exe", item.AppName);
        Assert.Equal("Game/Preview", item.RemotePath);
        var another = ProjectCatalog.Merge(list, [beta], "B", Endpoint);
        Assert.Equal("Game.exe", Assert.Single(another).AppName);
    }

    [Fact]
    public void RevocationKeepsLocalEntriesAndDoesNotAffectTheirFiles()
    {
        var local = LauncherSetting.CreateInstance();
        local.ProjectId = "Game";
        local.RemotePath = "Manual/Win";
        var list = ProjectCatalog.Merge([local], [Channel(1, "Win")], "A", Endpoint);
        Assert.Equal(2, list.Count);
        Assert.Same(local, Assert.Single(ProjectCatalog.Merge(list, [], "A", Endpoint)));
    }
}
