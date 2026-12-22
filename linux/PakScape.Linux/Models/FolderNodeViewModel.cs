using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PakStudio.Core.Nodes;

namespace PakScape.Linux.Models;

public sealed class FolderNodeViewModel : ObservableObject
{
    private string _displayName;
    private bool _isExpanded;

    public FolderNodeViewModel(
        ArchiveFolderNode folder,
        string displayName,
        bool isExpanded = false)
    {
        Folder = folder;
        _displayName = displayName;
        _isExpanded = isExpanded;
    }

    public ArchiveFolderNode Folder { get; }

    public string DisplayName
    {
        get => _displayName;
        internal set => SetProperty(ref _displayName, value);
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public ObservableCollection<FolderNodeViewModel> Children { get; } = [];
}
