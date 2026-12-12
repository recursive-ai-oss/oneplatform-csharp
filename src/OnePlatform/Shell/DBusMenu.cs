using System.Linq;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// The server side of the <c>com.canonical.dbusmenu</c> interface: a tree of <see cref="TrayMenuItem"/> that a menu host (a tray, or a desktop's
/// global menu) reads with <c>GetLayout</c> and activates with <c>Event</c>. Item ids are positions in a depth-first walk, so a menu that keeps its
/// shape keeps its ids, which lets a change of a label or a check mark go out as a property update instead of a new layout.
/// </summary>
internal sealed class DBusMenu : DBusInterfaceHandler
{
    internal const string InterfaceId = "com.canonical.dbusmenu";
    private static readonly string[] MenuProps = { "Version", "TextDirection", "Status", "IconThemePath" };

    private readonly object _lock = new();
    private readonly Dictionary<int, Node> _nodes = new();
    private Node _root = new(0, new TrayMenuItem());

    public DBusMenu()
        : base(InterfaceId)
    {
    }

    /// <summary>The layout revision the host sees; it goes up whenever the shape of the menu changes.</summary>
    public uint Revision { get; private set; } = 1;

    /// <summary>Replaces the menu; the caller says so to the host with <see cref="EmitLayoutUpdated"/>.</summary>
    public void Set(IReadOnlyList<TrayMenuItem> items)
    {
        lock (_lock)
        {
            Install(items);
        }
    }

    /// <summary>Tells the host to read the whole layout again.</summary>
    public void EmitLayoutUpdated(DBusConnection connection, string path) =>
        connection.EmitSignal(path, InterfaceId, "LayoutUpdated", DBusValue.FromUInt32(Revision), DBusValue.FromInt32(0));

    /// <summary>
    /// Replaces the menu and tells the host the smallest thing that is true: <c>ItemsPropertiesUpdated</c> for the items that changed when the
    /// menu kept its shape, <c>LayoutUpdated</c> when items came or went.
    /// </summary>
    public void Replace(DBusConnection connection, string path, IReadOnlyList<TrayMenuItem> items)
    {
        DBusValue? updated = null;
        DBusValue? removed = null;
        lock (_lock)
        {
            var old = _root;
            var oldProps = new Dictionary<int, List<KeyValuePair<string, DBusValue>>>();
            var sameShape = SameShape(old, items);
            if (sameShape)
            {
                foreach (var (id, node) in _nodes)
                {
                    oldProps[id] = PropList(node);
                }
            }

            Install(items);
            if (sameShape)
            {
                var upd = new List<DBusValue>();
                var rem = new List<DBusValue>();
                foreach (var (id, node) in _nodes.OrderBy(kv => kv.Key))
                {
                    if (id == 0)
                    {
                        continue;
                    }

                    var now = PropList(node);
                    var before = oldProps[id];
                    var changed = now.Where(kv => !before.Exists(b => b.Key == kv.Key && DBusValue.DeepEquals(b.Value, kv.Value))).ToList();
                    var gone = before.Where(b => !now.Exists(kv => kv.Key == b.Key)).Select(b => b.Key).ToList();
                    if (changed.Count > 0)
                    {
                        upd.Add(DBusValue.FromStruct(DBusValue.FromInt32(id), DBusValue.FromOptions(changed)));
                    }

                    if (gone.Count > 0)
                    {
                        rem.Add(DBusValue.FromStruct(DBusValue.FromInt32(id), DBusValue.FromStrings(gone)));
                    }
                }

                if (upd.Count == 0 && rem.Count == 0)
                {
                    return;
                }

                updated = DBusValue.FromArray("(ia{sv})", upd);
                removed = DBusValue.FromArray("(ias)", rem);
            }
        }

        if (updated is not null && removed is not null)
        {
            connection.EmitSignal(path, InterfaceId, "ItemsPropertiesUpdated", updated, removed);
        }
        else
        {
            EmitLayoutUpdated(connection, path);
        }
    }

    /// <summary>The item with this id, or null.</summary>
    public TrayMenuItem? ItemFor(int id)
    {
        lock (_lock)
        {
            return _nodes.TryGetValue(id, out var n) ? n.Item : null;
        }
    }

