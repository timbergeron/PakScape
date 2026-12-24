using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PakScape.Linux.Models;
using PakScape.Linux.Services;
using PakStudio.Core.Documents;
using PakStudio.Core.Interfaces;
using PakStudio.Core.Models;
using PakStudio.Core.Nodes;
using PakStudio.Core.Operations;
using PakStudio.Core.Pathing;
using PakStudio.Core.Playback;
using PakStudio.Core.Preview;

namespace PakScape.Linux.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private const int MaximumHistoryEntries = 100;
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(150);

    private readonly IArchiveService _archiveService;
    private readonly IArchiveFileTransferService _fileTransferService;
    private readonly IUserInteractionService _interactionService;
    private readonly IRecentFilesService _recentFilesService;
    private readonly ArchiveThumbnailService _thumbnailService;
    private readonly PakScapeSettings _settings = PakScapeSettings.Current;
    private readonly Dictionary<ArchiveFolderNode, FolderNodeViewModel> _folderLookup = [];
    private readonly Stack<ArchiveFolderNode> _backHistory = [];
    private readonly Stack<ArchiveFolderNode> _forwardHistory = [];
    private readonly List<ArchiveHistoryEntry> _undoHistory = [];
    private readonly List<ArchiveHistoryEntry> _redoHistory = [];
    private ArchiveDocument? _document;
    private FolderNodeViewModel? _selectedFolder;
    private ArchiveItemViewModel? _selectedItem;
    private List<ArchiveItemViewModel> _selectedItems = [];
    private ArchiveFolderNode? _currentFolder;
    private string _searchText = string.Empty;
    private readonly DispatcherTimer _searchTimer = new() { Interval = SearchDelay };
    private string _statusText = "Ready";
    private string _selectionStatus = "0 selected";
    private bool _isBusy;
    private ArchiveClipboardPayload? _clipboardPayload;
    private ArchiveClipboardPayload? _pendingClipboardPayload;
    private IReadOnlyList<string> _clipboardExportedPaths = [];
    private IReadOnlyList<string> _pendingClipboardExportedPaths = [];
    private ArchiveViewMode _activeViewMode = PakScapeSettings.Current.DefaultView;
    private ArchiveNode? _contextTarget;
    private int _iconZoomLevel = 1;
    private ArchiveSortColumn _sortColumn;
    private bool _sortDescending;
    private bool _isRenamingArchive;
    private string _archiveEditName = string.Empty;
    private int _nextRevision;
    private int _currentRevision;
    private int _savedRevision;

    public MainWindowViewModel(
        IArchiveService archiveService,
        IArchiveFileTransferService fileTransferService,
        IUserInteractionService interactionService,
        IRecentFilesService recentFilesService,
        ArchiveThumbnailService thumbnailService)
    {
        _archiveService = archiveService;
        _fileTransferService = fileTransferService;
        _interactionService = interactionService;
        _recentFilesService = recentFilesService;
        _thumbnailService = thumbnailService;
        _sortColumn = _settings.DefaultSort switch
        {
            DefaultSortPreference.Type => ArchiveSortColumn.Type,
            DefaultSortPreference.Size => ArchiveSortColumn.Size,
            _ => ArchiveSortColumn.Name,
        };
        _sortDescending = !_settings.DefaultSortAscending;
        _searchTimer.Tick += (_, _) => RebuildCurrentItems();
    }

    public event EventHandler? CloseRequested;

    public event EventHandler? GetInfoRequested;

    public event Action<ArchiveNode>? QuickPreviewRequested;

    public event EventHandler? RenameRequested;

    /// <summary>Raised when archive items may have been added, replaced, or removed.</summary>
    public event EventHandler? ArchiveTreeChanged;

    public event Action<string>? NewWindowRequested;

    public event Action<string>? OpenWindowRequested;

    public ObservableCollection<FolderNodeViewModel> FolderRoots { get; } = [];

    public ObservableCollection<ArchiveItemViewModel> CurrentItems { get; } = [];

    public ObservableCollection<string> RecentFiles { get; } = [];

    public ArchiveDocument? Document
    {
        get => _document;
        private set
        {
            if (SetProperty(ref _document, value))
            {
                OnPropertyChanged(nameof(CurrentFolderPath));
                NotifyArchiveNameChanged();
            }
        }
    }

    public FolderNodeViewModel? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            if (value is null)
            {
                SetProperty(ref _selectedFolder, null);
            }
            else if (!IsBusy)
            {
                NavigateToFolder(value.Folder);
            }
        }
    }

    public ArchiveItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set => SetProperty(ref _selectedItem, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                OnPropertyChanged(nameof(IsSearchActive));
                ScheduleSearch();
            }
        }
    }

    public string ArchiveDisplayName => Document?.DisplayName ?? "PakScape";

    /// <summary>Renaming the header renames the archive on disk, so it needs a saved file.</summary>
    public bool CanRenameArchive =>
        !IsBusy &&
        Document?.FilePath is { Length: > 0 } path &&
        File.Exists(path);

    public string ArchiveNameToolTip =>
        CanRenameArchive ? "Click to rename this archive" : ArchiveDisplayName;

    public bool IsRenamingArchive
    {
        get => _isRenamingArchive;
        private set
        {
            if (SetProperty(ref _isRenamingArchive, value))
            {
                NotifyCommandStatesChanged();
            }
        }
    }

    public string ArchiveEditName
    {
        get => _archiveEditName;
        set => SetProperty(ref _archiveEditName, value);
    }

    public ArchiveSortColumn SortColumn => _sortColumn;

    public bool IsSortDescending => _sortDescending;

    /// <summary>
    /// Whether this window still holds the empty archive it started with, so opening a file
    /// can take it over instead of leaving a blank window behind.
    /// </summary>
    public bool IsUntouchedNewArchive =>
        !IsBusy &&
        Document is { IsDirty: false, FilePath: null } document &&
        !document.Root.Children.Any() &&
        _undoHistory.Count == 0 &&
        _redoHistory.Count == 0;

    public string SearchPlaceholder => $"Search {ArchiveDisplayName}";

    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchText);

    public string SearchResultText => CurrentItems.Count == 1
        ? "1 result"
        : $"{CurrentItems.Count:N0} results";

    public bool HasNoSearchResults => IsSearchActive && CurrentItems.Count == 0;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string SelectionStatus
    {
        get => _selectionStatus;
        private set => SetProperty(ref _selectionStatus, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanRenameArchive));
                OnPropertyChanged(nameof(ArchiveNameToolTip));
                NotifyNavigationStateChanged();
            }
        }
    }

    public bool CanGoBack => !IsBusy && _backHistory.Any(IsReachableHistoryFolder);

    public bool CanGoForward => !IsBusy && _forwardHistory.Any(IsReachableHistoryFolder);

    public ArchiveViewMode ActiveViewMode
    {
        get => _activeViewMode;
        private set
        {
            if (SetProperty(ref _activeViewMode, value))
            {
                OnPropertyChanged(nameof(IsLargeIconsView));
                OnPropertyChanged(nameof(IsSmallIconsView));
                OnPropertyChanged(nameof(IsListView));
                OnPropertyChanged(nameof(IsDetailsView));
                ZoomInIconsCommand.NotifyCanExecuteChanged();
                ZoomOutIconsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsLargeIconsView => ActiveViewMode == ArchiveViewMode.LargeIcons;

    public bool IsSmallIconsView => ActiveViewMode == ArchiveViewMode.SmallIcons;

    public bool IsListView => ActiveViewMode == ArchiveViewMode.List;

    public bool IsDetailsView => ActiveViewMode == ArchiveViewMode.Details;

    public double LargeIconCardWidth => _iconZoomLevel switch { 0 => 104, 2 => 164, _ => 128 };

    public double LargeIconPreviewWidth => _iconZoomLevel switch { 0 => 64, 2 => 120, _ => 88 };

    public double LargeIconPreviewHeight => _iconZoomLevel switch { 0 => 54, 2 => 96, _ => 72 };

    public double LargeIconGlyphWidth => _iconZoomLevel switch { 0 => 40, 2 => 64, _ => 48 };

    public double LargeIconGlyphHeight => _iconZoomLevel switch { 0 => 34, 2 => 54, _ => 42 };

    public string WindowTitle
    {
        get
        {
            if (Document is null)
            {
                return "PakScape";
            }

            var dirtyMarker = Document.IsDirty ? "*" : string.Empty;
            return $"{Document.DisplayName}{dirtyMarker} - PakScape";
        }
    }

    public string CurrentFolderPath => _currentFolder?.FullPath ?? "/";

    public bool HasModelSkinSaveOptions =>
        _selectedItems is [var item] &&
        item.Node is ArchiveFileNode file &&
        Path.GetExtension(file.Name).Equals(".mdl", StringComparison.OrdinalIgnoreCase);

    public bool HasImageSaveOptions =>
        _selectedItems is [var item] &&
        item.Node is ArchiveFileNode file &&
        ImageFormatConverter.IsSupportedSource(file.Name);

    public bool HasBspTextureSaveOptions =>
        _selectedItems is [var item] &&
        item.Node is ArchiveFileNode file &&
        Path.GetExtension(file.Name).Equals(".bsp", StringComparison.OrdinalIgnoreCase);

    public bool HasWadTextureSaveOptions =>
        _selectedItems is [var item] &&
        item.Node is ArchiveFileNode file &&
        Path.GetExtension(file.Name).Equals(".wad", StringComparison.OrdinalIgnoreCase);

    public bool HasSkyboxPreview =>
        _selectedItems is [var item] && SkyboxFaceSet.Find(item.Node) is not null;

    public async Task InitializeAsync(string? archivePath, string initialFormatId = "pak")
    {
        RefreshRecentFiles();
        LoadDocument(CreateEmptyDocument(initialFormatId));

        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            await OpenPathAsync(archivePath, confirmReplacement: false);
        }
        else
        {
            StatusText = "Ready. Open an archive or add files to a new one.";
        }
    }

    public void SetSelectedItems(IEnumerable<ArchiveItemViewModel> items)
    {
        _selectedItems = items.Distinct().ToList();
        SelectedItem = _selectedItems.Count > 0 ? _selectedItems[0] : null;
        SelectionStatus = _selectedItems.Count switch
        {
            0 => $"{CurrentItems.Count} item(s)",
            1 => $"1 selected: {_selectedItems[0].Name}",
            _ => $"{_selectedItems.Count} selected",
        };
        NotifyCommandStatesChanged();
        OnPropertyChanged(nameof(HasModelSkinSaveOptions));
        OnPropertyChanged(nameof(HasImageSaveOptions));
        OnPropertyChanged(nameof(HasBspTextureSaveOptions));
        OnPropertyChanged(nameof(HasWadTextureSaveOptions));
        OnPropertyChanged(nameof(HasSkyboxPreview));
    }

    public bool CanCopySelection => _selectedItems.Count > 0 && !IsBusy;

    public bool CanPasteIntoCurrentFolder => CanModifyCurrentFolder();

    public IReadOnlyList<ArchiveNode> SelectedNodes =>
        _selectedItems.Select(item => item.Node).ToList();

    public IReadOnlyList<ArchiveNode> InfoNodes =>
        _selectedItems.Count > 0
            ? SelectedNodes
            : _currentFolder is { } folder ? [folder] : [];

    public void SetContextTarget(ArchiveNode? node) => _contextTarget = node;

    /// <summary>Whether a drop can import into <paramref name="folder"/>, or the current folder when null.</summary>
    public bool CanDropInto(ArchiveFolderNode? folder) =>
        CanModifyCurrentFolder() && (folder is null || _folderLookup.ContainsKey(folder));

    public async Task AddDroppedPathsAsync(
        IReadOnlyList<string> paths, ArchiveFolderNode? folder = null)
    {
        if (paths.Count > 0 && CanDropInto(folder))
        {
            await ImportPathsAsync(paths, folder);
        }
    }

    /// <summary>
    /// Returns the selection in on-screen order, so dragged items land in the
    /// order they were shown rather than the order they were clicked.
    /// </summary>
    public IReadOnlyList<ArchiveNode> GetSelectedDragItems()
    {
        if (IsBusy || _selectedItems.Count == 0)
        {
            return [];
        }

        var selected = _selectedItems.ToHashSet();
        return CurrentItems.Where(selected.Contains).Select(item => item.Node).ToList();
    }

    public bool CanMoveDroppedItems(IReadOnlyList<ArchiveNode> nodes, ArchiveFolderNode destination)
    {
        // Dropping a selection back onto its own folder is a no-op, not a move.
        if (nodes.Count == 0 || !CanDropInto(destination) ||
            nodes.All(node => ReferenceEquals(node.Parent, destination)))
        {
            return false;
        }

        // Reject drops into any folder that is part of the drag selection.
        var sources = nodes.ToHashSet();
        for (ArchiveNode? folder = destination; folder is not null; folder = folder.Parent)
        {
            if (sources.Contains(folder))
            {
                return false;
            }
        }

        // Reject stale sources whose folder is no longer in this archive.
        return nodes.All(node => node.Parent is { } parent && _folderLookup.ContainsKey(parent));
    }

    public async Task<bool> MoveDroppedItemsAsync(
        IReadOnlyList<ArchiveNode> nodes, ArchiveFolderNode destination)
    {
        if (!CanMoveDroppedItems(nodes, destination))
        {
            return false;
        }

        try
        {
            var history = CaptureHistory("Move");
            var moved = nodes.Count(node => !ReferenceEquals(node.Parent, destination));
            ArchiveTreeEditor.MoveTo(nodes, destination);
            RecordMutation(history);
            MarkDirty(moved == 1
                ? $"Moved 1 item to {destination.FullPath}."
                : $"Moved {moved} items to {destination.FullPath}.");
            RefreshAfterMutation(destination);
            return true;
        }
        catch (Exception exception)
        {
            await _interactionService.ShowErrorAsync("Move Failed", exception.Message);
            return false;
        }
    }

    public IReadOnlyList<string> CopySelection(bool isCut)
    {
        var nodes = _selectedItems.Select(item => item.Node).ToList();
        if (nodes.Count == 0 || IsBusy)
        {
            return [];
        }

        try
        {
            CancelPendingClipboardTransfer();
            _pendingClipboardPayload = new ArchiveClipboardPayload(
                Guid.NewGuid(),
                ArchiveTreeEditor.CreateSnapshot(nodes),
                nodes,
                isCut);
        }
        catch (Exception exception)
        {
            _pendingClipboardPayload = null;
            StatusText = $"{(isCut ? "Cut" : "Copy")} failed: {exception.Message}";
            return [];
        }

        try
        {
            _pendingClipboardExportedPaths =
                _fileTransferService.ExportToTemporaryLocation(nodes);
            return _pendingClipboardExportedPaths;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The in-process archive snapshot still supports paste when a temporary
            // file cannot represent an archive item on the host file system.
            StatusText += $" External clipboard export unavailable: {exception.Message}";
            return [];
        }
    }

    public IReadOnlyList<string> PrepareSelectedItemsForTransfer()
    {
        if (_selectedItems.Count == 0 || IsBusy)
        {
            return [];
        }
        return _fileTransferService.ExportToTemporaryLocation(GetSelectedDragItems());
    }

    public void ReleaseTemporaryTransfer(IReadOnlyList<string> paths) =>
        _fileTransferService.ReleaseTemporaryLocation(paths);

    public bool HasInternalClipboard => _clipboardPayload is not null;

    public byte[]? InternalClipboardId => _clipboardPayload?.Id.ToByteArray();

    public byte[]? PendingClipboardId => _pendingClipboardPayload?.Id.ToByteArray();

    public void CommitClipboardTransfer()
    {
        if (_pendingClipboardPayload is not { } payload)
        {
            return;
        }

        _fileTransferService.ReleaseTemporaryLocation(_clipboardExportedPaths);
        _clipboardPayload = payload;
        _clipboardExportedPaths = _pendingClipboardExportedPaths;
        _pendingClipboardPayload = null;
        _pendingClipboardExportedPaths = [];
        StatusText = payload.IsCut
            ? $"Cut {payload.Originals.Count} item(s)."
            : $"Copied {payload.Originals.Count} item(s).";
    }

    public void CancelPendingClipboardTransfer()
    {
        _fileTransferService.ReleaseTemporaryLocation(_pendingClipboardExportedPaths);
        _pendingClipboardExportedPaths = [];
        _pendingClipboardPayload = null;
    }

    public async Task<bool> PasteInternalClipboardAsync()
    {
        if (_clipboardPayload is not { } payload || _currentFolder is null || IsBusy)
        {
            return false;
        }

        try
        {
            var history = CaptureHistory(payload.IsCut ? "Move" : "Paste");
            if (payload.IsCut && payload.Originals.All(node => ReferenceEquals(node.Parent, _currentFolder)))
            {
                ClearInternalClipboard();
                StatusText = "The cut items are already in this folder.";
                return true;
            }

            var inserted = payload.IsCut
                ? ArchiveTreeEditor.MoveTo(payload.Originals, _currentFolder)
                : ArchiveTreeEditor.CopyTo(payload.Templates, _currentFolder);
            if (inserted.Count == 0)
            {
                return false;
            }

            if (payload.IsCut)
            {
                ClearInternalClipboard();
            }
            RecordMutation(history);
            MarkDirty(payload.IsCut
                ? $"Moved {inserted.Count} item(s)."
                : $"Pasted {inserted.Count} item(s).");
            RefreshAfterMutation(inserted[0]);
            return payload.IsCut;
        }
        catch (Exception exception)
        {
            await _interactionService.ShowErrorAsync("Paste Failed", exception.Message);
            return false;
        }
    }

    public void ClearInternalClipboard()
    {
        _fileTransferService.ReleaseTemporaryLocation(_clipboardExportedPaths);
        _clipboardExportedPaths = [];
        _clipboardPayload = null;
    }

    public async Task OpenItemAsync(ArchiveItemViewModel? item)
    {
        if (item is null || IsBusy)
        {
            return;
        }

        if (item.Node is ArchiveFolderNode folder)
        {
            NavigateToFolder(folder);
            return;
        }

        if (item.Node is ArchiveFileNode file)
        {
            if (ArchivePreviewBuilder.OpensInQuickPreview(file))
            {
                QuickPreviewRequested?.Invoke(file);
                return;
            }

            // A demo has a better destination than whichever application claims .dem.
            if (IsPlayableDemo(file))
            {
                await LaunchDemoInBrowserAsync(file);
                return;
            }

            try
            {
                _fileTransferService.OpenWithDefaultApplication(file);
                StatusText = $"Opened {file.Name} in the default application.";
            }
            catch (Exception exception)
            {
                StatusText = "Could not open the selected file.";
                await _interactionService.ShowErrorAsync("Open File Failed", exception.Message);
            }
        }
    }

    public Task OpenArchiveAsync(string path) => OpenPathAsync(path, confirmReplacement: false);

    public async Task<bool> CanCloseAsync()
    {
        if (IsBusy)
        {
            await _interactionService.ShowInfoAsync(
                "Operation in Progress",
                "Wait for the current archive operation to finish before closing PakScape.");
            return false;
        }

        return await ConfirmDocumentReplacementAsync();
    }

    [RelayCommand]
    private void New() => NewWindowRequested?.Invoke("pak");

    [RelayCommand]
    private void NewPk3() => NewWindowRequested?.Invoke("pk3");

    [RelayCommand]
    private void NewKpf() => NewWindowRequested?.Invoke("kpf");

    [RelayCommand]
    private async Task OpenAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var path = await _interactionService.PickArchiveToOpenAsync();
        if (!string.IsNullOrWhiteSpace(path))
        {
            OpenWindowRequested?.Invoke(path);
        }
    }

    [RelayCommand]
    private async Task OpenRecentAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsBusy)
        {
            return;
        }

        if (!File.Exists(path))
        {
            await _interactionService.ShowErrorAsync(
                "File Not Found",
                $"The recent archive no longer exists:\n{path}");
            return;
        }

        OpenWindowRequested?.Invoke(path);
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!IsBusy)
        {
            _ = await SaveDocumentAsync(saveAs: false);
        }
    }

    private bool CanSave() => Document is { IsDirty: true } && !IsBusy;

    private bool HasIdleDocument() => Document is not null && !IsBusy;

    private bool HasIdleSelection() => _selectedItems.Count > 0 && !IsBusy;

    private bool HasSingleIdleSelection() => _selectedItems.Count == 1 && !IsBusy;

    [RelayCommand(CanExecute = nameof(HasIdleDocument))]
    private async Task SaveAsAsync()
    {
        if (!IsBusy)
        {
            _ = await SaveDocumentAsync(saveAs: true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenPakFolder))]
    private async Task OpenPakFolderAsync()
    {
        if (!CanOpenPakFolder() || Document?.FilePath is not { } archivePath)
        {
            return;
        }

        try
        {
            await FileManagerService.RevealAsync(archivePath);
            StatusText = $"Opened {Path.GetDirectoryName(Path.GetFullPath(archivePath))}";
        }
        catch (Exception exception)
        {
            await _interactionService.ShowErrorAsync("Open PAK Folder Failed", exception.Message);
        }
    }

    private bool CanOpenPakFolder()
    {
        if (IsBusy || Document?.FilePath is not { } path)
        {
            return false;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        return !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory);
    }

    [RelayCommand]
    private void Exit()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (Document is null || _undoHistory.Count == 0)
        {
            return;
        }

        var target = TakeLast(_undoHistory);
        _redoHistory.Add(new ArchiveHistoryEntry(
            target.Action,
            ArchiveTreeEditor.CreateFolderSnapshot(Document.Root),
            _currentRevision));
        TrimHistory(_redoHistory);
        RestoreHistory(target);
        StatusText = $"Undid {target.Action.ToLowerInvariant()}.";
    }

    private bool CanUndo() => _undoHistory.Count > 0 && !IsBusy && !IsInlineRenameActive;

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (Document is null || _redoHistory.Count == 0)
        {
            return;
        }

        var target = TakeLast(_redoHistory);
        _undoHistory.Add(new ArchiveHistoryEntry(
            target.Action,
            ArchiveTreeEditor.CreateFolderSnapshot(Document.Root),
            _currentRevision));
        TrimHistory(_undoHistory);
        RestoreHistory(target);
        StatusText = $"Redid {target.Action.ToLowerInvariant()}.";
    }

    private bool CanRedo() => _redoHistory.Count > 0 && !IsBusy && !IsInlineRenameActive;

    private bool IsInlineRenameActive =>
        IsRenamingArchive || _selectedItems.Any(item => item.IsRenaming);

    [RelayCommand(CanExecute = nameof(CanGetInfo))]
    private void GetInfo() => GetInfoRequested?.Invoke(this, EventArgs.Empty);

    private bool CanGetInfo() => !IsBusy && InfoNodes.Count > 0;

    [RelayCommand(CanExecute = nameof(CanModifyCurrentFolder))]
    private async Task ContextNewFolderAsync() =>
        await CreateFolderInAsync(ResolveContextDestination());

    [RelayCommand(CanExecute = nameof(CanModifyCurrentFolder))]
    private async Task ContextAddFilesAsync() =>
        await AddFilesToAsync(ResolveContextDestination());

    [RelayCommand(CanExecute = nameof(CanModifyCurrentFolder))]
    private async Task ContextAddFolderAsync() =>
        await AddFolderToAsync(ResolveContextDestination());

    [RelayCommand(CanExecute = nameof(CanModifyCurrentFolder))]
    private async Task NewFolderAsync() => await CreateFolderInAsync(_currentFolder);

    private async Task CreateFolderInAsync(ArchiveFolderNode? destination)
    {
        if (!CanModifyCurrentFolder() || destination is null)
        {
            return;
        }

        var initialName = ArchiveTreeEditor.GetAvailableName(
            destination,
            "New Folder",
            preserveExtension: false);
        try
        {
            var history = CaptureHistory("Create Folder");
            var folder = ArchiveTreeEditor.CreateFolder(destination, initialName);
            RecordMutation(history);
            MarkDirty($"Created folder '{folder.Name}'.");
            if (!ReferenceEquals(destination, _currentFolder))
            {
                NavigateToFolder(destination);
            }
            RefreshAfterMutation(folder);
            Rename();
        }
        catch (Exception exception)
        {
            await _interactionService.ShowErrorAsync("Create Folder Failed", exception.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanModifyCurrentFolder))]
    private async Task AddFilesAsync() => await AddFilesToAsync(_currentFolder);

    private async Task AddFilesToAsync(ArchiveFolderNode? destination)
    {
        if (!CanModifyCurrentFolder() || destination is null)
        {
            return;
        }

        var paths = await _interactionService.PickFilesToAddAsync();
        if (paths.Count > 0)
        {
            await ImportPathsAsync(paths, destination);
        }
    }

    [RelayCommand(CanExecute = nameof(CanModifyCurrentFolder))]
    private async Task AddFolderAsync() => await AddFolderToAsync(_currentFolder);

    private async Task AddFolderToAsync(ArchiveFolderNode? destination)
    {
        if (!CanModifyCurrentFolder() || destination is null)
        {
            return;
        }

        var path = await _interactionService.PickFolderToAddAsync();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await ImportPathsAsync([path], destination);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSingleIdleSelection))]
    private void Rename()
    {
        if (_selectedItems.Count != 1 || IsBusy)
        {
            return;
        }

        var item = _selectedItems[0];
        item.BeginRenaming();
        RenameRequested?.Invoke(this, EventArgs.Empty);
    }

    public void BeginArchiveRename()
    {
        if (!CanRenameArchive || IsRenamingArchive)
        {
            return;
        }

        ArchiveEditName = ArchiveDisplayName;
        IsRenamingArchive = true;
    }

    public void CancelArchiveRename() => IsRenamingArchive = false;

    /// <summary>Renames the archive file itself, keeping the open document pointed at it.</summary>
    public async Task<bool> CommitArchiveRenameAsync(string proposedName)
    {
        ArgumentNullException.ThrowIfNull(proposedName);
        if (!IsRenamingArchive)
        {
            return false;
        }

        IsRenamingArchive = false;
        if (Document?.FilePath is not { Length: > 0 } currentPath)
        {
            return false;
        }

        // Moving the file while it is being replaced would leave two copies behind.
        if (IsBusy)
        {
            await _interactionService.ShowInfoAsync(
                "Operation in Progress",
                "Wait for the current archive operation to finish before renaming the archive.");
            return false;
        }

        var name = proposedName.Trim();
        if (name.Length == 0)
        {
            await _interactionService.ShowErrorAsync("Rename Failed", "The name cannot be empty.");
            return false;
        }

        var currentName = Path.GetFileName(currentPath);
        if (string.Equals(currentName, name, StringComparison.Ordinal))
        {
            return true;
        }

        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            await _interactionService.ShowErrorAsync("Rename Failed", $"'{name}' is not a valid file name.");
            return false;
        }

        try
        {
            var directory = Path.GetDirectoryName(currentPath);
            if (string.IsNullOrEmpty(directory))
            {
                throw new InvalidOperationException($"'{currentPath}' has no containing folder.");
            }

            // A change of case alone may name the same file; File.Move tells the two apart.
            var targetPath = Path.Combine(directory, name);
            if (!string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase) &&
                Path.Exists(targetPath))
            {
                await _interactionService.ShowErrorAsync(
                    "Rename Failed",
                    $"'{name}' already exists in this folder.");
                return false;
            }

            /* Changing the extension leaves a file the format handlers may no longer recognize. */
            if (!string.Equals(
                    Path.GetExtension(currentName),
                    Path.GetExtension(name),
                    StringComparison.OrdinalIgnoreCase) &&
                !await _interactionService.ConfirmAsync(
                    "Change Extension",
                    $"'{name}' uses a different extension than '{currentName}'. " +
                    "The archive contents stay in their current format, and the renamed file " +
                    "may no longer open as expected. Rename anyway?",
                    "Rename"))
            {
                return false;
            }

            File.Move(currentPath, targetPath);
            Document.FilePath = targetPath;
            RecordRecentFile(targetPath);
            NotifyArchiveNameChanged();
            StatusText = $"Renamed archive to '{name}'.";
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await _interactionService.ShowErrorAsync("Rename Failed", exception.Message);
            return false;
        }
    }

    public async Task<bool> CommitItemRenameAsync(ArchiveItemViewModel item, string proposedName)
    {
        var name = proposedName.Trim();
        if (string.IsNullOrEmpty(name))
        {
            await _interactionService.ShowErrorAsync("Rename Failed", "The name cannot be empty.");
            return false;
        }

        /* Closing an untouched editor must not mark the archive dirty. */
        if (string.Equals(item.Name, name, StringComparison.Ordinal))
        {
            item.EndRenaming();
            return true;
        }

        try
        {
            var history = CaptureHistory("Rename");
            ArchiveTreeEditor.Rename(item.Node, name);
            RecordMutation(history);
            MarkDirty($"Renamed item to '{name}'.");
            item.EndRenaming();
            RefreshAfterMutation(item.Node);
            return true;
        }
        catch (Exception exception)
        {
            await _interactionService.ShowErrorAsync("Rename Failed", exception.Message);
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasIdleSelection))]
    private async Task DeleteAsync()
    {
        var items = _selectedItems.ToList();
        if (items.Count == 0 || IsBusy)
        {
            return;
        }

        var description = items.Count == 1
            ? $"'{items[0].Name}'"
            : $"these {items.Count} items";
        if (_settings.ConfirmDeletion)
        {
            var confirmed = await _interactionService.ConfirmAsync(
                items.Count == 1 ? "Delete Item" : "Delete Items",
                $"Delete {description} from this archive? Folder contents will also be removed.",
                "Delete");
            if (!confirmed)
            {
                return;
            }
        }

        try
        {
            var history = CaptureHistory("Delete");
            foreach (var item in items)
            {
                ArchiveTreeEditor.Remove(item.Node);
            }
            RecordMutation(history);
            MarkDirty(items.Count == 1 ? $"Deleted '{items[0].Name}'." : $"Deleted {items.Count} items.");
            RefreshAfterMutation();
        }
        catch (Exception exception)
        {
            await _interactionService.ShowErrorAsync("Delete Failed", exception.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasIdleSelection))]
    private async Task ExportAsync()
    {
        var items = _selectedItems.ToList();
        if (items.Count == 0 || IsBusy)
        {
            return;
        }

        var directory = await _interactionService.PickExportDirectoryAsync();
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        IsBusy = true;
        var outputs = new List<string>();
        var failures = new List<string>();
        try
        {
            StatusText = items.Count == 1
                ? $"Exporting {items[0].Name}..."
                : $"Exporting {items.Count} items...";
            foreach (var item in items)
            {
                try
                {
                    var (proceed, replaceExisting) = await ConfirmExportDestinationAsync(directory, item.Name);
                    if (!proceed)
                    {
                        continue;
                    }

                    outputs.Add(await Task.Run(() =>
                        _fileTransferService.Export(item.Node, directory, replaceExisting)));
                }
                catch (Exception exception)
                {
                    failures.Add($"{item.Name}: {exception.Message}");
                }
            }

            StatusText = outputs.Count == 1
                ? $"Exported to {outputs[0]}"
                : $"Exported {outputs.Count} items to {directory}";
        }
        finally
        {
            IsBusy = false;
        }

        await ReportFailuresAsync("Some Items Were Not Exported", failures);
    }

    /// <summary>
    /// Confirms whether an existing file or folder should be atomically replaced during export.
    /// </summary>
    private async Task<(bool Proceed, bool ReplaceExisting)> ConfirmExportDestinationAsync(string directory, string name)
    {
        var destination = Path.Combine(directory, name);
        if (!Directory.Exists(destination) && !File.Exists(destination))
        {
            return (true, false);
        }

        if (_settings.ConfirmOverwrite &&
            !await _interactionService.ConfirmAsync(
                "Replace Existing Item?",
                $"'{name}' already exists in this folder. Do you want to replace it?",
                "Replace"))
        {
            return (false, false);
        }

        return (true, true);
    }

    [RelayCommand(CanExecute = nameof(CanSaveImageAs))]
    private async Task SaveImageAsAsync(string? formatId)
    {
        if (!ImageFormatConverter.TryParseFormat(formatId, out var format) ||
            _selectedItems is not [var item] ||
            item.Node is not ArchiveFileNode file ||
            !ImageFormatConverter.IsSupportedSource(file.Name))
        {
            return;
        }

        var extension = ImageFormatConverter.ExtensionFor(format);
        var suggestedName = Path.GetFileNameWithoutExtension(file.Name) + extension;
        var outputPath = await _interactionService.PickImageSavePathAsync(
            suggestedName,
            extension.TrimStart('.'));
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusText = $"Converting {file.Name}...";
            var converted = await Task.Run(() =>
                ImageFormatConverter.Convert(file.Name, file.Data, format));
            await File.WriteAllBytesAsync(outputPath, converted);
            StatusText = $"Saved {Path.GetFileName(outputPath)}";
        }
        catch (Exception exception)
        {
            StatusText = "Image conversion failed.";
            await _interactionService.ShowErrorAsync("Save Image As Failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanSaveImageAs(string? formatId)
    {
        return !IsBusy &&
               ImageFormatConverter.TryParseFormat(formatId, out _) &&
               _selectedItems is [var item] &&
               item.Node is ArchiveFileNode file &&
               ImageFormatConverter.IsSupportedSource(file.Name);
    }

    [RelayCommand(CanExecute = nameof(CanSaveModelSkinAs))]
    private async Task SaveModelSkinAsAsync(string? formatId)
    {
        if (!ImageFormatConverter.TryParseFormat(formatId, out var format) ||
            _selectedItems is not [var item] ||
            item.Node is not ArchiveFileNode file ||
            !Path.GetExtension(file.Name).Equals(".mdl", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusText = $"Reading skins from {file.Name}...";
            var convertedSkins = await Task.Run(() =>
            {
                using var viewer = NativeModelViewer.Create(file.Data, ".mdl");
                var outputs = new List<byte[]>();
                for (var skinIndex = 0; skinIndex < viewer.Statistics.SkinCount; skinIndex++)
                {
                    var skin = viewer.GetSkin(skinIndex) ??
                        throw new InvalidDataException("The model contains an unreadable skin.");
                    outputs.Add(ImageFormatConverter.EncodeRgba(
                        skin.Width, skin.Height, skin.RgbaPixels, format));
                }
                return outputs.Count > 0
                    ? outputs
                    : throw new InvalidDataException("The model does not contain a readable skin.");
            });

            var extension = ImageFormatConverter.ExtensionFor(format);
            var baseName = Path.GetFileNameWithoutExtension(file.Name);
            if (convertedSkins.Count == 1)
            {
                var outputPath = await _interactionService.PickImageSavePathAsync(
                    baseName + "_skin" + extension,
                    extension.TrimStart('.'));
                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    return;
                }
                await File.WriteAllBytesAsync(outputPath, convertedSkins[0]);
                StatusText = $"Saved {Path.GetFileName(outputPath)}";
            }
            else
            {
                var directory = await _interactionService.PickExportDirectoryAsync();
                if (string.IsNullOrWhiteSpace(directory))
                {
                    return;
                }
                var paths = convertedSkins
                    .Select((_, index) => Path.Combine(
                        directory, $"{baseName}_skin{index + 1}{extension}"))
                    .ToList();
                if (paths.Any(File.Exists))
                {
                    throw new IOException("One or more model skin files already exist in that folder.");
                }
                for (var skinIndex = 0; skinIndex < convertedSkins.Count; skinIndex++)
                {
                    await File.WriteAllBytesAsync(paths[skinIndex], convertedSkins[skinIndex]);
                }
                StatusText = $"Saved {convertedSkins.Count} skins to {directory}";
            }
        }
        catch (Exception exception)
        {
            StatusText = "Model skin export failed.";
            await _interactionService.ShowErrorAsync("Save Model Skins As Failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanSaveModelSkinAs(string? formatId)
    {
        return !IsBusy &&
               ImageFormatConverter.TryParseFormat(formatId, out _) &&
               _selectedItems is [var item] &&
               item.Node is ArchiveFileNode file &&
               Path.GetExtension(file.Name).Equals(".mdl", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand(CanExecute = nameof(CanSaveBspTexturesAs))]
    private async Task SaveBspTexturesAsAsync(string? formatId)
    {
        if (!ImageFormatConverter.TryParseFormat(formatId, out var format) ||
            _selectedItems is not [var item] ||
            item.Node is not ArchiveFileNode file ||
            !Path.GetExtension(file.Name).Equals(".bsp", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var directory = await _interactionService.PickExportDirectoryAsync();
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusText = $"Reading textures from {file.Name}...";
            var textures = await Task.Run(() =>
            {
                using var viewer = NativeModelViewer.Create(file.Data, ".bsp");
                var outputs = new List<(string Name, byte[] Data)>();
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var textureIndex = 0; textureIndex < viewer.EmbeddedTextureCount; textureIndex++)
                {
                    var texture = viewer.GetEmbeddedTexture(textureIndex) ??
                        throw new InvalidDataException("The BSP contains an unreadable texture.");
                    var baseName = ImageFormatConverter.SafeTextureFileStem(
                        texture.Name, textureIndex);
                    var uniqueName = baseName;
                    for (var duplicate = 2; !usedNames.Add(uniqueName); duplicate++)
                    {
                        uniqueName = $"{baseName}_{duplicate}";
                    }
                    outputs.Add((
                        uniqueName,
                        ImageFormatConverter.EncodeRgba(
                            texture.Width, texture.Height, texture.RgbaPixels, format)));
                }
                return outputs.Count > 0
                    ? outputs
                    : throw new InvalidDataException("The BSP does not contain readable textures.");
            });

            var extension = ImageFormatConverter.ExtensionFor(format);
            var paths = textures
                .Select(texture => Path.Combine(directory, texture.Name + extension))
                .ToList();
            if (paths.Any(File.Exists))
            {
                throw new IOException("One or more BSP texture files already exist in that folder.");
            }
            for (var index = 0; index < textures.Count; index++)
            {
                await File.WriteAllBytesAsync(paths[index], textures[index].Data);
            }
            StatusText = $"Saved {textures.Count} textures to {directory}";
        }
        catch (Exception exception)
        {
            StatusText = "BSP texture export failed.";
            await _interactionService.ShowErrorAsync(
                "Save BSP Textures As Failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanSaveBspTexturesAs(string? formatId)
    {
        return !IsBusy &&
               ImageFormatConverter.TryParseFormat(formatId, out _) &&
               _selectedItems is [var item] &&
               item.Node is ArchiveFileNode file &&
               Path.GetExtension(file.Name).Equals(".bsp", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand(CanExecute = nameof(CanSaveWadTexturesAs))]
    private async Task SaveWadTexturesAsAsync(string? formatId)
    {
        if (!ImageFormatConverter.TryParseFormat(formatId, out var format) ||
            _selectedItems is not [var item] ||
            item.Node is not ArchiveFileNode file ||
            !Path.GetExtension(file.Name).Equals(".wad", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var directory = await _interactionService.PickExportDirectoryAsync();
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusText = $"Reading textures from {file.Name}...";
            var textures = await Task.Run(() =>
            {
                var outputs = new List<(string Name, byte[] Data)>();
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var extracted = WadTextureExtractor.Extract(file.Data);
                for (var textureIndex = 0; textureIndex < extracted.Count; textureIndex++)
                {
                    var texture = extracted[textureIndex];
                    var baseName = ImageFormatConverter.SafeTextureFileStem(
                        texture.Name, textureIndex);
                    var uniqueName = baseName;
                    for (var duplicate = 2; !usedNames.Add(uniqueName); duplicate++)
                    {
                        uniqueName = $"{baseName}_{duplicate}";
                    }
                    outputs.Add((
                        uniqueName,
                        ImageFormatConverter.EncodeRgba(
                            texture.Width, texture.Height, texture.RgbaPixels, format)));
                }
                return outputs.Count > 0
                    ? outputs
                    : throw new InvalidDataException("The WAD does not contain readable mip textures.");
            });

            var extension = ImageFormatConverter.ExtensionFor(format);
            var paths = textures
                .Select(texture => Path.Combine(directory, texture.Name + extension))
                .ToList();
            if (paths.Any(File.Exists))
            {
                throw new IOException("One or more WAD texture files already exist in that folder.");
            }
            for (var index = 0; index < textures.Count; index++)
            {
                await File.WriteAllBytesAsync(paths[index], textures[index].Data);
            }
            StatusText = $"Saved {textures.Count} textures to {directory}";
        }
        catch (Exception exception)
        {
            StatusText = "WAD texture export failed.";
            await _interactionService.ShowErrorAsync(
                "Save WAD Textures As Failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanSaveWadTexturesAs(string? formatId)
    {
        return !IsBusy &&
               ImageFormatConverter.TryParseFormat(formatId, out _) &&
               _selectedItems is [var item] &&
               item.Node is ArchiveFileNode file &&
               Path.GetExtension(file.Name).Equals(".wad", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPlayableDemo(ArchiveFileNode file) =>
        file.Data.LongLength <= DemoPlaybackHandoff.MaximumSessionBytes &&
        string.Equals(Path.GetExtension(file.Name), ".dem", StringComparison.OrdinalIgnoreCase);

    private bool CanPlayDemoInBrowser()
    {
        return !IsBusy &&
               _selectedItems is [var item] &&
               item.Node is ArchiveFileNode file &&
               IsPlayableDemo(file);
    }

    [RelayCommand(CanExecute = nameof(CanPlayDemoInBrowser))]
    private async Task PlayDemoInBrowserAsync()
    {
        if (_selectedItems is [var item] && item.Node is ArchiveFileNode file)
        {
            await LaunchDemoInBrowserAsync(file);
        }
    }

    /// <summary>
    /// Publishes the demo on a loopback socket and opens the web player on it. The demo is
    /// never uploaded: the browser fetches it back from this machine.
    /// </summary>
    private async Task LaunchDemoInBrowserAsync(ArchiveFileNode file)
    {
        try
        {
            var summary = QuakeDemoInspector.Inspect(file.Data);
            var uri = DemoPlaybackHandoff.BuildLaunchUri(
                new DemoPlaybackAsset(file.Name, file.Data),
                DemoPlaybackPackages.Build(
                    Document,
                    summary?.Segments.Select(segment => segment.Map) ?? [],
                    DemoPlaybackHandoff.MaximumSessionBytes - file.Data.Length),
                summary,
                LoopbackAssetServer.Shared);

            Process.Start(new ProcessStartInfo("xdg-open", uri.AbsoluteUri) { UseShellExecute = false });
            StatusText = $"Opened {file.Name} in your browser.";
        }
        catch (Exception exception)
        {
            await ReportFailuresAsync("Play Demo Failed", [exception.Message]);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSingleIdleSelection))]
    private async Task OpenSelectedAsync()
    {
        if (_selectedItems.Count == 1)
        {
            await OpenItemAsync(_selectedItems[0]);
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void Up()
    {
        if (!IsBusy && _currentFolder?.Parent is { } parent)
        {
            NavigateToFolder(parent);
        }
    }

    private bool CanGoUp() => !IsBusy && _currentFolder?.Parent is not null;

    private bool IsReachableHistoryFolder(ArchiveFolderNode folder) =>
        !ReferenceEquals(folder, _currentFolder) && _folderLookup.ContainsKey(folder);

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Back()
    {
        while (_backHistory.TryPop(out var folder))
        {
            if (ReferenceEquals(folder, _currentFolder) ||
                !_folderLookup.TryGetValue(folder, out var folderViewModel))
            {
                continue;
            }
            if (_currentFolder is { } current)
            {
                _forwardHistory.Push(current);
            }
            SelectFolderCore(folderViewModel);
            NotifyNavigationStateChanged();
            return;
        }
        NotifyNavigationStateChanged();
    }

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void Forward()
    {
        while (_forwardHistory.TryPop(out var folder))
        {
            if (ReferenceEquals(folder, _currentFolder) ||
                !_folderLookup.TryGetValue(folder, out var folderViewModel))
            {
                continue;
            }
            if (_currentFolder is { } current)
            {
                _backHistory.Push(current);
            }
            SelectFolderCore(folderViewModel);
            NotifyNavigationStateChanged();
            return;
        }
        NotifyNavigationStateChanged();
    }

    [RelayCommand(CanExecute = nameof(HasIdleDocument))]
    private void Refresh()
    {
        if (!IsBusy)
        {
            RebuildFolderTree(_currentFolder ?? Document?.Root);
            StatusText = "Refreshed current folder.";
        }
    }

    /// <summary>Sorts every view by a column, reversing the order when it is already sorted by it.</summary>
    public void SortBy(ArchiveSortColumn column)
    {
        _sortDescending = _sortColumn == column && !_sortDescending;
        _sortColumn = column;
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(IsSortDescending));
        RebuildCurrentItems(_selectedItems.FirstOrDefault()?.Node);
    }

    [RelayCommand]
    private void ShowLargeIcons() => SetViewMode(ArchiveViewMode.LargeIcons);

    [RelayCommand]
    private void ShowSmallIcons() => SetViewMode(ArchiveViewMode.SmallIcons);

    [RelayCommand]
    private void ShowList() => SetViewMode(ArchiveViewMode.List);

    [RelayCommand]
    private void ShowDetails() => SetViewMode(ArchiveViewMode.Details);

    [RelayCommand(CanExecute = nameof(CanZoomInIcons))]
    private void ZoomInIcons() => SetIconZoomLevel(_iconZoomLevel + 1);

    private bool CanZoomInIcons() =>
        ActiveViewMode == ArchiveViewMode.LargeIcons && _iconZoomLevel < 2 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanZoomOutIcons))]
    private void ZoomOutIcons() => SetIconZoomLevel(_iconZoomLevel - 1);

    private bool CanZoomOutIcons() =>
        ActiveViewMode == ArchiveViewMode.LargeIcons && _iconZoomLevel > 0 && !IsBusy;

    private void SetIconZoomLevel(int level)
    {
        _iconZoomLevel = Math.Clamp(level, 0, 2);
        OnPropertyChanged(nameof(LargeIconCardWidth));
        OnPropertyChanged(nameof(LargeIconPreviewWidth));
        OnPropertyChanged(nameof(LargeIconPreviewHeight));
        OnPropertyChanged(nameof(LargeIconGlyphWidth));
        OnPropertyChanged(nameof(LargeIconGlyphHeight));
        ZoomInIconsCommand.NotifyCanExecuteChanged();
        ZoomOutIconsCommand.NotifyCanExecuteChanged();
        StatusText = $"Icon size: {_iconZoomLevel + 1} of 3";
    }

    [RelayCommand]
    private async Task AboutAsync()
    {
        await _interactionService.ShowAboutAsync();
    }

    [RelayCommand]
    private void Settings()
    {
        _interactionService.ShowSettings();
    }

    private async Task OpenPathAsync(string path, bool confirmReplacement)
    {
        if (confirmReplacement && !await ConfirmDocumentReplacementAsync())
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusText = "Opening archive...";
            var document = await _archiveService.OpenAsync(path);
            LoadDocument(document);
            RecordRecentFile(path);
            StatusText = $"Opened {Path.GetFileName(path)}";
        }
        catch (Exception exception)
        {
            StatusText = "Open failed.";
            await _interactionService.ShowErrorAsync("Open Failed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<bool> SaveDocumentAsync(bool saveAs)
    {
        if (Document is null)
        {
            return false;
        }

        var path = Document.FilePath;
        if (saveAs || string.IsNullOrWhiteSpace(path))
        {
            var extension = $".{Document.FormatId.ToLowerInvariant()}";
            var suggestedName = string.IsNullOrWhiteSpace(Document.FilePath)
                ? $"Untitled{extension}"
                : Path.GetFileName(Document.FilePath);
            path = await _interactionService.PickArchiveSavePathAsync(
                suggestedName,
                Document.FormatId,
                Document.FilePath);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            IsBusy = true;
            StatusText = "Saving archive...";
            var backupWarning = _settings.BackupBeforeSave
                ? await Task.Run(() => ArchiveBackup.TryCreate(path))
                : null;
            // A rename still being typed can land while the archive is written. It is not
            // part of this save, so it has to leave the archive marked as changed.
            var savingRevision = _currentRevision;
            await _archiveService.SaveAsync(Document, path);
            _savedRevision = savingRevision;
            Document.IsDirty = _currentRevision != _savedRevision;
            RecordRecentFile(path);
            RebuildFolderTree(_currentFolder ?? Document.Root);
            NotifyArchiveNameChanged();
            StatusText = $"Saved {Path.GetFileName(path)}";
            if (backupWarning is not null)
            {
                await _interactionService.ShowInfoAsync("Archive saved without a backup", backupWarning);
            }
            return true;
        }
        catch (Exception exception)
        {
            StatusText = "Save failed.";
            await _interactionService.ShowErrorAsync("Save Failed", exception.Message);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<bool> ConfirmDocumentReplacementAsync()
    {
        if (Document?.IsDirty != true)
        {
            return true;
        }

        return await _interactionService.ConfirmSaveChangesAsync(Document.DisplayName) switch
        {
            SaveChangesDecision.Discard => true,
            SaveChangesDecision.Cancel => false,
            SaveChangesDecision.Save => await SaveDocumentAsync(saveAs: false),
            _ => false,
        };
    }

    private void LoadDocument(ArchiveDocument document)
    {
        IsRenamingArchive = false;
        _contextTarget = null;
        _folderLookup.Clear();
        _undoHistory.Clear();
        _redoHistory.Clear();
        _nextRevision = 0;
        _currentRevision = 0;
        _savedRevision = 0;
        _backHistory.Clear();
        _forwardHistory.Clear();
        _currentFolder = null;
        _selectedFolder = null;
        CurrentItems.Clear();
        SetSelectedItems([]);
        _thumbnailService.Reset();
        NotifyNavigationStateChanged();
        Document = document;
        SearchText = string.Empty;
        RebuildFolderTree(document.Root);
        SetSelectedItems([]);
        NotifyNavigationStateChanged();
        OnPropertyChanged(nameof(WindowTitle));
        ArchiveTreeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildFolderTree(ArchiveFolderNode? folderToSelect, ArchiveNode? nodeToSelect = null)
    {
        if (Document is null)
        {
            return;
        }

        // Matched by path because undo and redo replace the folders themselves.
        var expandedPaths = _folderLookup.Values
            .Where(folder => folder.IsExpanded)
            .Select(folder => folder.Folder.FullPath)
            .ToHashSet(StringComparer.Ordinal);
        _folderLookup.Clear();
        FolderRoots.Clear();

        var rootViewModel = BuildFolderTree(
            Document.Root,
            Document.DisplayName,
            expandedPaths);
        rootViewModel.IsExpanded = true;
        // Expand the path before binding the rebuilt tree so the selection is visible.
        for (var parent = folderToSelect?.Parent; parent is not null; parent = parent.Parent)
        {
            if (_folderLookup.TryGetValue(parent, out var ancestor))
            {
                ancestor.IsExpanded = true;
            }
        }
        FolderRoots.Add(rootViewModel);
        var selected = folderToSelect is not null && _folderLookup.TryGetValue(folderToSelect, out var match)
            ? match
            : rootViewModel;
        SelectFolderCore(selected, nodeToSelect);
    }

    private FolderNodeViewModel BuildFolderTree(
        ArchiveFolderNode folder,
        string displayName,
        HashSet<string> expandedPaths)
    {
        var viewModel = new FolderNodeViewModel(
            folder, displayName, expandedPaths.Contains(folder.FullPath));
        _folderLookup[folder] = viewModel;
        foreach (var child in folder.Folders.OrderBy(
                     candidate => candidate.Name,
                     StringComparer.OrdinalIgnoreCase))
        {
            viewModel.Children.Add(BuildFolderTree(child, child.Name, expandedPaths));
        }
        return viewModel;
    }

    private void SelectFolderCore(FolderNodeViewModel folder, ArchiveNode? nodeToSelect = null)
    {
        _selectedFolder = folder;
        OnPropertyChanged(nameof(SelectedFolder));
        _currentFolder = folder.Folder;
        OnPropertyChanged(nameof(CurrentFolderPath));
        RebuildCurrentItems(nodeToSelect);
    }

    /// <summary>
    /// Waits for a pause in typing before searching the archive. Clearing the search is
    /// immediate, and any other rebuild already uses the latest text and cancels the wait.
    /// </summary>
    private void ScheduleSearch()
    {
        _searchTimer.Stop();
        if (IsSearchActive)
        {
            _searchTimer.Start();
        }
        else
        {
            RebuildCurrentItems();
        }
    }

    private void RebuildCurrentItems(ArchiveNode? nodeToSelect = null)
    {
        _searchTimer.Stop();
        CurrentItems.Clear();
        if (_currentFolder is null || Document is null)
        {
            OnPropertyChanged(nameof(SearchResultText));
            OnPropertyChanged(nameof(HasNoSearchResults));
            return;
        }

        var query = SearchText.Trim();
        var searchAllPaths = query.Length > 0;
        var nodes = searchAllPaths
            ? EnumerateDescendants(Document.Root).Where(new ArchiveSearchQuery(query).Matches)
            : _currentFolder.Children;
        var items = SortItems(nodes
            .Select(node => new ArchiveItemViewModel(
                node,
                ArchiveThumbnailService.CanCreateThumbnail(node)
                    ? () => _thumbnailService.GetThumbnail(node)
                    : null,
                searchAllPaths ? node.FullPath : null)));
        foreach (var item in items)
        {
            item.PropertyChanged += OnItemPropertyChanged;
            CurrentItems.Add(item);
        }

        OnPropertyChanged(nameof(SearchResultText));
        OnPropertyChanged(nameof(HasNoSearchResults));

        var selectedItem = nodeToSelect is null
            ? null
            : CurrentItems.FirstOrDefault(item => ReferenceEquals(item.Node, nodeToSelect));
        SetSelectedItems(selectedItem is null ? [] : [selectedItem]);
        StatusText = searchAllPaths
            ? $"{CurrentItems.Count} search result(s) in {ArchiveDisplayName}"
            : $"{CurrentItems.Count} item(s) in {CurrentFolderPath}";
    }

    /// <summary>Orders items by the current sort column, folders first as on macOS.</summary>
    private List<ArchiveItemViewModel> SortItems(IEnumerable<ArchiveItemViewModel> items)
    {
        var sorted = items.ToList();
        sorted.Sort((left, right) =>
        {
            if (left.IsFolder != right.IsFolder)
            {
                return left.IsFolder ? -1 : 1;
            }

            var comparison = _sortColumn switch
            {
                ArchiveSortColumn.Type => CompareText(left.TypeText, right.TypeText),
                ArchiveSortColumn.Details => CompareText(left.DetailsText, right.DetailsText),
                ArchiveSortColumn.Size => left.SizeBytes.CompareTo(right.SizeBytes),
                ArchiveSortColumn.Modified => left.ModifiedSortValue.CompareTo(right.ModifiedSortValue),
                _ => 0,
            };
            if (comparison == 0)
            {
                comparison = CompareText(left.Name, right.Name);
            }
            // Search results can repeat a name, and List.Sort does not keep equal items in order.
            if (comparison == 0)
            {
                comparison = string.CompareOrdinal(left.SearchPath, right.SearchPath);
            }
            return _sortDescending ? -comparison : comparison;
        });
        return sorted;
    }

    private static int CompareText(string left, string right) =>
        StringComparer.OrdinalIgnoreCase.Compare(left, right);

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ArchiveItemViewModel.IsRenaming))
        {
            UndoCommand.NotifyCanExecuteChanged();
            RedoCommand.NotifyCanExecuteChanged();
        }
    }

    private static IEnumerable<ArchiveNode> EnumerateDescendants(ArchiveFolderNode root)
    {
        var pending = new Stack<ArchiveNode>(root.Children.Reverse());
        while (pending.TryPop(out var node))
        {
            yield return node;
            if (node is ArchiveFolderNode folder)
            {
                foreach (var child in folder.Children.Reverse())
                {
                    pending.Push(child);
                }
            }
        }
    }

    private void RefreshAfterMutation(ArchiveNode? nodeToSelect = null)
    {
        var status = StatusText;
        var currentFolder = _currentFolder;
        CurrentItems.Clear();
        SetSelectedItems([]);
        _thumbnailService.Reset();
        RebuildFolderTree(currentFolder, nodeToSelect);
        StatusText = status;
        ArchiveTreeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void MarkDirty(string status)
    {
        if (Document is null)
        {
            return;
        }

        Document.IsDirty = true;
        OnPropertyChanged(nameof(WindowTitle));
        SaveCommand.NotifyCanExecuteChanged();
        StatusText = status;
    }

    private void NavigateToFolder(ArchiveFolderNode folder)
    {
        if (IsSearchActive)
        {
            SearchText = string.Empty;
        }
        if (ReferenceEquals(folder, _currentFolder) ||
            !_folderLookup.TryGetValue(folder, out var folderViewModel))
        {
            return;
        }
        if (_currentFolder is { } current)
        {
            _backHistory.Push(current);
            _forwardHistory.Clear();
        }
        SelectFolderCore(folderViewModel);
        for (var parent = folder.Parent; parent is not null; parent = parent.Parent)
        {
            _folderLookup[parent].IsExpanded = true;
        }
        folderViewModel.IsExpanded = true;
        NotifyNavigationStateChanged();
    }

    private bool CanModifyCurrentFolder()
    {
        return Document is not null && _currentFolder is not null && !IsBusy;
    }

    private ArchiveFolderNode? ResolveContextDestination() =>
        _contextTarget as ArchiveFolderNode ?? _currentFolder;

    private void NotifyNavigationStateChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        NotifyCommandStatesChanged();
    }

    /// <summary>Refreshes everything that shows the archive's file name.</summary>
    private void NotifyArchiveNameChanged()
    {
        if (Document is { } document &&
            _folderLookup.TryGetValue(document.Root, out var root))
        {
            root.DisplayName = document.DisplayName;
        }
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ArchiveDisplayName));
        OnPropertyChanged(nameof(CanRenameArchive));
        OnPropertyChanged(nameof(ArchiveNameToolTip));
        OnPropertyChanged(nameof(SearchPlaceholder));
        NotifyCommandStatesChanged();
    }

    private void NotifyCommandStatesChanged()
    {
        IRelayCommand[] commands =
        [
            SaveCommand, SaveAsCommand, OpenPakFolderCommand,
            UndoCommand, RedoCommand,
            AddFilesCommand, AddFolderCommand, NewFolderCommand,
            ContextAddFilesCommand, ContextAddFolderCommand, ContextNewFolderCommand,
            OpenSelectedCommand, RenameCommand, DeleteCommand, ExportCommand, GetInfoCommand,
            SaveImageAsCommand, SaveModelSkinAsCommand, SaveBspTexturesAsCommand, SaveWadTexturesAsCommand,
            PlayDemoInBrowserCommand,
            BackCommand, ForwardCommand, UpCommand, RefreshCommand,
            ZoomInIconsCommand, ZoomOutIconsCommand,
        ];
        foreach (var command in commands)
        {
            command.NotifyCanExecuteChanged();
        }
    }

    private void SetViewMode(ArchiveViewMode mode)
    {
        ActiveViewMode = mode;
        StatusText = $"View mode: {mode}";
    }

    private void RecordRecentFile(string path)
    {
        _recentFilesService.Add(path);
        RefreshRecentFiles();
    }

    private void RefreshRecentFiles()
    {
        RecentFiles.Clear();
        foreach (var path in _recentFilesService.GetRecentFiles())
        {
            RecentFiles.Add(path);
        }
    }

    private async Task ImportPathsAsync(
        IReadOnlyList<string> paths,
        ArchiveFolderNode? requestedDestination = null)
    {
        var destination = requestedDestination ?? _currentFolder;
        if (destination is null)
        {
            return;
        }

        var history = CaptureHistory(paths.Count == 1 ? "Add Item" : "Add Items");
        var imported = new List<ArchiveNode>();
        var failures = new List<string>();
        try
        {
            IsBusy = true;
            StatusText = paths.Count == 1 ? "Adding item..." : $"Adding {paths.Count} items...";
            foreach (var path in paths)
            {
                try
                {
                    var existing = destination.Children.FirstOrDefault(child =>
                        string.Equals(child.Name, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),
                            StringComparison.OrdinalIgnoreCase));
                    var decision = existing is null
                        ? ImportConflictDecision.KeepBoth
                        : await _interactionService.ResolveImportConflictAsync(existing.Name, existing is ArchiveFolderNode);
                    if (decision == ImportConflictDecision.Cancel)
                    {
                        break;
                    }
                    if (decision == ImportConflictDecision.Skip)
                    {
                        continue;
                    }
                    /*
                     * A replacement is staged in a detached root so the incoming item is
                     * read in full before the original goes away. The original is handed
                     * to the import so the archive's limits are still measured against
                     * the real document, less the item on its way out.
                     */
                    var replacing = decision == ImportConflictDecision.Replace ? existing : null;
                    var importDestination = replacing is null
                        ? destination
                        : ArchiveFolderNode.CreateRoot();
                    var node = await Task.Run(() =>
                    {
                        var attributes = File.GetAttributes(path);
                        return attributes.HasFlag(FileAttributes.Directory)
                            ? (ArchiveNode)_fileTransferService.ImportDirectory(importDestination, path, replacing)
                            : _fileTransferService.ImportFile(importDestination, path, replacing);
                    });
                    if (replacing is not null)
                    {
                        // Read and validate the incoming item before removing the original.
                        node = ArchiveTreeEditor.ReplaceWith(replacing, node);
                        imported.Remove(replacing);
                    }
                    imported.Add(node);
                }
                catch (Exception exception)
                {
                    failures.Add($"{Path.GetFileName(path)}: {exception.Message}");
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        if (imported.Count > 0)
        {
            RecordMutation(history);
            MarkDirty(imported.Count == 1 ? "Added 1 item." : $"Added {imported.Count} items.");
            if (!ReferenceEquals(destination, _currentFolder))
            {
                NavigateToFolder(destination);
            }
            RefreshAfterMutation(imported[0]);
        }
        if (imported.Count == 0)
        {
            StatusText = "No items were added.";
        }
        await ReportFailuresAsync("Some Items Were Not Added", failures);
    }

    private async Task ReportFailuresAsync(string title, List<string> failures)
    {
        if (failures.Count == 0)
        {
            return;
        }

        var visible = failures.Take(5).ToList();
        if (failures.Count > visible.Count)
        {
            visible.Add($"...and {failures.Count - visible.Count} more.");
        }
        await _interactionService.ShowErrorAsync(title, string.Join(Environment.NewLine, visible));
    }

    private static ArchiveDocument CreateEmptyDocument(string formatId)
    {
        return new ArchiveDocument { FormatId = formatId };
    }

    private ArchiveHistoryEntry CaptureHistory(string action)
    {
        var document = Document
            ?? throw new InvalidOperationException("No archive is open.");
        return new ArchiveHistoryEntry(
            action,
            ArchiveTreeEditor.CreateFolderSnapshot(document.Root),
            _currentRevision);
    }

    private void RecordMutation(ArchiveHistoryEntry history)
    {
        _undoHistory.Add(history);
        TrimHistory(_undoHistory);
        _redoHistory.Clear();
        _currentRevision = ++_nextRevision;
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    private void RestoreHistory(ArchiveHistoryEntry entry)
    {
        if (Document is null)
        {
            return;
        }

        var restoredFolder = ArchiveTreeEditor.RestoreFolderSnapshot(Document.Root, entry.Root, _currentFolder);
        _currentRevision = entry.Revision;
        Document.IsDirty = _currentRevision != _savedRevision;
        ClearInternalClipboard();
        _backHistory.Clear();
        _forwardHistory.Clear();
        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
        OnPropertyChanged(nameof(IsSearchActive));
        // Restoring history replaces node identities, so discard thumbnails
        // holding the old nodes just as an ordinary mutation does.
        _currentFolder = restoredFolder;
        RefreshAfterMutation();
        OnPropertyChanged(nameof(WindowTitle));
        NotifyNavigationStateChanged();
    }

    private static T TakeLast<T>(List<T> items)
    {
        var index = items.Count - 1;
        var item = items[index];
        items.RemoveAt(index);
        return item;
    }

    private static void TrimHistory(List<ArchiveHistoryEntry> history)
    {
        if (history.Count > MaximumHistoryEntries)
        {
            history.RemoveAt(0);
        }
    }

    private sealed record ArchiveClipboardPayload(
        Guid Id,
        IReadOnlyList<ArchiveNode> Templates,
        IReadOnlyList<ArchiveNode> Originals,
        bool IsCut);

    private sealed record ArchiveHistoryEntry(
        string Action,
        ArchiveFolderNode Root,
        int Revision);
}
