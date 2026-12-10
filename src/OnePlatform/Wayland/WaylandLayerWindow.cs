using System.Text;

namespace OnePlatform;

/// <summary>
/// A keep-on-top window on Wayland: a wl_surface given the wlr-layer-shell role. Anchors, margins, exclusive zone and keyboard
/// interactivity come from <see cref="OverlayOptions"/>; the compositor answers with the size it wants.
/// </summary>
internal sealed unsafe class WaylandLayerWindow : WaylandSurfaceWindow
{
    private readonly WlObject _layer;
    private readonly int _requestedWidth, _requestedHeight;

    // zwlr_layer_surface_v1.set_size: a size of 0 on an axis whose two opposite edges are anchored asks the compositor to stretch the
    // surface along that axis (X11 overlays do the same by hand).
    private readonly bool _stretchWidth, _stretchHeight;

    public WaylandLayerWindow(WaylandBackend backend, PlatformApp app, int id, WindowOptions o)
        : base(backend, app, id, o.Width, o.Height, o.Title, o.SoftwareSurface)
    {
        IsTransparent = o.Transparent;
        Role = WindowRole.Overlay;
        var overlay = o.Overlay!;
        var shell = backend.LayerShell!;
        _requestedWidth = o.Width;
        _requestedHeight = o.Height;
        var ns = Encoding.UTF8.GetBytes(overlay.Namespace + "\0");
        fixed (byte* n = ns)
        {
            _layer = shell.Create(
                ZwlrLayerShellV1.Request.GetLayerSurface,
                ZwlrLayerSurfaceV1.Info,
                shell.Version,
                [0, WlObject.Arg(Surface), 0, overlay.Layer == OverlayLayer.Top ? ZwlrLayerShellV1.LayerEnum.Top : ZwlrLayerShellV1.LayerEnum.Overlay, (ulong)n]);
        }

        _layer.Handler = OnLayer;
        _stretchWidth = overlay.Anchors.HasFlag(OverlayAnchors.Left) && overlay.Anchors.HasFlag(OverlayAnchors.Right);
        _stretchHeight = overlay.Anchors.HasFlag(OverlayAnchors.Top) && overlay.Anchors.HasFlag(OverlayAnchors.Bottom);
        _layer.Send(ZwlrLayerSurfaceV1.Request.SetSize, [WlObject.Arg(_stretchWidth ? 0 : o.Width), WlObject.Arg(_stretchHeight ? 0 : o.Height)]);
        var anchor = (overlay.Anchors.HasFlag(OverlayAnchors.Top) ? ZwlrLayerSurfaceV1.AnchorEnum.Top : 0u)
            | (overlay.Anchors.HasFlag(OverlayAnchors.Bottom) ? ZwlrLayerSurfaceV1.AnchorEnum.Bottom : 0u)
            | (overlay.Anchors.HasFlag(OverlayAnchors.Left) ? ZwlrLayerSurfaceV1.AnchorEnum.Left : 0u)
            | (overlay.Anchors.HasFlag(OverlayAnchors.Right) ? ZwlrLayerSurfaceV1.AnchorEnum.Right : 0u);
        _layer.Send(ZwlrLayerSurfaceV1.Request.SetAnchor, [anchor]);
        _layer.Send(ZwlrLayerSurfaceV1.Request.SetExclusiveZone, [WlObject.Arg(overlay.ExclusiveZone)]);
        _layer.Send(
            ZwlrLayerSurfaceV1.Request.SetMargin,
            [WlObject.Arg(overlay.MarginTop), WlObject.Arg(overlay.MarginRight), WlObject.Arg(overlay.MarginBottom), WlObject.Arg(overlay.MarginLeft)]);

        // on_demand exists from version 4 of the protocol; an older compositor gets no keyboard rather than a protocol error.
        var keyboard = overlay.Keyboard switch
        {
            OverlayKeyboard.Exclusive => ZwlrLayerSurfaceV1.KeyboardInteractivityEnum.Exclusive,
            OverlayKeyboard.OnDemand when _layer.Version >= 4 => ZwlrLayerSurfaceV1.KeyboardInteractivityEnum.OnDemand,
            _ => ZwlrLayerSurfaceV1.KeyboardInteractivityEnum.None,
        };
        _layer.Send(ZwlrLayerSurfaceV1.Request.SetKeyboardInteractivity, [keyboard]);
        if (overlay.ClickThrough)
        {
            // An empty input region (wl_surface.set_input_region): the surface takes no pointer or touch input, so the compositor
            // delivers it to the surface below. The region is applied with the next commit.
            var region = backend.Compositor.Create(WlCompositor.Request.CreateRegion, WlRegion.Info, backend.Compositor.Version, [0]);
            Surface.Send(WlSurface.Request.SetInputRegion, [WlObject.Arg(region)]);
            region.Destroy(WlRegion.Request.Destroy);
            ClickThrough = true;
        }
        InitNormalRect(0, 0, o.Width, o.Height);
    }

    internal WlObject Layer => _layer;

    public override void SetTitle(string title) => Title = title;

    public override void RequestSize(int width, int height)
    {
        LogicalWidth = Math.Max(1, (int)Math.Round(width / Scale));
        LogicalHeight = Math.Max(1, (int)Math.Round(height / Scale));
        _layer.Send(ZwlrLayerSurfaceV1.Request.SetSize, [WlObject.Arg(_stretchWidth ? 0 : LogicalWidth), WlObject.Arg(_stretchHeight ? 0 : LogicalHeight)]);
        ApplySize(Math.Max(1, width), Math.Max(1, height));
        Present();

        // The size is double-buffered state; a window drawn by a GPU swapchain would otherwise apply it only at its next frame.
        Surface.Send(WlSurface.Request.Commit);
    }

    // Overlays are never fullscreen, minimized or maximized: the layer decides how they are shown.
    public override void SetFullscreen(bool fullscreen)
    {
    }

    public override void Minimize()
    {
    }

    private protected override void DestroyNative()
    {
        DestroySurface();
        _layer.Destroy(ZwlrLayerSurfaceV1.Request.Destroy);
        DestroySurfaceObject();
    }

    private void OnLayer(WlObject sender, int opcode, WlArgs a)
    {
        switch (opcode)
        {
            case ZwlrLayerSurfaceV1.Event.Configure:
                sender.Send(ZwlrLayerSurfaceV1.Request.AckConfigure, [a.Uint(0)]);

                // Zero means "your choice": keep what was asked for.
                var w = a.Int(1) > 0 ? a.Int(1) : _requestedWidth;
                var h = a.Int(2) > 0 ? a.Int(2) : _requestedHeight;
                LogicalWidth = w;
                LogicalHeight = h;
                ApplySize(Math.Max(1, (int)Math.Round(w * Scale)), Math.Max(1, (int)Math.Round(h * Scale)));
                Configured = true;
                Present();
                break;
            case ZwlrLayerSurfaceV1.Event.Closed:
                App.Post(new PlatformEvent { Kind = PlatformEventKind.WindowCloseRequested, WindowId = Id });
                break;
        }
    }
}
