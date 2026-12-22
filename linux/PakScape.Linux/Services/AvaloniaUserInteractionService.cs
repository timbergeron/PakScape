using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PakScape.Linux.Views;
using PakStudio.Core.Documents;

namespace PakScape.Linux.Services;

public sealed class AvaloniaUserInteractionService(Func<Window?> ownerProvider)
    : IUserInteractionService
{
    public async Task ShowAboutAsync()
    {
        var dialog = new AboutWindow();
        await dialog.ShowDialog(Owner);
    }

    public void ShowSettings()
    {
        SettingsWindowService.Show(ownerProvider());
    }

    private static readonly FilePickerFileType AllArchivesType = new("Quake archives")
    {
        Patterns = ["*.pak", "*.pk3", "*.kpf"],
        MimeTypes = ["application/x-quake-pak", "application/x-quake-pk3", "application/x-quake-kpf"],
    };

    private static readonly FilePickerFileType PakArchiveType = new("PAK archives")
    {
        Patterns = ["*.pak"],
        MimeTypes = ["application/x-quake-pak"],
    };

    private static readonly FilePickerFileType Pk3ArchiveType = new("PK3 archives")
    {
        Patterns = ["*.pk3"],
        MimeTypes = ["application/x-quake-pk3"],
    };

    private static readonly FilePickerFileType KpfArchiveType = new("KPF archives")
    {
        Patterns = ["*.kpf"],
        MimeTypes = ["application/x-quake-kpf"],
    };

    public async Task<ImportConflictDecision> ResolveImportConflictAsync(string name, bool isFolder)
    {
        var message = $"An item named '{name}' already exists in this archive folder. " +
            (isFolder ? "Replace removes the existing folder and all its contents. " : "Replace overwrites the existing item. ") +
            "Keep Both adds a renamed copy. Skip leaves this item unchanged. Cancel stops the remaining import.";
        var dialog = new MessageDialogWindow("Replace or Skip Items", message, MessageDialogButtons.ImportConflict);
        var result = await dialog.ShowDialog<MessageDialogResult>(Owner);
        return result switch
        {
            MessageDialogResult.KeepBoth => ImportConflictDecision.KeepBoth,
            MessageDialogResult.Skip => ImportConflictDecision.Skip,
            MessageDialogResult.Replace => ImportConflictDecision.Replace,
            _ => ImportConflictDecision.Cancel,
        };
    }

    public async Task<string?> PickArchiveToOpenAsync()
    {
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Archive",
            AllowMultiple = false,
            FileTypeFilter =
            [
                AllArchivesType,
                PakArchiveType,
                Pk3ArchiveType,
                KpfArchiveType,
                FilePickerFileTypes.All,
            ],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickArchiveSavePathAsync(
        string suggestedFileName,
        string formatId,
        string? existingPath = null)
    {
        var directory = Path.GetDirectoryName(existingPath);
        var startLocation = string.IsNullOrEmpty(directory)
            ? null
            : await Owner.StorageProvider.TryGetFolderFromPathAsync(directory);
        var selectedType = formatId.ToLowerInvariant() switch
        {
            "pk3" => Pk3ArchiveType,
            "kpf" => KpfArchiveType,
            _ => PakArchiveType,
        };
        var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Archive",
            SuggestedStartLocation = startLocation,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = formatId.ToLowerInvariant(),
            FileTypeChoices = [PakArchiveType, Pk3ArchiveType, KpfArchiveType],
            SuggestedFileType = selectedType,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> PickFilesToAddAsync()
    {
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add Files to Archive",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.All],
        });
        return files
            .Select(file => file.TryGetLocalPath())
            .Where(path => path is not null)
            .Cast<string>()
            .ToList();
    }

    public async Task<string?> PickFolderToAddAsync()
    {
        var folders = await Owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Add Folder to Archive",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickExportDirectoryAsync()
    {
        var folders = await Owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose Export Folder",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickImageSavePathAsync(string suggestedFileName, string formatId)
    {
        var extension = formatId.Equals("jpeg", StringComparison.OrdinalIgnoreCase)
            ? "jpg"
            : formatId.ToLowerInvariant();
        var description = extension switch
        {
            "lmp" => "Quake LMP image",
            "jpg" => "JPEG image",
            "png" => "PNG image",
            "tga" => "TGA image",
            _ => "Image",
        };
        var fileType = new FilePickerFileType(description)
        {
            Patterns = [$"*.{extension}"],
        };
        var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Image As",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = extension,
            FileTypeChoices = [fileType],
            SuggestedFileType = fileType,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task ShowInfoAsync(string title, string message)
    {
        var dialog = new MessageDialogWindow(title, message, MessageDialogButtons.Ok);
        _ = await dialog.ShowDialog<MessageDialogResult>(Owner);
    }

    public async Task ShowErrorAsync(string title, string message)
    {
        var dialog = new MessageDialogWindow(title, message, MessageDialogButtons.Ok);
        _ = await dialog.ShowDialog<MessageDialogResult>(Owner);
    }

    public async Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmText = "Continue")
    {
        var dialog = new MessageDialogWindow(
            title,
            message,
            MessageDialogButtons.ConfirmCancel,
            confirmText);
        return await dialog.ShowDialog<MessageDialogResult>(Owner) == MessageDialogResult.Confirm;
    }

    public async Task<SaveChangesDecision> ConfirmSaveChangesAsync(string displayName)
    {
        var dialog = new MessageDialogWindow(
            "Unsaved Changes",
            $"Save changes to '{displayName}' before continuing?",
            MessageDialogButtons.SaveDiscardCancel);
        var result = await dialog.ShowDialog<MessageDialogResult>(Owner);
        return MessageDialogWindow.ToSaveChangesDecision(result);
    }

    private Window Owner => ownerProvider()
        ?? throw new InvalidOperationException("The main window is not available.");
}
