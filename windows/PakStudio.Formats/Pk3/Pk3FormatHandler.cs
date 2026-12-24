using System.IO.Compression;
using System.IO.Hashing;
using PakStudio.Core.Documents;
using PakStudio.Core.Interfaces;
using PakStudio.Core.Nodes;
using PakStudio.Core.Operations;
using PakStudio.Core.Validation;
using PakStudio.Formats.Common;

namespace PakStudio.Formats.Pk3;

public class Pk3FormatHandler : IArchiveFormatHandler
{
    public Pk3FormatHandler()
        : this("pk3", "Quake PK3 Archive", [".pk3"])
    {
    }

    protected Pk3FormatHandler(
        string formatId,
        string displayName,
        IReadOnlyList<string> extensions)
    {
        FormatId = formatId;
        DisplayName = displayName;
        Extensions = extensions;
        ArchiveLabel = formatId.ToUpperInvariant();
    }

    public string FormatId { get; }

    public string DisplayName { get; }

    public IReadOnlyList<string> Extensions { get; }

    private string ArchiveLabel { get; }

    public bool CanOpen(string path)
    {
        var extension = Path.GetExtension(path);
        return Extensions.Any(candidate =>
            string.Equals(candidate, extension, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<ArchiveDocument> OpenAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                throw new FileNotFoundException($"The selected {ArchiveLabel} does not exist.", path);
            }
            ArchiveSafetyLimits.EnsureTotalSize(0, file.Length, $"The {ArchiveLabel} archive");

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 128 * 1024,
                useAsync: true);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

            ArchiveSafetyLimits.EnsureEntryCount(archive.Entries.Count, $"The {ArchiveLabel} archive");

            var document = new ArchiveDocument
            {
                FormatId = FormatId,
            };
            var paths = new ArchivePathRegistry(ArchiveLabel);
            var entries = new List<(ZipArchiveEntry Entry, string Path, bool IsDirectory)>();
            long totalExpandedSize = 0;

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (entryPath, isDirectory) = ValidatePath(entry.FullName);
                paths.Register(entryPath, isDirectory);
                RejectSymbolicLink(entry, entryPath);

                if (isDirectory && entry.Length != 0)
                {
                    throw new ArchiveCorruptException(
                        $"{ArchiveLabel} directory '{entryPath}' contains file data.");
                }
                ArchiveSafetyLimits.EnsureFileSize(entry.Length, $"{ArchiveLabel} entry '{entryPath}'");
                ArchiveSafetyLimits.EnsureTotalSize(
                    totalExpandedSize,
                    entry.Length,
                    $"The expanded {ArchiveLabel} archive");
                totalExpandedSize += entry.Length;
                entries.Add((entry, entryPath, isDirectory));
            }

            // Validate the whole directory, including implicit folders and
            // expanded sizes, before allocating any entry payloads.
            var loader = new ArchiveTreeLoader(document.Root);
            foreach (var (entry, entryPath, isDirectory) in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (isDirectory)
                {
                    loader.EnsureFolder(entryPath);
                    continue;
                }

                var payload = await ReadEntryAsync(entry, entryPath, cancellationToken)
                    .ConfigureAwait(false);
                var modifiedUtc = GetModifiedUtc(entry);
                loader.AddFile(entryPath, payload, modifiedUtc);
            }

