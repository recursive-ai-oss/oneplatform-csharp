namespace OnePlatform.Accessibility;

/// <summary>What the platform side of a window's accessibility does. Implemented once per window system that has an accessibility API.</summary>
internal interface IAccessibilityPlatform : IDisposable
{
    /// <summary>The app set or cleared the provider.</summary>
    void ProviderChanged(IAccessibilityProvider? provider);

    /// <summary>Tells the system about a coalesced batch of changes.</summary>
    void Post(IReadOnlyList<AccessibilityNotification> batch);
}

/// <summary>
/// A window's accessibility: the provider the app attaches and the changes it reports. Reach it through <see cref="Window.Accessibility"/>.
/// </summary>
/// <remarks>
/// The model is pull, not push. Setting <see cref="Provider"/> costs nothing: the platform builds the system's accessibility objects for nodes
/// only when an assistive technology asks about them, and <see cref="IsActive"/> turns true at that first request. Until then the
/// <c>Notify</c> methods do nothing, so an app can call them on every change without cost. Once active, they queue; <see cref="Flush"/>
/// merges the queue and tells the system once, so call it at the end of a batch of changes. No timer or thread runs at idle.
/// All members are for the UI thread, except that nothing here blocks.
/// </remarks>
public sealed class WindowAccessibility
{
    private readonly List<AccessibilityNotification> _queue = [];
    private readonly IAccessibilityPlatform? _platform;
    private IAccessibilityProvider? _provider;

    internal WindowAccessibility(Window window, Func<WindowAccessibility, IAccessibilityPlatform?> createPlatform)
    {
        Window = window;
        _platform = createPlatform(this);
    }

    /// <summary>The window these belong to.</summary>
    public Window Window { get; }

    /// <summary>True where the window system has an accessibility API that OnePlatform bridges (macOS, Windows, iOS, and Android when the app runs in the platform activity). Elsewhere the provider is kept and nothing reads it.</summary>
    public bool IsSupported => _platform is not null;

    /// <summary>The app's provider, or null. Setting it replaces the previous one and resets <see cref="IsActive"/>.</summary>
    public IAccessibilityProvider? Provider
    {
        get => _provider;
        set
        {
            if (ReferenceEquals(_provider, value))
            {
                return;
            }

            _provider = value;
            _queue.Clear();
            IsActive = false;
            _platform?.ProviderChanged(value);
        }
    }

    /// <summary>True once an assistive technology has asked the provider something since it was set. The notify methods only record changes while this is true.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Raised on the UI thread when <see cref="IsActive"/> turns true: the app may start keeping its tree up to date, if it did not before.</summary>
    public event Action? Activated;

    /// <summary>Reports that keyboard focus moved.</summary>
    /// <param name="id">The node that now has focus, or 0.</param>
    public void NotifyFocusChanged(int id) => Queue(new(AccessibilityNotificationKind.FocusChanged, id));

    /// <summary>Reports that nodes were added, removed or reordered under a node.</summary>
    /// <param name="id">The node whose children changed (the root, for changes anywhere).</param>
    public void NotifyStructureChanged(int id) => Queue(new(AccessibilityNotificationKind.StructureChanged, id));

    /// <summary>Reports that a node's name or description changed.</summary>
    /// <param name="id">The node.</param>
    public void NotifyNameChanged(int id) => Queue(new(AccessibilityNotificationKind.NameChanged, id));

    /// <summary>Reports that a node's value, number or text changed.</summary>
    /// <param name="id">The node.</param>
    public void NotifyValueChanged(int id) => Queue(new(AccessibilityNotificationKind.ValueChanged, id));

    /// <summary>Reports that a state flag of a node changed.</summary>
    /// <param name="id">The node.</param>
    public void NotifyStatesChanged(int id) => Queue(new(AccessibilityNotificationKind.StatesChanged, id));

    /// <summary>Reports that the text selection or caret of a text field changed.</summary>
    /// <param name="id">The text field.</param>
    public void NotifySelectionChanged(int id) => Queue(new(AccessibilityNotificationKind.SelectionChanged, id));

    /// <summary>Reports that the content of a live region changed, so assistive technology that follows live regions speaks it.</summary>
    /// <param name="id">The live region (a node whose <see cref="AccessibleNode.Live"/> or role makes it one).</param>
    public void NotifyLiveRegionChanged(int id) => Queue(new(AccessibilityNotificationKind.LiveRegionChanged, id));

    /// <summary>Asks the screen reader to speak a text that belongs to no node, such as "File saved".</summary>
    /// <param name="text">What to say.</param>
    /// <param name="priority">How urgent it is.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public void Announce(string text, AnnouncementPriority priority = AnnouncementPriority.Polite)
    {
        ArgumentNullException.ThrowIfNull(text);
        Queue(new(AccessibilityNotificationKind.Announcement, 0, text, priority));
    }

    /// <summary>Merges the changes reported since the last flush and tells the system. Does nothing when nothing was reported.</summary>
    public void Flush()
    {
        if (_queue.Count == 0)
        {
            return;
        }

        var batch = AccessibilityBatch.Coalesce(_queue, _provider);
        _queue.Clear();
        if (batch.Count > 0 && _platform is not null && _provider is not null)
        {
            _platform.Post(batch);
        }
    }

    /// <summary>Called by the platform on the first request after a provider was set.</summary>
    internal void MarkActive()
    {
        if (IsActive)
        {
            return;
        }

        IsActive = true;
        Activated?.Invoke();
    }

    internal void Detach()
    {
        _provider = null;
        _queue.Clear();
        IsActive = false;
        _platform?.Dispose();
    }

    private void Queue(AccessibilityNotification n)
    {
        if (IsActive && _provider is not null)
        {
            _queue.Add(n);
        }
    }
}
