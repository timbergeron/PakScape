using System.Collections.Specialized;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PakScape.Linux.Models;
using PakScape.Linux.Services;
using PakScape.Linux.ViewModels;
using PakStudio.Core.Interfaces;
using PakStudio.Core.Nodes;
using PakStudio.Core.Preview;
using PakStudio.Core.Validation;

namespace PakScape.Linux.Views;

public partial class MainWindow : Window
{
    private const double FolderPaneCollapseThreshold = 120;
    private const double FolderPaneReopenWidth = 220;
    private const double FolderPaneIndicatorDragThreshold = 4;
    private const double FolderPaneMinContentWidth = 260;
    private static readonly TimeSpan FolderPaneAnimationDuration = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan FolderPaneAnimationInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan TypeSelectionResetInterval = TimeSpan.FromSeconds(1);

    /* No portable way to read the desktop double-click time; this matches the GTK default. */
    private static readonly TimeSpan RenameClickDelay = TimeSpan.FromMilliseconds(500);

    private static readonly DataFormat<byte[]> ArchiveClipboardFormat =
        DataFormat.CreateBytesApplicationFormat("org.pakscape.archive-clipboard-id");
    // Marks a drag that started in this window, so dropping on a folder moves instead of copying.
    private static readonly DataFormat<byte[]> ArchiveItemDragFormat =
        DataFormat.CreateBytesApplicationFormat("org.pakscape.archive-item-drag");
    private const string DropTargetClass = "drop-target";
    private const double DragAutoScrollMargin = 24;
    private MainWindowViewModel? _viewModel;
    private IArchiveFileTransferService? _fileTransferService;
    private string? _startupPath;
    private string _initialFormatId = "pak";
    private bool _closeConfirmed;
    private bool _isCloseConfirmationPending;
    private PreviewWindow? _previewWindow;
    private PointerPressedEventArgs? _dragTriggerEvent;
    private Point? _dragStartPoint;
    private Control? _dragSource;
    private bool _isStartingDrag;
    private ArchiveItemDrag? _archiveItemDrag;
    private Control? _dropHighlight;
    private Control? _deferredSelectionItem;
    private bool _isSynchronizingSelection;
    private bool _isFolderPaneIndicatorPressed;
    private bool _isDraggingFolderPaneIndicator;
    private bool _suppressFolderPaneIndicatorClick;
    private double _folderPaneIndicatorPressX;
    private DispatcherTimer? _folderPaneAnimationTimer;
    private DateTimeOffset _folderPaneAnimationStartedAt;
    private double _folderPaneAnimationFrom;
    private double _folderPaneAnimationTo;
    private bool _folderPaneAnimationCollapses;
    private bool _isCommittingRename;
    private double _lastExpandedFolderPaneWidth = 280;
    private string _typeSelectionBuffer = string.Empty;
    private DateTimeOffset _lastTypeSelectionInput;
    private readonly DispatcherTimer _renameClickTimer = new() { Interval = RenameClickDelay };
    private ArchiveItemViewModel? _renameClickCandidate;
    private ArchiveItemViewModel? _pendingRenameItem;
    private Control? _renameClickSource;
    private Point? _renameClickOrigin;
    private readonly ItemInfoWindowService _itemInfoWindows;
    private XdgDetailsColumnLayoutService? _columnLayoutService;
    private double[] _pressedColumnWidths = [];
    private TextBox? _editMenuTarget;

