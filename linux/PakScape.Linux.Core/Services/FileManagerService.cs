using System.ComponentModel;
using System.Diagnostics;

namespace PakScape.Linux.Services;

/// <summary>Shows files in the desktop's file manager.</summary>
public static class FileManagerService
{
    private static readonly TimeSpan RevealTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Opens the folder holding <paramref name="path"/> with the file selected. File managers
    /// without the freedesktop FileManager1 interface just open the folder.
    /// </summary>
    public static async Task RevealAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) && await TryShowItemAsync(fullPath).ConfigureAwait(false))
        {
            return;
        }

        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"'{path}' has no containing folder.");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "xdg-open",
            UseShellExecute = false,
            ArgumentList = { directory },
        }) ?? throw new InvalidOperationException("The desktop file manager could not be started.");
    }

    /// <summary>
    /// The path as a file URI. dbus-send splits array values at commas, which a URI may
    /// legally contain, so those are escaped as well.
    /// </summary>
    public static string ToItemUri(string fullPath) =>
        new Uri(fullPath).AbsoluteUri.Replace(",", "%2C", StringComparison.Ordinal);

    private static async Task<bool> TryShowItemAsync(string fullPath)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "dbus-send",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "--session",
                    "--print-reply",
                    $"--reply-timeout={(int)RevealTimeout.TotalMilliseconds}",
                    "--dest=org.freedesktop.FileManager1",
                    "/org/freedesktop/FileManager1",
                    "org.freedesktop.FileManager1.ShowItems",
                    $"array:string:{ToItemUri(fullPath)}",
                    "string:",
                },
            });
            if (process is null)
            {
                return false;
            }

            using var timeout = new CancellationTokenSource(RevealTimeout + TimeSpan.FromSeconds(1));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
