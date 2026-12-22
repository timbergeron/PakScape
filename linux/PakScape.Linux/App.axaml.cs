using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using PakScape.Linux.Services;
using PakScape.Linux.ViewModels;
using PakScape.Linux.Views;
using PakStudio.Core.Interfaces;
using PakStudio.Formats.Pak;
using PakStudio.Formats.Pk3;

namespace PakScape.Linux;

public partial class App : Application, IDisposable
{
    private const double NewWindowCascade = 28;
    private readonly List<WindowSession> _sessions = [];
    private readonly PakScapeSettings _settings = PakScapeSettings.Current;
    private ArchiveService? _archiveService;
    private XdgRecentFilesService? _recentFilesService;
    private XdgDetailsColumnLayoutService? _columnLayoutService;
    private IClassicDesktopStyleApplicationLifetime? _desktop;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var handlers = new IArchiveFormatHandler[]
            {
                new PakFormatHandler(),
                new Pk3FormatHandler(),
                new KpfFormatHandler(),
            };
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            _archiveService = new ArchiveService(new ArchiveFormatRegistry(handlers));
            _recentFilesService = new XdgRecentFilesService();
            _columnLayoutService = new XdgDetailsColumnLayoutService();

            ApplyAppearance();
            ApplyTextSize();
            _settings.PropertyChanged += OnSettingsChanged;

            /* Scripts are refreshed so they follow the running copy of PakScape. */
            DesktopIntegrationService.UpdateFileManagerActions(_settings.FileManagerActionsEnabled);

            if (!DesktopCommandRunner.TryStart(desktop, _archiveService, desktop.Args))
            {
                var startupPath = desktop.Args?
                    .FirstOrDefault(argument => argument.Length > 0 && argument[0] != '-');
                OpenArchiveWindow(startupPath);
            }

            desktop.Exit += (_, _) => Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ApplyAppearance()
    {
        RequestedThemeVariant = _settings.Appearance switch
        {
            AppearancePreference.Light => ThemeVariant.Light,
            AppearancePreference.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    /// <summary>Every window's font size follows this resource, so the change is live.</summary>
    private void ApplyTextSize()
    {
        Resources["AppTextSize"] = _settings.TextSize;
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PakScapeSettings.Appearance):
                ApplyAppearance();
                break;
            case nameof(PakScapeSettings.TextSize):
                ApplyTextSize();
                break;
        }
    }

    /// <summary>
    /// Opens an archive in its own window. An archive that is already open is brought forward,
    /// and a requesting window that is still blank is used instead of leaving it behind.
    /// </summary>
    public void OpenArchiveWindow(string? archivePath, string formatId = "pak", MainWindow? requester = null)
    {
        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            var fullPath = Path.GetFullPath(archivePath);
            var existing = _sessions.FirstOrDefault(session =>
                session.ViewModel.Document?.FilePath is { } openPath &&
                string.Equals(Path.GetFullPath(openPath), fullPath, StringComparison.Ordinal));
            if (existing is not null)
            {
                WindowPlacement.BringToFront(existing.Window);
                return;
            }

            if (requester is not null &&
                _sessions.FirstOrDefault(session => ReferenceEquals(session.Window, requester)) is
                    { ViewModel.IsUntouchedNewArchive: true } blank)
            {
                _ = blank.ViewModel.OpenArchiveAsync(archivePath);
                return;
            }
        }

        var archiveService = _archiveService
            ?? throw new InvalidOperationException("Archive services are not initialized.");
        var recentFilesService = _recentFilesService
            ?? throw new InvalidOperationException("Recent-file services are not initialized.");
        var transferService = new LinuxArchiveFileTransferService();
        var thumbnailService = new ArchiveThumbnailService();
        var window = new MainWindow();
        var interactionService = new AvaloniaUserInteractionService(() => window);
        var viewModel = new MainWindowViewModel(
            archiveService,
            transferService,
            interactionService,
            recentFilesService,
            thumbnailService);
        var neighbour = _sessions.LastOrDefault(open => open.Window.IsActive) ?? _sessions.LastOrDefault();
        var session = new WindowSession(window, viewModel, transferService, thumbnailService);
        _sessions.Add(session);
        window.Closed += (_, _) =>
        {
            _sessions.Remove(session);
            session.Dispose();
        };
        window.Configure(viewModel, transferService, archivePath, formatId, _columnLayoutService);
        var isFirstWindow = _desktop?.MainWindow is null;
        if (isFirstWindow)
        {
            _desktop!.MainWindow = window;
        }
        else
        {
            if (neighbour is { Window.WindowState: WindowState.Normal })
            {
                var offset = (int)Math.Round(NewWindowCascade * neighbour.Window.DesktopScaling);
                WindowPlacement.Place(
                    window,
                    neighbour.Window,
                    neighbour.Window.Position + new PixelVector(offset, offset));
            }
            window.Show();
        }
    }

    public void Dispose()
    {
        foreach (var session in _sessions.ToList())
        {
            session.Dispose();
        }
        _sessions.Clear();
        GC.SuppressFinalize(this);
    }

    private sealed record WindowSession(
        MainWindow Window,
        MainWindowViewModel ViewModel,
        LinuxArchiveFileTransferService TransferService,
        ArchiveThumbnailService ThumbnailService) : IDisposable
    {
        public void Dispose()
        {
            TransferService.Dispose();
            ThumbnailService.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
