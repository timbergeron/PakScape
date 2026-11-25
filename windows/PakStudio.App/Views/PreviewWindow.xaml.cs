using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PakStudio.App.Controls;
using PakStudio.App.Services;
using PakStudio.Core.Audio;
using PakStudio.Core.Nodes;
using PakStudio.Core.Preview;

namespace PakStudio.App.Views;

public partial class PreviewWindow : Window
{
    private readonly IReadOnlyList<ArchiveNode> _nodes;
    private readonly DispatcherTimer _audioProgressTimer;
    private NativeAudioPlayer? _audioPlayer;
    private ModelPreviewControl? _modelPreview;
    private SkyboxPreviewControl? _skyboxPreview;
    private ArchivePreview? _activePreview;
    private int _index;
    private bool _showSkybox;
    private bool _isAudioPlaying;
    private bool _isUpdatingAudioProgress;
    private bool _isShowingPreview;

    public PreviewWindow(IReadOnlyList<ArchiveNode> nodes, bool showSkybox = false)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArchivePreviewBuilder.ValidateSelection(nodes);
        if (nodes.Count == 0)
        {
            throw new ArchivePreviewException("Select an item to preview.");
        }

        _nodes = nodes;
        _showSkybox = showSkybox;
        _audioProgressTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        InitializeComponent();
        ApplyBspMarkerPreference();
        _audioProgressTimer.Tick += (_, _) => UpdateAudioProgress();
        ShowCurrentPreview();
    }

    /// <summary>Seeds the BSP marker checkboxes from the preference; each window can still override them.</summary>
    private void ApplyBspMarkerPreference()
    {
        var showMarkers = PakScapeSettings.Current.ShowBspMarkers;
        ShowBspArmors.IsChecked = showMarkers;
        ShowBspMegaHealth.IsChecked = showMarkers;
        ShowBspPowerups.IsChecked = showMarkers;
        ShowBspMajorWeapons.IsChecked = showMarkers;
        ShowBspFlags.IsChecked = showMarkers;
    }

    private void ShowCurrentPreview()
    {
        _isShowingPreview = true;
        try
        {
            ResetContent();
            if (_showSkybox)
            {
                ShowSkybox();
                return;
            }

            ArchivePreview preview;
            try
            {
                preview = ArchivePreviewBuilder.Build(
                    _nodes[_index],
                    bspOptions: CurrentBspOptions());
            }
            catch (Exception exception)
            {
                preview = new ArchivePreview(
                    _nodes[_index].Name,
                    "Preview unavailable",
                    0,
                    ArchivePreviewKind.Metadata,
                    Message: exception.Message);
            }

            Title = $"{preview.Title} — Quick Preview";
            _activePreview = preview;
            TitleText.Text = preview.Title;
            SubtitleText.Text = $"{preview.TypeDescription} • {ArchivePreviewBuilder.FormatSize(preview.Size)}";
            var metadata = ArchiveMetadataInspector.Inspect(_nodes[_index]);
            if (!string.IsNullOrWhiteSpace(metadata.Summary))
            {
                SubtitleText.Text += $" • {metadata.Summary}";
            }
            PositionText.Text = _nodes.Count == 1 ? "1 of 1" : $"{_index + 1:N0} of {_nodes.Count:N0}";
            PreviousButton.IsEnabled = _nodes.Count > 1;
            NextButton.IsEnabled = _nodes.Count > 1;
            ViewSkyboxButton.Visibility =
                SkyboxFaceSet.Find(_nodes[_index]) is not null
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            if (TryShowWadGallery())
            {
                return;
            }

            switch (preview.Kind)
            {
                case ArchivePreviewKind.Text:
                    TextPreview.Text = preview.Text ?? string.Empty;
                    TextPreview.Visibility = Visibility.Visible;
                    if (!string.IsNullOrWhiteSpace(preview.Message))
                    {
                        SubtitleText.Text += $" • {preview.Message}";
                    }
                    break;
                case ArchivePreviewKind.Audio:
                    ShowAudio(preview);
                    break;
                case ArchivePreviewKind.Model when preview.Model is { } model:
                    ShowModel(preview, model);
                    break;
                case ArchivePreviewKind.EncodedImage:
                case ArchivePreviewKind.Bitmap:
                    if (PreviewImageFactory.TryCreate(
                            preview,
                            EncodedImageInspector.MaximumRenderedDimension,
                            out var previewImage))
                    {
                        ImagePreview.Source = previewImage;
                        ImagePanel.Visibility = Visibility.Visible;
                        BspMarkerOptionsPanel.Visibility =
                            IsBspLevelPreview(preview) ? Visibility.Visible : Visibility.Collapsed;
                    }
                    else
                    {
                        ShowMetadata(preview with { Message = "The native image decoder could not read this file." });
                    }
                    break;
                default:
                    ShowMetadata(preview);
                    break;
            }
        }
        finally
        {
            _isShowingPreview = false;
        }
    }

    /// <summary>Shows every WAD entry as a named tile instead of a single contact sheet.</summary>
    private bool TryShowWadGallery()
    {
        if (_nodes[_index] is not ArchiveFileNode file ||
            !WadPreviewCatalog.SupportsExtension(file.Extension) ||
            !WadPreviewCatalog.TryRead(file.Data, out var items))
        {
            return false;
        }

        WadGalleryItems.ItemsSource = items.Select(WadGalleryTile.Create).ToList();
        WadGalleryPanel.ScrollToTop();
        WadGalleryPanel.Visibility = Visibility.Visible;
        SubtitleText.Text += items.Count == 1 ? " • 1 item" : $" • {items.Count:N0} items";
        return true;
    }

    private sealed record WadGalleryTile(
        string Name,
        string Detail,
        string ToolTip,
        ImageSource? Image,
        Visibility PlaceholderVisibility)
    {
        public static WadGalleryTile Create(WadPreviewItem item)
        {
            ImageSource? image = null;
            if (item.Thumbnail is { } thumbnail)
            {
                var source = BitmapSource.Create(
                    thumbnail.Width,
                    thumbnail.Height,
                    96,
                    96,
                    PixelFormats.Bgra32,
                    null,
                    thumbnail.BgraPixels,
                    thumbnail.Stride);
                source.Freeze();
                image = source;
            }

            var detail = item.Width > 0
                ? $"{item.TypeDescription} • {item.Width}×{item.Height}"
                : item.TypeDescription;
            return new WadGalleryTile(
                item.Name,
                detail,
                $"{item.Name}{Environment.NewLine}{detail}",
                image,
                image is null ? Visibility.Visible : Visibility.Collapsed);
        }
    }

    private BspLevelPreviewOptions CurrentBspOptions() => new(
        ShowBspArmors.IsChecked == true,
        ShowBspMegaHealth.IsChecked == true,
        ShowBspPowerups.IsChecked == true,
        ShowBspMajorWeapons.IsChecked == true,
        ShowBspFlags.IsChecked == true);

    private bool IsBspLevelPreview(ArchivePreview preview) =>
        preview.Kind == ArchivePreviewKind.Bitmap &&
        _nodes[_index] is ArchiveFileNode file &&
        file.Extension.Equals(".bsp", StringComparison.OrdinalIgnoreCase);

    private void BspMarkerOption_OnChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_isShowingPreview &&
            _nodes[_index] is ArchiveFileNode file &&
            file.Extension.Equals(".bsp", StringComparison.OrdinalIgnoreCase))
        {
            ShowCurrentPreview();
        }
    }

    private void ShowModel(ArchivePreview preview, PreviewModel model)
    {
        try
        {
            var control = ModelPreviewControl.Create(model, preview.Title);
            _modelPreview = control;
            ModelPanel.Content = control;
            ModelPanel.Visibility = Visibility.Visible;
            SubtitleText.Text += $" • {control.StatusLine}";
            control.Focus();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ResetModelPreview();

            /* Fall back to whatever flat preview the file can still produce. */
            var fallback = ArchivePreviewBuilder.Build(_nodes[_index], includeInteractiveModels: false);
            if (fallback.Kind == ArchivePreviewKind.Bitmap &&
                PreviewImageFactory.TryCreate(
                    fallback,
                    EncodedImageInspector.MaximumRenderedDimension,
                    out var fallbackImage))
            {
                ImagePreview.Source = fallbackImage;
                ImagePanel.Visibility = Visibility.Visible;
                SubtitleText.Text += $" • {exception.Message}";
                return;
            }

            ShowMetadata(preview with { Message = exception.Message });
        }
    }

    private void ResetModelPreview()
    {
        var control = _modelPreview;
        _modelPreview = null;
        ModelPanel.Content = null;
        ModelPanel.Visibility = Visibility.Collapsed;
        control?.Dispose();
    }

    private void ShowMetadata(ArchivePreview preview)
    {
        var metadata = ArchiveMetadataInspector.Inspect(_nodes[_index]);
        MetadataTypeText.Text = preview.TypeDescription;
        MetadataSizeText.Text = ArchivePreviewBuilder.FormatSize(preview.Size);
        var message = preview.Message == "No rich preview is available for this file type."
            ? null
            : preview.Message;
        MetadataMessageText.Text = string.Join(
            Environment.NewLine + Environment.NewLine,
            new[] { metadata.DisplayText, message }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        MetadataPanel.Visibility = Visibility.Visible;
    }

    private void ShowAudio(ArchivePreview preview)
    {
        try
        {
            var audioData = preview.EncodedAudio
                ?? throw new InvalidOperationException("The audio preview contains no playable data.");
            var player = NativeAudioPlayer.Create(audioData, Path.GetExtension(preview.Title));
            _audioPlayer = player;

            AudioPanel.Visibility = Visibility.Visible;
            AudioPlayPauseButton.IsEnabled = true;
            AudioProgressSlider.Maximum = Math.Max(player.DurationSeconds, 1);
            AudioProgressSlider.IsEnabled = true;
            AudioStatusText.Text = $"{FormatAudioTime(TimeSpan.FromSeconds(player.DurationSeconds))} audio";
            UpdateAudioProgress();
        }
        catch (Exception exception)
        {
            ResetAudioPlayback();
            ShowMetadata(preview with { Message = $"Audio preview unavailable: {exception.Message}" });
        }
    }

    private void ResetContent()
    {
        ResetAudioPlayback();
        ResetModelPreview();
        ResetSkyboxPreview();
        ImagePreview.Source = null;
        TextPreview.Text = string.Empty;
        ImagePanel.Visibility = Visibility.Collapsed;
        WadGalleryItems.ItemsSource = null;
        WadGalleryPanel.Visibility = Visibility.Collapsed;
        BspMarkerOptionsPanel.Visibility = Visibility.Collapsed;
        TextPreview.Visibility = Visibility.Collapsed;
        MetadataPanel.Visibility = Visibility.Collapsed;
        ViewSkyboxButton.Visibility = Visibility.Collapsed;
        ResetSkyboxButton.Visibility = Visibility.Collapsed;
        BackToImageButton.Visibility = Visibility.Collapsed;
    }

    private void ShowSkybox()
    {
        var faceSet = SkyboxFaceSet.Find(_nodes[_index])
            ?? throw new ArchivePreviewException(
                "The selected image is not part of a complete six-face Quake skybox.");
        var control = new SkyboxPreviewControl(faceSet);
        _skyboxPreview = control;
        SkyboxPanel.Content = control;
        SkyboxPanel.Visibility = Visibility.Visible;
        Title = $"{faceSet.Name} — Skybox Preview";
        TitleText.Text = faceSet.Name;
        SubtitleText.Text = "Drag to look around • Scroll to zoom";
        PositionText.Text = _nodes.Count == 1 ? "1 of 1" : $"{_index + 1:N0} of {_nodes.Count:N0}";
        PreviousButton.IsEnabled = false;
        NextButton.IsEnabled = false;
        ResetSkyboxButton.Visibility = Visibility.Visible;
        BackToImageButton.Visibility = Visibility.Visible;
        control.Focus();
    }

    private void ResetSkyboxPreview()
    {
        var control = _skyboxPreview;
        _skyboxPreview = null;
        SkyboxPanel.Content = null;
        SkyboxPanel.Visibility = Visibility.Collapsed;
        control?.Dispose();
    }

    private void ResetAudioPlayback()
    {
        _audioProgressTimer.Stop();
        _isAudioPlaying = false;

        var player = _audioPlayer;
        _audioPlayer = null;
        player?.Dispose();

        AudioPanel.Visibility = Visibility.Collapsed;
        AudioPlayPauseButton.IsEnabled = false;
        AudioProgressSlider.IsEnabled = false;
        _isUpdatingAudioProgress = true;
        AudioProgressSlider.Maximum = 1;
        AudioProgressSlider.Value = 0;
        _isUpdatingAudioProgress = false;
        AudioTimeText.Text = "0:00 / --:--";
        AudioStatusText.Text = "Loading audio...";
        UpdateAudioPlayPauseButton();
    }

    private void UpdateAudioProgress()
    {
        var player = _audioPlayer;
        if (player is null)
        {
            return;
        }

        try
        {
            var durationSeconds = player.DurationSeconds;
            var seconds = Math.Clamp(player.PositionSeconds, 0, durationSeconds);
            _isUpdatingAudioProgress = true;
            AudioProgressSlider.Value = seconds;
            _isUpdatingAudioProgress = false;
            AudioTimeText.Text =
                $"{FormatAudioTime(TimeSpan.FromSeconds(seconds))} / " +
                FormatAudioTime(TimeSpan.FromSeconds(durationSeconds));

            if (_isAudioPlaying && player.IsFinished)
            {
                _audioProgressTimer.Stop();
                _isAudioPlaying = false;
                AudioStatusText.Text = "Ready";
                UpdateAudioPlayPauseButton();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowAudioFailure(player, exception);
        }
    }

    private void UpdateAudioPlayPauseButton()
    {
        AudioPlayPauseGlyph.Text = _isAudioPlaying ? "\uE769" : "\uE768";
        AudioPlayPauseButton.ToolTip = _isAudioPlaying ? "Pause audio" : "Play audio";
    }

    private static string FormatAudioTime(TimeSpan value) =>
        value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");

    private void Move(int delta)
    {
        _index = (_index + delta + _nodes.Count) % _nodes.Count;
        _showSkybox = false;
        ShowCurrentPreview();
    }

    private void Window_OnKeyDown(object sender, KeyEventArgs e)
    {
        /* The model viewer steers with the arrow keys, so it gets first refusal. */
        if (e.Key is not (Key.Space or Key.Escape) &&
            _modelPreview?.HandleKey(e.Key) == true)
        {
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Left when !_showSkybox && !TextPreview.IsKeyboardFocusWithin && _nodes.Count > 1:
            case Key.Up when !_showSkybox && !TextPreview.IsKeyboardFocusWithin && _nodes.Count > 1:
                Move(-1);
                e.Handled = true;
                break;
            case Key.Right when !_showSkybox && !TextPreview.IsKeyboardFocusWithin && _nodes.Count > 1:
            case Key.Down when !_showSkybox && !TextPreview.IsKeyboardFocusWithin && _nodes.Count > 1:
                Move(1);
                e.Handled = true;
                break;
        }
    }

    private void PreviousButton_OnClick(object sender, RoutedEventArgs e) => Move(-1);

    private void NextButton_OnClick(object sender, RoutedEventArgs e) => Move(1);

    private void AudioPlayPauseButton_OnClick(object sender, RoutedEventArgs e)
    {
        var player = _audioPlayer;
        if (player is null)
        {
            return;
        }

        try
        {
            if (_isAudioPlaying)
            {
                player.Pause();
                _audioProgressTimer.Stop();
                AudioStatusText.Text = "Paused";
            }
            else
            {
                if (player.IsFinished || player.PositionSeconds >= player.DurationSeconds)
                {
                    player.Seek(0);
                }
                player.Play();
                _audioProgressTimer.Start();
                AudioStatusText.Text = "Playing";
            }

            _isAudioPlaying = !_isAudioPlaying;
            UpdateAudioPlayPauseButton();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowAudioFailure(player, exception);
        }
    }

    private void AudioProgressSlider_OnValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        var player = _audioPlayer;
        if (_isUpdatingAudioProgress || player is null)
        {
            return;
        }

        try
        {
            var seconds = Math.Clamp(e.NewValue, 0, player.DurationSeconds);
            player.Seek(seconds);
            AudioTimeText.Text =
                $"{FormatAudioTime(TimeSpan.FromSeconds(seconds))} / " +
                FormatAudioTime(TimeSpan.FromSeconds(player.DurationSeconds));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowAudioFailure(player, exception);
        }
    }

    private void ShowAudioFailure(NativeAudioPlayer player, Exception exception)
    {
        if (!ReferenceEquals(player, _audioPlayer) || _activePreview is not { } preview)
        {
            return;
        }

        ResetAudioPlayback();
        ShowMetadata(preview with
        {
            Message = $"Audio preview unavailable: {exception.Message}",
        });
    }

    private void ViewSkyboxButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _showSkybox = true;
            ShowCurrentPreview();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _showSkybox = false;
            ShowCurrentPreview();
            var dialog = new MessageDialogWindow(
                "Unable to Preview Skybox",
                exception.Message,
                MessageDialogButtons.Ok)
            {
                Owner = this,
            };
            dialog.ShowDialogResult();
        }
    }

    private void ResetSkyboxButton_OnClick(object sender, RoutedEventArgs e)
    {
        _skyboxPreview?.ResetView();
        _skyboxPreview?.Focus();
    }

    private void BackToImageButton_OnClick(object sender, RoutedEventArgs e)
    {
        _showSkybox = false;
        ShowCurrentPreview();
    }

    protected override void OnClosed(EventArgs e)
    {
        ResetAudioPlayback();
        ResetModelPreview();
        ResetSkyboxPreview();
        base.OnClosed(e);
    }
}
