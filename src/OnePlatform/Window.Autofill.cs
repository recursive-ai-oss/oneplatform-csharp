namespace OnePlatform;

public abstract partial class Window
{
    private IReadOnlyList<AutofillField> _autofillFields = [];

    /// <summary>
    /// What the window system does with autofill for this window: whether it is told what the fields are, whether it fills them, whether it offers to
    /// save, and which <see cref="AutofillHint"/> it has words for. Never a silent no-op: a system that does nothing says <see cref="AutofillSupport.None"/>.
    /// Android (8.0 and later) reports hints, fill and save; iOS hints and fill (the password bar types into the focused field) and, where the system
    /// asks for it, save; macOS hints for the focused field and accessibility; Windows accessibility; Wayland, X11 and the browser none (on Linux the
    /// host's AT-SPI bridge is what a password manager reaches). Any thread.
    /// </summary>
    public virtual AutofillCapabilities Autofill => s_noAutofill;

    private static readonly AutofillCapabilities s_noAutofill = new(AutofillSupport.None, 0, "This window system has no autofill protocol; a password manager reaches the fields only through the accessibility tree the host exposes (AT-SPI on Linux).");

    /// <summary>The fields last given to <see cref="SetAutofillFields"/>; empty when none. Any thread.</summary>
    public IReadOnlyList<AutofillField> AutofillFields => _autofillFields;

    /// <summary>The id of the field with keyboard focus, as last given to <see cref="SetAutofillFields"/>; 0 when none.</summary>
    public int AutofillFocusedId { get; private set; }

    /// <summary>
    /// Tells the system what fields the window shows now, so it can offer saved values next to them. Give the fields of the form the user is in (not
    /// the whole page), each time the set, a value or the focus changes; the call replaces the previous list. An empty list ends the session. Where
    /// <see cref="Autofill"/> says there is no support it only records the list. Call it on the UI thread.
    /// </summary>
    /// <param name="fields">The fields; at most 500, each with a positive, unique id and finite bounds.</param>
    /// <param name="focusedId">The id of the focused field, or 0 when none has focus.</param>
    /// <exception cref="AutofillFieldException">A field breaks the rules above.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="fields"/> is null.</exception>
    public void SetAutofillFields(IReadOnlyList<AutofillField> fields, int focusedId = 0)
    {
        ArgumentNullException.ThrowIfNull(fields);
        AutofillMaps.Validate(fields);
        if (focusedId != 0 && !HasAutofillField(fields, focusedId))
        {
            throw new AutofillFieldException($"Focused autofill field {focusedId} is not in the list.");
        }

        var copy = new AutofillField[fields.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = fields[i];
        }

        _autofillFields = copy;
        AutofillFocusedId = focusedId;
        ApplyAutofill();
    }

    /// <summary>
    /// The user finished the form (pressed Sign in, Submit): the system may now offer to save what was entered, where <see cref="AutofillSupport.Save"/>
    /// is set. The fields stay until the next <see cref="SetAutofillFields"/>. Call it on the UI thread.
    /// </summary>
    public void CompleteAutofill()
    {
        AutofillEnds = (AutofillEnds.Completed + 1, AutofillEnds.Cancelled);
        ApplyAutofillEnd(commit: true);
    }

    /// <summary>The form was dismissed without being used: the system forgets what it saw and does not offer to save. Call it on the UI thread.</summary>
    public void CancelAutofill()
    {
        AutofillEnds = (AutofillEnds.Completed, AutofillEnds.Cancelled + 1);
        ApplyAutofillEnd(commit: false);
    }

    internal static bool HasAutofillField(IReadOnlyList<AutofillField> fields, int id)
    {
        foreach (var f in fields)
        {
            if (f.Id == id)
            {
                return true;
            }
        }

        return false;
    }

    internal (int Completed, int Cancelled) AutofillEnds { get; private set; }

    /// <summary>Passes <see cref="AutofillFields"/> and <see cref="AutofillFocusedId"/> to the window system, where it has an autofill protocol.</summary>
    private protected virtual void ApplyAutofill()
    {
    }

    /// <summary>Tells the window system the form was submitted or dropped.</summary>
    private protected virtual void ApplyAutofillEnd(bool commit)
    {
    }

    /// <summary>Reports a value the system wrote into a field as <see cref="PlatformEventKind.AutofillFill"/>. Any thread.</summary>
    private protected void PostAutofillFill(int fieldId, string text) =>
        App.Post(new PlatformEvent { Kind = PlatformEventKind.AutofillFill, WindowId = Id, FieldId = fieldId, Text = text });
}
