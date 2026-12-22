using PakStudio.Core.Operations;
using Xunit;

namespace PakStudio.Tests;

public sealed class ArchiveBackupTests
{
    [Fact]
    public void FailedBackupReportsErrorAndLeavesExistingDirectoryAlone()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "maps.pk3");
            Assert.Null(ArchiveBackup.TryCreate(path));
            File.WriteAllText(path, "original");
            var backup = path + ".bak";
            Directory.CreateDirectory(backup);
            var sentinel = Path.Combine(backup, "keep");
            File.WriteAllText(sentinel, "preserve");

            Assert.NotNull(ArchiveBackup.TryCreate(path));
            Assert.Equal("preserve", File.ReadAllText(sentinel));
            Assert.Equal("original", File.ReadAllText(path));
            Assert.Empty(directory.GetFiles("*.tmp"));

            Directory.Delete(backup, recursive: true);
            File.WriteAllText(backup, "old");
            Assert.Null(ArchiveBackup.TryCreate(path));
            Assert.Equal("original", File.ReadAllText(backup));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
