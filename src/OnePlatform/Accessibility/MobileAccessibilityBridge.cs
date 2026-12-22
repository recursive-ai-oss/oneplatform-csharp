namespace OnePlatform.Accessibility;

/// <summary>
/// A picture of a window's accessibility tree at one moment, built on the app thread and read on the system's thread. The mobile systems
/// ask about elements on the UI thread (UIKit's main thread, Android's main looper) while the provider belongs to the app thread, so
/// the answers come from a copy instead of a call across threads. Immutable once built.
/// </summary>
internal sealed class AccessibilitySnapshot
{
    /// <summary>The most nodes one snapshot holds; a provider that keeps going past it is cut off.</summary>
    internal const int MaxNodes = 20_000;

    internal AccessibilitySnapshot(int rootId, int focusedId, Dictionary<int, AccessibleNode> nodes, List<int> order)
    {
        RootId = rootId;
        FocusedId = focusedId;
        Nodes = nodes;
        Order = order;
    }

    /// <summary>The root's id.</summary>
    public int RootId { get; }

    /// <summary>The focused node's id, or 0.</summary>
    public int FocusedId { get; }

    /// <summary>Every node reached from the root.</summary>
    public IReadOnlyDictionary<int, AccessibleNode> Nodes { get; }

    /// <summary>The ids in reading order: each node before its children.</summary>
    public IReadOnlyList<int> Order { get; }

    /// <summary>Walks a provider's tree from its root. App thread. A node the provider no longer knows, or one seen twice, is skipped.</summary>
    public static AccessibilitySnapshot Build(IAccessibilityProvider provider)
    {
        var nodes = new Dictionary<int, AccessibleNode>();
        var order = new List<int>();
        var root = provider.RootId;
        var stack = new Stack<int>();
        stack.Push(root);
        while (stack.Count > 0 && order.Count < MaxNodes)
        {
            var id = stack.Pop();
            if (id <= 0 || nodes.ContainsKey(id) || provider.GetNode(id) is not { } node)
            {
                continue;
            }

            nodes[id] = node;
            order.Add(id);
            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }

        return new AccessibilitySnapshot(root, provider.FocusedId, nodes, order);
    }

    /// <summary>A node, or null when the snapshot has none with that id.</summary>
    public AccessibleNode? Get(int id) => Nodes.GetValueOrDefault(id);
}

/// <summary>
/// The part of a mobile accessibility bridge that does not depend on the system: it keeps an <see cref="AccessibilitySnapshot"/> for the
/// UI thread and moves provider calls (rebuilding the snapshot, carrying out an action) to the app thread. The iOS and Android bridges
/// derive from it and add the system's objects. The provider is touched only on the app thread, and only after a system client has asked.
/// </summary>
internal abstract class MobileAccessibilityBridge : IAccessibilityPlatform
{
    /// <summary>How long the UI thread waits for the app thread before it answers from what it has (or nothing). The app's loop wakes at once for it.</summary>
    internal const int WaitMilliseconds = 1500;

    /// <summary>The node id that stands for the app's view itself, which holds the tree (Android's <c>View.NO_ID</c>).</summary>
    internal const int HostNodeId = -1;

    private readonly WindowAccessibility _owner;
    private volatile AccessibilitySnapshot? _snapshot;
    private volatile bool _disposed;

    protected MobileAccessibilityBridge(WindowAccessibility owner) => _owner = owner;

    /// <summary>The window accessibility object these serve.</summary>
    protected WindowAccessibility Owner => _owner;

    /// <summary><see cref="WaitMilliseconds"/>, except where a test sets how long the caller waits.</summary>
    internal int Wait { get; set; } = WaitMilliseconds;

    /// <summary>The latest snapshot, or null before the first one was built or after the provider changed.</summary>
    internal AccessibilitySnapshot? Current => _snapshot;

    /// <summary>Runs <paramref name="work"/> on the app thread, in its event loop, and wakes the loop. Any thread; does not wait.</summary>
    protected abstract void RunOnAppThread(Action work);

    /// <summary>Tells the system what changed. App thread; the snapshot is already current. The implementation moves to the UI thread itself.</summary>
    protected abstract void PostToSystem(IReadOnlyList<AccessibilityNotification> batch, AccessibilitySnapshot snapshot);

    /// <summary>The provider was replaced or cleared. Any thread of the app side.</summary>
    protected virtual void OnProviderChanged(IAccessibilityProvider? provider)
    {
    }

    public void ProviderChanged(IAccessibilityProvider? provider)
    {
        _snapshot = null;
        OnProviderChanged(provider);
    }

