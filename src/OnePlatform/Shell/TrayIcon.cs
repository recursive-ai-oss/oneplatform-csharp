using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>An entry of a tray icon's menu.</summary>
public sealed class TrayMenuItem
{
    /// <summary>Text. A literal underscore is escaped for the menu protocol automatically.</summary>
    public string Label { get; init; } = "";

    /// <summary>False greys the item out.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>False hides the item.</summary>
    public bool Visible { get; init; } = true;

    /// <summary>Null for a plain item; true or false shows a checkmark in that state.</summary>
    public bool? Checked { get; init; }

    /// <summary>Themed icon name.</summary>
    public string? IconName { get; init; }

    /// <summary>
    /// A key equivalent such as <c>Ctrl+Shift+S</c>, shown and handled by menus the system draws (the macOS menu bar, where <c>Ctrl</c> means
    /// the Command key). The tray menu protocol on Linux ignores it.
    /// </summary>
    public string? Shortcut { get; init; }

    /// <summary>Called through the connection's dispatcher when the item is clicked.</summary>
    public Action? Click { get; init; }

    /// <summary>Submenu items.</summary>
    public IReadOnlyList<TrayMenuItem> Children { get; init; } = Array.Empty<TrayMenuItem>();

    /// <summary>True for a separator line (the other properties are ignored).</summary>
    public bool IsSeparator { get; init; }

    /// <summary>A separator.</summary>
    public static TrayMenuItem Separator() => new() { IsSeparator = true };
}

/// <summary>Raised for clicks on the tray icon: the screen position the host reports.</summary>
public delegate void TrayClickHandler(int x, int y);

