namespace OnePlatform.Cocoa;

internal sealed unsafe partial class CocoaWindow
{
    private static nint s_dockProgress, s_dockBar;

    /// <inheritdoc />
    public override bool CanShowTaskbarStatus => true;

    // The dock tile belongs to the application (NSApplication.dockTile), so the last window to set it wins. The badge is the tile's own
    // label; progress needs a content view, so an image view with the app icon holds a bar drawn by an NSProgressIndicator.
    private protected override void ApplyTaskbarStatus(TaskbarStatus status)
    {
        var app = ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication");
        var tile = ObjC.Send(app, "dockTile");
        if (tile == 0)
        {
            throw new OnePlatform.Shell.ShellUnavailableException("Taskbar status", "the application has no dock tile");
        }

        Msg.Void(tile, ObjC.Sel("setBadgeLabel:"), status.BadgeCount > 0 ? ObjC.NSString(status.BadgeCount.ToString(System.Globalization.CultureInfo.InvariantCulture)) : 0);
        if (status.State == TaskbarProgressState.None)
        {
            if (s_dockProgress != 0)
            {
                Msg.Void(tile, ObjC.Sel("setContentView:"), (nint)0);
                ObjC.Release(ref s_dockProgress);
                ObjC.Release(ref s_dockBar);
            }
        }
        else
        {
            if (s_dockProgress == 0)
            {
                const double Edge = 128;
                var icon = ObjC.Send(app, "applicationIconImage");
                var holder = Msg.Obj(ObjC.Send(ObjC.Class("NSImageView"), "alloc"), ObjC.Sel("initWithFrame:"), new CGRect { Size = new CGSize { Width = Edge, Height = Edge } });
                Msg.Void(holder, ObjC.Sel("setImage:"), icon);
                var bar = Msg.Obj(ObjC.Send(ObjC.Class("NSProgressIndicator"), "alloc"), ObjC.Sel("initWithFrame:"),
                    new CGRect { Origin = new CGPoint { X = 8, Y = 6 }, Size = new CGSize { Width = Edge - 16, Height = 14 } });
                Msg.Void(bar, ObjC.Sel("setStyle:"), (nuint)0); // NSProgressIndicatorStyleBar
                Msg.Void(bar, ObjC.Sel("setMinValue:"), 0.0);
                Msg.Void(bar, ObjC.Sel("setMaxValue:"), 1.0);
                Msg.Void(holder, ObjC.Sel("addSubview:"), bar);
                Msg.Void(tile, ObjC.Sel("setContentView:"), holder);
                s_dockProgress = holder;
                s_dockBar = bar; // kept: the image view has subviews of its own, so the bar is not found by position
            }

            var indicator = s_dockBar;
            var indeterminate = status.State == TaskbarProgressState.Indeterminate;
            Msg.Void(indicator, ObjC.Sel("setIndeterminate:"), (byte)(indeterminate ? 1 : 0));
            Msg.Void(indicator, ObjC.Sel("setDoubleValue:"), status.Fraction);
            if (indeterminate)
            {
                Msg.Void(indicator, ObjC.Sel("startAnimation:"), (nint)0);
            }
        }

        Msg.Void(tile, ObjC.Sel("display"));
    }
}
