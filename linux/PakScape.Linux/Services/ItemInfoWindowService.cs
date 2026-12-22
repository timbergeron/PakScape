using Avalonia;
using Avalonia.Controls;
using PakScape.Linux.Views;
using PakStudio.Core.Nodes;

namespace PakScape.Linux.Services;

/// <summary>Tracks the Get Info windows an archive window has open, one per item.</summary>
public sealed class ItemInfoWindowService(Window owner)
{
    public const int MaximumWindows = 32;
    private const int CascadeOffset = 26;
    private const int CascadeLength = 10;
    private const int OwnerGap = 12;
    private const int FallbackLeft = 50;
    private const int TopOffset = 36;

    private readonly Dictionary<ArchiveNode, ItemInfoWindow> _windows =
        new(ReferenceEqualityComparer.Instance);
    private int _cascadeIndex;

    public int OpenCount => _windows.Count;

    public void Show(ArchiveNode node, string archiveName)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_windows.TryGetValue(node, out var existing))
        {
            WindowPlacement.BringToFront(existing);
            return;
        }

        var window = new ItemInfoWindow(node, archiveName);
        window.Closed += (_, _) => _windows.Remove(node);
        _windows[node] = window;
        WindowPlacement.Place(window, owner, NextPosition(window));
        window.Show(owner);
    }

    public void CloseAll()
    {
        foreach (var window in _windows.Values.ToList())
        {
            window.Close();
        }
    }

    /// <summary>Closes windows describing items that are no longer in the archive.</summary>
    public void CloseMissingFrom(ArchiveFolderNode? root)
    {
        foreach (var (node, window) in _windows.ToList())
        {
            if (root is null || !IsInside(node, root))
            {
                window.Close();
            }
        }
    }

    private static bool IsInside(ArchiveNode node, ArchiveFolderNode root)
    {
        // A removed node can keep a stale parent, so each step checks the parent still lists it.
        ArchiveNode current = node;
        while (!ReferenceEquals(current, root))
        {
            if (current.Parent is not { } parent ||
                !parent.Children.Any(child => ReferenceEquals(child, current)))
            {
                return false;
            }
            current = parent;
        }
        return true;
    }

    /// <summary>Beside the archive window when there is room, otherwise over it.</summary>
    private PixelPoint NextPosition(ItemInfoWindow window)
    {
        var cascade = _cascadeIndex++ % CascadeLength * CascadeOffset;
        var scaling = owner.DesktopScaling;
        int Scale(double value) => (int)Math.Round(value * scaling);

        var left = owner.Position.X + Scale(owner.Bounds.Width + OwnerGap);
        if (owner.Screens.ScreenFromWindow(owner) is { } screen &&
            left + Scale(window.Width) > screen.WorkingArea.Right)
        {
            left = owner.Position.X + Scale(FallbackLeft);
        }
        return new PixelPoint(left + Scale(cascade), owner.Position.Y + Scale(TopOffset + cascade));
    }
}
