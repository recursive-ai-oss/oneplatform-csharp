using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace OnePlatform.DBus;

/// <summary>
/// One interface of an exported object. Subclasses answer method calls and expose properties; the connection supplies
/// <c>org.freedesktop.DBus.Properties</c>, <c>Introspectable</c> and <c>Peer</c> around them. Everything is explicit code, no reflection.
/// </summary>
public abstract class DBusInterfaceHandler
{
    /// <summary>Creates a handler for the named interface.</summary>
    protected DBusInterfaceHandler(string interfaceName)
    {
        InterfaceName = interfaceName;
    }

    /// <summary>The interface name this handler serves.</summary>
    public string InterfaceName { get; }

    /// <summary>The <c>&lt;interface&gt;</c> element returned by Introspect. The default declares the name only.</summary>
    public virtual string IntrospectionXml => "<interface name=\"" + InterfaceName + "\"/>";

    /// <summary>
    /// Handles a call to this interface. Return the reply body (an empty array for a method with no results), or null when the method does
    /// not exist (the caller then gets <c>UnknownMethod</c>). Throw <see cref="DBusErrorException"/> to send an error reply. Runs on the
    /// connection's dispatcher.
    /// </summary>
    public abstract DBusValue[]? HandleMethodCall(DBusMessage message);

    /// <summary>The current value of a property, or null if there is no such property.</summary>
    public virtual DBusValue? GetProperty(string name) => null;

    /// <summary>All readable properties, for <c>GetAll</c>.</summary>
    public virtual IReadOnlyDictionary<string, DBusValue> GetAllProperties() => new Dictionary<string, DBusValue>();

    /// <summary>Sets a property; returns false if it does not exist or is read-only.</summary>
    public virtual bool SetProperty(string name, DBusValue value) => false;
}

/// <summary>A signal subscription filter, sent to the bus as a match rule and also applied locally (specification, "Match Rules").</summary>
public sealed class DBusMatchRule
{
    /// <summary>Message type to match; default is signals.</summary>
    public DBusMessageType Type { get; init; } = DBusMessageType.Signal;

    /// <summary>Sender bus name. A well-known name is filtered by the bus only; a unique name is also checked locally.</summary>
    public string? Sender { get; init; }

    /// <summary>Interface name.</summary>
    public string? Interface { get; init; }

    /// <summary>Member name.</summary>
    public string? Member { get; init; }

    /// <summary>Exact object path.</summary>
    public string? Path { get; init; }

    /// <summary>Object path or any path below it.</summary>
    public string? PathNamespace { get; init; }

    /// <summary>First string argument of the body.</summary>
    public string? Arg0 { get; init; }

    /// <summary>The rule in the text form AddMatch takes.</summary>
    public override string ToString()
    {
        var sb = new StringBuilder();
        void Add(string key, string? value)
        {
            if (value is null)
            {
                return;
            }

            if (sb.Length > 0)
            {
                sb.Append(',');
            }

            sb.Append(key).Append("='").Append(value.Replace("'", "'\\''", StringComparison.Ordinal)).Append('\'');
        }

        Add("type", Type switch
        {
            DBusMessageType.MethodCall => "method_call",
            DBusMessageType.MethodReturn => "method_return",
            DBusMessageType.Error => "error",
            _ => "signal",
        });
        Add("sender", Sender);
        Add("interface", Interface);
        Add("member", Member);
        Add("path", Path);
        Add("path_namespace", PathNamespace);
        Add("arg0", Arg0);
        return sb.ToString();
    }

    /// <summary>True if the message passes this rule (sender is checked only for unique names).</summary>
    public bool Matches(DBusMessage m)
    {
        if (m.Type != Type || (Interface is not null && m.Interface != Interface) || (Member is not null && m.Member != Member))
        {
            return false;
        }

        if (Sender is { Length: > 0 } s && s[0] == ':' && m.Sender != s)
        {
            return false;
        }

        if (Path is not null && m.Path != Path)
        {
            return false;
        }

        if (PathNamespace is not null && m.Path is { } p
            && !(p == PathNamespace || p.StartsWith(PathNamespace == "/" ? "/" : PathNamespace + "/", StringComparison.Ordinal)))
        {
            return false;
        }

        if (PathNamespace is not null && m.Path is null)
        {
            return false;
        }

        if (Arg0 is not null && !(m.Body.Count > 0 && m.Body[0].Signature is "s" or "o" && m.Body[0].GetString() == Arg0))
        {
            return false;
        }

        return true;
    }
}

/// <summary>Result of asking the bus for a name (specification, <c>RequestName</c>).</summary>
public enum DBusRequestNameResult : uint
{
    /// <summary>This connection now owns the name.</summary>
    PrimaryOwner = 1,

    /// <summary>The name is owned by someone else and this connection is queued for it.</summary>
    InQueue = 2,

    /// <summary>The name is owned by someone else and queueing was not requested.</summary>
    Exists = 3,

    /// <summary>This connection already owned the name.</summary>
    AlreadyOwner = 4,
}

/// <summary>Flags for <c>RequestName</c>.</summary>
[Flags]
public enum DBusRequestNameOptions : uint
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Let another connection take the name by asking with <see cref="ReplaceExisting"/>.</summary>
    AllowReplacement = 1,

    /// <summary>Take the name from a current owner that allows replacement.</summary>
    ReplaceExisting = 2,

    /// <summary>Fail instead of queueing when the name is taken.</summary>
    DoNotQueue = 4,
}