/// <summary>
/// A system tray icon using the StatusNotifierItem protocol with a <c>com.canonical.dbusmenu</c> menu, registered with the desktop's
/// StatusNotifierWatcher. Updates are signalled to the host; if the watcher restarts the item registers again.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const string ItemIface = "org.kde.StatusNotifierItem";
    private const string MenuIface = "com.canonical.dbusmenu";
    private const string ItemPath = "/StatusNotifierItem";
    private const string MenuPath = "/MenuBar";
    private static readonly string[] WatcherNames = { "org.kde.StatusNotifierWatcher", "org.freedesktop.StatusNotifierWatcher" };
    private static readonly string[] ItemProps = { "Category", "Id", "Title", "Status", "IconName", "IconPixmap", "ToolTip", "ItemIsMenu", "Menu" };
    private static readonly string[] MenuProps = { "Version", "TextDirection", "Status", "IconThemePath" };
    private static int _counter;

    private readonly DBusConnection _connection;
    private readonly string _busName;
    private readonly ItemHandler _item;
    private readonly MenuHandler _menu;
    private readonly List<IDisposable> _subs = new();
    private string _watcher = "";

    private TrayIcon(DBusConnection connection, string id)
    {
        _connection = connection;
        _busName = "org.kde.StatusNotifierItem-" + Environment.ProcessId + "-" + Interlocked.Increment(ref _counter);
        _item = new ItemHandler(this, id);
        _menu = new MenuHandler(this);
    }

    /// <summary>Raised when the user primary-clicks the icon.</summary>
    public event TrayClickHandler? Activated;

    /// <summary>Raised when the user middle-clicks the icon.</summary>
    public event TrayClickHandler? SecondaryActivated;

    /// <summary>The watcher service the icon registered with.</summary>
    public string Watcher => _watcher;

    /// <summary>Creates the icon and registers it.</summary>
    /// <param name="connection">Session bus connection.</param>
    /// <param name="id">Stable identifier of the app's tray item.</param>
    /// <param name="title">Title for the host.</param>
    /// <param name="iconName">Themed icon name.</param>
    /// <exception cref="PortalUnavailableException">No StatusNotifierWatcher is on the bus (the desktop has no tray).</exception>
    public static async Task<TrayIcon> CreateAsync(DBusConnection connection, string id, string title, string iconName)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return await FinishAsync(new TrayIcon(connection, id), connection, title, iconName).ConfigureAwait(false);
    }

    private static async Task<TrayIcon> FinishAsync(TrayIcon t, DBusConnection connection, string title, string iconName)
    {
        t._item.Title = title;
        t._item.IconName = iconName;
        connection.Export(ItemPath, t._item);
        connection.Export(MenuPath, t._menu);
        try
        {
            connection.RequestName(t._busName);
            await t.RegisterAsync().ConfigureAwait(false);
            foreach (var w in WatcherNames)
            {
                // A watcher that restarts has forgotten us; registering again puts the icon back.
                t._subs.Add(await connection.SubscribeAsync(
                    new DBusMatchRule { Sender = "org.freedesktop.DBus", Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = w },
                    m =>
                    {
                        if (m.BodySignature == "sss" && m.Body[2].GetString().Length > 0)
                        {
                            _ = t.RegisterAgainAsync();
                        }
                    }).ConfigureAwait(false));
            }
        }
        catch (DBusServiceUnavailableException e)
        {
            t.Dispose();
            throw Portal.Unavailable("Tray icon", e);
        }
        catch
        {
            t.Dispose();
            throw;
        }

        return t;
    }

    /// <summary>Creates the icon with pictures, for an application that has no icon installed in the icon theme, and registers it.</summary>
    /// <param name="connection">Session bus connection.</param>
    /// <param name="id">Stable identifier of the app's tray item.</param>
    /// <param name="title">Title for the host.</param>
    /// <param name="images">The icon's pictures; a single square picture is also published at the smaller standard sizes.</param>
    /// <param name="iconName">A themed icon name for the host to prefer, or null. A host that cannot find a name in the icon theme may draw
    /// nothing instead of falling back to the pictures, so give a name only when the theme has it.</param>
    /// <exception cref="ArgumentException"><paramref name="images"/> is empty.</exception>
    /// <exception cref="PortalUnavailableException">No StatusNotifierWatcher is on the bus (the desktop has no tray).</exception>
    public static async Task<TrayIcon> CreateAsync(DBusConnection connection, string id, string title, IReadOnlyList<IconImage> images, string? iconName = null)
    {
        var pixmaps = ToPixmaps(images);
        var t = await CreateAsync(connection, id, title, iconName ?? "", pixmaps).ConfigureAwait(false);
        return t;
    }

    private static async Task<TrayIcon> CreateAsync(DBusConnection connection, string id, string title, string iconName, List<(int W, int H, byte[] Argb)> pixmaps)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var t = new TrayIcon(connection, id);
        t._item.Pixmaps = pixmaps;
        return await FinishAsync(t, connection, title, iconName).ConfigureAwait(false);
    }

    private static List<(int W, int H, byte[] Argb)> ToPixmaps(IReadOnlyList<IconImage> images)
    {
        var all = new List<(int W, int H, byte[] Argb)>();
        foreach (var image in IconImage.Expand(images))
        {
            all.Add((image.Width, image.Height, image.ToArgbNetworkOrder()));
        }

        return all;
    }

    /// <summary>Replaces the menu and tells the host to re-read it.</summary>
    public void SetMenu(IReadOnlyList<TrayMenuItem> items)
    {
        _menu.Set(items);
        _connection.EmitSignal(MenuPath, MenuIface, "LayoutUpdated", DBusValue.FromUInt32(_menu.Revision), DBusValue.FromInt32(0));
    }

    /// <summary>Changes the themed icon.</summary>
    public void SetIcon(string iconName)
    {
        _item.IconName = iconName;
        _connection.EmitSignal(ItemPath, ItemIface, "NewIcon");
    }

    /// <summary>Changes the icon to pictures (a single square picture is also published at the smaller standard sizes) and, when given, a themed name.</summary>
    /// <param name="images">The icon's pictures.</param>
    /// <param name="iconName">A themed icon name for the host to prefer, or null for none; see <see cref="CreateAsync(DBusConnection, string, string, IReadOnlyList{IconImage}, string?)"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="images"/> is empty.</exception>
    public void SetIcon(IReadOnlyList<IconImage> images, string? iconName = null)
    {
        _item.Pixmaps = ToPixmaps(images);
        _item.IconName = iconName ?? "";
        _connection.EmitSignal(ItemPath, ItemIface, "NewIcon");
    }

    /// <summary>Sets an icon from raw pixels: <paramref name="argb32"/> is width×height pixels, each 4 bytes in A,R,G,B order.</summary>
    /// <exception cref="ArgumentException">The buffer size does not match the dimensions.</exception>
    public void SetPixmap(int width, int height, ReadOnlySpan<byte> argb32)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4 != argb32.Length)
        {
            throw new ArgumentException("Pixmap needs width*height*4 bytes of ARGB32.");
        }

        _item.Pixmaps = [(width, height, argb32.ToArray())];
        _connection.EmitSignal(ItemPath, ItemIface, "NewIcon");
    }

    /// <summary>Sets the tooltip.</summary>
    public void SetToolTip(string title, string text)
    {
        _item.ToolTip = (title, text);
        _connection.EmitSignal(ItemPath, ItemIface, "NewToolTip");
    }

    /// <summary>Sets the status: <c>Active</c>, <c>Passive</c> or <c>NeedsAttention</c>.</summary>
    public void SetStatus(string status)
    {
        _item.Status = status;
        _connection.EmitSignal(ItemPath, ItemIface, "NewStatus", DBusValue.FromString(status));
    }

    /// <summary>Removes the icon.</summary>
    public void Dispose()
    {
        foreach (var s in _subs)
        {
            s.Dispose();
        }

        _subs.Clear();
        _connection.Unexport(ItemPath);
        _connection.Unexport(MenuPath);
        try
        {
            _connection.ReleaseName(_busName);
        }
        catch (DBusException)
        {
        }
    }

    // A watcher can own its name a moment before it answers calls, and the owner-changed signal arrives in that moment; one failed
    // attempt would leave the icon missing until the watcher restarts again, so try a few times.
    private async Task RegisterAgainAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                await RegisterAsync().ConfigureAwait(false);
                return;
            }
            catch (DBusServiceUnavailableException)
            {
                await Task.Delay(200).ConfigureAwait(false);
            }
            catch (DBusException)
            {
                return; // The connection is closing, or the watcher answered with something we cannot fix by asking again.
            }
        }
    }

    private async Task RegisterAsync()
    {
        foreach (var w in WatcherNames)
        {
            try
            {
                await _connection.CallAsync(w, "/StatusNotifierWatcher", w, "RegisterStatusNotifierItem", DBusValue.FromString(_busName)).ConfigureAwait(false);
                _watcher = w;
                return;
            }
            catch (DBusErrorException e) when (e.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner"
                or "org.freedesktop.DBus.Error.UnknownObject" or "org.freedesktop.DBus.Error.UnknownMethod")
            {
            }
        }

        throw new DBusServiceUnavailableException(WatcherNames[0], WatcherNames[0]);
    }

    private sealed class ItemHandler : DBusInterfaceHandler
    {
        private readonly TrayIcon _owner;
        private readonly string _id;

        public ItemHandler(TrayIcon owner, string id) : base(ItemIface)
        {
            _owner = owner;
            _id = id;
        }

        public string Title { get; set; } = "";

        public string IconName { get; set; } = "";

        public string Status { get; set; } = "Active";

        public List<(int W, int H, byte[] Argb)> Pixmaps { get; set; } = [];

        public (string Title, string Text) ToolTip { get; set; } = ("", "");

        public override string IntrospectionXml =>
            "<interface name=\"org.kde.StatusNotifierItem\">"
            + "<property name=\"Category\" type=\"s\" access=\"read\"/><property name=\"Id\" type=\"s\" access=\"read\"/>"
            + "<property name=\"Title\" type=\"s\" access=\"read\"/><property name=\"Status\" type=\"s\" access=\"read\"/>"
            + "<property name=\"IconName\" type=\"s\" access=\"read\"/><property name=\"IconPixmap\" type=\"a(iiay)\" access=\"read\"/>"
            + "<property name=\"ToolTip\" type=\"(sa(iiay)ss)\" access=\"read\"/><property name=\"ItemIsMenu\" type=\"b\" access=\"read\"/>"
            + "<property name=\"Menu\" type=\"o\" access=\"read\"/>"
            + "<method name=\"ContextMenu\"><arg type=\"i\" direction=\"in\"/><arg type=\"i\" direction=\"in\"/></method>"
            + "<method name=\"Activate\"><arg type=\"i\" direction=\"in\"/><arg type=\"i\" direction=\"in\"/></method>"
            + "<method name=\"SecondaryActivate\"><arg type=\"i\" direction=\"in\"/><arg type=\"i\" direction=\"in\"/></method>"
            + "<method name=\"Scroll\"><arg type=\"i\" direction=\"in\"/><arg type=\"s\" direction=\"in\"/></method>"
            + "<signal name=\"NewIcon\"/><signal name=\"NewTitle\"/><signal name=\"NewStatus\"><arg type=\"s\"/></signal><signal name=\"NewToolTip\"/>"
            + "</interface>";

        public override DBusValue[]? HandleMethodCall(DBusMessage message)
        {
            switch (message.Member)
            {
                case "Activate" when message.BodySignature == "ii":
                    _owner.Activated?.Invoke(message.Body[0].GetInt32(), message.Body[1].GetInt32());
                    return Array.Empty<DBusValue>();
                case "SecondaryActivate" when message.BodySignature == "ii":
                    _owner.SecondaryActivated?.Invoke(message.Body[0].GetInt32(), message.Body[1].GetInt32());
                    return Array.Empty<DBusValue>();
                case "ContextMenu" or "Scroll":
                    // The host draws the menu itself from the Menu property; scrolling is not used.
                    return Array.Empty<DBusValue>();
                default:
                    return null;
            }
        }

        public override DBusValue? GetProperty(string name) => name switch
        {
            "Category" => DBusValue.FromString("ApplicationStatus"),
            "Id" => DBusValue.FromString(_id),
            "Title" => DBusValue.FromString(Title),
            "Status" => DBusValue.FromString(Status),
            "IconName" => DBusValue.FromString(IconName),
            "IconPixmap" => PixmapValue(),
            "ToolTip" => DBusValue.FromStruct(DBusValue.FromString(""), DBusValue.FromArray("(iiay)", Array.Empty<DBusValue>()),
                DBusValue.FromString(ToolTip.Title), DBusValue.FromString(ToolTip.Text)),
            "ItemIsMenu" => DBusValue.FromBoolean(false),
            "Menu" => DBusValue.FromObjectPath(MenuPath),
            _ => null,
        };

        public override IReadOnlyDictionary<string, DBusValue> GetAllProperties() =>
            ItemProps
                .ToDictionary(n => n, n => GetProperty(n)!);

        private DBusValue PixmapValue() => DBusValue.FromArray("(iiay)", Pixmaps.Select(p =>
            DBusValue.FromStruct(DBusValue.FromInt32(p.W), DBusValue.FromInt32(p.H), DBusValue.FromBytes(p.Argb))).ToArray());
    }

    private sealed class MenuHandler : DBusInterfaceHandler
    {
        private readonly TrayIcon _owner;
        private readonly object _lock = new();
        private readonly Dictionary<int, Node> _nodes = new();
        private Node _root = new(0, new TrayMenuItem());

        public MenuHandler(TrayIcon owner) : base(MenuIface)
        {
            _owner = owner;
            _ = _owner;
        }

        public uint Revision { get; private set; } = 1;

        public void Set(IReadOnlyList<TrayMenuItem> items)
        {
            lock (_lock)
            {
                _nodes.Clear();
                var next = 1;
                _root = Build(0, new TrayMenuItem { Children = items }, ref next);
                Revision++;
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
                    p.Add(new("toggle-type", DBusValue.FromString("checkmark")));
                    p.Add(new("toggle-state", DBusValue.FromInt32(c ? 1 : 0)));
                }

                if (i.IconName is not null)
                {
                    p.Add(new("icon-name", DBusValue.FromString(i.IconName)));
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

            return DBusValue.FromOptions(names.Length == 0 ? p : p.Where(kv => names.Contains(kv.Key)));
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
}
