namespace OnePlatform.Accessibility;

/// <summary>
/// What an app gives a window so assistive technologies can read and operate it: a tree of <see cref="AccessibleNode"/>s, pulled on demand.
/// Nothing calls the provider until a system service asks, and nothing calls it at idle.
/// </summary>
/// <remarks>
/// Every member is called on the UI thread, the one that pumps the window's events, and must not block. The provider owns the tree: it
/// answers from its current state, so it needs no copy of it. When the tree changes, tell the window through
/// <see cref="WindowAccessibility"/>; the provider itself is never told what the system has seen.
/// </remarks>
public interface IAccessibilityProvider
{
    /// <summary>The id of the root node: the content of the window. Its parent is 0.</summary>
    int RootId { get; }

    /// <summary>Describes a node.</summary>
    /// <param name="id">A node id, as given by <see cref="RootId"/>, <see cref="AccessibleNode.Children"/> or an earlier call.</param>
    /// <returns>The node, or null when there is no node with that id any more.</returns>
    AccessibleNode? GetNode(int id);

    /// <summary>The id of the node that has keyboard focus in this window, or 0 when none has.</summary>
    int FocusedId { get; }

    /// <summary>Finds the deepest node at a point.</summary>
    /// <param name="x">Pixels from the left edge of the client area.</param>
    /// <param name="y">Pixels from the top edge of the client area.</param>
    /// <returns>The node's id, or 0 when no node is there.</returns>
    int HitTest(float x, float y);

    /// <summary>Carries out an action an assistive technology asked for.</summary>
    /// <param name="id">The node.</param>
    /// <param name="action">What to do. Only actions in the node's <see cref="AccessibleNode.Actions"/> are asked for.</param>
    /// <param name="args">The action's arguments.</param>
    /// <returns>True when it was done.</returns>
    bool Perform(int id, AccessibleAction action, in AccessibleActionArgs args);
}
