namespace OnePlatform;

/// <summary>
/// What a text field holds, as the system's autofill and password managers understand it: the field names of the HTML autofill
/// specification (<c>autocomplete</c>, HTML section 4.10.18.7.1). Parse the attribute with <see cref="AutofillToken.Parse"/>.
/// </summary>
public enum AutofillHint : byte
{
    /// <summary>No hint: the system is not told what the field is.</summary>
    None,

    /// <summary><c>autocomplete="off"</c>: the field must not be filled or offered for saving.</summary>
    Off,

    /// <summary><c>username</c>: the name of an account.</summary>
    Username,

    /// <summary><c>current-password</c>: the password of an existing account.</summary>
    CurrentPassword,

    /// <summary><c>new-password</c>: a password being chosen.</summary>
    NewPassword,

    /// <summary><c>one-time-code</c>: a code sent to the user to confirm a sign-in.</summary>
    OneTimeCode,

    /// <summary><c>email</c>.</summary>
    Email,

    /// <summary><c>name</c>: a full name.</summary>
    Name,

    /// <summary><c>honorific-prefix</c>.</summary>
    HonorificPrefix,

    /// <summary><c>given-name</c>.</summary>
    GivenName,

    /// <summary><c>additional-name</c>: a middle name.</summary>
    AdditionalName,

    /// <summary><c>family-name</c>.</summary>
    FamilyName,

    /// <summary><c>honorific-suffix</c>.</summary>
    HonorificSuffix,

    /// <summary><c>nickname</c>.</summary>
    Nickname,

    /// <summary><c>organization-title</c>: a job title.</summary>
    OrganizationTitle,

    /// <summary><c>organization</c>.</summary>
    Organization,

    /// <summary><c>street-address</c>: the whole street address.</summary>
    StreetAddress,

    /// <summary><c>address-line1</c>.</summary>
    AddressLine1,

    /// <summary><c>address-line2</c>.</summary>
    AddressLine2,

    /// <summary><c>address-line3</c>.</summary>
    AddressLine3,

    /// <summary><c>address-level1</c>: a state or province.</summary>
    AddressLevel1,

    /// <summary><c>address-level2</c>: a city.</summary>
    AddressLevel2,

    /// <summary><c>address-level3</c>: a district.</summary>
    AddressLevel3,

    /// <summary><c>address-level4</c>: the smallest administrative level.</summary>
    AddressLevel4,

    /// <summary><c>country</c>: a country code.</summary>
    Country,

    /// <summary><c>country-name</c>.</summary>
    CountryName,

    /// <summary><c>postal-code</c>.</summary>
    PostalCode,

    /// <summary><c>cc-name</c>: the name on a payment card.</summary>
    CcName,

    /// <summary><c>cc-given-name</c>.</summary>
    CcGivenName,

    /// <summary><c>cc-additional-name</c>.</summary>
    CcAdditionalName,

    /// <summary><c>cc-family-name</c>.</summary>
    CcFamilyName,

    /// <summary><c>cc-number</c>.</summary>
    CcNumber,

    /// <summary><c>cc-exp</c>: the expiry as month and year.</summary>
    CcExp,

    /// <summary><c>cc-exp-month</c>.</summary>
    CcExpMonth,

    /// <summary><c>cc-exp-year</c>.</summary>
    CcExpYear,

    /// <summary><c>cc-csc</c>: the security code.</summary>
    CcCsc,

    /// <summary><c>cc-type</c>: the card scheme.</summary>
    CcType,

    /// <summary><c>transaction-currency</c>.</summary>
    TransactionCurrency,

    /// <summary><c>transaction-amount</c>.</summary>
    TransactionAmount,

    /// <summary><c>language</c>.</summary>
    Language,

    /// <summary><c>bday</c>: a birth date.</summary>
    Birthday,

    /// <summary><c>bday-day</c>.</summary>
    BirthdayDay,

    /// <summary><c>bday-month</c>.</summary>
    BirthdayMonth,

    /// <summary><c>bday-year</c>.</summary>
    BirthdayYear,

    /// <summary><c>sex</c>.</summary>
    Sex,

    /// <summary><c>url</c>.</summary>
    Url,

    /// <summary><c>photo</c>.</summary>
    Photo,

    /// <summary><c>tel</c>: a whole phone number with country code.</summary>
    Tel,

    /// <summary><c>tel-country-code</c>.</summary>
    TelCountryCode,

    /// <summary><c>tel-national</c>.</summary>
    TelNational,

    /// <summary><c>tel-area-code</c>.</summary>
    TelAreaCode,

    /// <summary><c>tel-local</c>.</summary>
    TelLocal,

    /// <summary><c>tel-extension</c>.</summary>
    TelExtension,

