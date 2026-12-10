using OnePlatform.Accessibility;

namespace OnePlatform;

/// <summary>What a window system can do with a window's autofill fields. Flags; see <see cref="AutofillCapabilities"/>.</summary>
[Flags]
public enum AutofillSupport : byte
{
    /// <summary>Nothing: the system is told nothing about the fields and offers nothing.</summary>
    None = 0,

    /// <summary>The system is told each field's kind through its own hint vocabulary (<see cref="AutofillCapabilities.Supports"/> says which hints it has words for).</summary>
    Hints = 1,

    /// <summary>The system writes values into fields and the window reports them as <see cref="PlatformEventKind.AutofillFill"/> (Android), or as typed text (iOS).</summary>
    Fill = 2,

    /// <summary>After <see cref="Window.CompleteAutofill"/> the system may offer to save what was entered.</summary>
    Save = 4,

    /// <summary>
    /// Password managers reach the fields through the accessibility tree: a field exposed as a password field takes a value set through the
    /// system's accessibility API (Windows UI Automation, macOS NSAccessibility). The values arrive as <see cref="AccessibleAction.SetValue"/>
    /// on <see cref="Window.Accessibility"/>, not as <see cref="PlatformEventKind.AutofillFill"/>.
    /// </summary>
    Accessibility = 8,
}

/// <summary>What one window can do for autofill, from <see cref="Window.Autofill"/>.</summary>
/// <param name="Support">The ways the system helps.</param>
/// <param name="HintMask">One bit per <see cref="AutofillHint"/> the system has a word for; read it with <see cref="Supports"/>.</param>
/// <param name="Note">Where <see cref="Support"/> is thin, a sentence saying what the system does instead; empty otherwise.</param>
public readonly record struct AutofillCapabilities(AutofillSupport Support, ulong HintMask, string Note)
{
    /// <summary>Nothing is offered and nothing is told.</summary>
    public static AutofillCapabilities None { get; } = new(AutofillSupport.None, 0, "");

    /// <summary>Whether the system understands <paramref name="hint"/>. False for <see cref="AutofillHint.None"/> and for hints with no word in the system's vocabulary.</summary>
    /// <param name="hint">The hint.</param>
    /// <returns>True when the system gets the hint.</returns>
    public bool Supports(AutofillHint hint) => (int)hint < 64 && (HintMask & (1UL << (int)hint)) != 0;

    internal static ulong MaskOf(Func<AutofillHint, bool> has)
    {
        var mask = 0UL;
        foreach (var h in Enum.GetValues<AutofillHint>())
        {
            if (h > AutofillHint.Off && has(h))
            {
                mask |= 1UL << (int)h;
            }
        }

        return mask;
    }
}

/// <summary>
/// A field a window shows that the system may fill. The host describes the focused page's fields with <see cref="Window.SetAutofillFields"/>
/// and the system's answer for each arrives as <see cref="PlatformEventKind.AutofillFill"/>.
/// </summary>
public sealed record AutofillField
{
    /// <summary>The field's id: positive and unique in the window, the same for the same field across updates.</summary>
    public required int Id { get; init; }

    /// <summary>What shape of value the field takes.</summary>
    public AutofillFieldKind Kind { get; init; }

    /// <summary>What the field holds, from the field's <c>autocomplete</c> value (see <see cref="AutofillToken.Parse"/>).</summary>
    public AutofillHint Hint { get; init; }

    /// <summary>Where the field is, in window pixels as the pointer is: the system draws its suggestions next to it.</summary>
    public AccessibleRect Bounds { get; init; }

    /// <summary>The text now in the field. Ignored for a secret field's display; the system gets it only so it can see that it changed. At most 4096 UTF-16 units are passed on.</summary>
    public string? Value { get; init; }

    /// <summary>The field's label, such as "Email". Passed to the system as a hint to the field's meaning. At most 256 UTF-16 units are passed on.</summary>
    public string? Label { get; init; }

    /// <summary>Whether the field hides what is typed in it (a password field). A secret field is sensitive: systems keep it out of logs and screenshots of the structure where they can.</summary>
    public bool IsSecret { get; init; }

    /// <summary>
    /// Whether the field is shown: a field the user cannot see is not offered. The default is true.
    /// </summary>
    public bool IsVisible { get; init; } = true;

