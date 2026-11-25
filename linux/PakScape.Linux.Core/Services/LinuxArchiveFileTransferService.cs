using System.Diagnostics;
using PakStudio.Core.Interfaces;
using PakStudio.Core.Nodes;
using PakStudio.Core.Operations;
using PakStudio.Core.Validation;

namespace PakScape.Linux.Services;

public sealed class LinuxArchiveFileTransferService : IArchiveFileTransferService, IDisposable
{
    private readonly string _previewDirectory = CreatePrivatePreviewDirectory();
    private bool _disposed;

    public ArchiveFileNode ImportFile(
        ArchiveFolderNode destination,
        string sourcePath,
        ArchiveNode? replacing = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        var info = new FileInfo(sourcePath);
        RejectLink(info);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The selected file does not exist.", sourcePath);
        }

        var scope = LimitScope(destination, replacing);
        ArchiveSafetyLimits.EnsurePathDepth(scope.Depth + 1, "The imported file");
        var budget = new ImportBudget(scope, replacing);
        budget.RegisterEntry();
        var data = ReadFileWithLimits(info, budget);

        return ArchiveTreeEditor.AddFile(
            destination,
            info.Name,
            data,
            info.LastWriteTimeUtc);
    }

    public ArchiveFolderNode ImportDirectory(
        ArchiveFolderNode destination,
        string sourcePath,
        ArchiveNode? replacing = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        var source = new DirectoryInfo(sourcePath);
        RejectLink(source);
        if (!source.Exists)
        {
            throw new DirectoryNotFoundException($"The selected folder does not exist: {sourcePath}");
        }

        var scope = LimitScope(destination, replacing);
        var preflightBudget = new ImportBudget(scope, replacing);
        preflightBudget.RegisterEntry();
        PreflightDirectory(source.FullName, preflightBudget, scope.Depth + 1);
        var importedRoot = ArchiveTreeEditor.CreateFolder(destination, source.Name);
        try
        {
            PopulateFolder(importedRoot, source.FullName, new ImportBudget(importedRoot));
            return importedRoot;
        }
        catch
        {
            ArchiveTreeEditor.Remove(importedRoot);
            throw;
        }
    }

    public string Export(ArchiveNode node, string destinationDirectory, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArchiveNameValidator.ValidateNodeName(node.Name);
        Directory.CreateDirectory(destinationDirectory);

        var outputPath = replaceExisting
            ? Path.Combine(destinationDirectory, node.Name)
            : GetAvailableFileSystemPath(destinationDirectory, node.Name, node is ArchiveFileNode);
        var stagingPath = Path.Combine(destinationDirectory, $".pakscape-export-{Guid.NewGuid():N}.tmp");
        try
        {
            if (node is ArchiveFileNode file)
            {
                WriteFileAtomically(stagingPath, file.Data);
            }
            else
            {
                Directory.CreateDirectory(stagingPath);
                WriteFolder((ArchiveFolderNode)node, stagingPath);
            }
            ArchiveExportCommit.Commit(stagingPath, outputPath, replaceExisting);
            return outputPath;
        }
        finally
        {
            ArchiveExportCommit.Cleanup(stagingPath);
        }
    }

    public IReadOnlyList<string> ExportToTemporaryLocation(IReadOnlyList<ArchiveNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (nodes.Count == 0)
        {
            return [];
        }

        var operationDirectory = Path.Combine(_previewDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(operationDirectory);
        try
        {
            return nodes.Select(node => Export(node, operationDirectory)).ToList();
        }
        catch
        {
            TryDeleteDirectory(operationDirectory);
            throw;
        }
    }

    public void ReleaseTemporaryLocation(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var operationDirectory in GetOwnedOperationDirectories(paths))
        {
            TryDeleteDirectory(operationDirectory);
        }
    }

    public void OpenWithDefaultApplication(ArchiveFileNode file)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArchiveNameValidator.ValidateNodeName(file.Name);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var path = GetAvailableFileSystemPath(_previewDirectory, file.Name, preserveExtension: true);
        WriteFileAtomically(path, file.Data);

        var startInfo = new ProcessStartInfo("xdg-open")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(path);
        _ = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start xdg-open.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        TryDeleteDirectory(_previewDirectory);
        GC.SuppressFinalize(this);
    }

    private IEnumerable<string> GetOwnedOperationDirectories(IReadOnlyList<string> paths)
    {
        var previewRoot = Path.GetFullPath(_previewDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string? operationDirectory;
            try
            {
                operationDirectory = Path.GetDirectoryName(Path.GetFullPath(path));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (operationDirectory is not null &&
                string.Equals(
                    Path.GetDirectoryName(operationDirectory),
                    previewRoot,
                    StringComparison.Ordinal))
            {
                yield return operationDirectory;
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Temporary export cleanup is best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Temporary export cleanup is best effort.
        }
    }

    /*
     * An import staged in a detached root still has to be measured against the document
     * the replaced item lives in. A plain import is already rooted in that document.
     */
    private static ArchiveFolderNode LimitScope(
        ArchiveFolderNode destination,
        ArchiveNode? replacing) => replacing?.Parent ?? destination;

    private static void PreflightDirectory(string sourcePath, ImportBudget budget, int depth)
    {
        var pending = new Stack<(string Path, int Depth)>();
        ArchiveSafetyLimits.EnsurePathDepth(depth, "The selected folder");
        pending.Push((sourcePath, depth));

        while (pending.TryPop(out var pendingDirectory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(pendingDirectory.Path))
            {
                FileSystemInfo info = Directory.Exists(path)
                    ? new DirectoryInfo(path)
                    : new FileInfo(path);
                RejectLink(info);

                budget.RegisterEntry();
                ArchiveSafetyLimits.EnsurePathDepth(pendingDirectory.Depth + 1, "The selected folder");

                if (info is DirectoryInfo childDirectory)
                {
                    var childDepth = pendingDirectory.Depth + 1;
                    pending.Push((childDirectory.FullName, childDepth));
                    continue;
                }

                var file = (FileInfo)info;
                ArchiveSafetyLimits.EnsureFileSize(file.Length, $"'{file.Name}'");
                budget.CommitSize(file.Length);
            }
        }
    }

    private static void PopulateFolder(
        ArchiveFolderNode destination,
        string sourcePath,
        ImportBudget budget,
        int depth = 1)
    {
        foreach (var entry in Directory
                     .EnumerateFileSystemEntries(sourcePath)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            FileSystemInfo info = Directory.Exists(entry)
                ? new DirectoryInfo(entry)
                : new FileInfo(entry);
            RejectLink(info);
            budget.RegisterEntry();
            ArchiveSafetyLimits.EnsurePathDepth(destination.Depth + 1, "The imported item");

            if (info is DirectoryInfo directory)
            {
                var childDepth = depth + 1;
                ArchiveSafetyLimits.EnsurePathDepth(childDepth, "The selected folder");
                // The import budget validates the whole document incrementally.
                // Avoid rescanning it for every child in a large folder import.
                var name = ArchiveTreeEditor.GetAvailableName(destination, directory.Name, preserveExtension: false);
                var folder = ArchiveTreeBuilder.EnsureFolder(destination, name);
                PopulateFolder(folder, directory.FullName, budget, childDepth);
            }
            else
            {
                var file = (FileInfo)info;
                var name = ArchiveTreeEditor.GetAvailableName(destination, file.Name, preserveExtension: true);
                ArchiveTreeBuilder.AddFile(
                    destination,
                    name,
                    ReadFileWithLimits(file, budget),
                    file.LastWriteTimeUtc);
            }
        }
    }

    private static byte[] ReadFileWithLimits(FileInfo file, ImportBudget budget)
    {
        file.Refresh();
        RejectLink(file);
        var initialModifiedUtc = file.LastWriteTimeUtc;
        using var stream = new FileStream(
            file.FullName,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            FileOptions.SequentialScan);
        var length = stream.Length;
        ArchiveSafetyLimits.EnsureFileSize(length, $"'{file.Name}'");
        budget.EnsureSizeAvailable(length);

        var data = new byte[checked((int)length)];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1)
        {
            throw new ArchiveValidationException(
                $"'{file.Name}' changed size while it was being imported.");
        }
        file.Refresh();
        if (!file.Exists || file.Length != data.LongLength || file.LastWriteTimeUtc != initialModifiedUtc)
        {
            throw new ArchiveValidationException(
                $"'{file.Name}' changed while it was being imported.");
        }

        budget.CommitSize(data.LongLength);
        return data;
    }

    private static void WriteFolder(ArchiveFolderNode folder, string destinationPath)
    {
        foreach (var childFolder in folder.Folders)
        {
            ArchiveNameValidator.ValidateNodeName(childFolder.Name);
            var childPath = Path.Combine(destinationPath, childFolder.Name);
            Directory.CreateDirectory(childPath);
            WriteFolder(childFolder, childPath);
        }

        foreach (var file in folder.Files)
        {
            ArchiveNameValidator.ValidateNodeName(file.Name);
            WriteFileAtomically(Path.Combine(destinationPath, file.Name), file.Data);
        }
    }

    private static void WriteFileAtomically(string path, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArchiveValidationException("The output path has no parent folder.");
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static string GetAvailableFileSystemPath(
        string directory,
        string suggestedName,
        bool preserveExtension)
    {
        ArchiveNameValidator.ValidateNodeName(suggestedName);
        var candidate = Path.Combine(directory, suggestedName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var extension = preserveExtension ? Path.GetExtension(suggestedName) : string.Empty;
        var stem = preserveExtension ? Path.GetFileNameWithoutExtension(suggestedName) : suggestedName;
        if (string.IsNullOrEmpty(stem))
        {
            stem = suggestedName;
            extension = string.Empty;
        }

        for (var suffix = 2; suffix < int.MaxValue; suffix++)
        {
            candidate = Path.Combine(directory, $"{stem} ({suffix}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new ArchiveValidationException("Could not generate a unique output name.");
    }

    private static void RejectLink(FileSystemInfo info)
    {
        info.Refresh();
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new ArchiveValidationException(
                $"Symbolic links cannot be imported: {info.FullName}");
        }
    }

    private static string CreatePrivatePreviewDirectory()
    {
        var runtimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDirectory) &&
            Path.IsPathFullyQualified(runtimeDirectory) &&
            Directory.Exists(runtimeDirectory))
        {
            try
            {
                return CreatePrivateDirectory(runtimeDirectory);
            }
            catch (IOException)
            {
                // Some containers expose an XDG runtime path that is not writable.
            }
            catch (UnauthorizedAccessException)
            {
                // Fall back to a private, randomly named directory in the temp root.
            }
        }

        return CreatePrivateDirectory(Path.GetTempPath());
    }

    private static string CreatePrivateDirectory(string baseDirectory)
    {
        var previewDirectory = Path.Combine(
            baseDirectory,
            $"pakscape-preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(previewDirectory);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(
                previewDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return previewDirectory;
    }

    private sealed class ImportBudget
    {
        private int _entryCount;
        private long _totalSize;

        private readonly ArchiveNode? _replaced;

        public ImportBudget(ArchiveFolderNode destination, ArchiveNode? replaced = null)
        {
            var root = destination;
            while (root.Parent is { } parent)
            {
                root = parent;
            }
            _replaced = replaced;
            RegisterExistingChildren(root);
        }

        public void RegisterEntry()
        {
            _entryCount++;
            ArchiveSafetyLimits.EnsureEntryCount(_entryCount, "The selected folder");
        }

        public void EnsureSizeAvailable(long length)
        {
            ArchiveSafetyLimits.EnsureTotalSize(_totalSize, length, "The selected folder");
        }

        public void CommitSize(long length)
        {
            EnsureSizeAvailable(length);
            _totalSize += length;
        }

        private void RegisterExistingChildren(ArchiveFolderNode folder)
        {
            foreach (var childFolder in folder.Folders)
            {
                /* A replaced item is about to leave, so it does not spend any budget. */
                if (ReferenceEquals(childFolder, _replaced))
                {
                    continue;
                }
                RegisterEntry();
                RegisterExistingChildren(childFolder);
            }
            foreach (var file in folder.Files)
            {
                if (ReferenceEquals(file, _replaced))
                {
                    continue;
                }
                RegisterEntry();
                ArchiveSafetyLimits.EnsureFileSize(file.Size, $"'{file.Name}'");
                CommitSize(file.Size);
            }
        }
    }
}
