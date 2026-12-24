using PakStudio.Core.Nodes;
using PakStudio.Core.Validation;

namespace PakStudio.Core.Operations;

/// <summary>
/// Fills a new tree from an archive's file table. It applies the same path and
/// conflict rules as <see cref="ArchiveTreeBuilder"/>, but looks names up instead of
/// scanning the folder for every file, which is quadratic in large folders.
/// </summary>
/// <remarks>
/// Names are cached per folder, so nothing else may change the tree while it loads.
/// </remarks>
public sealed class ArchiveTreeLoader
{
    private readonly ArchiveFolderNode _root;
    private readonly Dictionary<ArchiveFolderNode, Dictionary<string, ArchiveNode>> _childrenByName = [];

    public ArchiveTreeLoader(ArchiveFolderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        _root = root;
    }

    public ArchiveFolderNode EnsureFolder(string path)
    {
        var segments = ArchiveTreeBuilder.SplitValidatedPath(path, allowEmpty: false);
        return EnsureFolder(segments, segments.Count);
    }

    /// <summary>Adds a file that takes ownership of <paramref name="data"/> without copying it.</summary>
    public ArchiveFileNode AddFile(string path, byte[] data, DateTime? modifiedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        var segments = ArchiveTreeBuilder.SplitValidatedPath(path, allowEmpty: false);
        var folder = EnsureFolder(segments, segments.Count - 1);
        var file = new ArchiveFileNode(segments[^1], data)
        {
            Parent = folder,
            ModifiedUtc = modifiedUtc,
        };

        var siblings = GetChildrenByName(folder);
        if (!siblings.TryAdd(file.Name, file))
        {
            var kind = siblings[file.Name] is ArchiveFolderNode ? "folder" : "file";
            throw new ArchivePathConflictException($"A {kind} already exists at '{path}'.");
        }

        folder.Files.Add(file);
        return file;
    }

    private ArchiveFolderNode EnsureFolder(IReadOnlyList<string> segments, int count)
    {
        var current = _root;
        for (var index = 0; index < count; index++)
        {
            var segment = segments[index];
            var children = GetChildrenByName(current);
            if (!children.TryGetValue(segment, out var existing))
            {
                var folder = new ArchiveFolderNode(segment)
                {
                    Parent = current,
                };
                children.Add(segment, folder);
                current.Folders.Add(folder);
                current = folder;
            }
            else if (existing is ArchiveFolderNode folder)
            {
                current = folder;
            }
            else
            {
                throw new ArchivePathConflictException($"A file already exists at '{segment}'.");
            }
        }
        return current;
    }

    private Dictionary<string, ArchiveNode> GetChildrenByName(ArchiveFolderNode folder)
    {
        if (!_childrenByName.TryGetValue(folder, out var children))
        {
            children = new Dictionary<string, ArchiveNode>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in folder.Children)
            {
                children.TryAdd(child.Name, child);
            }
            _childrenByName.Add(folder, children);
        }
        return children;
    }
}