    public override string IntrospectionXml =>
        "<interface name=\"com.canonical.dbusmenu\">"
        + "<method name=\"GetLayout\"><arg type=\"i\" direction=\"in\"/><arg type=\"i\" direction=\"in\"/><arg type=\"as\" direction=\"in\"/><arg type=\"u\" direction=\"out\"/><arg type=\"(ia{sv}av)\" direction=\"out\"/></method>"
        + "<method name=\"GetGroupProperties\"><arg type=\"ai\" direction=\"in\"/><arg type=\"as\" direction=\"in\"/><arg type=\"a(ia{sv})\" direction=\"out\"/></method>"
        + "<method name=\"GetProperty\"><arg type=\"i\" direction=\"in\"/><arg type=\"s\" direction=\"in\"/><arg type=\"v\" direction=\"out\"/></method>"
        + "<method name=\"Event\"><arg type=\"i\" direction=\"in\"/><arg type=\"s\" direction=\"in\"/><arg type=\"v\" direction=\"in\"/><arg type=\"u\" direction=\"in\"/></method>"
        + "<method name=\"EventGroup\"><arg type=\"a(isvu)\" direction=\"in\"/><arg type=\"ai\" direction=\"out\"/></method>"
        + "<method name=\"AboutToShow\"><arg type=\"i\" direction=\"in\"/><arg type=\"b\" direction=\"out\"/></method>"
        + "<method name=\"AboutToShowGroup\"><arg type=\"ai\" direction=\"in\"/><arg type=\"ai\" direction=\"out\"/><arg type=\"ai\" direction=\"out\"/></method>"
        + "<property name=\"Version\" type=\"u\" access=\"read\"/><property name=\"TextDirection\" type=\"s\" access=\"read\"/>"
        + "<property name=\"Status\" type=\"s\" access=\"read\"/><property name=\"IconThemePath\" type=\"as\" access=\"read\"/>"
        + "<signal name=\"LayoutUpdated\"><arg type=\"u\"/><arg type=\"i\"/></signal>"
        + "<signal name=\"ItemsPropertiesUpdated\"><arg type=\"a(ia{sv})\"/><arg type=\"a(ias)\"/></signal>"
        + "</interface>";

    public override DBusValue? GetProperty(string name) => name switch
    {
        "Version" => DBusValue.FromUInt32(3),
        "TextDirection" => DBusValue.FromString("ltr"),
        "Status" => DBusValue.FromString("normal"),
        "IconThemePath" => DBusValue.FromStrings(Array.Empty<string>()),
        _ => null,
    };

    public override IReadOnlyDictionary<string, DBusValue> GetAllProperties() =>
        MenuProps.ToDictionary(n => n, n => GetProperty(n)!);

    public override DBusValue[]? HandleMethodCall(DBusMessage message)
    {
        var b = message.Body;
        switch (message.Member)
        {
            case "GetLayout" when message.BodySignature == "iias":
                lock (_lock)
                {
                    var node = Find(b[0].GetInt32());
                    return new[] { DBusValue.FromUInt32(Revision), Layout(node, b[1].GetInt32(), b[2].GetStrings()) };
                }

            case "GetGroupProperties" when message.BodySignature == "aias":
                lock (_lock)
                {
                    var ids = b[0].Items.Select(i => i.GetInt32()).ToArray();
                    var names = b[1].GetStrings();
                    var nodes = (ids.Length == 0 ? _nodes.Keys.Append(0).Order().ToArray() : ids)
                        .Select(id => _nodes.TryGetValue(id, out var n) ? n : id == 0 ? _root : null).Where(n => n is not null);
                    return new[] { DBusValue.FromArray("(ia{sv})", nodes.Select(n => DBusValue.FromStruct(DBusValue.FromInt32(n!.Id), Props(n, names)))) };
                }

            case "GetProperty" when message.BodySignature == "is":
                lock (_lock)
                {
                    var n = Find(b[0].GetInt32());
                    var props = Props(n, new[] { b[1].GetString() }).GetOptions();
                    return new[] { DBusValue.FromVariant(props.TryGetValue(b[1].GetString(), out var v) ? v
                        : throw new DBusErrorException("org.freedesktop.DBus.Error.InvalidArgs", "No property " + b[1].GetString())) };
                }

            case "Event" when message.BodySignature == "isvu":
                Fire(b[0].GetInt32(), b[1].GetString());
                return Array.Empty<DBusValue>();
            case "EventGroup" when message.BodySignature == "a(isvu)":
                var missing = new List<DBusValue>();
                foreach (var e in b[0].Items)
                {
                    if (!Fire(e.Items[0].GetInt32(), e.Items[1].GetString()))
                    {
                        missing.Add(e.Items[0]);
                    }
                }

                return new[] { DBusValue.FromArray("i", missing) };
            case "AboutToShow" when message.BodySignature == "i":
                return new[] { DBusValue.FromBoolean(false) };
            case "AboutToShowGroup" when message.BodySignature == "ai":
                return new[] { DBusValue.FromArray("i", Array.Empty<DBusValue>()), DBusValue.FromArray("i", Array.Empty<DBusValue>()) };
            default:
                return null;
        }
    }

    private void Install(IReadOnlyList<TrayMenuItem> items)
    {
        _nodes.Clear();
        var next = 1;
        _root = Build(0, new TrayMenuItem { Children = items }, ref next);
        Revision++;
    }

