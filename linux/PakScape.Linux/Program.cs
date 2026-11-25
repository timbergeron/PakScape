using Avalonia;
using Avalonia.OpenGL;

namespace PakScape.Linux;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions
            {
                /*
                 * The native model renderer draws with fixed-function OpenGL, the way
                 * the Windows build asks OpenTK for a 2.1 context. Avalonia otherwise
                 * asks for core and ES contexts only, where those calls do nothing, so
                 * a compatibility profile is tried first and Avalonia's own list is
                 * kept behind it: on a driver without one the window still renders and
                 * the model preview falls back to its software renderer.
                 */
                GlProfiles =
                [
                    new GlVersion(GlProfileType.OpenGL, 3, 2, isCompatibilityProfile: true),
                    new GlVersion(GlProfileType.OpenGL, 2, 1),
                    new GlVersion(GlProfileType.OpenGL, 4, 0),
                    new GlVersion(GlProfileType.OpenGL, 3, 2),
                    new GlVersion(GlProfileType.OpenGL, 3, 0),
                    new GlVersion(GlProfileType.OpenGLES, 3, 2),
                    new GlVersion(GlProfileType.OpenGLES, 3, 0),
                    new GlVersion(GlProfileType.OpenGLES, 2, 0),
                ],
            })
            .WithInterFont()
            .LogToTrace();
    }
}
