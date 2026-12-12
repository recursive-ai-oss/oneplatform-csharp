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

    /// <summary>
    /// How many children a node has. Platform bridges ask this, and <see cref="GetChildId"/> and <see cref="GetIndexInParent"/>, instead of
    /// reading <see cref="AccessibleNode.Children"/>, so a table of a hundred thousand rows is walked one row at a time and no list of its rows
    /// is ever made. The default reads the node; a provider that can answer without building the node (and its child list) should override it.
    /// </summary>
    /// <param name="id">A node id.</param>
    /// <returns>The number of children, or 0 when the node has none or is gone.</returns>
    int GetChildCount(int id) => GetNode(id)?.Children.Count ?? 0;

    /// <summary>The id of a node's child at an index, in reading order. See <see cref="GetChildCount"/>.</summary>
    /// <param name="id">The parent's id.</param>
    /// <param name="index">The child's position, from 0.</param>
    /// <returns>The child's id, or 0 when the parent is gone or <paramref name="index"/> is outside 0 to <see cref="GetChildCount"/> minus one.</returns>
    int GetChildId(int id, int index) => GetNode(id) is { } n && (uint)index < (uint)n.Children.Count ? n.Children[index] : 0;

    /// <summary>The position of a node among its parent's children, so a bridge can step to its next or previous sibling in constant time. See <see cref="GetChildCount"/>.</summary>
    /// <param name="id">The node's id.</param>
    /// <returns>The index, from 0, or -1 for the root, a node that is gone, or one its parent does not list. The default searches the parent's children; override it where that is slow.</returns>
    int GetIndexInParent(int id)
    {
        if (id == RootId || GetNode(id) is not { } n || GetNode(n.ParentId) is not { } parent)
        {
            return -1;
        }

        for (var i = 0; i < parent.Children.Count; i++)
        {
            if (parent.Children[i] == id)
            {
                return i;
            }
        }

        return -1;
    }
}
