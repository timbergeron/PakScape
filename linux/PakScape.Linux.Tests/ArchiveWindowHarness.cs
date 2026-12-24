using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PakScape.Linux.Services;
using PakScape.Linux.ViewModels;
using PakScape.Linux.Views;
using PakStudio.Core.Documents;
using PakStudio.Formats.Pak;

namespace PakScape.Linux.Tests;

/// <summary>An archive window on a blank archive, with its state kept in a temporary folder.</summary>
internal sealed class ArchiveWindowHarness : IDisposable
{
    private readonly LinuxArchiveFileTransferService _transfer = new();
    private readonly ArchiveThumbnailService _thumbnails = new();

    public ArchiveWindowHarness()
    {
        Model = new MainWindowViewModel(
            new ArchiveService(new ArchiveFormatRegistry([new PakFormatHandler()])),
            _transfer,
            Interaction,
            new XdgRecentFilesService(Folder.FullName),
            _thumbnails);
        ColumnLayout = new XdgDetailsColumnLayoutService(Folder.FullName);
        Window.Configure(Model, _transfer, null, columnLayoutService: ColumnLayout);
        Window.Show();
        Pump();
        Model.ShowDetailsCommand.Execute(null);
        Pump();
    }

    public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory();

    public RecordingInteractionService Interaction { get; } = new();

    public MainWindow Window { get; } = new();

    public MainWindowViewModel Model { get; }

    public XdgDetailsColumnLayoutService ColumnLayout { get; }

    public DataGrid Grid => Find<DataGrid>("ArchiveGrid");

    public T Find<T>(string name) where T : Control => Window.FindControl<T>(name)!;

    public TextBox RenameEditor => Window.GetVisualDescendants().OfType<TextBox>()
        .Single(box => box.Classes.Contains("inline-rename") && box.IsEffectivelyVisible);

    public void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Waits for work that leaves the UI thread, such as reading or writing a file.</summary>
    public void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The window did not reach the expected state.");
            }
            Pump();
            Thread.Sleep(5);
        }
        Pump();
    }

    /// <summary>
    /// Lets the pause that search waits for after typing run out. Timers only fire while the
    /// dispatcher's own loop runs, so pumping queued jobs is not enough.
    /// </summary>
    public static void WaitForSearch()
    {
        using var pause = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        Dispatcher.UIThread.MainLoop(pause.Token);
    }

    public void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Window.KeyPressQwerty(key, modifiers);
        Window.KeyReleaseQwerty(key, modifiers);
        Pump();
    }

    public void Drag(Point from, Point to)
    {
        Window.MouseMove(from);
        Window.MouseDown(from, MouseButton.Left);
        Pump();
        const int steps = 8;
        for (var step = 1; step <= steps; step++)
        {
            Window.MouseMove(from + ((to - from) * ((double)step / steps)), RawInputModifiers.LeftMouseButton);
            Pump();
        }
        Window.MouseUp(to, MouseButton.Left);
        Pump();
    }

    public void Dispose()
    {
        if (Model.Document is { } document)
        {
            document.IsDirty = false;
        }
        Window.Close();
        Pump();
        _transfer.Dispose();
        _thumbnails.Dispose();
        Folder.Delete(recursive: true);
    }
}

/// <summary>Answers every prompt without showing one, and remembers what was reported.</summary>
internal sealed class RecordingInteractionService : IUserInteractionService
{
    public List<string> Errors { get; } = [];

    public List<string> Confirmations { get; } = [];

    public bool ConfirmResult { get; set; } = true;

    public string? SavePath { get; set; }

    public Task ShowAboutAsync() => Task.CompletedTask;

    public void ShowSettings()
    {
    }

    public Task<string?> PickArchiveToOpenAsync() => Task.FromResult<string?>(null);

    public Task<string?> PickArchiveSavePathAsync(
        string suggestedFileName,
        string formatId,
        string? existingPath = null) => Task.FromResult(SavePath);

    public Task<IReadOnlyList<string>> PickFilesToAddAsync() =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<string?> PickFolderToAddAsync() => Task.FromResult<string?>(null);

    public Task<string?> PickExportDirectoryAsync() => Task.FromResult<string?>(null);

    public Task<string?> PickImageSavePathAsync(string suggestedFileName, string formatId) =>
        Task.FromResult<string?>(null);

    public Task ShowInfoAsync(string title, string message) => Task.CompletedTask;

    public Task ShowErrorAsync(string title, string message)
    {
        Errors.Add($"{title}: {message}");
        return Task.CompletedTask;
    }

    public Task<ImportConflictDecision> ResolveImportConflictAsync(string name, bool isFolder) =>
        throw new NotSupportedException();

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Continue")
    {
        Confirmations.Add(title);
        return Task.FromResult(ConfirmResult);
    }

    public Task<SaveChangesDecision> ConfirmSaveChangesAsync(string displayName) =>
        throw new NotSupportedException();
}
