using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Headless;

namespace PakScape.Linux.Tests;

/// <summary>
/// Runs UI tests on one shared thread. Avalonia can only be set up once per process and
/// belongs to the thread that did it, while xunit may start each test on a different one.
/// </summary>
internal static class HeadlessUi
{
    private static readonly BlockingCollection<Action> Work = [];
    private static readonly Lazy<Thread> UiThread = new(Start);

    public static void Run(Action test)
    {
        _ = UiThread.Value;
        using var done = new ManualResetEventSlim();
        ExceptionDispatchInfo? failure = null;
        Work.Add(() =>
        {
            try
            {
                test();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                done.Set();
            }
        });
        done.Wait();
        failure?.Throw();
    }

    private static Thread Start()
    {
        Work.Add(() => AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions())
            .SetupWithoutStarting());
        var thread = new Thread(() =>
        {
            foreach (var action in Work.GetConsumingEnumerable())
            {
                action();
            }
        })
        {
            IsBackground = true,
            Name = "Headless UI",
        };
        thread.Start();
        return thread;
    }
}
