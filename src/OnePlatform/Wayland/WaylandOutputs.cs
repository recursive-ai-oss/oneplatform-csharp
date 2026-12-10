namespace OnePlatform;

// The display list on Wayland: wl_output (position in the compositor's space, physical mode, integer scale, name) refined by xdg-output
// (logical position and size, which is what a program lays windows out in, and shows fractional scaling as logical size < mode size).
// wl_output state is applied on wl_output.done; xdg-output below version 3 has its own done.
internal sealed unsafe partial class WaylandBackend
{
    private WlObject? _xdgOutputManager;
    private readonly List<OutputState> _outputStates = [];

    internal sealed class OutputState
    {
        public uint GlobalName;
        public WlObject Output = null!;
        public WlObject? Xdg;
        public int Scale = 1;
        public string? Name, Description;
        public int GeoX, GeoY, ModeWidth, ModeHeight;
        public int? LogicalX, LogicalY, LogicalWidth, LogicalHeight;
        // Values received since the last done; applied together so a reader never sees half of a change.
        public int PGeoX, PGeoY, PModeWidth, PModeHeight, PScale = 1;
        public int? PLogicalX, PLogicalY, PLogicalWidth, PLogicalHeight;
        public string? PName, PDescription;
        public bool HadDone;
    }

    private void OutputAdded(uint globalName, WlObject output)
    {
        var state = new OutputState { GlobalName = globalName, Output = output };
        _outputStates.Add(state);
        AttachXdgOutput(state);
    }

    private void OutputManagerArrived()
    {
        foreach (var state in _outputStates)
        {
            AttachXdgOutput(state);
        }
    }

    private void AttachXdgOutput(OutputState state)
    {
        if (_xdgOutputManager is not { } manager || state.Xdg is not null)
        {
            return;
        }

        var xdg = manager.Create(ZxdgOutputManagerV1.Request.GetXdgOutput, ZxdgOutputV1.Info, manager.Version, [0, WlObject.Arg(state.Output)]);
        state.Xdg = xdg;
        xdg.Handler = (sender, op, a) =>
        {
            switch (op)
            {
                case ZxdgOutputV1.Event.LogicalPosition:
                    state.PLogicalX = a.Int(0);
                    state.PLogicalY = a.Int(1);
                    break;
                case ZxdgOutputV1.Event.LogicalSize:
                    state.PLogicalWidth = a.Int(0);
                    state.PLogicalHeight = a.Int(1);
                    break;
                case ZxdgOutputV1.Event.Name:
                    state.PName = a.String(0);
                    break;
                case ZxdgOutputV1.Event.Description:
                    state.PDescription = a.String(0);
                    break;
                case ZxdgOutputV1.Event.Done when sender.Version < 3:
                    CommitOutput(state);
                    break;
            }
        };
    }

    // Called from the wl_output handler for every event of an output.
    private void OutputEvent(nint outputProxy, int opcode, WlArgs a)
    {
        var state = _outputStates.Find(s => s.Output.Proxy == outputProxy);
        if (state is null)
        {
            return;
        }

        switch (opcode)
        {
            case WlOutput.Event.Geometry:
                state.PGeoX = a.Int(0);
                state.PGeoY = a.Int(1);
                break;
            case WlOutput.Event.Mode:
                // Only the current mode counts; a compositor may also list the others.
                if ((a.Uint(0) & WlOutput.ModeEnum.Current) != 0)
                {
                    state.PModeWidth = a.Int(1);
                    state.PModeHeight = a.Int(2);
                }

                break;
            case WlOutput.Event.Scale:
                state.PScale = Math.Max(1, a.Int(0));
                break;
            case WlOutput.Event.Name:
                state.PName = a.String(0);
                break;
            case WlOutput.Event.Description:
                state.PDescription ??= a.String(0);
                break;
            case WlOutput.Event.Done:
                CommitOutput(state);
                break;
        }
    }

    private void CommitOutput(OutputState s)
    {
        s.GeoX = s.PGeoX;
        s.GeoY = s.PGeoY;
        s.ModeWidth = s.PModeWidth;
        s.ModeHeight = s.PModeHeight;
        s.Scale = s.PScale;
        s.LogicalX = s.PLogicalX;
        s.LogicalY = s.PLogicalY;
        s.LogicalWidth = s.PLogicalWidth;
        s.LogicalHeight = s.PLogicalHeight;
        s.Name = s.PName;
        s.Description = s.PDescription;
        s.HadDone = true;
        App.Post(new PlatformEvent { Kind = PlatformEventKind.DisplaysChanged });
    }

    private void OutputRemoved(uint globalName)
    {
        var i = _outputStates.FindIndex(s => s.GlobalName == globalName);
        if (i < 0)
        {
            return;
        }

        var s = _outputStates[i];
        _outputStates.RemoveAt(i);
        _outputs.Remove(s.Output);
        _outputScales.Remove(s.Output.Proxy);
        s.Xdg?.Destroy(ZxdgOutputV1.Request.Destroy);
        s.Output.Destroy(WlOutput.Request.Release);
        App.Post(new PlatformEvent { Kind = PlatformEventKind.DisplaysChanged });
    }

    public override IReadOnlyList<PlatformDisplay> Displays()
    {
        var list = new List<PlatformDisplay>(_outputStates.Count);
        foreach (var s in _outputStates)
        {
            if (s.HadDone && Describe(s, list.Count) is { } d)
            {
                list.Add(d);
            }
        }

        return list;
    }

    // Logical geometry from xdg-output when the compositor offers it. Otherwise wl_output's: its position is in the compositor's space,
    // and its size is the mode divided by the integer scale, which is what a client sees.
    internal static PlatformDisplay? Describe(OutputState s, int index)
    {
        int x, y, w, h;
        if (s.LogicalWidth is { } lw && s.LogicalHeight is { } lh && lw > 0 && lh > 0)
        {
            x = s.LogicalX ?? s.GeoX;
            y = s.LogicalY ?? s.GeoY;
            w = lw;
            h = lh;
        }
        else if (s.ModeWidth > 0 && s.ModeHeight > 0)
        {
            var scale = Math.Max(1, s.Scale);
            x = s.GeoX;
            y = s.GeoY;
            w = Math.Max(1, s.ModeWidth / scale);
            h = Math.Max(1, s.ModeHeight / scale);
        }
        else
        {
            return null;
        }

        // The factor between device pixels and logical units: the mode over the logical size shows fractional scaling (a 3840 wide mode
        // shown as 2560 logical is 1.5). A rotated output swaps the mode's axes, so the larger over the larger is compared. Without a
        // mode, wl_output's integer scale is all there is.
        float factor = Math.Max(1, s.Scale);
        if (s.ModeWidth > 0 && s.ModeHeight > 0 && s.LogicalWidth is > 0 && s.LogicalHeight is > 0)
        {
            var mode = Math.Max(s.ModeWidth, s.ModeHeight);
            var logical = Math.Max(w, h);
            factor = Math.Clamp((float)Math.Round(mode / (double)logical, 2), 0.25f, 16f);
        }

        var name = !string.IsNullOrEmpty(s.Name) ? s.Name : !string.IsNullOrEmpty(s.Description) ? s.Description : "Display " + (index + 1);
        return new PlatformDisplay(name, new ScreenRect(x, y, w, h), null, factor, index == 0);
    }
}
