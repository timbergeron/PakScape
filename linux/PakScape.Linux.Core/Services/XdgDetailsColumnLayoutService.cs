using System.Text;
using System.Text.Json;

namespace PakScape.Linux.Services;

/// <summary>One details column, in display order, with its share of the available width.</summary>
public sealed record DetailsColumnState(string Key, double Weight);

/// <summary>
/// Remembers the order and widths of the details columns in
/// $XDG_STATE_HOME/pakscape/details-columns.json.
/// </summary>
public sealed class XdgDetailsColumnLayoutService
{
    private const int MaximumColumns = 16;
    private const long MaximumSettingsFileSize = 64 * 1024;
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };
    private readonly string _settingsPath;

    public XdgDetailsColumnLayoutService()
        : this(stateHome: null)
    {
    }

    public XdgDetailsColumnLayoutService(string? stateHome)
    {
        stateHome ??= Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(stateHome) || !Path.IsPathFullyQualified(stateHome))
        {
            stateHome = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local",
                "state");
        }
        _settingsPath = Path.Combine(stateHome, "pakscape", "details-columns.json");
    }

    public IReadOnlyList<DetailsColumnState> Load()
    {
        try
        {
            var file = new FileInfo(_settingsPath);
            if (!file.Exists || file.Length > MaximumSettingsFileSize)
            {
                return [];
            }

            var columns = JsonSerializer.Deserialize<List<DetailsColumnState?>>(
                File.ReadAllText(_settingsPath));
            return columns?
                .OfType<DetailsColumnState>()
                .Where(column =>
                    !string.IsNullOrWhiteSpace(column.Key) &&
                    double.IsFinite(column.Weight) &&
                    column.Weight > 0)
                .DistinctBy(column => column.Key, StringComparer.OrdinalIgnoreCase)
                .Take(MaximumColumns)
                .ToList() ?? [];
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Save(IReadOnlyList<DetailsColumnState> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var directory = Path.GetDirectoryName(_settingsPath)!;
        var temporaryPath = Path.Combine(directory, $".details-columns.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(columns.Take(MaximumColumns), SerializerOptions),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryPath, _settingsPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Column layout is non-critical; archive operations must still succeed.
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of an uncommitted state file.
            }
        }
    }
}
