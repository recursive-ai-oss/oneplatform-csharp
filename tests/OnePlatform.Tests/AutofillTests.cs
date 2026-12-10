using OnePlatform.Accessibility;
using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

/// <summary>The autofill hint grammar, each system's words for the hints, the field encoding and the window API.</summary>
public class AutofillTests
{
    [Theory]
    [InlineData("username", AutofillHint.Username, null, AutofillAddressGroup.None, AutofillContact.None)]
    [InlineData("  Current-Password ", AutofillHint.CurrentPassword, null, AutofillAddressGroup.None, AutofillContact.None)]
    [InlineData("one-time-code", AutofillHint.OneTimeCode, null, AutofillAddressGroup.None, AutofillContact.None)]
    [InlineData("shipping street-address", AutofillHint.StreetAddress, null, AutofillAddressGroup.Shipping, AutofillContact.None)]
    [InlineData("section-blue billing cc-number", AutofillHint.CcNumber, "blue", AutofillAddressGroup.Billing, AutofillContact.None)]
    [InlineData("work tel", AutofillHint.Tel, null, AutofillAddressGroup.None, AutofillContact.Work)]
    [InlineData("section-a shipping home email", AutofillHint.Email, "a", AutofillAddressGroup.Shipping, AutofillContact.Home)]
    [InlineData("off", AutofillHint.Off, null, AutofillAddressGroup.None, AutofillContact.None)]
    [InlineData("on", AutofillHint.None, null, AutofillAddressGroup.None, AutofillContact.None)]
    [InlineData("", AutofillHint.None, null, AutofillAddressGroup.None, AutofillContact.None)]
    public void ParsesTheHtmlGrammar(string value, AutofillHint hint, string? section, AutofillAddressGroup group, AutofillContact contact)
    {
        var t = AutofillToken.Parse(value);
        Assert.True(t.IsValid);
        Assert.Equal((hint, section, group, contact), (t.Hint, t.Section, t.Group, t.Contact));
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("home username")]          // a contact token only goes with the tel family, email and impp
    [InlineData("username shipping")]      // the field name is not last
    [InlineData("off username")]           // off is only valid alone
    [InlineData("section-")]
    [InlineData("shipping")]
    [InlineData("webauthn")]
    public void RejectsWhatTheGrammarDoesNotAllow(string value)
    {
        var t = AutofillToken.Parse(value);
        Assert.False(t.IsValid);
        Assert.Equal(AutofillHint.None, t.Hint);
    }

    [Fact]
    public void WebAuthnIsATrailingToken()
    {
        var t = AutofillToken.Parse("username webauthn");
        Assert.True(t.IsValid && t.WebAuthn);
        Assert.Equal(AutofillHint.Username, t.Hint);
    }

    [Fact]
    public void AVeryLongValueIsInvalidNotAnException()
    {
        Assert.False(AutofillToken.Parse(new string('a', 100_000)).IsValid);
    }

    [Fact]
    public void EveryFieldNameOfTheSpecificationParsesToADistinctHint()
    {
        // The field names of HTML section 4.10.18.7.1 (the table of autofill field names, without the tokens that are not field names).
        const string names = "username current-password new-password one-time-code email name honorific-prefix given-name additional-name family-name honorific-suffix nickname organization-title organization street-address address-line1 address-line2 address-line3 address-level1 address-level2 address-level3 address-level4 country country-name postal-code cc-name cc-given-name cc-additional-name cc-family-name cc-number cc-exp cc-exp-month cc-exp-year cc-csc cc-type transaction-currency transaction-amount language bday bday-day bday-month bday-year sex url photo tel tel-country-code tel-national tel-area-code tel-local tel-extension impp";
        var seen = new HashSet<AutofillHint>();
        foreach (var name in names.Split(' '))
        {
            var t = AutofillToken.Parse(name);
            Assert.True(t.IsValid && t.Hint != AutofillHint.None, name);
            Assert.True(seen.Add(t.Hint), $"{name} repeats {t.Hint}");
        }

        // Every hint but None and Off has a name.
        Assert.Equal(Enum.GetValues<AutofillHint>().Length - 2, seen.Count);
        Assert.True((int)Enum.GetValues<AutofillHint>().Max() < 64, "the capability mask is 64 bits");
    }