    /// <summary><c>impp</c>: an instant messaging address.</summary>
    Impp,
}

/// <summary>The kind of a field the system may fill, which decides the value shape the system writes.</summary>
public enum AutofillFieldKind : byte
{
    /// <summary>A text field (also a password field: see <see cref="AutofillField.IsSecret"/>).</summary>
    Text,

    /// <summary>A check box or switch; fills are <c>"true"</c> or <c>"false"</c>.</summary>
    Toggle,

    /// <summary>A list, such as a drop-down for a country; fills are the text of the chosen item.</summary>
    List,

    /// <summary>A date or time; fills are the text the field would accept when typed.</summary>
    Date,
}

/// <summary>Which contact group a <c>tel</c>, <c>email</c> or <c>impp</c> field belongs to, from the HTML autofill detail tokens.</summary>
public enum AutofillContact : byte
{
    /// <summary>Not stated.</summary>
    None,

    /// <summary><c>home</c>.</summary>
    Home,

    /// <summary><c>work</c>.</summary>
    Work,

    /// <summary><c>mobile</c>.</summary>
    Mobile,

    /// <summary><c>fax</c>.</summary>
    Fax,

    /// <summary><c>pager</c>.</summary>
    Pager,
}

/// <summary>Whose address a field is, from the HTML autofill detail tokens <c>shipping</c> and <c>billing</c>.</summary>
public enum AutofillAddressGroup : byte
{
    /// <summary>Not stated.</summary>
    None,

    /// <summary><c>shipping</c>.</summary>
    Shipping,

    /// <summary><c>billing</c>.</summary>
    Billing,
}

