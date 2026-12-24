using PakStudio.Core.Nodes;
using PakStudio.Core.Operations;
using PakStudio.Core.Pathing;
using Xunit;

namespace PakStudio.Tests;

public sealed class ArchiveSearchTests
{
    [Theory]
    [InlineData("*.BSP", "start.bsp", true)]
    [InlineData("maps/e?m?.bsp", "maps/E1M2.BSP", true)]
    [InlineData("maps/*.bsp", "maps/episode/start.bsp", true)]
    [InlineData("e?m?.bsp", "e1m10.bsp", false)]
    [InlineData("start.*", "restart.bsp", false)]
    [InlineData("*a?b", "aaacb", true)]
    [InlineData("*a?b", "aaacbc", false)]
    [InlineData("file[1].*", "file[1].txt", true)]
    [InlineData("file[1].*", "file1.txt", false)]
    [InlineData("***", "", true)]
    [InlineData("?", "", false)]
    [InlineData("", "", true)]
    [InlineData("", "x", false)]
    public void WildcardsMatchWholeNamesAndPaths(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, ArchiveSearch.MatchesWildcard(pattern, value));
    }

    [Fact]
    public void RepeatedWildcardsDoNotCauseRegexBacktrackingTimeouts()
    {
        var pattern = string.Concat(Enumerable.Repeat("*a", 32)) + "b";
        var value = new string('a', 256);

        Assert.False(ArchiveSearch.MatchesWildcard(pattern, value));
        Assert.True(ArchiveSearch.MatchesWildcard(pattern, value + "b"));
    }

    [Theory]
    [InlineData("shot", true)]
    [InlineData("VSHOT", true)]
    [InlineData("progs mdl", true)]
    [InlineData("mdl file", true)]
    [InlineData("/progs/v_shot", true)]
    [InlineData("*.mdl", true)]
    [InlineData("/progs/*.mdl", true)]
    [InlineData("v_sh?t.*", true)]
    [InlineData("shot maps", false)]
    [InlineData("*.bsp", false)]
    [InlineData("folder", false)]
    [InlineData("--", false)]
    public void QueriesMatchNamesTypesAndPaths(string query, bool expected)
    {
        var file = ArchiveTreeBuilder.AddFile(ArchiveFolderNode.CreateRoot(), "progs/v_shot.mdl", []);

        Assert.Equal(expected, new ArchiveSearchQuery(query).Matches(file));
    }

    [Fact]
    public void QueriesMatchFoldersAndInspectedMetadata()
    {
        var root = ArchiveFolderNode.CreateRoot();
        var demo = ArchiveTreeBuilder.AddFile(root, "demos/run.dem", "noise maps/e1m3.bsp"u8.ToArray());

        Assert.True(new ArchiveSearchQuery("e1m3").Matches(demo));
        Assert.True(new ArchiveSearchQuery("demos folder").Matches(Assert.Single(root.Folders)));
    }
}