    [Fact]
    public void AndroidWordsAreTheDocumentedHintStrings()
    {
        Assert.Equal("username", AutofillMaps.Android(AutofillHint.Username));
        Assert.Equal("password", AutofillMaps.Android(AutofillHint.CurrentPassword));
        Assert.Equal("newPassword", AutofillMaps.Android(AutofillHint.NewPassword));
        Assert.Equal("smsOTPCode", AutofillMaps.Android(AutofillHint.OneTimeCode));
        Assert.Equal("emailAddress", AutofillMaps.Android(AutofillHint.Email));
        Assert.Equal("creditCardNumber", AutofillMaps.Android(AutofillHint.CcNumber));
        Assert.Equal("creditCardExpirationMonth", AutofillMaps.Android(AutofillHint.CcExpMonth));
        Assert.Equal("postalCode", AutofillMaps.Android(AutofillHint.PostalCode));
        Assert.Null(AutofillMaps.Android(AutofillHint.TransactionAmount));
        Assert.Null(AutofillMaps.Android(AutofillHint.None));
        var distinct = Enum.GetValues<AutofillHint>().Select(AutofillMaps.Android).Where(s => s is not null).ToList();
        // Country and country-name share one word, nothing else does.
        Assert.Equal(distinct.Count - 1, distinct.Distinct().Count());
    }

    [Fact]
    public void AppleWordsAreTheConstantNamesWithoutTheirPrefix()
    {
        Assert.Equal("Username", AutofillMaps.Apple(AutofillHint.Username));
        Assert.Equal("Password", AutofillMaps.Apple(AutofillHint.CurrentPassword));
        Assert.Equal("NewPassword", AutofillMaps.Apple(AutofillHint.NewPassword));
        Assert.Equal("OneTimeCode", AutofillMaps.Apple(AutofillHint.OneTimeCode));
        Assert.Equal("EmailAddress", AutofillMaps.Apple(AutofillHint.Email));
        Assert.Equal("TelephoneNumber", AutofillMaps.Apple(AutofillHint.Tel));
        Assert.Equal("URL", AutofillMaps.Apple(AutofillHint.Url));
        Assert.Null(AutofillMaps.Apple(AutofillHint.Language));
    }

    [Fact]
    public void AppleConstantsAreAbsentOffApple()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
        {
            return;
        }

