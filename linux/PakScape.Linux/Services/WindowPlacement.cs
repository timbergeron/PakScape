using Avalonia;
using Avalonia.Controls;

namespace PakScape.Linux.Services;

/// <summary>
/// Places new windows next to existing ones. Wayland compositors choose window positions
/// themselves and ignore these requests.
/// </summary>
public static class WindowPlacement
{
    /// <summary>
    /// Moves a window that has not been shown yet to a screen position, kept inside the
    /// working area of the screen its neighbour is on.
    /// </summary>
    public static void Place(Window window, Window neighbour, PixelPoint desired)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(neighbour);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = neighbour.Screens.ScreenFromWindow(neighbour) is { } screen
            ? Clamp(desired, PixelSize.FromSize(new Size(window.Width, window.Height), screen.Scaling), screen.WorkingArea)
            : desired;
    }

    /// <summary>Keeps a window's top-left corner visible even when it is larger than the area.</summary>
    public static PixelPoint Clamp(PixelPoint desired, PixelSize size, PixelRect area) => new(
        Math.Max(area.X, Math.Min(desired.X, area.Right - size.Width)),
        Math.Max(area.Y, Math.Min(desired.Y, area.Bottom - size.Height)));

    /// <summary>Brings a window to the front, restoring it first when it is minimized.</summary>
    public static void BringToFront(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }
        window.Activate();
    }
}