    public MainWindow()
    {
        InitializeComponent();
        _itemInfoWindows = new ItemInfoWindowService(this);
        AddHandler(InputElement.GotFocusEvent, OnFocusMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(InputElement.KeyDownEvent, OnArchiveShortcut, RoutingStrategies.Tunnel);
        ArchiveGrid.AddHandler(
            InputElement.KeyDownEvent,
            OnArchiveGridKeyDown,
            RoutingStrategies.Tunnel);
        /* Every view can drag its selection out to the desktop or onto an archive folder. */
        foreach (var itemsView in new Control[] { LargeIconsList, SmallIconsList, ArchiveList, ArchiveGrid })
        {
            itemsView.AddHandler(
                InputElement.PointerPressedEvent,
                OnArchiveGridPointerPressed,
                RoutingStrategies.Tunnel);
            itemsView.AddHandler(
                InputElement.PointerMovedEvent,
                OnArchiveGridPointerMoved,
                RoutingStrategies.Tunnel);
            itemsView.AddHandler(
                InputElement.PointerReleasedEvent,
                OnArchiveGridPointerReleased,
                RoutingStrategies.Tunnel);
        }
        ArchiveGrid.AddHandler(
            InputElement.PointerPressedEvent,
            (_, _) => _pressedColumnWidths = GetDetailsColumnWidths(),
            RoutingStrategies.Tunnel);
        ArchiveGrid.AddHandler(
            InputElement.PointerReleasedEvent,
            (_, _) => SaveResizedDetailsColumns(),
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        FolderSplitter.DragStarted += OnFolderSplitterDragStarted;
        FolderSplitter.DragCompleted += OnFolderSplitterDragCompleted;

        AddHandler(
            InputElement.PointerPressedEvent,
            OnWindowPointerPressed,
            RoutingStrategies.Tunnel);

        /* Tunnel so the pressed handler sees the selection as it was before the click. */
        foreach (var itemsView in new Control[] { LargeIconsList, SmallIconsList, ArchiveList, ArchiveGrid })
        {
            itemsView.AddHandler(
                InputElement.PointerPressedEvent,
                OnArchiveItemRenameClickPressed,
                RoutingStrategies.Tunnel);
            itemsView.AddHandler(
                InputElement.PointerReleasedEvent,
                OnArchiveItemRenameClickReleased,
                RoutingStrategies.Tunnel);
        }
        _renameClickTimer.Tick += OnRenameClickTimerTick;
    }

    public void Configure(
        MainWindowViewModel viewModel,
        IArchiveFileTransferService fileTransferService,
        string? startupPath,
        string initialFormatId = "pak",
        XdgDetailsColumnLayoutService? columnLayoutService = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(fileTransferService);
        if (_viewModel is not null)
        {
            throw new InvalidOperationException("The main window has already been configured.");
        }

        _viewModel = viewModel;
        _fileTransferService = fileTransferService;
        _startupPath = startupPath;
        _initialFormatId = initialFormatId;
        _columnLayoutService = columnLayoutService;
        DataContext = viewModel;
        ApplyDetailsColumnLayout(columnLayoutService?.Load() ?? []);
        UpdateDetailsColumnHeaders();
        viewModel.ArchiveTreeChanged += (_, _) =>
            _itemInfoWindows.CloseMissingFrom(viewModel.Document?.Root);
        AttachArchiveContextMenus(viewModel);

        Opened += OnOpened;
        Closing += OnClosing;
        viewModel.CloseRequested += OnCloseRequested;
        viewModel.GetInfoRequested += OnGetInfoRequested;
        viewModel.QuickPreviewRequested += node => ShowQuickPreview([node]);
        viewModel.RenameRequested += OnRenameRequested;
        viewModel.NewWindowRequested += OnNewWindowRequested;
        viewModel.OpenWindowRequested += OnOpenWindowRequested;
        viewModel.RecentFiles.CollectionChanged += OnRecentFilesChanged;
        RebuildRecentFilesMenu();
    }

    private void AttachArchiveContextMenus(MainWindowViewModel viewModel)
    {
        LargeIconsList.ContextMenu = CreateArchiveContextMenu(viewModel);
        SmallIconsList.ContextMenu = CreateArchiveContextMenu(viewModel);
        ArchiveList.ContextMenu = CreateArchiveContextMenu(viewModel);
        ArchiveGrid.ContextMenu = CreateArchiveContextMenu(viewModel);
    }

    private ContextMenu CreateArchiveContextMenu(MainWindowViewModel viewModel)
    {
        var quickPreview = CreateMenuItem("Quick Preview", OnQuickPreviewClick, "Space");
        var viewSkybox = CreateMenuItem("View Skybox", OnViewSkyboxClick);
        var cut = CreateMenuItem("Cut", OnCutClick, "Ctrl+X");
        var copy = CreateMenuItem("Copy", OnCopyClick, "Ctrl+C");
        var paste = CreateMenuItem("Paste", OnPasteClick, "Ctrl+V");

        var saveImageAs = new MenuItem
        {
            Header = "Save As",
            ItemsSource = new[]
            {
                SaveImageMenuItem("LMP…", "lmp", viewModel),
                SaveImageMenuItem("JPEG…", "jpg", viewModel),
                SaveImageMenuItem("PNG…", "png", viewModel),
                SaveImageMenuItem("TGA…", "tga", viewModel),
            },
        };

        var saveSkinAs = new MenuItem
        {
            Header = "Save Model Skins As",
            ItemsSource = new[]
            {
                SaveModelSkinMenuItem("LMP…", "lmp", viewModel),
                SaveModelSkinMenuItem("JPEG…", "jpg", viewModel),
                SaveModelSkinMenuItem("PNG…", "png", viewModel),
                SaveModelSkinMenuItem("TGA…", "tga", viewModel),
            },
        };
        var saveBspTexturesAs = new MenuItem
        {
            Header = "Save BSP Textures As",
            ItemsSource = new[]
            {
                SaveBspTextureMenuItem("LMP…", "lmp", viewModel),
                SaveBspTextureMenuItem("JPEG…", "jpg", viewModel),
                SaveBspTextureMenuItem("PNG…", "png", viewModel),
                SaveBspTextureMenuItem("TGA…", "tga", viewModel),
            },
        };
        var saveWadTexturesAs = new MenuItem
        {
            Header = "Save WAD Textures As",
            ItemsSource = new[]
            {
                SaveWadTextureMenuItem("LMP…", "lmp", viewModel),
                SaveWadTextureMenuItem("JPEG…", "jpg", viewModel),
                SaveWadTextureMenuItem("PNG…", "png", viewModel),
                SaveWadTextureMenuItem("TGA…", "tga", viewModel),
            },
        };

        var playDemo = CreateMenuItem("Play Demo in Browser…", viewModel.PlayDemoInBrowserCommand);
        var contextMenu = new ContextMenu
        {
            ItemsSource = new object[]
            {
                CreateMenuItem("Open", viewModel.OpenSelectedCommand, "Enter"),
                quickPreview,
                viewSkybox,
                CreateMenuItem("Get Info", viewModel.GetInfoCommand, "Alt+Enter"),
                playDemo,
                new Separator(),
                cut,
                copy,
                paste,
                new Separator(),
                CreateMenuItem("Add Files…", viewModel.ContextAddFilesCommand),
                CreateMenuItem("Add Folder…", viewModel.ContextAddFolderCommand),
                CreateMenuItem("New Folder", viewModel.ContextNewFolderCommand),
                new Separator(),
                CreateMenuItem("Export…", viewModel.ExportCommand),
                saveImageAs,
                saveSkinAs,
                saveBspTexturesAs,
                saveWadTexturesAs,
                CreateMenuItem("Rename", viewModel.RenameCommand, "F2"),
                CreateMenuItem("Delete", viewModel.DeleteCommand, "Delete"),
            },
        };
        contextMenu.Opened += (_, _) =>
        {
            viewModel.SetContextTarget(
                viewModel.SelectedNodes.Count == 1 ? viewModel.SelectedNodes[0] : null);
            saveImageAs.IsVisible = viewModel.HasImageSaveOptions;
            saveSkinAs.IsVisible = viewModel.HasModelSkinSaveOptions;
            saveBspTexturesAs.IsVisible = viewModel.HasBspTextureSaveOptions;
            saveWadTexturesAs.IsVisible = viewModel.HasWadTextureSaveOptions;
            viewSkybox.IsVisible = viewModel.HasSkyboxPreview;
            quickPreview.IsEnabled = viewModel.SelectedNodes.Count > 0;
            cut.IsEnabled = copy.IsEnabled = viewModel.CanCopySelection;
            _ = UpdatePasteItemAsync(paste);
        };
        /* The clicked item has already run by now, so it saw the target. */
        contextMenu.Closed += (_, _) => viewModel.SetContextTarget(null);
        return contextMenu;
    }

    private static MenuItem CreateMenuItem(
        string header,
        EventHandler<RoutedEventArgs> onClick,
        string? gesture = null)
    {
        var item = new MenuItem { Header = header, InputGesture = ParseGesture(gesture) };
        item.Click += onClick;
        return item;
    }

    private static MenuItem CreateMenuItem(
        string header,
        System.Windows.Input.ICommand command,
        string? gesture = null) =>
        new() { Header = header, Command = command, InputGesture = ParseGesture(gesture) };

    private static KeyGesture? ParseGesture(string? gesture) =>
        gesture is null ? null : KeyGesture.Parse(gesture);

    /// <summary>Paste is only useful for items cut or copied here, or files from the file manager.</summary>
    private async Task UpdatePasteItemAsync(MenuItem paste)
    {
        paste.IsEnabled = ViewModel.CanPasteIntoCurrentFolder && ViewModel.HasInternalClipboard;
        if (paste.IsEnabled || !ViewModel.CanPasteIntoCurrentFolder || Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            var formats = await clipboard.GetDataFormatsAsync();
            paste.IsEnabled = formats.Contains(DataFormat.File);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            /* An unreadable clipboard has nothing to offer; leave the item disabled. */
        }
    }

    private static MenuItem SaveImageMenuItem(
        string header,
        string formatId,
        MainWindowViewModel viewModel) =>
        new()
        {
            Header = header,
            Command = viewModel.SaveImageAsCommand,
            CommandParameter = formatId,
        };

    private void OnViewSkyboxClick(object? sender, RoutedEventArgs e) =>
        ShowQuickPreview(ViewModel.SelectedNodes, showSkybox: true);

    private void OnGetInfoRequested(object? sender, EventArgs e)
    {
        const int maximumWindows = ItemInfoWindowService.MaximumWindows;
        var nodes = ViewModel.InfoNodes
            .Distinct()
            .Take(maximumWindows + 1)
            .ToList();
        if (nodes.Count > maximumWindows)
        {
            var dialog = new MessageDialogWindow(
                "Too Many Get Info Windows",
                $"Select no more than {maximumWindows:N0} items at once.",
                MessageDialogButtons.Ok);
            _ = dialog.ShowDialog<MessageDialogResult>(this);
            return;
        }

        foreach (var node in nodes)
        {
            _itemInfoWindows.Show(node, ViewModel.ArchiveDisplayName);
        }
    }

    private static void OnNewWindowRequested(string formatId)
    {
        if (Application.Current is App app)
        {
            app.OpenArchiveWindow(null, formatId);
        }
    }

    private void OnOpenWindowRequested(string path)
    {
        if (Application.Current is App app)
        {
            app.OpenArchiveWindow(path, requester: this);
        }
    }

    private void OnRenameRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ViewModel.SelectedItem is { IsRenaming: true } item)
            {
                foreach (var other in ViewModel.CurrentItems)
                {
                    if (other.IsRenaming && !ReferenceEquals(other, item))
                    {
                        other.EndRenaming();
                    }
                }

                /* A new or distant item has no editor to focus until it is scrolled into view. */
                ScrollSelectionIntoView(null, item);
                UpdateLayout();
            }

            if (FindActiveInlineRenameEditor() is { DataContext: ArchiveItemViewModel active } editor)
            {
                FocusNameEditor(editor, active.EditName, isFile: !active.IsFolder);
            }
        });
    }

    /// <summary>Focuses a name editor with the name selected, leaving a file's extension out.</summary>
    private static void FocusNameEditor(TextBox editor, string name, bool isFile)
    {
        editor.Focus();
        var stemLength = isFile ? name.Length - Path.GetExtension(name).Length : name.Length;
        editor.SelectionStart = 0;
        editor.SelectionEnd = stemLength > 0 ? stemLength : name.Length;
    }

    private Control VisibleItemsView =>
        LargeIconsList.IsVisible ? LargeIconsList
        : SmallIconsList.IsVisible ? SmallIconsList
        : ArchiveList.IsVisible ? ArchiveList
        : ArchiveGrid;

    /// <summary>Returns the keyboard to the item list once a name editor closes.</summary>
    private void FocusItemsView() => Dispatcher.UIThread.Post(() =>
    {
        var view = VisibleItemsView;
        if (view is ListBox list &&
            ViewModel.SelectedItem is { } item &&
            list.ContainerFromItem(item) is { } container)
        {
            container.Focus();
            return;
        }
        view.Focus();
    });

    private void OnArchiveNamePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || !ViewModel.CanRenameArchive)
        {
            return;
        }

        ViewModel.BeginArchiveRename();
        e.Handled = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (ViewModel.IsRenamingArchive)
            {
                FocusNameEditor(ArchiveNameEditor, ViewModel.ArchiveEditName, isFile: true);
            }
        });
    }

    private async void OnArchiveNameEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ViewModel.CancelArchiveRename();
            FocusItemsView();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ViewModel.CommitArchiveRenameAsync(ArchiveNameEditor.Text ?? string.Empty);
            FocusItemsView();
        }
    }

    private async void OnArchiveNameEditorLostFocus(object? sender, RoutedEventArgs e) =>
        await CommitOpenArchiveRenameAsync();

    private async Task CommitOpenArchiveRenameAsync()
    {
        if (ViewModel.IsRenamingArchive)
        {
            await ViewModel.CommitArchiveRenameAsync(ArchiveNameEditor.Text ?? string.Empty);
        }
    }

    private TextBox? FindActiveInlineRenameEditor() =>
        this.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(textBox =>
                textBox.Classes.Contains("inline-rename") &&
                textBox.IsEffectivelyVisible &&
                textBox.DataContext is ArchiveItemViewModel { IsRenaming: true });

    /// <summary>Commits an open inline rename when the click lands anywhere else. Clicking
    /// another item already commits by moving focus, but empty list space and other chrome
    /// never take focus, which would otherwise leave the editor open.</summary>
    private async void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual &&
            (visual as TextBox ?? visual.FindAncestorOfType<TextBox>()) is { } clicked &&
            (clicked.Classes.Contains("inline-rename") || ReferenceEquals(clicked, ArchiveNameEditor)))
        {
            return;
        }

        await CommitOpenArchiveRenameAsync();
        if (FindActiveInlineRenameEditor() is { DataContext: ArchiveItemViewModel item } editor)
        {
            await CommitInlineRenameAsync(item, editor.Text ?? string.Empty);
        }
    }

    /* Finder/Explorer-style slow double click: clicking the name of an item that is
       already the lone selection starts an inline rename once the double-click
       window has passed without a second click. */
    private void OnArchiveItemRenameClickPressed(object? sender, PointerPressedEventArgs e)
    {
        CancelPendingRenameClick();
        _renameClickCandidate = null;
        if (sender is not Control source ||
            e.ClickCount != 1 ||
            e.KeyModifiers != KeyModifiers.None ||
            !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed ||
            e.Source is not TextBlock { Tag: "NameText", DataContext: ArchiveItemViewModel item } nameText ||
            !IsPointOverRenderedText(nameText, e.GetPosition(nameText)) ||
            !IsSoleSelectedItem(source, item))
        {
            return;
        }

        _renameClickCandidate = item;
        _renameClickSource = source;
        _renameClickOrigin = e.GetPosition(source);
    }

    private void OnArchiveItemRenameClickReleased(object? sender, PointerReleasedEventArgs e)
    {
        var candidate = _renameClickCandidate;
        _renameClickCandidate = null;
        if (candidate is null ||
            sender is not Control source ||
            !ReferenceEquals(source, _renameClickSource) ||
            e.InitialPressMouseButton != MouseButton.Left ||
            e.KeyModifiers != KeyModifiers.None ||
            !IsSoleSelectedItem(source, candidate))
        {
            return;
        }

        /* A click that turned into a drag is not a rename request. */
        if (_renameClickOrigin is { } origin)
        {
            var current = e.GetPosition(source);
            if (Math.Abs(current.X - origin.X) >= 4 || Math.Abs(current.Y - origin.Y) >= 4)
            {
                return;
            }
        }

        _pendingRenameItem = candidate;
        _renameClickTimer.Start();
    }

    private void OnRenameClickTimerTick(object? sender, EventArgs e)
    {
        var item = _pendingRenameItem;
        var source = _renameClickSource;
        CancelPendingRenameClick();
        if (item is null || source is null || !IsSoleSelectedItem(source, item))
        {
            return;
        }

        ViewModel.RenameCommand.Execute(null);
    }

    /// <summary>Drops an armed rename. The candidate from the current press is left alone;
    /// it is re-validated against the selection when the button is released.</summary>
    private void CancelPendingRenameClick()
    {
        _renameClickTimer.Stop();
        _pendingRenameItem = null;
    }

    private static bool IsSoleSelectedItem(Control itemsView, ArchiveItemViewModel item)
    {
        var selection = itemsView switch
        {
            ListBox listBox => listBox.SelectedItems,
            DataGrid dataGrid => dataGrid.SelectedItems,
            _ => null,
        };
        return selection is { Count: 1 } && ReferenceEquals(selection[0], item);
    }

    /// <summary>Reports whether <paramref name="point"/> lands on drawn glyphs rather than
    /// the padding the label stretches over.</summary>
    private static bool IsPointOverRenderedText(TextBlock label, Point point)
    {
        var x = point.X - label.Padding.Left;
        var y = point.Y - label.Padding.Top;
        var lineTop = 0.0;
        foreach (var line in label.TextLayout.TextLines)
        {
            if (y >= lineTop &&
                y <= lineTop + line.Height &&
                x >= line.Start &&
                x <= line.Start + line.Width)
            {
                return true;
            }
            lineTop += line.Height;
        }
        return false;
    }

    private async void OnInlineRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: ArchiveItemViewModel item } editor)
        {
            return;
        }
        if (e.Key == Key.Escape)
        {
            item.EndRenaming();
            e.Handled = true;
            FocusItemsView();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (await CommitInlineRenameAsync(item, editor.Text ?? string.Empty))
            {
                FocusItemsView();
            }
        }
    }

    private async void OnInlineRenameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: ArchiveItemViewModel { IsRenaming: true } item } editor)
        {
            await CommitInlineRenameAsync(item, editor.Text ?? string.Empty);
        }
    }

    private async Task<bool> CommitInlineRenameAsync(ArchiveItemViewModel item, string name)
    {
        if (_isCommittingRename)
        {
            return false;
        }
        _isCommittingRename = true;
        try
        {
            if (await ViewModel.CommitItemRenameAsync(item, name))
            {
                return true;
            }
            item.BeginRenaming();
            OnRenameRequested(this, EventArgs.Empty);
            return false;
        }
        finally
        {
            _isCommittingRename = false;
        }
    }

    private static MenuItem SaveModelSkinMenuItem(
        string header,
        string formatId,
        MainWindowViewModel viewModel) =>
        new()
        {
            Header = header,
            Command = viewModel.SaveModelSkinAsCommand,
            CommandParameter = formatId,
        };

    private static MenuItem SaveBspTextureMenuItem(
        string header,
        string formatId,
        MainWindowViewModel viewModel) =>
        new()
        {
            Header = header,
            Command = viewModel.SaveBspTexturesAsCommand,
            CommandParameter = formatId,
        };

    private static MenuItem SaveWadTextureMenuItem(
        string header,
        string formatId,
        MainWindowViewModel viewModel) =>
        new()
        {
            Header = header,
            Command = viewModel.SaveWadTexturesAsCommand,
            CommandParameter = formatId,
        };

    private async void OnOpened(object? sender, EventArgs e)
    {
        Opened -= OnOpened;
        await ViewModel.InitializeAsync(_startupPath, _initialFormatId);
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeConfirmed)
        {
            return;
        }

        e.Cancel = true;
        if (_isCloseConfirmationPending)
        {
            return;
        }

        _isCloseConfirmationPending = true;
        try
        {
            if (await ViewModel.CanCloseAsync())
            {
                _closeConfirmed = true;
                Close();
            }
        }
        finally
        {
            _isCloseConfirmationPending = false;
        }
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        Close();
    }

    private void OnFolderTreeContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is TreeViewItem item)
        {
            item.Classes.Set(
                "root-folder",
                item.DataContext is FolderNodeViewModel { Folder.Parent: null });
        }
    }

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.SearchText = string.Empty;
        ArchiveSearchBox.Focus();
    }

    private void OnFolderPaneToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_suppressFolderPaneIndicatorClick)
        {
            // The press became a drag, which already settled the pane width. A drag
            // released off the grip leaves the flag set, so the toolbar toggle clears
            // it without being swallowed.
            _suppressFolderPaneIndicatorClick = false;
            if (ReferenceEquals(sender, FolderPaneCollapsedIndicator))
            {
                return;
            }
        }

        if (FolderPaneColumn.ActualWidth < 1)
        {
            AnimateFolderPaneWidth(
                Math.Max(FolderPaneReopenWidth, _lastExpandedFolderPaneWidth),
                collapseWhenDone: false);
            return;
        }

        _lastExpandedFolderPaneWidth = Math.Max(
            FolderPaneReopenWidth,
            FolderPaneColumn.ActualWidth);
        CollapseFolderPane();
    }

    private void OnFolderSplitterDragStarted(object? sender, VectorEventArgs e) =>
        StopFolderPaneAnimation();

    private void OnFolderSplitterDragCompleted(object? sender, VectorEventArgs e) =>
        SettleFolderPaneWidth(FolderPaneColumn.ActualWidth);

    /// <summary>
    /// Decides where a released drag lands: past the collapse threshold it animates
    /// shut, short of a usable width it springs back open to that width, and anywhere
    /// wider it simply rests where it was dropped.
    /// </summary>
    private void SettleFolderPaneWidth(double width)
    {
        if (width < FolderPaneCollapseThreshold)
        {
            AnimateFolderPaneWidth(0, collapseWhenDone: true);
        }
        else if (width < FolderPaneReopenWidth)
        {
            AnimateFolderPaneWidth(FolderPaneReopenWidth, collapseWhenDone: false);
        }
        else
        {
            _lastExpandedFolderPaneWidth = width;
            SetFolderPaneChrome(collapsed: false);
        }
    }

    private void AnimateFolderPaneWidth(double target, bool collapseWhenDone)
    {
        StopFolderPaneAnimation();

        _folderPaneAnimationFrom = FolderPaneColumn.ActualWidth;
        _folderPaneAnimationTo = target;
        _folderPaneAnimationCollapses = collapseWhenDone;

        if (!collapseWhenDone)
        {
            // Bring the seam back before the pane grows into it; a collapse keeps its
            // chrome until the very end so the pane shrinks with the splitter attached.
            SetFolderPaneChrome(collapsed: false);
        }

        if (Math.Abs(_folderPaneAnimationFrom - target) < 1)
        {
            FinishFolderPaneAnimation();
            return;
        }

        _folderPaneAnimationStartedAt = DateTimeOffset.UtcNow;
        _folderPaneAnimationTimer = new DispatcherTimer { Interval = FolderPaneAnimationInterval };
        _folderPaneAnimationTimer.Tick += OnFolderPaneAnimationTick;
        _folderPaneAnimationTimer.Start();
    }

    private void OnFolderPaneAnimationTick(object? sender, EventArgs e)
    {
        var elapsed = (DateTimeOffset.UtcNow - _folderPaneAnimationStartedAt).TotalMilliseconds;
        var progress = Math.Clamp(elapsed / FolderPaneAnimationDuration.TotalMilliseconds, 0, 1);
        /* Ease out cubic, so the pane decelerates into its resting width. */
        var eased = 1 - Math.Pow(1 - progress, 3);
        FolderPaneColumn.Width = new GridLength(
            _folderPaneAnimationFrom + ((_folderPaneAnimationTo - _folderPaneAnimationFrom) * eased));

        if (progress >= 1)
        {
            FinishFolderPaneAnimation();
        }
    }

    private void FinishFolderPaneAnimation()
    {
        StopFolderPaneAnimation();
        FolderPaneColumn.Width = new GridLength(_folderPaneAnimationTo);
        if (_folderPaneAnimationCollapses)
        {
            SetFolderPaneChrome(collapsed: true);
            FolderPaneCollapsedIndicator.Opacity = FolderPaneCollapsedIndicator.IsPointerOver ? 1 : 0;
        }
        else
        {
            _lastExpandedFolderPaneWidth = _folderPaneAnimationTo;
            SetFolderPaneChrome(collapsed: false);
        }
    }

    private void StopFolderPaneAnimation()
    {
        if (_folderPaneAnimationTimer is null)
        {
            return;
        }

        _folderPaneAnimationTimer.Stop();
        _folderPaneAnimationTimer.Tick -= OnFolderPaneAnimationTick;
        _folderPaneAnimationTimer = null;
    }

    private void CollapseFolderPane() => AnimateFolderPaneWidth(0, collapseWhenDone: true);

    // A drag from the grip keeps the grip alive (hiding it would drop the pointer
    // capture mid-drag), so it opts out of the indicator half of the chrome.
    private void SetFolderPaneChrome(bool collapsed, bool updateIndicator = true)
    {
        FolderSplitterColumn.Width = collapsed ? new GridLength(0) : new GridLength(6);
        FolderSplitter.IsVisible = !collapsed;
        FolderPaneToggleMenuItem.Header = collapsed ? "_Show Sidebar" : "_Hide Sidebar";
        if (updateIndicator)
        {
            if (!collapsed)
            {
                FolderPaneCollapsedIndicator.Opacity = 0;
            }
            FolderPaneCollapsedIndicator.IsVisible = collapsed;
        }
        ContentPaneBorder.CornerRadius = collapsed
            ? new CornerRadius(0)
            : new CornerRadius(12, 0, 0, 0);
        ContentPaneBorder.BorderThickness = collapsed
            ? new Thickness(0, 1, 0, 0)
            : new Thickness(1, 1, 0, 0);
    }

    private void OnFolderPaneIndicatorPointerEntered(object? sender, PointerEventArgs e) =>
        FolderPaneCollapsedIndicator.Opacity = 1;

    private void OnFolderPaneIndicatorPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingFolderPaneIndicator)
        {
            FolderPaneCollapsedIndicator.Opacity = 0;
        }
    }

    private void OnFolderPaneIndicatorPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(FolderPaneCollapsedIndicator).Properties.IsLeftButtonPressed)
        {
            return;
        }

        StopFolderPaneAnimation();
        _isFolderPaneIndicatorPressed = true;
        _isDraggingFolderPaneIndicator = false;
        _suppressFolderPaneIndicatorClick = false;
        _folderPaneIndicatorPressX = e.GetPosition(ContentLayoutGrid).X;
        e.Pointer.Capture(FolderPaneCollapsedIndicator);
    }

    private void OnFolderPaneIndicatorPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isFolderPaneIndicatorPressed)
        {
            return;
        }

        var delta = e.GetPosition(ContentLayoutGrid).X - _folderPaneIndicatorPressX;
        if (!_isDraggingFolderPaneIndicator)
        {
            if (Math.Abs(delta) < FolderPaneIndicatorDragThreshold)
            {
                return;
            }

            _isDraggingFolderPaneIndicator = true;
            _suppressFolderPaneIndicatorClick = true;
            // Show the seam while dragging; the grip stays put until the drag settles.
            SetFolderPaneChrome(collapsed: false, updateIndicator: false);
        }

        FolderPaneColumn.Width = new GridLength(ClampDraggedFolderPaneWidth(delta));
    }

    private void OnFolderPaneIndicatorPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isFolderPaneIndicatorPressed)
        {
            return;
        }

        _isFolderPaneIndicatorPressed = false;
        e.Pointer.Capture(null);

        if (!_isDraggingFolderPaneIndicator)
        {
            return;
        }

        _isDraggingFolderPaneIndicator = false;
        SettleFolderPaneWidth(FolderPaneColumn.ActualWidth);
    }

    private double ClampDraggedFolderPaneWidth(double width)
    {
        var available = Math.Max(0, ContentLayoutGrid.Bounds.Width - FolderPaneMinContentWidth);
        return Math.Clamp(width, 0, available);
    }

    private void OnDetailsSorting(object? sender, DataGridColumnEventArgs e)
    {
        /* The view model sorts, so the order also holds in the other views and between folders. */
        e.Handled = true;
        if (Enum.TryParse<ArchiveSortColumn>(GetColumnKey(e.Column), out var column))
        {
            ViewModel.SortBy(column);
            UpdateDetailsColumnHeaders();
        }
    }

    private void UpdateDetailsColumnHeaders()
    {
        foreach (var column in ArchiveGrid.Columns)
        {
            var title = GetColumnKey(column);
            column.Header = title == ViewModel.SortColumn.ToString()
                ? $"{title} {(ViewModel.IsSortDescending ? "▼" : "▲")}"
                : title;
        }
    }

    private void OnDetailsColumnReordered(object? sender, DataGridColumnEventArgs e) => SaveDetailsColumnLayout();

    private double[] GetDetailsColumnWidths() =>
        ArchiveGrid.Columns.Select(column => column.ActualWidth).ToArray();

    private void SaveResizedDetailsColumns()
    {
        var widths = GetDetailsColumnWidths();
        if (_pressedColumnWidths.Length == widths.Length &&
            widths.Zip(_pressedColumnWidths).Any(pair => Math.Abs(pair.First - pair.Second) > 0.5))
        {
            SaveDetailsColumnLayout();
        }
        _pressedColumnWidths = [];
    }

    private void SaveDetailsColumnLayout()
    {
        /* Widths are unknown until the details view has been shown. */
        if (_columnLayoutService is null || ArchiveGrid.Columns.Any(column => column.ActualWidth <= 0))
        {
            return;
        }

        _columnLayoutService.Save(ArchiveGrid.Columns
            .OrderBy(column => column.DisplayIndex)
            .Select(column => new DetailsColumnState(GetColumnKey(column), column.ActualWidth))
            .ToList());
    }

    /// <summary>
    /// Restores saved order and widths. A saved layout that does not cover exactly the
    /// current columns is ignored, which leaves the default one.
    /// </summary>
    private void ApplyDetailsColumnLayout(IReadOnlyList<DetailsColumnState> layout)
    {
        var columns = ArchiveGrid.Columns.ToDictionary(GetColumnKey, StringComparer.OrdinalIgnoreCase);
        if (layout.Count != columns.Count || layout.Any(state => !columns.ContainsKey(state.Key)))
        {
            return;
        }

        for (var index = 0; index < layout.Count; index++)
        {
            var column = columns[layout[index].Key];
            column.DisplayIndex = index;
            column.Width = new DataGridLength(layout[index].Weight, DataGridLengthUnitType.Star);
        }
    }

    private static string GetColumnKey(DataGridColumn column) => column.Tag as string ?? string.Empty;

    private void OnRecentFilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildRecentFilesMenu();
    }

    private void RebuildRecentFilesMenu()
    {
        if (RecentMenu is null)
        {
            return;
        }

        if (ViewModel.RecentFiles.Count == 0)
        {
            RecentMenu.ItemsSource = new List<MenuItem>
            {
                new MenuItem { Header = "No recent archives", IsEnabled = false },
            };
            return;
        }

        RecentMenu.ItemsSource = ViewModel.RecentFiles.Select(path => new MenuItem
        {
            Header = path,
            Command = ViewModel.OpenRecentCommand,
            CommandParameter = path,
        }).ToList();
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ArchiveGrid.IsVisible)
        {
            UpdateSelection(ArchiveGrid.SelectedItems.OfType<ArchiveItemViewModel>());
        }
    }

    private void OnAlternateSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { IsVisible: true } listBox)
        {
            UpdateSelection(
                listBox.SelectedItems?.OfType<ArchiveItemViewModel>() ?? []);
        }
    }

    private void UpdateSelection(IEnumerable<ArchiveItemViewModel> selectedItems)
    {
        if (_isSynchronizingSelection)
        {
            return;
        }

        var items = selectedItems.Distinct().ToList();
        _isSynchronizingSelection = true;
        try
        {
            ViewModel.SetSelectedItems(items);
            ReplaceSelection(ArchiveGrid.SelectedItems, items);
            ReplaceSelection(LargeIconsList.SelectedItems, items);
            ReplaceSelection(SmallIconsList.SelectedItems, items);
            ReplaceSelection(ArchiveList.SelectedItems, items);
        }
        finally
        {
            _isSynchronizingSelection = false;
        }

        PreviewSelectionIfPreferred(items);
    }

    /// <summary>Opens Quick Preview for the new selection when that preference is on.</summary>
    private void PreviewSelectionIfPreferred(List<ArchiveItemViewModel> items)
    {
        if (!PakScapeSettings.Current.QuickPreviewOnSelection ||
            _previewWindow is { IsVisible: true } ||
            items.Count == 0 ||
            !ArchivePreviewBuilder.OpensInQuickPreview(items[0].Node))
        {
            return;
        }

        ShowQuickPreview(items.Select(item => item.Node).ToList());

        /* Keep the keyboard on the item list so arrow keys keep browsing the archive. */
        Activate();
    }

    private static void ReplaceSelection(
        System.Collections.IList? selection,
        IReadOnlyList<ArchiveItemViewModel> items)
    {
        if (selection is null)
        {
            return;
        }
        selection.Clear();
        foreach (var item in items)
        {
            selection.Add(item);
        }
    }

    private async void OnItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ArchiveGrid.SelectedItem is ArchiveItemViewModel item)
        {
            await ViewModel.OpenItemAsync(item);
            e.Handled = true;
        }
    }

    private async void OnAlternateItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ArchiveItemViewModel item })
        {
            await ViewModel.OpenItemAsync(item);
            e.Handled = true;
        }
    }

    // Avalonia checks Window.KeyBindings before a TextBox can handle editing keys.
    // Route the overlapping gestures here, leaving the editor's native behavior intact.
    private async void OnArchiveShortcut(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            ArchiveSearchBox.Focus();
            ArchiveSearchBox.SelectAll();
            return;
        }

        if (e.Key == Key.Escape &&
            ArchiveSearchBox.IsKeyboardFocusWithin &&
            ViewModel.SearchText.Length > 0)
        {
            e.Handled = true;
            ViewModel.SearchText = string.Empty;
            return;
        }

        if (GetZoomCommand(e) is { } zoomCommand)
        {
            e.Handled = true;
            if (zoomCommand.CanExecute(null))
            {
                zoomCommand.Execute(null);
            }
            return;
        }

        if (e.Source is Visual source &&
            (source.FindAncestorOfType<TextBox>(includeSelf: true) is not null ||
             source.FindAncestorOfType<MenuItem>(includeSelf: true) is not null))
        {
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.X or Key.C or Key.V or Key.A)
        {
            e.Handled = true;
            CancelPendingRenameClick();
            await RunEditShortcutAsync(e.Key);
            return;
        }

        System.Windows.Input.ICommand? command = (e.KeyModifiers, e.Key) switch
        {
            (KeyModifiers.None, Key.Back) => ViewModel.UpCommand,
            (KeyModifiers.None, Key.Enter) => ViewModel.OpenSelectedCommand,
            (KeyModifiers.None, Key.Delete) => ViewModel.DeleteCommand,
            (KeyModifiers.None, Key.F2) => ViewModel.RenameCommand,
            (KeyModifiers.Control, Key.Z) => ViewModel.UndoCommand,
            (KeyModifiers.Control, Key.Y) or
                (KeyModifiers.Control | KeyModifiers.Shift, Key.Z) => ViewModel.RedoCommand,
            _ => null,
        };
        if (command?.CanExecute(null) == true)
        {
            e.Handled = true;
            command.Execute(null);
        }
    }

    private System.Windows.Input.ICommand? GetZoomCommand(KeyEventArgs e) => (e.KeyModifiers, e.Key) switch
    {
        (KeyModifiers.Control, Key.OemPlus or Key.Add) or
            (KeyModifiers.Control | KeyModifiers.Shift, Key.OemPlus) => ViewModel.ZoomInIconsCommand,
        (KeyModifiers.Control, Key.OemMinus or Key.Subtract) => ViewModel.ZoomOutIconsCommand,
        _ => null,
    };

    private async Task RunEditShortcutAsync(Key key)
    {
        switch (key)
        {
            case Key.X:
                await CopyToClipboardAsync(isCut: true);
                break;
            case Key.C:
                await CopyToClipboardAsync(isCut: false);
                break;
            case Key.V:
                await PasteFromClipboardAsync();
                break;
            case Key.A:
                SelectAllVisibleItems(null);
                break;
        }
    }

    private void OnArchiveGridKeyDown(object? sender, KeyEventArgs e)
    {
        CancelPendingRenameClick();
        if (e.Source is TextBox)
        {
            return;
        }

        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            ToggleQuickPreview();
            e.Handled = true;
            return;
        }

        if (TryTypeSelect(sender, e))
        {
            e.Handled = true;
        }
    }

    private bool TryTypeSelect(object? sender, KeyEventArgs e)
    {
        const KeyModifiers shortcutModifiers =
            KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta;
        if ((e.KeyModifiers & shortcutModifiers) != KeyModifiers.None ||
            string.IsNullOrEmpty(e.KeySymbol) ||
            e.KeySymbol.Any(character =>
                char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            return false;
        }

        var input = e.KeySymbol.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        if (now - _lastTypeSelectionInput > TypeSelectionResetInterval)
        {
            _typeSelectionBuffer = string.Empty;
        }
        else if (_typeSelectionBuffer.Length == 1 &&
                 string.Equals(_typeSelectionBuffer, input, StringComparison.Ordinal))
        {
            // Repeatedly pressing one key cycles through every matching item.
            _typeSelectionBuffer = string.Empty;
        }

        _typeSelectionBuffer += input;
        _lastTypeSelectionInput = now;

        var items = ViewModel.CurrentItems;
        if (items.Count == 0)
        {
            return true;
        }

        var selectedIndex = ViewModel.SelectedItem is { } selected
            ? items.IndexOf(selected)
            : -1;
        var matchIndex = FindTypeSelectionMatch(items, selectedIndex + 1);
        if (matchIndex < 0)
        {
            return true;
        }

        var match = items[matchIndex];
        UpdateSelection([match]);
        ScrollSelectionIntoView(sender, match);
        return true;
    }

    private int FindTypeSelectionMatch(
        ObservableCollection<ArchiveItemViewModel> items,
        int startIndex)
    {
        for (var offset = 0; offset < items.Count; offset++)
        {
            var index = (startIndex + offset) % items.Count;
            if (items[index].Name.StartsWith(
                    _typeSelectionBuffer,
                    StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private void ScrollSelectionIntoView(object? sender, ArchiveItemViewModel item)
    {
        if (sender is ListBox sourceList)
        {
            sourceList.ScrollIntoView(item);
            return;
        }

        if (ArchiveGrid.IsVisible)
        {
            ArchiveGrid.ScrollIntoView(item, null);
        }
        else if (LargeIconsList.IsVisible)
        {
            LargeIconsList.ScrollIntoView(item);
        }
        else if (SmallIconsList.IsVisible)
        {
            SmallIconsList.ScrollIntoView(item);
        }
        else
        {
            ArchiveList.ScrollIntoView(item);
        }
    }

    /// <summary>
    /// Remembers the text box being edited. Opening the menu moves focus onto the menu, so
    /// the Edit commands need to know where the keyboard was.
    /// </summary>
    private void OnFocusMoved(object? sender, FocusChangedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<MenuBase>(includeSelf: true) is null)
        {
            _editMenuTarget = source.FindAncestorOfType<TextBox>(includeSelf: true);
        }
    }

    private TextBox? EditMenuTarget =>
        _editMenuTarget is { IsEffectivelyVisible: true } target ? target : null;

    private void OnEditMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (EditMenuTarget is { } target)
        {
            EditCutMenuItem.IsEnabled = target.CanCut;
            EditCopyMenuItem.IsEnabled = target.CanCopy;
            EditPasteMenuItem.IsEnabled = target.CanPaste;
            return;
        }

        EditCutMenuItem.IsEnabled = EditCopyMenuItem.IsEnabled = ViewModel.CanCopySelection;
        _ = UpdatePasteItemAsync(EditPasteMenuItem);
    }

    private async void OnCutClick(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, EditCutMenuItem) && EditMenuTarget is { } target)
        {
            target.Cut();
            return;
        }
        await CopyToClipboardAsync(isCut: true);
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, EditCopyMenuItem) && EditMenuTarget is { } target)
        {
            target.Copy();
            return;
        }
        await CopyToClipboardAsync(isCut: false);
    }

    private async void OnPasteClick(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, EditPasteMenuItem) && EditMenuTarget is { } target)
        {
            target.Paste();
            return;
        }
        await PasteFromClipboardAsync();
    }

    private void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        if (EditMenuTarget is { } target)
        {
            target.Focus();
            target.SelectAll();
            return;
        }
        SelectAllVisibleItems(null);
    }

    private async Task CopyToClipboardAsync(bool isCut)
    {
        if (!ViewModel.CanCopySelection)
        {
            return;
        }

        var paths = ViewModel.CopySelection(isCut);
        var clipboardId = ViewModel.PendingClipboardId;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null || clipboardId is null)
        {
            ViewModel.CancelPendingClipboardTransfer();
            return;
        }

        DataTransfer? transfer = null;
        try
        {
            transfer = await CreateFileTransferAsync(paths);
            transfer.Add(DataTransferItem.Create(ArchiveClipboardFormat, clipboardId));
            await clipboard.SetDataAsync(transfer);
            transfer = null;
            ViewModel.CommitClipboardTransfer();
        }
        catch (Exception exception)
        {
            if (transfer is not null)
            {
                ((IDataTransfer)transfer).Dispose();
            }
            ViewModel.CancelPendingClipboardTransfer();
            await ShowTransferErrorAsync(isCut ? "Cut Failed" : "Copy Failed", exception);
        }
    }

    private async Task PasteFromClipboardAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        try
        {
            using var transfer = await clipboard.TryGetDataAsync();
            if (transfer is null)
            {
                return;
            }

            var clipboardId = await transfer.TryGetValueAsync(ArchiveClipboardFormat);
            if (ViewModel.HasInternalClipboard &&
                clipboardId is not null &&
                ViewModel.InternalClipboardId is { } ownedId &&
                clipboardId.SequenceEqual(ownedId))
            {
                if (await ViewModel.PasteInternalClipboardAsync())
                {
                    await clipboard.ClearAsync();
                }
                return;
            }

            ViewModel.ClearInternalClipboard();
            var paths = ((await transfer.TryGetFilesAsync()) ?? [])
                .Select(item => item.TryGetLocalPath())
                .Where(path => path is not null)
                .Cast<string>()
                .ToList();
            await ViewModel.AddDroppedPathsAsync(paths);
        }
        catch (Exception exception)
        {
            await ShowTransferErrorAsync("Paste Failed", exception);
        }
    }

    private void OnArchiveGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control selectionSource &&
            e.Source is Visual selectionVisual &&
            e.GetCurrentPoint(selectionSource).Properties.IsRightButtonPressed)
        {
            var dataGridRow = selectionVisual as DataGridRow ??
                selectionVisual.FindAncestorOfType<DataGridRow>();
            var listBoxItem = selectionVisual as ListBoxItem ??
                selectionVisual.FindAncestorOfType<ListBoxItem>();

            if (dataGridRow is { IsSelected: false } && selectionSource is DataGrid dataGrid)
            {
                dataGrid.SelectedItems.Clear();
                dataGridRow.IsSelected = true;
            }
            else if (listBoxItem is { IsSelected: false } && selectionSource is ListBox listBox)
            {
                listBox.SelectedItems?.Clear();
                listBoxItem.IsSelected = true;
            }
            else if (dataGridRow is null &&
                     listBoxItem is null &&
                     selectionVisual.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is null &&
                     selectionVisual.FindAncestorOfType<ScrollBar>(includeSelf: true) is null)
            {
                // The menu for empty space acts on the current folder, not on a leftover selection.
                UpdateSelection([]);
            }
            return;
        }

        if (sender is Control source &&
            e.Source is Visual visual &&
            // Dragging inside an inline-rename box selects text rather than items.
            visual.FindAncestorOfType<TextBox>(includeSelf: true) is null &&
            (visual is DataGridRow or ListBoxItem ||
             visual.FindAncestorOfType<DataGridRow>() is not null ||
             visual.FindAncestorOfType<ListBoxItem>() is not null) &&
            e.GetCurrentPoint(source).Properties.IsLeftButtonPressed)
        {
            _dragTriggerEvent = e;
            _dragStartPoint = e.GetPosition(source);
            _dragSource = source;

            // Pressing an item collapses a multi-selection before a drag can use it.
            // Defer that click until release so dragging keeps every selected item.
            if (e.ClickCount == 1 &&
                e.KeyModifiers == KeyModifiers.None &&
                FindItemContainer(visual) is { } container &&
                IsContainerSelected(container) &&
                GetSelectedCount(source) > 1)
            {
                _deferredSelectionItem = container;
                e.Pointer.Capture(source);
                e.Handled = true;
            }
        }
    }

    private static Control? FindItemContainer(Visual visual) =>
        (Control?)(visual as DataGridRow ?? visual.FindAncestorOfType<DataGridRow>()) ??
        visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>();

    private static bool IsContainerSelected(Control container) => container switch
    {
        DataGridRow row => row.IsSelected,
        ListBoxItem item => item.IsSelected,
        _ => false,
    };

    private static int GetSelectedCount(Control view) => view switch
    {
        DataGrid grid => grid.SelectedItems.Count,
        ListBox list => list.SelectedItems?.Count ?? 0,
        _ => 0,
    };

    /// <summary>Completes a deferred click by selecting only the pressed item.</summary>
    private static void SelectOnly(Control view, Control container)
    {
        switch (view, container)
        {
            case (DataGrid grid, DataGridRow row):
                grid.SelectedItems.Clear();
                row.IsSelected = true;
                break;
            case (ListBox list, ListBoxItem item):
                list.SelectedItems?.Clear();
                item.IsSelected = true;
                break;
        }
        container.Focus();
    }

    private async void OnArchiveGridPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isStartingDrag || _dragTriggerEvent is null || _dragStartPoint is not { } start || _dragSource is not { } source)
        {
            return;
        }
        if (!e.GetCurrentPoint(source).Properties.IsLeftButtonPressed)
        {
            ClearDragStart();
            return;
        }

        var current = e.GetPosition(source);
        if (Math.Abs(current.X - start.X) < 4 && Math.Abs(current.Y - start.Y) < 4)
        {
            return;
        }

        var triggerEvent = _dragTriggerEvent;
        ClearDragStart();
        e.Pointer.Capture(null);
        CancelPendingRenameClick();
        _isStartingDrag = true;
        IReadOnlyList<string> paths = [];
        try
        {
            var nodes = ViewModel.GetSelectedDragItems();
            if (nodes.Count == 0)
            {
                return;
            }

            DataTransfer transfer;
            Exception? exportError = null;
            try
            {
                paths = ViewModel.PrepareSelectedItemsForTransfer();
                transfer = await CreateFileTransferAsync(paths);
            }
            catch (Exception exception) when (exception is IOException or ArgumentException
                                              or UnauthorizedAccessException or ArchiveValidationException)
            {
                // Archive items can still move if staging them for the file manager fails.
                exportError = exception;
                transfer = new DataTransfer();
            }

            var allowedEffects = transfer.Items.Count > 0
                ? DragDropEffects.Copy | DragDropEffects.Move
                : DragDropEffects.Move;
            var drag = new ArchiveItemDrag(Guid.NewGuid().ToByteArray(), nodes);
            transfer.Add(DataTransferItem.Create(ArchiveItemDragFormat, drag.Token));
            _archiveItemDrag = drag;
            var result = await DragDrop.DoDragDropAsync(triggerEvent, transfer, allowedEffects);
            e.Handled = true;
            if (result == DragDropEffects.None && exportError is not null)
            {
                await ShowTransferErrorAsync("Unable to Drag Selection", exportError);
            }
        }
        catch (Exception exception)
        {
            await ShowTransferErrorAsync("Unable to Drag Selection", exception);
        }
        finally
        {
            _archiveItemDrag = null;
            SetDropHighlight(null);
            ViewModel.ReleaseTemporaryTransfer(paths);
            _isStartingDrag = false;
        }
    }

    private void OnArchiveGridPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var deferredSelectionItem = _deferredSelectionItem;
        ClearDragStart();
        if (deferredSelectionItem is null)
        {
            return;
        }

        e.Pointer.Capture(null);
        if (sender is Control view && IsContainerSelected(deferredSelectionItem))
        {
            SelectOnly(view, deferredSelectionItem);
        }
        e.Handled = true;
    }

    private void ClearDragStart()
    {
        _dragTriggerEvent = null;
        _dragStartPoint = null;
        _dragSource = null;
        _deferredSelectionItem = null;
    }

    private async Task<DataTransfer> CreateFileTransferAsync(IReadOnlyList<string> paths)
    {
        var transfer = new DataTransfer();
        try
        {
            foreach (var path in paths)
            {
                IStorageItem? item = Directory.Exists(path)
                    ? await StorageProvider.TryGetFolderFromPathAsync(path)
                    : await StorageProvider.TryGetFileFromPathAsync(path);
                if (item is not null)
                {
                    transfer.Add(DataTransferItem.CreateFile(item));
                }
            }
            return transfer;
        }
        catch
        {
            ((IDataTransfer)transfer).Dispose();
            throw;
        }
    }

    private async Task ShowTransferErrorAsync(string title, Exception exception)
    {
        var dialog = new MessageDialogWindow(title, exception.Message, MessageDialogButtons.Ok);
        await dialog.ShowDialog<MessageDialogResult>(this);
    }

    private void SelectAllVisibleItems(object? sender)
    {
        if (sender is ListBox sourceList)
        {
            sourceList.SelectAll();
            sourceList.Focus();
            return;
        }
        if (LargeIconsList.IsVisible)
        {
            LargeIconsList.SelectAll();
            LargeIconsList.Focus();
        }
        else if (SmallIconsList.IsVisible)
        {
            SmallIconsList.SelectAll();
            SmallIconsList.Focus();
        }
        else if (ArchiveList.IsVisible)
        {
            ArchiveList.SelectAll();
            ArchiveList.Focus();
        }
        else
        {
            ArchiveGrid.SelectAll();
            ArchiveGrid.Focus();
        }
    }

    private void OnQuickPreviewClick(object? sender, RoutedEventArgs e)
    {
        ToggleQuickPreview();
    }

    private void ToggleQuickPreview()
    {
        if (_previewWindow is { IsVisible: true })
        {
            _previewWindow.Close();
            return;
        }

        if (ViewModel.PlayDemoInBrowserCommand.CanExecute(null))
        {
            ViewModel.PlayDemoInBrowserCommand.Execute(null);
            return;
        }

        ShowQuickPreview(ViewModel.SelectedNodes);
    }

    private void ShowQuickPreview(IReadOnlyList<ArchiveNode> nodes, bool showSkybox = false)
    {
        if (nodes.Count == 0)
        {
            return;
        }

        /* Replace whatever is already being previewed. */
        if (_previewWindow is { IsVisible: true })
        {
            _previewWindow.Close();
        }

        try
        {
            var previewWindow = new PreviewWindow(nodes, showSkybox);
            previewWindow.Closed += (_, _) =>
            {
                if (ReferenceEquals(_previewWindow, previewWindow))
                {
                    _previewWindow = null;
                }
            };
            _previewWindow = previewWindow;
            try
            {
                previewWindow.Show(this);
            }
            catch
            {
                _previewWindow = null;
                throw;
            }
        }
        catch (Exception exception)
        {
            var dialog = new MessageDialogWindow(
                "Unable to Preview Selection",
                exception.Message,
                MessageDialogButtons.Ok);
            _ = dialog.ShowDialog<MessageDialogResult>(this);
        }
    }

    private ArchiveItemDrag? GetArchiveItemDrag(DragEventArgs e) =>
        _archiveItemDrag is { } drag &&
        e.DataTransfer.Formats.Contains(ArchiveItemDragFormat) &&
        e.DataTransfer.TryGetValue(ArchiveItemDragFormat) is { } token &&
        token.AsSpan().SequenceEqual(drag.Token)
            ? drag
            : null;

    /// <summary>Finds the archive folder row under the pointer, in the folder tree or an item view.</summary>
    private static (ArchiveFolderNode? Folder, Control? Row) GetDropFolder(DragEventArgs e)
    {
        if (e.Source is not Visual visual)
        {
            return (null, null);
        }

        if ((visual as TreeViewItem ?? visual.FindAncestorOfType<TreeViewItem>()) is
            { DataContext: FolderNodeViewModel folder } treeItem)
        {
            return (folder.Folder, treeItem);
        }

        return FindItemContainer(visual) is
            { DataContext: ArchiveItemViewModel { Node: ArchiveFolderNode node } } row
            ? (node, row)
            : (null, null);
    }

    /// <summary>
    /// Archive items only move onto a folder row. Files from the file manager
    /// import into the folder under the pointer, or the current folder elsewhere.
    /// </summary>
    private DragDropEffects GetDropEffect(DragEventArgs e, ArchiveFolderNode? folder, ArchiveItemDrag? drag)
    {
        if (drag is not null)
        {
            return folder is not null && ViewModel.CanMoveDroppedItems(drag.Nodes, folder)
                ? DragDropEffects.Move
                : DragDropEffects.None;
        }

        return e.DataTransfer.Formats.Contains(DataFormat.File) && ViewModel.CanDropInto(folder)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var (folder, row) = GetDropFolder(e);
        e.DragEffects = GetDropEffect(e, folder, GetArchiveItemDrag(e));
        // Pointer-over styling does not update during a drag, so mark the target row.
        SetDropHighlight(e.DragEffects == DragDropEffects.None ? null : row);
        ScrollDuringDrag(e);
        e.Handled = true;
    }

    /// <summary>Scrolls the folder tree or item view while a drag rests near its top or bottom edge.</summary>
    private void ScrollDuringDrag(DragEventArgs e)
    {
        if (e.Source is not Visual visual)
        {
            return;
        }

        if (visual.FindAncestorOfType<DataGrid>(includeSelf: true) is { } grid)
        {
            ScrollGridDuringDrag(grid, GetDragScrollDirection(e, grid));
            return;
        }

        if (visual.FindAncestorOfType<ScrollViewer>(includeSelf: true) is { } scrollViewer)
        {
            switch (GetDragScrollDirection(e, scrollViewer))
            {
                case < 0:
                    scrollViewer.LineUp();
                    break;
                case > 0:
                    scrollViewer.LineDown();
                    break;
            }
        }
    }

    private static int GetDragScrollDirection(DragEventArgs e, Control view)
    {
        var y = e.GetPosition(view).Y;
        return y < DragAutoScrollMargin ? -1
            : y > view.Bounds.Height - DragAutoScrollMargin ? 1
            : 0;
    }

    /// <summary>A DataGrid scrolls itself rather than through a ScrollViewer, so step by rows.</summary>
    private void ScrollGridDuringDrag(DataGrid grid, int direction)
    {
        if (direction == 0)
        {
            return;
        }

        var items = ViewModel.CurrentItems;
        var visibleIndexes = grid.GetVisualDescendants()
            .OfType<DataGridRow>()
            .Where(row => row.IsVisible)
            .Select(row => row.DataContext is ArchiveItemViewModel item ? items.IndexOf(item) : -1)
            .Where(index => index >= 0)
            .ToList();
        if (visibleIndexes.Count == 0)
        {
            return;
        }

        var target = direction < 0 ? visibleIndexes.Min() - 1 : visibleIndexes.Max() + 1;
        grid.ScrollIntoView(items[Math.Clamp(target, 0, items.Count - 1)], null);
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => SetDropHighlight(null);

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        SetDropHighlight(null);
        var (folder, _) = GetDropFolder(e);
        var drag = GetArchiveItemDrag(e);
        e.DragEffects = GetDropEffect(e, folder, drag);
        e.Handled = true;
        if (e.DragEffects == DragDropEffects.None)
        {
            return;
        }

        if (drag is not null)
        {
            await ViewModel.MoveDroppedItemsAsync(drag.Nodes, folder!);
            return;
        }

        var paths = e.DataTransfer.TryGetFiles()?
            .Select(item => item.TryGetLocalPath())
            .Where(path => path is not null)
            .Cast<string>()
            .ToList() ?? [];
        await ViewModel.AddDroppedPathsAsync(paths, folder);
    }

    private void SetDropHighlight(Control? row)
    {
        if (ReferenceEquals(row, _dropHighlight))
        {
            return;
        }

        _dropHighlight?.Classes.Remove(DropTargetClass);
        _dropHighlight = row;
        row?.Classes.Add(DropTargetClass);
    }

    private sealed record ArchiveItemDrag(byte[] Token, IReadOnlyList<ArchiveNode> Nodes);

    private MainWindowViewModel ViewModel => _viewModel
        ?? throw new InvalidOperationException("The main window has not been configured.");

    private IArchiveFileTransferService FileTransferService => _fileTransferService
        ?? throw new InvalidOperationException("The main window has not been configured.");

    private ColumnDefinition FolderPaneColumn => ContentLayoutGrid.ColumnDefinitions[0];

    private ColumnDefinition FolderSplitterColumn => ContentLayoutGrid.ColumnDefinitions[1];
}
