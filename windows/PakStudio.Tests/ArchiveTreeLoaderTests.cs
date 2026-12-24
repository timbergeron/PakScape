using PakStudio.Core.Nodes;
using PakStudio.Core.Operations;
using PakStudio.Core.Validation;
using Xunit;

namespace PakStudio.Tests;

public sealed class ArchiveTreeLoaderTests
{
    [Fact]
    public void AddFile_SharesFoldersCaseInsensitivelyAndKeepsTheGivenData()
    {
        var root = ArchiveFolderNode.CreateRoot();
        var loader = new ArchiveTreeLoader(root);
        byte[] data = [1, 2, 3];
        var modified = new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc);

        var start = loader.AddFile("maps/start.bsp", data, modified);
        loader.AddFile("MAPS/end.bsp", [4]);

        var maps = Assert.Single(root.Folders);
        Assert.Equal("maps", maps.Name);
        Assert.Equal(new[] { "start.bsp", "end.bsp" }, maps.Files.Select(file => file.Name));
        Assert.Same(maps, start.Parent);
        Assert.Same(data, start.Data);
        Assert.Equal(modified, start.ModifiedUtc);
        Assert.Equal("/maps/start.bsp", start.FullPath);
    }

    [Fact]
    public void EnsureFolder_ReusesExistingFolders()
    {
        var root = ArchiveFolderNode.CreateRoot();
        ArchiveTreeBuilder.EnsureFolder(root, "maps/episode");
        var loader = new ArchiveTreeLoader(root);

        var episode = loader.EnsureFolder("Maps/Episode");

        Assert.Same(Assert.Single(Assert.Single(root.Folders).Folders), episode);
    }

    [Fact]
    public void RejectsDuplicateAndConflictingPaths()
    {
        var loader = new ArchiveTreeLoader(ArchiveFolderNode.CreateRoot());
        loader.AddFile("maps/start.bsp", [1]);

        Assert.Throws<ArchivePathConflictException>(() => loader.AddFile("maps/START.bsp", [2]));
        Assert.Throws<ArchivePathConflictException>(() => loader.AddFile("maps", [2]));
        Assert.Throws<ArchivePathConflictException>(() => loader.AddFile("maps/start.bsp/x.txt", [2]));
        Assert.Throws<ArchivePathConflictException>(() => loader.EnsureFolder("maps/start.bsp"));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("maps//broken.txt")]
    [InlineData("maps/")]
    [InlineData("maps/bad\nname.txt")]
    [InlineData("")]
    public void AddFile_RejectsUnsafePaths(string path)
    {
        var root = ArchiveFolderNode.CreateRoot();
        var loader = new ArchiveTreeLoader(root);

        Assert.Throws<ArchiveValidationException>(() => loader.AddFile(path, [1]));
        Assert.Empty(root.Children);
    }
}