            ArchiveTreeBuilder.SortRecursively(document.Root);
            document.FilePath = Path.GetFullPath(path);
            document.IsDirty = false;
            return document;
        }
        catch (ArchiveException)
        {
            throw;
        }
        catch (InvalidDataException exception)
        {
            throw new ArchiveCorruptException($"The {ArchiveLabel} is invalid: {exception.Message}");
        }
    }

    public async Task SaveAsync(
        ArchiveDocument document,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ValidateDocumentForWrite(document);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("The destination path has no parent directory.", nameof(path));
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.ReadWrite,
                             FileShare.None,
                             bufferSize: 128 * 1024,
                             useAsync: true))
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    await WriteFolderAsync(
                            archive,
                            document.Root,
                            parentPath: string.Empty,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
            {
                File.Replace(temporaryPath, fullPath, null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporaryPath, fullPath);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        document.FilePath = fullPath;
        document.FormatId = FormatId;
        document.IsDirty = false;
    }

    private static async Task WriteFolderAsync(
        ZipArchive archive,
        ArchiveFolderNode folder,
        string parentPath,
        CancellationToken cancellationToken)
    {
        foreach (var childFolder in folder.Folders.OrderBy(
                     child => child.Name,
                     StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArchiveNameValidator.ValidateNodeName(childFolder.Name);
            var folderPath = CombinePath(parentPath, childFolder.Name);
            archive.CreateEntry(folderPath + "/", CompressionLevel.NoCompression);
            await WriteFolderAsync(archive, childFolder, folderPath, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var file in folder.Files.OrderBy(
                     child => child.Name,
                     StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArchiveNameValidator.ValidateNodeName(file.Name);
            var entryPath = CombinePath(parentPath, file.Name);
            var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
            SetModifiedTime(entry, file.ModifiedUtc);
            await using var output = entry.Open();
            await output.WriteAsync(file.Data, cancellationToken).ConfigureAwait(false);
        }
    }

    private void ValidateDocumentForWrite(ArchiveDocument document)
    {
        var paths = new ArchivePathRegistry(ArchiveLabel);
        var entryCount = 0;
        long totalExpandedSize = 0;

        try
        {
            ValidateFolder(document.Root, string.Empty);
        }
        catch (ArchiveCorruptException exception)
        {
            throw new ArchiveValidationException(exception.Message);
        }

        void ValidateFolder(ArchiveFolderNode folder, string parentPath)
        {
            foreach (var childFolder in folder.Folders)
            {
                ArchiveNameValidator.ValidateNodeName(childFolder.Name);
                var path = CombinePath(parentPath, childFolder.Name);
                ArchiveSafetyLimits.EnsurePathDepth(path.Count(character => character == '/') + 1, $"{ArchiveLabel} entry '{path}'");
                paths.Register(path, isDirectory: true);
                entryCount++;
                ArchiveSafetyLimits.EnsureEntryCount(entryCount, $"The {ArchiveLabel} archive");
                ValidateFolder(childFolder, path);
            }

            foreach (var file in folder.Files)
            {
                ArchiveNameValidator.ValidateNodeName(file.Name);
                var path = CombinePath(parentPath, file.Name);
                ArchiveSafetyLimits.EnsurePathDepth(path.Count(character => character == '/') + 1, $"{ArchiveLabel} entry '{path}'");
                paths.Register(path, isDirectory: false);
                entryCount++;
                ArchiveSafetyLimits.EnsureEntryCount(entryCount, $"The {ArchiveLabel} archive");
                ArchiveSafetyLimits.EnsureFileSize(file.Data.LongLength, $"{ArchiveLabel} entry '{path}'");
                ArchiveSafetyLimits.EnsureTotalSize(
                    totalExpandedSize,
                    file.Data.LongLength,
                    $"The expanded {ArchiveLabel} archive");
                totalExpandedSize += file.Data.LongLength;
            }
        }
    }

    private async Task<byte[]> ReadEntryAsync(
        ZipArchiveEntry entry,
        string entryPath,
        CancellationToken cancellationToken)
    {
        // The declared size was checked against the safety limits before this
        // point, so read straight into the array the document will keep.
        var payload = new byte[checked((int)entry.Length)];
        await using var input = entry.Open();
        var actualLength = 0;
        var checksum = new Crc32();

        while (actualLength < payload.Length)
        {
            var read = await input.ReadAsync(payload.AsMemory(actualLength), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new ArchiveCorruptException(
                    $"{ArchiveLabel} entry '{entryPath}' does not match its declared expanded size.");
            }
            checksum.Append(payload.AsSpan(actualLength, read));
            actualLength += read;
        }

        if (await input.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new ArchiveCorruptException(
                $"{ArchiveLabel} entry '{entryPath}' expands beyond its declared safe size.");
        }
        if (checksum.GetCurrentHashAsUInt32() != entry.Crc32)
        {
            throw new ArchiveCorruptException(
                $"{ArchiveLabel} entry '{entryPath}' failed its CRC32 checksum. The archive may be damaged.");
        }
        return payload;
    }

    private (string Path, bool IsDirectory) ValidatePath(string rawPath)
    {
        var normalized = rawPath.Replace('\\', '/');
        var isDirectory = normalized.EndsWith('/');
        var path = isDirectory ? normalized[..^1] : normalized;
        var segments = path.Split('/', StringSplitOptions.None);

        if (path.Length == 0 ||
            path.StartsWith('/') ||
            path.EndsWith('/') ||
            segments.Any(string.IsNullOrEmpty))
        {
            throw new ArchiveCorruptException($"{ArchiveLabel} entry '{rawPath}' has an unsafe path.");
        }

        try
        {
            ArchiveSafetyLimits.EnsurePathDepth(segments.Length, $"{ArchiveLabel} entry '{rawPath}'");
            foreach (var segment in segments)
            {
                ArchiveNameValidator.ValidateNodeName(segment);
            }
        }
        catch (ArchiveValidationException exception)
        {
            throw new ArchiveCorruptException(
                $"{ArchiveLabel} entry '{rawPath}' has an unsafe path: {exception.Message}");
        }

        return (string.Join('/', segments), isDirectory);
    }

    private void RejectSymbolicLink(ZipArchiveEntry entry, string path)
    {
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixMode == 0xA000)
        {
            throw new ArchiveCorruptException($"{ArchiveLabel} entry '{path}' is a symbolic link.");
        }
    }

    private static DateTime? GetModifiedUtc(ZipArchiveEntry entry)
    {
        var value = entry.LastWriteTime;
        return value.Year >= 1980 ? value.UtcDateTime : null;
    }

    private static void SetModifiedTime(ZipArchiveEntry entry, DateTime? modifiedUtc)
    {
        if (modifiedUtc is not { Year: >= 1980 and <= 2107 })
        {
            return;
        }

        var local = DateTime.SpecifyKind(modifiedUtc.Value, DateTimeKind.Utc).ToLocalTime();
        if (local.Year is < 1980 or > 2107)
        {
            return;
        }

        entry.LastWriteTime = new DateTimeOffset(local);
    }

    private static string CombinePath(string parentPath, string name)
    {
        return parentPath.Length == 0 ? name : $"{parentPath}/{name}";
    }
}