    /// <summary>Whether the field is a password of either kind (<see cref="IsSecret"/>, or a current or new password <see cref="Hint"/>).</summary>
    public bool IsPassword => IsSecret || Hint is AutofillHint.CurrentPassword or AutofillHint.NewPassword;
}

/// <summary>Thrown when the fields given to <see cref="Window.SetAutofillFields"/> break its rules; the message names the field.</summary>
public sealed class AutofillFieldException : ArgumentException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What is wrong and the fix.</param>
    public AutofillFieldException(string message)
        : base(message, "fields")
    {
    }
}

/// <summary>The words each system uses for <see cref="AutofillHint"/>, and the encoding of fields for Android's activity. Kept free of native calls so it can be tested anywhere.</summary>
internal static class AutofillMaps
{
    internal const int MaxFields = 500;
    internal const int MaxValueUnits = 4096;
    internal const int MaxLabelUnits = 256;

    /// <summary>
    /// Android's autofill hint for a field name: the <c>View.AUTOFILL_HINT_*</c> strings and the ones of <c>androidx.autofill.HintConstants</c> that the
    /// system's autofill service and password managers read. Null where Android has no word.
    /// </summary>
    internal static string? Android(AutofillHint h) => h switch
    {
        AutofillHint.Username => "username",
        AutofillHint.CurrentPassword => "password",
        AutofillHint.NewPassword => "newPassword",
        AutofillHint.OneTimeCode => "smsOTPCode",
        AutofillHint.Email => "emailAddress",
        AutofillHint.Name => "personName",
        AutofillHint.GivenName => "personGivenName",
        AutofillHint.AdditionalName => "personMiddleName",
        AutofillHint.FamilyName => "personFamilyName",
        AutofillHint.HonorificPrefix => "personNamePrefix",
        AutofillHint.HonorificSuffix => "personNameSuffix",
        AutofillHint.StreetAddress => "postalAddress",
        AutofillHint.AddressLine1 => "streetAddress",
        AutofillHint.AddressLine2 => "extendedAddress",
        AutofillHint.AddressLevel1 => "addressRegion",
        AutofillHint.AddressLevel2 => "addressLocality",
        AutofillHint.AddressLevel3 => "dependentLocality",
        AutofillHint.Country or AutofillHint.CountryName => "addressCountry",
        AutofillHint.PostalCode => "postalCode",
        AutofillHint.CcNumber => "creditCardNumber",
        AutofillHint.CcCsc => "creditCardSecurityCode",
        AutofillHint.CcExp => "creditCardExpirationDate",
        AutofillHint.CcExpMonth => "creditCardExpirationMonth",
        AutofillHint.CcExpYear => "creditCardExpirationYear",
        AutofillHint.Birthday => "birthDateFull",
        AutofillHint.BirthdayDay => "birthDateDay",
        AutofillHint.BirthdayMonth => "birthDateMonth",
        AutofillHint.BirthdayYear => "birthDateYear",
        AutofillHint.Sex => "gender",
        AutofillHint.Tel => "phoneNumber",
        AutofillHint.TelCountryCode => "phoneCountryCode",
        AutofillHint.TelNational => "phoneNational",
        _ => null,
    };