/// <summary>
/// An <c>autocomplete</c> attribute value taken apart as the HTML autofill specification says (HTML section 4.10.18.7.1): an optional
/// <c>section-*</c> token, an optional <c>shipping</c> or <c>billing</c> token, an optional contact token, the field name, and an optional
/// <c>webauthn</c> token, in that order.
/// </summary>
/// <param name="Hint">The field name; <see cref="AutofillHint.None"/> for an empty value, <c>on</c> or an invalid one.</param>
/// <param name="Section">The part after <c>section-</c>, lower case; null when there is none.</param>
/// <param name="Group">Shipping or billing.</param>
/// <param name="Contact">The contact group, only for the field names that take one (<c>tel</c> family, <c>email</c>, <c>impp</c>).</param>
/// <param name="WebAuthn">Whether the <c>webauthn</c> token is there: the field also takes a passkey.</param>
/// <param name="IsValid">False when the value breaks the grammar. An invalid value gives <see cref="AutofillHint.None"/>, as a browser treats it.</param>
public readonly record struct AutofillToken(AutofillHint Hint, string? Section, AutofillAddressGroup Group, AutofillContact Contact, bool WebAuthn, bool IsValid)
{
    private const int MaxLength = 256;

    /// <summary>
    /// Parses an <c>autocomplete</c> attribute value. Case does not matter and tokens are separated by ASCII white space. Never throws: text that is
    /// too long or not in the grammar gives an invalid result with <see cref="AutofillHint.None"/>.
    /// </summary>
    /// <param name="value">The attribute value; null or empty for none.</param>
    /// <returns>The parsed value. Any thread.</returns>
    public static AutofillToken Parse(string? value)
    {
        var none = new AutofillToken(AutofillHint.None, null, AutofillAddressGroup.None, AutofillContact.None, false, true);
        if (string.IsNullOrWhiteSpace(value))
        {
            return none;
        }

        if (value.Length > MaxLength)
        {
            return none with { IsValid = false };
        }

        var tokens = value.Split([' ', '\t', '\n', '\r', '\f'], StringSplitOptions.RemoveEmptyEntries);
        var invalid = none with { IsValid = false };
        if (tokens.Length == 1)
        {
            // "on" and "off" are only valid alone.
            if (tokens[0].Equals("on", StringComparison.OrdinalIgnoreCase))
            {
                return none;
            }

            if (tokens[0].Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                return none with { Hint = AutofillHint.Off };
            }
        }

        var end = tokens.Length;
        var webauthn = false;
        if (end > 0 && tokens[end - 1].Equals("webauthn", StringComparison.OrdinalIgnoreCase))
        {
            webauthn = true;
            end--;
        }

        if (end == 0)
        {
            return invalid;
        }

        var i = 0;
        string? section = null;
        if (tokens[i].StartsWith("section-", StringComparison.OrdinalIgnoreCase) && tokens[i].Length > "section-".Length)
        {
            section = tokens[i].ToLowerInvariant()["section-".Length..];
            i++;
        }

        var group = AutofillAddressGroup.None;
        if (i < end)
        {
            if (tokens[i].Equals("shipping", StringComparison.OrdinalIgnoreCase))
            {
                group = AutofillAddressGroup.Shipping;
                i++;
            }
            else if (tokens[i].Equals("billing", StringComparison.OrdinalIgnoreCase))
            {
                group = AutofillAddressGroup.Billing;
                i++;
            }
        }

        var contact = AutofillContact.None;
        if (i < end - 1 && TryContact(tokens[i], out var c))
        {
            contact = c;
            i++;
        }

        if (end - i != 1 || !TryName(tokens[i], out var hint))
        {
            return invalid;
        }

        if (contact != AutofillContact.None && !TakesContact(hint))
        {
            return invalid;
        }

        return new AutofillToken(hint, section, group, contact, webauthn, true);
    }

    private static bool TryContact(string token, out AutofillContact contact)
    {
        contact = token.ToLowerInvariant() switch
        {
            "home" => AutofillContact.Home,
            "work" => AutofillContact.Work,
            "mobile" => AutofillContact.Mobile,
            "fax" => AutofillContact.Fax,
            "pager" => AutofillContact.Pager,
            _ => AutofillContact.None,
        };
        return contact != AutofillContact.None;
    }

    private static bool TakesContact(AutofillHint hint) =>
        hint is AutofillHint.Tel or AutofillHint.TelCountryCode or AutofillHint.TelNational or AutofillHint.TelAreaCode or AutofillHint.TelLocal
            or AutofillHint.TelExtension or AutofillHint.Email or AutofillHint.Impp;

    private static bool TryName(string token, out AutofillHint hint)
    {
        hint = token.ToLowerInvariant() switch
        {
            "username" => AutofillHint.Username,
            "current-password" => AutofillHint.CurrentPassword,
            "new-password" => AutofillHint.NewPassword,
            "one-time-code" => AutofillHint.OneTimeCode,
            "email" => AutofillHint.Email,
            "name" => AutofillHint.Name,
            "honorific-prefix" => AutofillHint.HonorificPrefix,
            "given-name" => AutofillHint.GivenName,
            "additional-name" => AutofillHint.AdditionalName,
            "family-name" => AutofillHint.FamilyName,
            "honorific-suffix" => AutofillHint.HonorificSuffix,
            "nickname" => AutofillHint.Nickname,
            "organization-title" => AutofillHint.OrganizationTitle,
            "organization" => AutofillHint.Organization,
            "street-address" => AutofillHint.StreetAddress,
            "address-line1" => AutofillHint.AddressLine1,
            "address-line2" => AutofillHint.AddressLine2,
            "address-line3" => AutofillHint.AddressLine3,
            "address-level1" => AutofillHint.AddressLevel1,
            "address-level2" => AutofillHint.AddressLevel2,
            "address-level3" => AutofillHint.AddressLevel3,
            "address-level4" => AutofillHint.AddressLevel4,
            "country" => AutofillHint.Country,
            "country-name" => AutofillHint.CountryName,
            "postal-code" => AutofillHint.PostalCode,
            "cc-name" => AutofillHint.CcName,
            "cc-given-name" => AutofillHint.CcGivenName,
            "cc-additional-name" => AutofillHint.CcAdditionalName,
            "cc-family-name" => AutofillHint.CcFamilyName,
            "cc-number" => AutofillHint.CcNumber,
            "cc-exp" => AutofillHint.CcExp,
            "cc-exp-month" => AutofillHint.CcExpMonth,
            "cc-exp-year" => AutofillHint.CcExpYear,
            "cc-csc" => AutofillHint.CcCsc,
            "cc-type" => AutofillHint.CcType,
            "transaction-currency" => AutofillHint.TransactionCurrency,
            "transaction-amount" => AutofillHint.TransactionAmount,
            "language" => AutofillHint.Language,
            "bday" => AutofillHint.Birthday,
            "bday-day" => AutofillHint.BirthdayDay,
            "bday-month" => AutofillHint.BirthdayMonth,
            "bday-year" => AutofillHint.BirthdayYear,
            "sex" => AutofillHint.Sex,
            "url" => AutofillHint.Url,
            "photo" => AutofillHint.Photo,
            "tel" => AutofillHint.Tel,
            "tel-country-code" => AutofillHint.TelCountryCode,
            "tel-national" => AutofillHint.TelNational,
            "tel-area-code" => AutofillHint.TelAreaCode,
            "tel-local" => AutofillHint.TelLocal,
            "tel-extension" => AutofillHint.TelExtension,
            "impp" => AutofillHint.Impp,
            _ => AutofillHint.None,
        };
        return hint != AutofillHint.None;
    }
}