    public void Post(IReadOnlyList<AccessibilityNotification> batch)
    {
        if (_disposed)
        {
            return;
        }

        if (Rebuild() is { } snapshot)
        {
            PostToSystem(batch, snapshot);
        }
    }

    public virtual void Dispose()
    {
        _disposed = true;
        _snapshot = null;
    }

    /// <summary>Rebuilds the snapshot from the provider. App thread. The first one marks the window's accessibility active.</summary>
    internal AccessibilitySnapshot? Rebuild()
    {
        var provider = _owner.Provider;
        if (_disposed || provider is null)
        {
            _snapshot = null;
            return null;
        }

        var snapshot = AccessibilitySnapshot.Build(provider);
        _snapshot = snapshot;
        if (!_owner.IsActive)
        {
            // The app may fill its tree in when it learns a client is here, so look again after it had the chance.
            _owner.MarkActive();
            if (_owner.Provider is { } again)
            {
                snapshot = AccessibilitySnapshot.Build(again);
                _snapshot = snapshot;
            }
        }

        return snapshot;
    }

    /// <summary>The snapshot for a UI-thread caller: the current one, or one the app thread builds now (waiting a bounded time). Null when there is no provider or the app thread does not answer.</summary>
    internal AccessibilitySnapshot? GetSnapshot()
    {
        if (_snapshot is { } current)
        {
            return current;
        }

        if (_disposed || _owner.Provider is null)
        {
            return null;
        }

        // The first build can take longer than the caller waits. The system was then told the window is empty, and nothing would make it
        // ask again while the screen stays as it is.
        return CallOnApp(Rebuild, late: snapshot =>
        {
            if (snapshot is not null)
            {
                PostToSystem([new(AccessibilityNotificationKind.StructureChanged, HostNodeId)], snapshot);
            }
        });
    }

    /// <summary>Carries out a system client's action on the app thread and returns whether the provider did it. UI thread.</summary>
    internal bool Perform(int id, AccessibleAction action, AccessibleActionArgs args) =>
        CallOnApp(() => _owner.Provider is { } p && p.GetNode(id) is { } node && MobileAccessibilityMap.Offers(node, action) && p.Perform(id, action, args));

    /// <summary>
    /// Carries out the custom action an element's list names (see <see cref="MobileAccessibilityMap.IosCustomActions"/>): the provider is asked
    /// for the action with the arguments the list gives it. UI thread. False when the node has no such action or the provider declines.
    /// </summary>
    internal bool PerformCustom(int id, string name)
    {
        if (Current?.Get(id) is not { } node || !MobileAccessibilityMap.IosCustomActions(node).Exists(a => a.Name == name))
        {
            return false;
        }

        return CallOnApp(() =>
        {
            // Asked again on the app thread: the node may have changed since the snapshot, and its text is what a selection spans.
            if (_owner.Provider is not { } p || p.GetNode(id) is not { } fresh)
            {
                return false;
            }

            foreach (var a in MobileAccessibilityMap.IosCustomActions(fresh))
            {
                if (a.Name == name)
                {
                    return p.Perform(id, a.Action, a.Args);
                }
            }

            return false;
        });
    }

    /// <summary>
    /// Runs a function on the app thread and waits for its result, up to <see cref="WaitMilliseconds"/>. Returns the default when it did not
    /// finish in time; <paramref name="late"/> then gets the result on the app thread, once there is one.
    /// </summary>
    internal T? CallOnApp<T>(Func<T> function, Action<T?>? late = null)
    {
        // Not disposed: after a timeout the queued work still finishes and sets it, and an unused event holds no handle.
        var done = new ManualResetEventSlim();
        T? result = default;
        // Set once, by whichever comes first: the app thread finishing (Finished) or the caller giving up (GaveUp).
        const int Finished = 1, GaveUp = 2;
        var outcome = 0;
        RunOnAppThread(() =>
        {
            try
            {
                result = function();
                if (Interlocked.CompareExchange(ref outcome, Finished, 0) == GaveUp)
                {
                    late?.Invoke(result);
                }
            }
            catch (Exception ex)
            {
                // A throwing provider must not take the app thread down; the client sees "no answer".
                Console.Error.WriteLine("oneplatform: accessibility provider failed: " + ex.Message);
            }
            finally
            {
                done.Set();
            }
        });
        return done.Wait(Wait) || Interlocked.CompareExchange(ref outcome, GaveUp, 0) == Finished ? result : default;
    }
}
