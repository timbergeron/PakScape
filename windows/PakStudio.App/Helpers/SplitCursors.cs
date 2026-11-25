using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;

namespace PakStudio.App.Helpers;

/// <summary>
/// WPF only ships the plain double arrow for horizontal resizing. Explorer and the
/// column headers everywhere else use the split bar instead - a pair of rails with an
/// arrow leaning off each side - and that artwork is a cursor resource inside
/// comctl32, the one the Win32 header control itself loads. It is borrowed from there
/// rather than redrawn, and WPF's own SizeWE stands in if it cannot be read.
/// </summary>
public static class SplitCursors
{
    /*
     * The header control's divider cursor. The id is not documented, which is why
     * every failure here falls back rather than throwing: a comctl32 that no longer
     * carries it costs the app the nicer artwork and nothing else.
     */
    private const int DividerCursorResourceId = 106;

    private const string ComCtl32 = "comctl32.dll";
    private const uint ImageCursor = 2;
    private const uint LoadDefaultSize = 0x0000_0040;
    private const uint LoadShared = 0x0000_8000;
    private const uint LoadLibraryAsDatafile = 0x0000_0002;

    private static readonly Lazy<Cursor> LazyVerticalSplit = new(CreateVerticalSplit);

    /// <summary>The split bar shown over a seam that resizes columns.</summary>
    public static Cursor VerticalSplit => LazyVerticalSplit.Value;

    private static Cursor CreateVerticalSplit()
    {
        try
        {
            /*
             * A WPF app has comctl32 loaded already; reading it as a data file is only
             * for the case where it is not, and is enough to get at its resources.
             */
            var module = GetModuleHandle(ComCtl32);
            if (module == IntPtr.Zero)
            {
                module = LoadLibraryEx(ComCtl32, IntPtr.Zero, LoadLibraryAsDatafile);
            }
            if (module == IntPtr.Zero)
            {
                return Cursors.SizeWE;
            }

            var handle = LoadImage(
                module,
                new IntPtr(DividerCursorResourceId),
                ImageCursor,
                0,
                0,
                LoadDefaultSize | LoadShared);
            if (handle == IntPtr.Zero)
            {
                return Cursors.SizeWE;
            }

            // A shared image belongs to the system for the life of the process, so the
            // handle outlives every wrapper we hand out and must not be closed here.
            return CursorInteropHelper.Create(new SafeFileHandle(handle, ownsHandle: false));
        }
        catch (Exception)
        {
            return Cursors.SizeWE;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadImage(
        IntPtr instance,
        IntPtr name,
        uint type,
        int desiredWidth,
        int desiredHeight,
        uint load);
}
