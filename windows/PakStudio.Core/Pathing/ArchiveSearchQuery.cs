using PakStudio.Core.Nodes;
using PakStudio.Core.Preview;

namespace PakStudio.Core.Pathing;

/// <summary>
/// A search typed by the user, split into terms once and then matched against archive
/// nodes directly, so callers only build list items for the nodes that match.
/// </summary>
public sealed class ArchiveSearchQuery
{
    private static readonly char[] PartSeparators = [' ', '/', '\\'];

    private readonly List<Term> _terms;

    public ArchiveSearchQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        _terms = query
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => new Term(text, Compact(text), text.Contains('*') || text.Contains('?')))
            .ToList();
    }

    /// <summary>
    /// Whether every term appears in the node's name, type, full path, or inspected metadata.
    /// </summary>
    public bool Matches(ArchiveNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        var fullPath = node.FullPath;
        var searchable = string.Join(
            " ",
            node.Name,
            Path.GetFileNameWithoutExtension(node.Name),
            GetTypeText(node),
            fullPath,
            ArchiveMetadataInspector.Inspect(node).SearchText);
        string? compactSearchable = null;

        foreach (var term in _terms)
        {
            if (term.IsWildcard)
            {
                if (!ArchiveSearch.MatchesWildcard(term.Text, fullPath) &&
                    !searchable
                        .Split(PartSeparators, StringSplitOptions.RemoveEmptyEntries)
                        .Any(part => ArchiveSearch.MatchesWildcard(term.Text, part)))
                {
                    return false;
                }
                continue;
            }

            if (searchable.Contains(term.Text, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (term.Compact.Length == 0)
            {
                return false;
            }

            compactSearchable ??= Compact(searchable);
            if (!compactSearchable.Contains(term.Compact, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static string GetTypeText(ArchiveNode node) => node switch
    {
        ArchiveFolderNode => "Folder",
        ArchiveFileNode file when string.IsNullOrWhiteSpace(file.Extension) => "File",
        ArchiveFileNode file => $"{file.Extension.TrimStart('.').ToUpperInvariant()} File",
        _ => "Item",
    };

    private static string Compact(string value) =>
        new(value
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());

    private sealed record Term(string Text, string Compact, bool IsWildcard);
}
