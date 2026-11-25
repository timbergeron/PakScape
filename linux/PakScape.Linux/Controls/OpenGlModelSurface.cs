using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;

namespace PakScape.Linux.Controls;

/// <summary>Hosts the native model renderer inside Avalonia's current GL context.</summary>
internal sealed class OpenGlModelSurface : OpenGlControlBase
{
    private readonly ModelPreviewControl _owner;

    public OpenGlModelSurface(ModelPreviewControl owner)
    {
        _owner = owner;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
    }

    protected override void OnOpenGlInit(GlInterface gl)
    {
        base.OnOpenGlInit(gl);
        if (!SupportsFixedFunction(GlVersion))
        {
            /* Nothing the native renderer draws exists here, so give up the surface
             * instead of showing an empty viewport. */
            _owner.FallBackFromOpenGl();
            return;
        }
        RequestNextFrameRendering();
    }

    /// <summary>
    /// The native renderer draws with the fixed-function pipeline, which a core
    /// profile removed and an ES context never had.
    /// </summary>
    private static bool SupportsFixedFunction(GlVersion version) =>
        version.Type == GlProfileType.OpenGL &&
        version.Major >= 1 &&
        (version.IsCompatibilityProfile ||
         version.Major < 3 ||
         (version.Major == 3 && version.Minor < 2));

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        _owner.DeinitializeOpenGl();
        base.OnOpenGlDeinit(gl);
    }

    protected override void OnOpenGlRender(GlInterface gl, int framebuffer)
    {
        _owner.RenderOpenGl(gl, framebuffer);
    }
}
