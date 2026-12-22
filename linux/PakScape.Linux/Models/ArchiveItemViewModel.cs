using System.Globalization;
using System.Threading;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using PakStudio.Core.Nodes;
using PakStudio.Core.Preview;

namespace PakScape.Linux.Models;

public sealed class ArchiveItemViewModel : ObservableObject
{
    private readonly Func<Bitmap?>? _thumbnailFactory;
    private readonly ArchiveMetadata _metadata;
    private Bitmap? _thumbnail;
    private int _thumbnailLoadStarted;
    private bool _isRenaming;
    private string _editName = string.Empty;

    public ArchiveItemViewModel(
        ArchiveNode node,
        Func<Bitmap?>? thumbnailFactory,
        string? searchPath = null)
    {
        Node = node;
        SearchPath = searchPath;
        _thumbnailFactory = thumbnailFactory;
        _metadata = ArchiveMetadataInspector.Inspect(node);
    }

    public ArchiveNode Node { get; }

    public Bitmap? Thumbnail
    {
        get
        {
            if (_thumbnailFactory is not null &&
                Interlocked.Exchange(ref _thumbnailLoadStarted, 1) == 0)
            {
                _ = LoadThumbnailAsync();
            }
            return _thumbnail;
        }
    }

    private async Task LoadThumbnailAsync()
    {
        Bitmap? thumbnail;
        try
        {
            thumbnail = await Task.Run(_thumbnailFactory!);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            thumbnail = null;
        }

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _thumbnail = thumbnail;
                OnPropertyChanged(nameof(Thumbnail));
                OnPropertyChanged(nameof(HasThumbnail));
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The desktop dispatcher may be shutting down while generation is in flight.
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    public Geometry Icon => ArchiveIcons.ForNode(Node);

    public string Name => Node.Name;

    public bool IsRenaming
    {
        get => _isRenaming;
        private set => SetProperty(ref _isRenaming, value);
    }

    public string EditName
    {
        get => _editName;
        set => SetProperty(ref _editName, value);
    }

    public void BeginRenaming()
    {
        EditName = Name;
        IsRenaming = true;
    }

    public void EndRenaming() => IsRenaming = false;

    public bool IsFolder => Node is ArchiveFolderNode;

    public string TypeText => Node switch
    {
        ArchiveFolderNode => "Folder",
        ArchiveFileNode file when string.IsNullOrWhiteSpace(file.Extension) => "File",
        ArchiveFileNode file => $"{file.Extension.TrimStart('.').ToUpperInvariant()} File",
        _ => "Item",
    };

    /// <summary>The item's full path while search results span the archive; otherwise null.</summary>
    public string? SearchPath { get; }

    public string PrimaryText => SearchPath ?? Name;

    public string SecondaryText => SearchPath ?? TypeText;

    public string DetailsText => _metadata.DetailsColumnText;

    public string SearchableMetadata => _metadata.SearchText;

    public string SizeText => Node is ArchiveFileNode file ? FormatSize(file.Size) : "--";

    public long SizeBytes => Node is ArchiveFileNode file ? file.Size : 0;

    public string ModifiedText => Node is ArchiveFileNode { ModifiedUtc: { } modified }
        ? modified.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
        : "--";

    public DateTime ModifiedSortValue => Node is ArchiveFileNode file
        ? file.ModifiedUtc ?? DateTime.MinValue
        : DateTime.MinValue;

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return $"{value:0.#} {units[unitIndex]}";
    }
}
