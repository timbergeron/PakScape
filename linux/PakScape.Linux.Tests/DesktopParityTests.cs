using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PakScape.Linux.Models;
using PakScape.Linux.Services;
using PakScape.Linux.Views;
using PakStudio.Core.Nodes;
using PakStudio.Core.Operations;
using PakStudio.Formats.Pak;
using Xunit;

namespace PakScape.Linux.Tests;

/// <summary>Behaviour the Linux window shares with the Windows and macOS editions.</summary>
public sealed class DesktopParityTests
{
    private static readonly string[] Suffixes = ["rt", "bk", "lf", "ft", "up", "dn"];

    [Fact]
    public void NewFolderIsCreatedAtOnceAndNamedInPlace() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        Assert.True(app.Model.IsUntouchedNewArchive);

        app.Model.NewFolderCommand.Execute(null);
        app.Pump();

        Assert.False(app.Model.IsUntouchedNewArchive);
        Assert.Equal("New Folder", Assert.Single(app.Model.CurrentItems).Name);
        var editor = app.RenameEditor;
        Assert.True(editor.IsFocused);
        Assert.Equal("New Folder", editor.SelectedText);
        Assert.False(app.Model.UndoCommand.CanExecute(null));

        editor.Text = "maps";
        app.Press(PhysicalKey.Enter);
        Assert.Equal("maps", Assert.Single(app.Model.CurrentItems).Name);
        Assert.True(app.Grid.IsKeyboardFocusWithin);
        Assert.True(app.Model.UndoCommand.CanExecute(null));
    });

    [Fact]
    public void RenamingAFileLeavesItsExtensionUnselected() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, "readme.txt", [1]);
        app.Model.RefreshCommand.Execute(null);
        app.Pump();
        app.Grid.SelectedIndex = 0;
        app.Grid.Focus();
        app.Pump();

        app.Press(PhysicalKey.F2);
        Assert.Equal("readme", app.RenameEditor.SelectedText);
        app.Press(PhysicalKey.Escape);
        Assert.False(Assert.Single(app.Model.CurrentItems).IsRenaming);
        Assert.True(app.Grid.IsKeyboardFocusWithin);
    });

    [Fact]
    public void ArchiveIsRenamedFromItsHeader() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        Assert.False(app.Model.CanRenameArchive);
        Assert.False(app.Model.SaveCommand.CanExecute(null));

        var original = Path.Combine(app.Folder.FullName, "pak0.pak");
        var taken = Path.Combine(app.Folder.FullName, "pak1.pak");
        File.WriteAllBytes(taken, [1]);
        app.Interaction.SavePath = original;
        app.Model.NewFolderCommand.Execute(null);
        app.Press(PhysicalKey.Escape);
        ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, "readme.txt", [1]);
        Assert.True(app.Model.SaveCommand.CanExecute(null));
        app.Model.SaveCommand.Execute(null);
        app.PumpUntil(() => app.Model.CanRenameArchive);
        Assert.False(app.Model.SaveCommand.CanExecute(null));

        void Rename(string name)
        {
            app.Model.BeginArchiveRename();
            app.Pump();
            var editor = app.Find<TextBox>("ArchiveNameEditor");
            Assert.True(editor.IsEffectivelyVisible);
            editor.Focus();
            editor.Text = name;
            app.Press(PhysicalKey.Enter);
            Assert.False(app.Model.IsRenamingArchive);
        }

        Rename("pak1.pak");
        Assert.Equal("Rename Failed: 'pak1.pak' already exists in this folder.", Assert.Single(app.Interaction.Errors));
        Assert.True(File.Exists(original));

        Rename("nested/pak2.pak");
        Assert.Equal(2, app.Interaction.Errors.Count);

        app.Interaction.ConfirmResult = false;
        Rename("pak2.zip");
        Assert.Equal("Change Extension", Assert.Single(app.Interaction.Confirmations));
        Assert.True(File.Exists(original));

        Rename("pak2.pak");
        var renamed = Path.Combine(app.Folder.FullName, "pak2.pak");
        Assert.True(File.Exists(renamed));
        Assert.False(File.Exists(original));
        Assert.Equal(renamed, app.Model.Document!.FilePath);
        Assert.Equal("pak2.pak", app.Model.FolderRoots.Single().DisplayName);
        Assert.Equal("pak2.pak - PakScape", app.Window.Title);
        Assert.Equal(2, app.Interaction.Errors.Count);
    });

    [Fact]
    public void SortingKeepsFoldersFirstInBothDirections() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        var root = app.Model.Document!.Root;
        ArchiveTreeBuilder.AddFile(root, "maps/start.bsp", new byte[8]);
        ArchiveTreeBuilder.AddFile(root, "b.dat", new byte[1]);
        ArchiveTreeBuilder.AddFile(root, "a.dat", new byte[9]);
        app.Model.RefreshCommand.Execute(null);

        string[] Names() => app.Model.CurrentItems.Select(item => item.Name).ToArray();

        app.Model.SortBy(ArchiveSortColumn.Size);
        if (app.Model.IsSortDescending)
        {
            app.Model.SortBy(ArchiveSortColumn.Size);
        }
        Assert.Equal(["maps", "b.dat", "a.dat"], Names());
        app.Model.SortBy(ArchiveSortColumn.Size);
        Assert.True(app.Model.IsSortDescending);
        Assert.Equal(["maps", "a.dat", "b.dat"], Names());

        // The order belongs to the window, so it survives a view change and a refresh.
        app.Model.ShowListCommand.Execute(null);
        app.Model.RefreshCommand.Execute(null);
        Assert.Equal(["maps", "a.dat", "b.dat"], Names());
    });

    [Fact]
    public void DetailsColumnLayoutIsRestored() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, "a.dat", [1]);
        app.Model.RefreshCommand.Execute(null);
        app.Pump();

        Rect HeaderBounds(string key)
        {
            var header = app.Grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
                .Single(candidate => candidate.IsVisible &&
                    candidate.Content is string title &&
                    title.StartsWith(key, StringComparison.Ordinal));
            return new Rect(header.TranslatePoint(default, app.Window)!.Value, header.Bounds.Size);
        }

        // Move Modified in front of Name, then widen it by its right edge.
        app.Drag(HeaderBounds("Modified").Center, HeaderBounds("Name").TopLeft + new Point(4, 10));
        string[] expected = ["Modified", "Name", "Type", "Details", "Size"];
        var moved = app.ColumnLayout.Load();
        Assert.Equal(expected, moved.Select(column => column.Key));

        var bounds = HeaderBounds("Modified");
        var edge = new Point(bounds.Right - 2, bounds.Center.Y);
        app.Drag(edge, edge + new Point(60, 0));
        var resized = app.ColumnLayout.Load();
        Assert.Equal(moved[0].Weight + 60, resized[0].Weight, tolerance: 2);

        using var transfer = new LinuxArchiveFileTransferService();
        var second = new MainWindow();
        second.Configure(app.Model, transfer, null, columnLayoutService: app.ColumnLayout);
        var restored = second.FindControl<DataGrid>("ArchiveGrid")!.Columns
            .OrderBy(column => column.DisplayIndex)
            .Select(column => (string?)column.Tag);
        Assert.Equal(expected, restored);
    });

    [Fact]
    public void DamagedColumnLayoutFallsBackToTheDefault()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var service = new XdgDetailsColumnLayoutService(folder.FullName);
            Assert.Empty(service.Load());
            service.Save([new("Name", 3), new("Size", 1)]);
            Assert.Equal([new("Name", 3), new("Size", 1)], service.Load());

            var path = Path.Combine(folder.FullName, "pakscape", "details-columns.json");
            File.WriteAllText(path, """[null, {"Key":"Name","Weight":-1}, {"Key":"Size","Weight":2}, {"Key":"size","Weight":4}]""");
            Assert.Equal([new("Size", 2)], service.Load());
            File.WriteAllText(path, "not json");
            Assert.Empty(service.Load());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void RenamingDuringASaveLeavesTheArchiveUnsaved() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        var path = Path.Combine(app.Folder.FullName, "pak0.pak");
        app.Interaction.SavePath = path;
        ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, "readme.txt", [1]);
        app.Model.RefreshCommand.Execute(null);
        app.Pump();

        // The rename arrives before the window is told that the save has finished.
        app.Model.SaveAsCommand.Execute(null);
        _ = app.Model.CommitItemRenameAsync(Assert.Single(app.Model.CurrentItems), "renamed.txt");
        app.PumpUntil(() => !app.Model.IsBusy);

        Assert.Empty(app.Interaction.Errors);
        Assert.Equal("renamed.txt", Assert.Single(app.Model.CurrentItems).Name);
        Assert.True(app.Model.Document!.IsDirty);
        var saved = new PakFormatHandler().Parse(File.ReadAllBytes(path));
        Assert.Equal("readme.txt", Assert.Single(saved.Root.Files).Name);

        app.Model.SaveCommand.Execute(null);
        app.PumpUntil(() => !app.Model.IsBusy);
        Assert.False(app.Model.Document!.IsDirty);
        saved = new PakFormatHandler().Parse(File.ReadAllBytes(path));
        Assert.Equal("renamed.txt", Assert.Single(saved.Root.Files).Name);
    });

    [Fact]
    public void SearchAndZoomHaveKeyboardShortcuts() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, "maps/start.bsp", new byte[8]);
        app.Model.RefreshCommand.Execute(null);

        app.Press(PhysicalKey.F, RawInputModifiers.Control);
        var search = app.Find<TextBox>("ArchiveSearchBox");
        Assert.True(search.IsFocused);
        search.Text = "start";
        ArchiveWindowHarness.WaitForSearch();
        Assert.Equal("/maps/start.bsp", Assert.Single(app.Model.CurrentItems).PrimaryText);
        search.Text = "nothing";
        ArchiveWindowHarness.WaitForSearch();
        Assert.True(app.Model.HasNoSearchResults);
        app.Press(PhysicalKey.Escape);
        Assert.Equal(string.Empty, app.Model.SearchText);
        Assert.False(app.Model.HasNoSearchResults);

        app.Model.ShowLargeIconsCommand.Execute(null);
        app.Pump();
        var width = app.Model.LargeIconPreviewWidth;
        app.Press(PhysicalKey.Equal, RawInputModifiers.Control);
        Assert.True(app.Model.LargeIconPreviewWidth > width);
        app.Press(PhysicalKey.Minus, RawInputModifiers.Control);
        Assert.Equal(width, app.Model.LargeIconPreviewWidth);
    });

    [Fact]
    public void InfoWindowsCloseWithTheirItems() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, "a.txt", [1]);
        ArchiveTreeBuilder.AddFile(app.Model.Document.Root, "b.txt", [1]);
        app.Model.RefreshCommand.Execute(null);
        app.Pump();

        int InfoWindows() => app.Window.OwnedWindows.OfType<ItemInfoWindow>().Count();

        int[] selections = [0, 1, 1];
        foreach (var index in selections)
        {
            app.Grid.SelectedIndex = index;
            app.Pump();
            app.Model.GetInfoCommand.Execute(null);
            app.Pump();
        }
        Assert.Equal(2, InfoWindows());

        DeleteItem(app, "b.txt");
        Assert.Equal(1, InfoWindows());
    });

    [Fact]
    public void SkyboxOpensInsideQuickPreview() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        byte[] face = [0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 24, 0, 10, 20, 30];
        foreach (var suffix in Suffixes)
        {
            ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, $"gfx/env/dusk_{suffix}.tga", face);
        }
        var folder = (ArchiveFolderNode)app.Model.Document!.Root.Children.OfType<ArchiveFolderNode>()
            .Single().Children.Single();

        var preview = new PreviewWindow([folder.Children.First()], showSkybox: true);
        preview.Show(app.Window);
        app.Pump();
        preview.UpdateLayout();
        app.Pump();

        Button ActionNamed(string text) => preview.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Content as string == text);

        Assert.Contains("Skybox Preview", preview.Title);
        var skybox = preview.GetVisualDescendants().OfType<Image>()
            .Single(image => image.GetType().Name == "SkyboxPreviewControl");
        Assert.True(skybox.Bounds.Width > 100);
        Assert.NotNull(skybox.Source);
        Assert.False(ActionNamed("View Skybox").IsVisible);

        ActionNamed("Back to Image").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        app.PumpUntil(() => ActionNamed("View Skybox").IsVisible);
        Assert.False(ActionNamed("Reset View").IsVisible);

        ActionNamed("View Skybox").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        app.Pump();
        Assert.True(ActionNamed("Reset View").IsVisible);
        preview.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        app.Pump();
        Assert.Empty(app.Window.OwnedWindows);
    });

    [Fact]
    public void CommandsFollowTheSelectionAndLocation() => HeadlessUi.Run(() =>
    {
        using var app = new ArchiveWindowHarness();
        ArchiveTreeBuilder.AddFile(app.Model.Document!.Root, "maps/start.bsp", new byte[8]);
        app.Model.RefreshCommand.Execute(null);
        app.Pump();
        app.Grid.SelectedItems.Clear();
        app.Pump();
        Assert.False(app.Model.DeleteCommand.CanExecute(null));
        Assert.False(app.Model.RenameCommand.CanExecute(null));
        Assert.False(app.Model.ExportCommand.CanExecute(null));
        Assert.False(app.Model.UpCommand.CanExecute(null));
        Assert.False(app.Model.BackCommand.CanExecute(null));

        app.Grid.SelectedIndex = 0;
        app.Pump();
        Assert.True(app.Model.DeleteCommand.CanExecute(null));
        app.Model.OpenSelectedCommand.Execute(null);
        app.Pump();
        Assert.Equal("/maps", app.Model.CurrentFolderPath);
        Assert.True(app.Model.UpCommand.CanExecute(null));
        Assert.True(app.Model.BackCommand.CanExecute(null));
        app.Model.BackCommand.Execute(null);
        app.Pump();
        Assert.False(app.Model.BackCommand.CanExecute(null));
        Assert.True(app.Model.ForwardCommand.CanExecute(null));
    });

    [Fact]
    public void WindowsStayInsideTheWorkingArea()
    {
        var area = new PixelRect(100, 50, 1000, 800);
        var size = new PixelSize(400, 300);
        Assert.Equal(new PixelPoint(300, 200), WindowPlacement.Clamp(new(300, 200), size, area));
        Assert.Equal(new PixelPoint(700, 550), WindowPlacement.Clamp(new(5000, 5000), size, area));
        Assert.Equal(new PixelPoint(100, 50), WindowPlacement.Clamp(new(-5, -5), size, area));
        Assert.Equal(new PixelPoint(100, 50), WindowPlacement.Clamp(new(300, 200), new(4000, 4000), area));
    }

    [Fact]
    public void FileManagerUriSurvivesDbusSendArraySyntax()
    {
        Assert.Equal("file:///games/a%2Cb%20c.pak", FileManagerService.ToItemUri("/games/a,b c.pak"));
    }

    private static void DeleteItem(ArchiveWindowHarness app, string name)
    {
        ArchiveItemViewModel item = app.Model.CurrentItems.Single(candidate => candidate.Name == name);
        app.Grid.SelectedItem = item;
        app.Pump();
        app.Model.DeleteCommand.Execute(null);
        app.Pump();
        Assert.DoesNotContain(app.Model.CurrentItems, candidate => candidate.Name == name);
    }
}