    private static bool SameShape(Node old, IReadOnlyList<TrayMenuItem> items) => SameShape(old.Children, items);

    private static bool SameShape(List<Node> old, IReadOnlyList<TrayMenuItem> items)
    {
        if (old.Count != items.Count)
        {
            return false;
        }

        for (var i = 0; i < old.Count; i++)
        {
            if (old[i].Item.IsSeparator != items[i].IsSeparator || !SameShape(old[i].Children, items[i].Children))
            {
                return false;
            }
        }

        return true;
    }

    private Node Find(int id) =>
        id == 0 ? _root : _nodes.TryGetValue(id, out var n) ? n : throw new DBusErrorException("org.freedesktop.DBus.Error.InvalidArgs", "No menu item " + id);

    private bool Fire(int id, string eventId)
    {
        Node? n;
        lock (_lock)
        {
            _nodes.TryGetValue(id, out n);
        }

        if (n is null)
        {
            return false;
        }

        if (eventId == "clicked" && n.Item is { Enabled: true, IsSeparator: false })
        {
            n.Item.Click?.Invoke();
        }

        return true;
    }

    private Node Build(int id, TrayMenuItem item, ref int next)
    {
        var node = new Node(id, item);
        _nodes[id] = node;
        foreach (var c in item.Children)
        {
            node.Children.Add(Build(next++, c, ref next));
        }

        return node;
    }

    private static DBusValue Layout(Node n, int depth, string[] names) =>
        DBusValue.FromStruct(
            DBusValue.FromInt32(n.Id),
            Props(n, names),
            DBusValue.FromArray("v", depth == 0 ? Array.Empty<DBusValue>() : n.Children.Select(c => DBusValue.FromVariant(Layout(c, depth < 0 ? -1 : depth - 1, names)))));

    private static DBusValue Props(Node n, string[] names)
    {
        var p = PropList(n);
        return DBusValue.FromOptions(names.Length == 0 ? p : p.Where(kv => names.Contains(kv.Key)));
    }

    private static List<KeyValuePair<string, DBusValue>> PropList(Node n)
    {
        var i = n.Item;
        var p = new List<KeyValuePair<string, DBusValue>>();
        if (n.Id == 0)
        {
            p.Add(new("children-display", DBusValue.FromString("submenu")));
        }
        else if (i.IsSeparator)
        {
            p.Add(new("type", DBusValue.FromString("separator")));
        }
        else
        {
            p.Add(new("label", DBusValue.FromString(i.Label.Replace("_", "__", StringComparison.Ordinal))));
            p.Add(new("enabled", DBusValue.FromBoolean(i.Enabled)));
            if (i.Checked is { } c)
            {
                p.Add(new("toggle-type", DBusValue.FromString(i.Radio ? "radio" : "checkmark")));
                p.Add(new("toggle-state", DBusValue.FromInt32(c ? 1 : 0)));
            }

            if (i.IconName is not null)
            {
                p.Add(new("icon-name", DBusValue.FromString(i.IconName)));
            }

            if (ShortcutKeys(i.Shortcut) is { } keys)
            {
                p.Add(new("shortcut", DBusValue.FromArray("as", new[] { DBusValue.FromStrings(keys) })));
            }

            if (i.Children.Count > 0)
            {
                p.Add(new("children-display", DBusValue.FromString("submenu")));
            }
        }

        if (n.Id != 0 && !i.Visible)
        {
            p.Add(new("visible", DBusValue.FromBoolean(false)));
        }

        return p;
    }

    /// <summary>
    /// Turns <c>Ctrl+Shift+S</c> into the words the menu protocol's <c>shortcut</c> property uses (<c>Control</c>, <c>Shift</c>, <c>Alt</c>,
    /// <c>Super</c>, then the key). Null for text that has no key.
    /// </summary>
    internal static string[]? ShortcutKeys(string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut))
        {
            return null;
        }

        var parts = shortcut.Split('+', StringSplitOptions.TrimEntries);
        var keys = new List<string>();
        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                continue;
            }

            keys.Add(part.ToLowerInvariant() switch
            {
                "ctrl" or "control" or "cmd" or "command" or "maccmd" => "Control",
                "shift" => "Shift",
                "alt" or "option" => "Alt",
                "meta" or "super" or "win" or "windows" => "Super",
                _ => part.Length == 1 ? part.ToUpperInvariant() : part,
            });
        }

        return keys.Count == 0 || keys[^1] is "Control" or "Shift" or "Alt" or "Super" ? null : keys.ToArray();
    }

    private sealed class Node
    {
        public Node(int id, TrayMenuItem item)
        {
            Id = id;
            Item = item;
        }

        public int Id { get; }

        public TrayMenuItem Item { get; }

        public List<Node> Children { get; } = new();
    }
}