        Assert.Equal(0, AppleContentTypes.Lookup("/System/Library/Frameworks/UIKit.framework/UIKit", "UITextContentType", AutofillHint.Username));
        Assert.Equal(0UL, AppleContentTypes.Mask("/System/Library/Frameworks/UIKit.framework/UIKit", "UITextContentType"));
    }

    [Fact]
    public void IosAsksForACurrentPasswordOverASecureFieldWithNoHint()
    {
        Assert.Equal(AutofillHint.CurrentPassword, IosText.EffectiveHint(new TextInputOptions { Keyboard = KeyboardType.Password }));
        Assert.Equal(AutofillHint.NewPassword, IosText.EffectiveHint(new TextInputOptions { Keyboard = KeyboardType.Password, Autofill = AutofillHint.NewPassword }));
        Assert.Equal(AutofillHint.None, IosText.EffectiveHint(new TextInputOptions()));
        Assert.Equal(AutofillHint.Username, IosText.EffectiveHint(new TextInputOptions { Autofill = AutofillHint.Username }));
    }

    [Fact]
    public void FieldsEncodeForAndroidWithoutSeparatorsInTheirText()
    {
        var fields = new[]
        {
            new AutofillField { Id = 1, Hint = AutofillHint.Username, Bounds = new AccessibleRect(10.4f, 20.6f, 200, 30), Value = "a\u001fb\u001ec", Label = "Email" },
            new AutofillField { Id = 7, Hint = AutofillHint.CurrentPassword, IsSecret = true, Bounds = new AccessibleRect(10, 60, 200, 30), Value = "pw", IsVisible = false, Kind = AutofillFieldKind.Text },
            new AutofillField { Id = 9, Kind = AutofillFieldKind.Toggle, Hint = AutofillHint.None, Value = "true" },
        };
        var encoded = AutofillMaps.EncodeAndroid(fields);
        var rows = encoded.Split('\u001e');
        Assert.Equal(3, rows.Length);
        Assert.Equal(["1", "0", "username", "2", "10", "21", "200", "30", "a b c", "Email"], rows[0].Split('\u001f'));
        Assert.Equal(["7", "0", "password", "1", "10", "60", "200", "30", "pw", ""], rows[1].Split('\u001f'));
        Assert.Equal(["9", "1", "", "2", "0", "0", "0", "0", "true", ""], rows[2].Split('\u001f'));
    }

    [Fact]
    public void LongValuesAreCutWithoutSplittingASurrogatePair()
    {
        var value = new string('x', AutofillMaps.MaxValueUnits - 1) + "\U0001F600";
        var row = AutofillMaps.EncodeAndroid([new AutofillField { Id = 1, Value = value }]).Split('\u001f');
        Assert.Equal(AutofillMaps.MaxValueUnits - 1, row[8].Length);
        Assert.False(char.IsHighSurrogate(row[8][^1]));
    }

    [Fact]
    public void BadFieldListsAreRefusedWithTheFieldNamed()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var w = app.CreateWindow();
        Assert.Contains("twice", Assert.Throws<AutofillFieldException>(() => w.SetAutofillFields([new AutofillField { Id = 1 }, new AutofillField { Id = 1 }])).Message);
        Assert.Contains("positive", Assert.Throws<AutofillFieldException>(() => w.SetAutofillFields([new AutofillField { Id = 0 }])).Message);
        Assert.Contains("finite", Assert.Throws<AutofillFieldException>(() => w.SetAutofillFields([new AutofillField { Id = 2, Bounds = new AccessibleRect(float.NaN, 0, 1, 1) }])).Message);
        Assert.Contains("not in the list", Assert.Throws<AutofillFieldException>(() => w.SetAutofillFields([new AutofillField { Id = 2 }], focusedId: 3)).Message);
        Assert.Contains("at most", Assert.Throws<AutofillFieldException>(() => w.SetAutofillFields(Enumerable.Range(1, AutofillMaps.MaxFields + 1).Select(i => new AutofillField { Id = i }).ToArray())).Message);
        Assert.Throws<ArgumentNullException>(() => w.SetAutofillFields(null!));
        Assert.Empty(w.AutofillFields);
    }

    [Fact]
    public void TheHeadlessWindowRecordsFieldsAndTakesFills()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var w = app.CreateWindow();
        Assert.Equal(AutofillSupport.Hints | AutofillSupport.Fill | AutofillSupport.Save, w.Autofill.Support);
        Assert.True(w.Autofill.Supports(AutofillHint.Username));
        Assert.False(w.Autofill.Supports(AutofillHint.None));

        var user = new AutofillField { Id = 1, Hint = AutofillHint.Username };
        var pass = new AutofillField { Id = 2, Hint = AutofillHint.CurrentPassword };
        w.SetAutofillFields([user, pass], focusedId: 2);
        Assert.Equal([1, 2], w.AutofillFields.Select(f => f.Id));
        Assert.Equal(2, w.AutofillFocusedId);
        Assert.True(w.AutofillFields[1].IsPassword);

        app.Injector.Autofill(w.Id, 2, "hunter2");
        Assert.True(app.TryGetEvent(out var e));
        Assert.Equal((PlatformEventKind.AutofillFill, w.Id, 2, "hunter2"), (e.Kind, e.WindowId, e.FieldId, e.Text));

        w.CompleteAutofill();
        w.CancelAutofill();
        Assert.Equal((1, 1), w.TestHooks.AutofillEnds);
        w.SetAutofillFields([]);
        Assert.Empty(w.AutofillFields);
        Assert.Equal(0, w.AutofillFocusedId);
    }

    [Fact]
    public void DesktopSystemsSayWhatTheyDoInsteadOfNothing()
    {
        // The base answer (Wayland, X11, browser): none, with the reason. Windows and macOS answer accessibility.
        var none = AutofillCapabilities.None;
        Assert.Equal(AutofillSupport.None, none.Support);
        Assert.False(none.Supports(AutofillHint.Username));
    }
}

/// <summary>What a password field looks like to the accessibility APIs password managers use.</summary>
public class AutofillAccessibilityTests
{
    private static AccessibleNode Password(AccessibleStates extra = default) => new()
    {
        Id = 5,
        Role = AccessibleRole.TextField,
        Name = "Password",
        Text = "secret",
        States = AccessibleStates.Password | AccessibleStates.Focusable | extra,
        Actions = AccessibleActions.SetValue | AccessibleActions.Focus,
    };

    [Fact]
    public void AMacPasswordFieldIsASecureTextField()
    {
        Assert.Equal(("AXTextField", "AXSecureTextField"), CocoaAccessibilityMap.Map(Password()));
        Assert.Equal(("AXTextField", null), CocoaAccessibilityMap.Map(Password() with { States = AccessibleStates.Focusable }));
        // A multi-line field cannot be a password field.
        Assert.Equal(("AXTextArea", null), CocoaAccessibilityMap.Map(Password(AccessibleStates.Multiline)));
    }

    [Fact]
    public void AWindowsPasswordFieldHidesItsValueButTakesASet()
    {
        var n = Password();
        Assert.Equal(string.Empty, UiaMap.ValueText(n));
        Assert.False(UiaMap.IsValueReadOnly(n));
        Assert.True(UiaMap.IsValueReadOnly(n with { States = n.States | AccessibleStates.ReadOnly }));
    }
}
