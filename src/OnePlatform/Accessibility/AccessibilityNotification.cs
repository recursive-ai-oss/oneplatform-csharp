namespace OnePlatform.Accessibility;

/// <summary>What changed, as an app tells a window's <see cref="WindowAccessibility"/>.</summary>
public enum AccessibilityNotificationKind
{
    /// <summary>Keyboard focus moved to <see cref="AccessibilityNotification.NodeId"/> (0 when it left the window's nodes).</summary>
    FocusChanged,

    /// <summary>Nodes were added to, removed from or reordered under <see cref="AccessibilityNotification.NodeId"/>.</summary>
    StructureChanged,

    /// <summary>The name or description of the node changed.</summary>
    NameChanged,

    /// <summary>The value, number or text of the node changed.</summary>
    ValueChanged,

    /// <summary>A state flag of the node changed (checked, selected, expanded, enabled).</summary>
    StatesChanged,

    /// <summary>The text selection or caret of the text field changed.</summary>
    SelectionChanged,

    /// <summary>Text to speak that belongs to no node.</summary>
    Announcement,

    /// <summary>The content of a live region (<see cref="AccessibleNode.Live"/>) changed: its text, or what it holds.</summary>
    LiveRegionChanged,
}

/// <summary>How urgently an announcement is spoken.</summary>
public enum AnnouncementPriority
{
    /// <summary>When the screen reader is idle.</summary>
    Polite,

    /// <summary>At once, interrupting what is being spoken.</summary>
    Assertive,
}

/// <summary>One change reported to the platform.</summary>
/// <param name="Kind">What changed.</param>
/// <param name="NodeId">The node it concerns; 0 for an announcement.</param>
/// <param name="Text">For an announcement, the text to speak.</param>
/// <param name="Priority">For an announcement, how urgent it is.</param>
public readonly record struct AccessibilityNotification(AccessibilityNotificationKind Kind, int NodeId, string? Text = null, AnnouncementPriority Priority = AnnouncementPriority.Polite);

/// <summary>Merges the changes an app reported since the last flush into what the platform needs to hear.</summary>
internal static class AccessibilityBatch
{
    private const int MaxDepth = 512;

    /// <summary>
    /// Drops what a later or broader change makes redundant, and orders the rest: structure, name, value, states, selection, focus,
    /// announcements. A repeated notification is sent once. Name, value, states and selection changes of a node under one whose structure
    /// changed are dropped, because a client re-reads that whole subtree. Only the last focus change is kept. Announcements all stay, in order.
    /// </summary>
    /// <param name="queue">The changes in the order they were reported.</param>
    /// <param name="provider">Gives the parents of nodes, to find which changes a structure change covers. May be null.</param>
    public static List<AccessibilityNotification> Coalesce(IReadOnlyList<AccessibilityNotification> queue, IAccessibilityProvider? provider)
    {
        var structure = new HashSet<int>();
        foreach (var n in queue)
        {
            if (n.Kind == AccessibilityNotificationKind.StructureChanged)
            {
                structure.Add(n.NodeId);
            }
        }

        var result = new List<AccessibilityNotification>();
        var seen = new HashSet<(AccessibilityNotificationKind, int)>();
        foreach (var kind in new[]
        {
            AccessibilityNotificationKind.StructureChanged,
            AccessibilityNotificationKind.NameChanged,
            AccessibilityNotificationKind.ValueChanged,
            AccessibilityNotificationKind.StatesChanged,
            AccessibilityNotificationKind.SelectionChanged,
            AccessibilityNotificationKind.LiveRegionChanged,
        })
        {
            foreach (var n in queue)
            {
                if (n.Kind != kind || !seen.Add((kind, n.NodeId)))
                {
                    continue;
                }

                // A live region's change is news even when its parent's children changed: that is how it got its new content.
                if (kind != AccessibilityNotificationKind.LiveRegionChanged && HasAncestorIn(n.NodeId, structure, provider))
                {
                    continue;
                }

                result.Add(n);
            }
        }

        for (var i = queue.Count - 1; i >= 0; i--)
        {
            if (queue[i].Kind == AccessibilityNotificationKind.FocusChanged)
            {
                result.Add(queue[i]);
                break;
            }
        }

        foreach (var n in queue)
        {
            if (n.Kind == AccessibilityNotificationKind.Announcement)
            {
                result.Add(n);
            }
        }

        return result;
    }

    // A proper ancestor, found through the provider; a node the provider no longer knows has none.
    private static bool HasAncestorIn(int id, HashSet<int> set, IAccessibilityProvider? provider)
    {
        if (provider is null || set.Count == 0)
        {
            return false;
        }

        var current = id;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var parent = provider.GetNode(current)?.ParentId ?? 0;
            if (parent == 0)
            {
                return false;
            }

            if (set.Contains(parent))
            {
                return true;
            }

            current = parent;
        }

        return false;
    }
}