    /// <summary>
    /// The name of Apple's text content type constant for a field name, without its prefix: <c>UITextContentType</c> on iOS and
    /// <c>NSTextContentType</c> on macOS are both followed by this. Null where Apple has no word.
    /// </summary>
    internal static string? Apple(AutofillHint h) => h switch
    {
        AutofillHint.Username => "Username",
        AutofillHint.CurrentPassword => "Password",
        AutofillHint.NewPassword => "NewPassword",
        AutofillHint.OneTimeCode => "OneTimeCode",
        AutofillHint.Email => "EmailAddress",
        AutofillHint.Name => "Name",
        AutofillHint.HonorificPrefix => "NamePrefix",
        AutofillHint.GivenName => "GivenName",
        AutofillHint.AdditionalName => "MiddleName",
        AutofillHint.FamilyName => "FamilyName",
        AutofillHint.HonorificSuffix => "NameSuffix",
        AutofillHint.Nickname => "Nickname",
        AutofillHint.OrganizationTitle => "JobTitle",
        AutofillHint.Organization => "OrganizationName",
        AutofillHint.StreetAddress => "FullStreetAddress",
        AutofillHint.AddressLine1 => "StreetAddressLine1",
        AutofillHint.AddressLine2 => "StreetAddressLine2",
        AutofillHint.AddressLevel1 => "AddressState",
        AutofillHint.AddressLevel2 => "AddressCity",
        AutofillHint.AddressLevel3 => "Sublocality",
        AutofillHint.Country or AutofillHint.CountryName => "CountryName",
        AutofillHint.PostalCode => "PostalCode",
        AutofillHint.CcName => "CreditCardName",
        AutofillHint.CcGivenName => "CreditCardGivenName",
        AutofillHint.CcAdditionalName => "CreditCardMiddleName",
        AutofillHint.CcFamilyName => "CreditCardFamilyName",
        AutofillHint.CcNumber => "CreditCardNumber",
        AutofillHint.CcExp => "CreditCardExpiration",
        AutofillHint.CcExpMonth => "CreditCardExpirationMonth",
        AutofillHint.CcExpYear => "CreditCardExpirationYear",
        AutofillHint.CcCsc => "CreditCardSecurityCode",
        AutofillHint.CcType => "CreditCardType",
        AutofillHint.Birthday => "Birthdate",
        AutofillHint.BirthdayDay => "BirthdateDay",
        AutofillHint.BirthdayMonth => "BirthdateMonth",
        AutofillHint.BirthdayYear => "BirthdateYear",
        AutofillHint.Url => "URL",
        AutofillHint.Tel => "TelephoneNumber",
        _ => null,
    };

    /// <summary>Checks a field list: ids positive and unique, not too many. Throws <see cref="AutofillFieldException"/>.</summary>
    internal static void Validate(IReadOnlyList<AutofillField> fields)
    {
        if (fields.Count > MaxFields)
        {
            throw new AutofillFieldException($"A window takes at most {MaxFields} autofill fields; give the fields of the focused form only.");
        }

        var seen = new HashSet<int>();
        foreach (var f in fields)
        {
            if (f is null)
            {
                throw new AutofillFieldException("An autofill field is null.");
            }

            if (f.Id <= 0)
            {
                throw new AutofillFieldException($"Autofill field id {f.Id} must be positive.");
            }

            if (!seen.Add(f.Id))
            {
                throw new AutofillFieldException($"Autofill field id {f.Id} is used twice; ids must be unique in the window.");
            }

            var b = f.Bounds;
            if (!float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Width) || !float.IsFinite(b.Height) || b.Width < 0 || b.Height < 0)
            {
                throw new AutofillFieldException($"Autofill field {f.Id} has bounds that are not finite or are negative.");
            }
        }
    }

    internal const char FieldSeparator = '\u001e';
    internal const char PartSeparator = '\u001f';

    /// <summary>
    /// One field for the Android activity: id, kind, hint, flags (1 secret, 2 visible), x, y, width, height, value, label, joined by U+001F; fields are
    /// joined by U+001E. Values are cut to their limits and carry no separator characters, so the Java side can split the text without escapes.
    /// </summary>
    internal static string EncodeAndroid(IReadOnlyList<AutofillField> fields)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var f in fields)
        {
            if (sb.Length > 0)
            {
                sb.Append(FieldSeparator);
            }

            var flags = (f.IsPassword ? 1 : 0) | (f.IsVisible ? 2 : 0);
            sb.Append(f.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(PartSeparator)
              .Append(((int)f.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(PartSeparator)
              .Append(Android(f.Hint) ?? "").Append(PartSeparator)
              .Append(flags.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(PartSeparator);
            foreach (var n in new[] { f.Bounds.X, f.Bounds.Y, f.Bounds.Width, f.Bounds.Height })
            {
                sb.Append(((int)Math.Clamp(MathF.Round(n), -1_000_000f, 1_000_000f)).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(PartSeparator);
            }

            sb.Append(Clean(f.Value, MaxValueUnits)).Append(PartSeparator).Append(Clean(f.Label, MaxLabelUnits));
        }

        return sb.ToString();
    }

    private static string Clean(string? s, int max)
    {
        if (string.IsNullOrEmpty(s))
        {
            return "";
        }

        if (s.Length > max)
        {
            // Do not cut a surrogate pair in half.
            var cut = char.IsHighSurrogate(s[max - 1]) ? max - 1 : max;
            s = s[..cut];
        }

        return s.Contains(FieldSeparator) || s.Contains(PartSeparator) ? s.Replace(FieldSeparator, ' ').Replace(PartSeparator, ' ') : s;
    }
}
