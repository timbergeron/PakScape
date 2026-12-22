namespace PakStudio.Core.Operations;

public static class ArchiveBackup
{
    /// <summary>Returns a warning on failure so the caller can still save the document.</summary>
    public static string? TryCreate(string path)
    {
        var backup = path + ".bak";
        var temporary = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty,
            $".pakscape-backup-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(path, temporary);
            File.Move(temporary, backup, overwrite: true);
            return null;
        }
        catch (FileNotFoundException) when (!File.Exists(path))
        {
            // A first save has no previous version to back up.
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"Could not create '{Path.GetFileName(backup)}'. {error.Message}";
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Preserve the result of the backup attempt.
            }
        }
    }
}
