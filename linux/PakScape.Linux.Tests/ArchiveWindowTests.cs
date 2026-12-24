using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PakScape.Linux.Services;
using PakScape.Linux.ViewModels;
using PakScape.Linux.Views;
using PakStudio.Core.Operations;
using PakStudio.Formats.Pak;
using Xunit;

namespace PakScape.Linux.Tests;

public sealed class ArchiveWindowTests
{
    [Fact]
    public void TextEditingAndNavigationKeepTheirOwnShortcuts() =>
        HeadlessUi.Run(ExerciseShortcuts);

    private static void ExerciseShortcuts()
    {
        var state = Directory.CreateTempSubdirectory();
        using var transfer = new LinuxArchiveFileTransferService();
        using var thumbnails = new ArchiveThumbnailService();
        var window = new MainWindow();
        var model = new MainWindowViewModel(
            new ArchiveService(new ArchiveFormatRegistry([new PakFormatHandler()])),
            transfer, new AvaloniaUserInteractionService(() => window),
            new XdgRecentFilesService(state.FullName), thumbnails);
        window.Configure(model, transfer, null);

        void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPressQwerty(key, modifiers);
            window.KeyReleaseQwerty(key, modifiers);
            Pump();
        }

        try
        {
            window.Show();
            Pump();
            model.ShowDetailsCommand.Execute(null);
            var root = model.Document!.Root;
            ArchiveTreeBuilder.AddFile(root, "maps/episode/pop.lmp", new byte[256]);
            ArchiveTreeBuilder.AddFile(root, "other/maps.txt", [1]);
            model.RefreshCommand.Execute(null);
            Pump();

            var search = window.FindControl<TextBox>("ArchiveSearchBox")!;
            search.Focus();
            search.Text = "mapsx";
            search.CaretIndex = 5;
            Press(PhysicalKey.Backspace);
            Assert.Equal("maps", search.Text);
            ArchiveWindowHarness.WaitForSearch();
            Assert.Contains(model.CurrentItems, item => item.Name == "maps.txt");
            model.SetSelectedItems([model.CurrentItems.Single(item => item.Name == "maps")]);
            model.OpenSelectedCommand.Execute(null);
            Pump();
            Assert.False(model.IsSearchActive);
            Assert.Equal("episode", Assert.Single(model.CurrentItems).Name);

            var grid = window.FindControl<DataGrid>("ArchiveGrid")!;
            grid.SelectedIndex = 0;
            grid.Focus();
            Pump();
            Press(PhysicalKey.F2);
            var editor = window.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Classes.Contains("inline-rename") && box.IsEffectivelyVisible);
            editor.Focus();
            editor.SelectAll();
            Press(PhysicalKey.Delete);
            Assert.True(string.IsNullOrEmpty(editor.Text));
            editor.Text = "renamed";
            Press(PhysicalKey.Enter);
            Assert.Equal("renamed", Assert.Single(model.CurrentItems).Name);

            search.Focus();
            search.Text = "r";
            Press(PhysicalKey.Z, RawInputModifiers.Control);
            Assert.True(model.Document.IsDirty);
            search.Text = string.Empty;
            grid.Focus();
            Press(PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal("/maps", model.CurrentFolderPath);
            Assert.Equal("episode", Assert.Single(model.CurrentItems).Name);
            Press(PhysicalKey.Y, RawInputModifiers.Control);
            Assert.Equal("/maps", model.CurrentFolderPath);
            Assert.Equal("renamed", Assert.Single(model.CurrentItems).Name);

            // Enter navigates into folders and opens previewable files in the app.
            grid.SelectedIndex = 0;
            grid.Focus();
            Press(PhysicalKey.Enter);
            Assert.Equal("/maps/renamed", model.CurrentFolderPath);
            grid.SelectedIndex = 0;
            grid.Focus();
            Press(PhysicalKey.Enter);
            var preview = Assert.IsType<PreviewWindow>(Assert.Single(window.OwnedWindows));
            Assert.Contains("pop.lmp", preview.Title);
            preview.Close();
            grid.Focus();
            Press(PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal("/maps/episode", model.CurrentFolderPath);
            Assert.True(model.FolderRoots.Single().Children.Single(item => item.DisplayName == "maps").IsExpanded);
        }
        finally
        {
            if (model.Document is { } document)
            {
                document.IsDirty = false;
            }
            window.Close();
            state.Delete(recursive: true);
        }
    }
}
