using System.Globalization;
using System.Runtime.InteropServices;
using OnePlatform.Accessibility;

namespace OnePlatform;

/// <summary>
/// The Android side of <see cref="WindowAccessibility"/>: the activity's accessibility view (an <c>AccessibilityNodeProvider</c> over the
/// drawing surface, in <c>OnePlatformActivity.java</c>) asks this class on the main thread for one node at a time and for actions to be
/// done; the answers come from a snapshot of the app's tree built on the app thread. Changes go the other way through the activity's
/// <c>opAxNotify</c>, which sends the matching <c>AccessibilityEvent</c>. Behaviour follows the Android accessibility documentation
/// (<c>AccessibilityNodeInfo</c>, <c>AccessibilityNodeProvider</c>, <c>AccessibilityEvent</c>).
/// </summary>
internal sealed unsafe class AndroidAccessibility : MobileAccessibilityBridge
{
    private const int MaxTextBytes = 64 * 1024;

    private static AndroidAccessibility? s_current;

    private readonly AndroidActivityHost _host;

    public AndroidAccessibility(WindowAccessibility owner, AndroidActivityHost host)
        : base(owner)
    {
        _host = host;
        s_current = this;
    }

    /// <summary>When set, every change handed to the activity is also recorded here (kind, node id, text), for tests.</summary>
    internal List<(int Kind, int NodeId, string? Text)>? Posted { get; set; }

    /// <summary>Whether the activity this app runs in carries the accessibility view (the platform activity does).</summary>
    internal static bool IsAvailable(AndroidActivityHost host) => host.HasActivityHooks;

    protected override void RunOnAppThread(Action work) => _host.RunOnAppThread(work);

    public override void Dispose()
    {
        base.Dispose();
        if (ReferenceEquals(s_current, this))
        {
            s_current = null;
        }
    }

    protected override void PostToSystem(IReadOnlyList<AccessibilityNotification> batch, AccessibilitySnapshot snapshot)
    {
        foreach (var n in batch)
        {
            // 1 focus, 2 structure, 3 node content, 4 text selection, 5 announcement: the kinds the activity's opAxNotify takes.
            var kind = n.Kind switch
            {
                AccessibilityNotificationKind.FocusChanged => 1,
                AccessibilityNotificationKind.StructureChanged => 2,
                AccessibilityNotificationKind.SelectionChanged => 4,
                AccessibilityNotificationKind.Announcement => 5,
                _ => 3,
            };
            var id = kind == 2 && n.NodeId == 0 ? snapshot.RootId : n.NodeId;
            Posted?.Add((kind, id, n.Text));
            _host.NotifyAccessibility(kind, id, n.Text);
        }
    }

    // ---- what the activity's accessibility view asks (main thread) --------------------------------------------------------------------

    internal static nint NodeText(AndroidJni jni, int id)
    {
        var bridge = s_current;
        var snapshot = bridge?.GetSnapshot();
        return snapshot?.Get(id) is { } node ? jni.NewString(MobileAccessibilityMap.EncodeAndroid(snapshot, node)) : 0;
    }

    internal static nint RootText(AndroidJni jni)
    {
        var snapshot = s_current?.GetSnapshot();
        return snapshot is null ? 0 : jni.NewString(snapshot.RootId.ToString(CultureInfo.InvariantCulture) + "," + snapshot.FocusedId.ToString(CultureInfo.InvariantCulture));
    }

    internal static bool Do(AndroidJni jni, int id, int action, nint text, int start, int end)
    {
        var bridge = s_current;
        if (bridge is null || action < 0 || action > (int)AccessibleAction.SetSelection)
        {
            return false;
        }

        var s = jni.GetStringBounded(text, MaxTextBytes, out _);
        var a = (AccessibleAction)action;
        AccessibleActionArgs args;
        if (a == AccessibleAction.SetValue && bridge.Current?.Get(id) is { } node && MobileAccessibilityMap.IsRanged(node))
        {
            // A ranged node takes its number as text from the Java side (ACTION_SET_PROGRESS carries a float).
            args = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? new AccessibleActionArgs(Number: number) : default;
            if (args.Number == 0 && s != "0")
            {
                return false;
            }
        }
        else
        {
            args = new AccessibleActionArgs(Text: s, Start: Math.Max(0, start), End: Math.Max(0, end));
        }

        return bridge.Perform(id, a, args);
    }
}
