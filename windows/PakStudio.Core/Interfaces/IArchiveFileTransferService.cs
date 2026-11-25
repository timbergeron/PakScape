using PakStudio.Core.Nodes;

namespace PakStudio.Core.Interfaces;

public interface IArchiveFileTransferService
{
    /// <param name="replacing">
    /// The item this import is going to replace, when the caller stages the import in a
    /// detached root so the incoming data is read before the original is removed. The
    /// safety limits are then measured against the document that item belongs to, less
    /// the item itself, instead of against the empty staging root.
    /// </param>
    ArchiveFileNode ImportFile(
        ArchiveFolderNode destination,
        string sourcePath,
        ArchiveNode? replacing = null);

    /// <param name="replacing">
    /// The item this import is going to replace; see <see cref="ImportFile" />.
    /// </param>
    ArchiveFolderNode ImportDirectory(
        ArchiveFolderNode destination,
        string sourcePath,
        ArchiveNode? replacing = null);

    string Export(ArchiveNode node, string destinationDirectory, bool replaceExisting = false);

    IReadOnlyList<string> ExportToTemporaryLocation(IReadOnlyList<ArchiveNode> nodes);

    void ReleaseTemporaryLocation(IReadOnlyList<string> paths);

    void OpenWithDefaultApplication(ArchiveFileNode file);
}
