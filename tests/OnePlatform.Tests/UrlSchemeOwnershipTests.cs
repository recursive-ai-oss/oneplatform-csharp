using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>Windows URL schemes: another program's registration is never written over or removed.</summary>
public class UrlSchemeOwnershipTests
{
    private const string Key = @"Software\Classes\oneplatformtest";
    private const string Command = Key + @"\shell\open\command";
    private const string Ours = @"C:\apps\notes\notes.exe";
    private const string Theirs = "\"C:\\other\\other.exe\" \"%1\"";
    private static readonly UrlSchemeRegistration Registration = new() { Scheme = "OnePlatformTest", AppId = "Notes", Name = "Notes" };

    private static FakeRegistry OtherPrograms()
    {
        var reg = new FakeRegistry();
        reg.SetString(Key, null, "URL:Other");
        reg.SetString(Key, "URL Protocol", "");
        reg.SetString(Command, null, Theirs);
        return reg;
    }

    // What Register of 1.6.0 to 1.6.2 wrote.
    private static void RegisterAsBefore(FakeRegistry reg, string exe)
    {
        reg.SetString(Key, null, "URL:Notes");
        reg.SetString(Key, "URL Protocol", "");
        reg.SetString(Key, "OneAppId", "Notes");
        reg.SetString(Key + @"\DefaultIcon", null, "\"" + exe + "\",0");
        reg.SetString(Command, null, "\"" + exe + "\" \"%1\"");
    }

    [Fact]
    public void AnotherProgramsSchemeStaysAsItWasAndNothingElseIsWritten()
    {
        var reg = OtherPrograms();
        var before = reg.Dump("Software");

        UrlSchemes.RegisterWindows(reg, Registration, Ours);

        Assert.Equal(before, reg.Dump("Software"));
        Assert.False(UrlSchemes.IsRegisteredWindows(reg, "oneplatformtest", "Notes", Ours));
        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", Ours);
        Assert.Equal(before, reg.Dump("Software"));
    }

    [Fact]
    public void ASchemeSetForEveryUserIsNotOverriddenForThisOne()
    {
        var reg = new FakeRegistry();
        reg.SetMachine(Key, "URL Protocol", "");
        reg.SetMachine(Command, null, Theirs);

        UrlSchemes.RegisterWindows(reg, Registration, Ours);

        Assert.False(reg.HasContent(Key));
        Assert.False(UrlSchemes.IsRegisteredWindows(reg, "oneplatformtest", "Notes", Ours));
    }

    [Theory]
    [InlineData(Ours, true)]
    [InlineData(Ours, false)]
    [InlineData(@"C:\apps\notes-2\notes.exe", false)]
    public void ASchemeFromAnEarlierVersionIsStillRemoved(string now, bool oldProgramExists)
    {
        var reg = new FakeRegistry();
        RegisterAsBefore(reg, Ours);
        bool Exists(string p) => oldProgramExists || p != Ours;

        Assert.True(UrlSchemes.IsRegisteredWindows(reg, "oneplatformtest", "Notes", now, Exists));
        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", now, Exists);

        Assert.False(reg.HasContent(Key));
    }

    [Fact]
    public void ASchemeFromAnEarlierVersionFollowsTheAppWhenItsOldProgramIsGone()
    {
        var reg = new FakeRegistry();
        RegisterAsBefore(reg, Ours);
        var moved = @"C:\apps\notes-2\notes.exe";

        UrlSchemes.RegisterWindows(reg, Registration, moved, p => p == moved);

        Assert.Equal("\"" + moved + "\" \"%1\"", reg.GetString(Command, null));
    }

    [Fact]
    public void ANewVersionInstalledBesideTheOldOneTakesTheSchemeOver()
    {
        var reg = new FakeRegistry();
        RegisterAsBefore(reg, Ours);
        var beside = @"C:\apps\notes-2\notes.exe";

        UrlSchemes.RegisterWindows(reg, Registration, beside, _ => true);
        Assert.Equal("\"" + beside + "\" \"%1\"", reg.GetString(Command, null));

        reg = new FakeRegistry();
        RegisterAsBefore(reg, Ours);
        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", beside, _ => true);
        Assert.False(reg.HasContent(Key));
    }

    // The old program is still there and the icon is not the one Register took from it, as with the installer's keys.
    [Fact]
    public void ASchemeThatCannotBeToldApartIsLeftAlone()
    {
        var reg = new FakeRegistry();
        RegisterAsBefore(reg, Ours);
        reg.DeleteValue(Key + @"\DefaultIcon", "");
        var before = reg.Dump(Key);

        UrlSchemes.RegisterWindows(reg, Registration, @"C:\apps\notes-2\notes.exe", _ => true);
        Assert.False(UrlSchemes.IsRegisteredWindows(reg, "oneplatformtest", "Notes", @"C:\apps\notes-2\notes.exe", _ => true));
        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", @"C:\apps\notes-2\notes.exe", _ => true);

        Assert.Equal(before, reg.Dump(Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AKeyAnotherProgramTookBackKeepsItsRegistration(bool registeredByThisVersion)
    {
        var reg = new FakeRegistry();
        if (registeredByThisVersion)
        {
            UrlSchemes.RegisterWindows(reg, Registration, Ours);
        }
        else
        {
            RegisterAsBefore(reg, Ours);
        }

        // The other program writes its command again and leaves the values it does not know.
        reg.SetString(Command, null, Theirs);
        var before = reg.Dump(Key);

        UrlSchemes.RegisterWindows(reg, Registration, Ours);
        Assert.False(UrlSchemes.IsRegisteredWindows(reg, "oneplatformtest", "Notes", Ours));
        Assert.Equal(before, reg.Dump(Key));
        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", Ours);
        Assert.Equal(before, reg.Dump(Key));
    }

    [Fact]
    public void AComHandlerPutOnOurKeyTakesItOver()
    {
        var reg = new FakeRegistry();
        UrlSchemes.RegisterWindows(reg, Registration, Ours);
        reg.SetString(Command, "DelegateExecute", "{00000000-0000-0000-0000-000000000001}");
        var before = reg.Dump(Key);

        UrlSchemes.RegisterWindows(reg, Registration with { Name = "Notes 2" }, Ours);

        Assert.Equal(before, reg.Dump(Key));
        Assert.False(UrlSchemes.IsRegisteredWindows(reg, "oneplatformtest", "Notes", Ours));
        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", Ours);
        Assert.Equal(before, reg.Dump(Key));
    }

    [Fact]
    public void ACustomProgramIsRecognisedByWhatWasRecorded()
    {
        var reg = new FakeRegistry();
        UrlSchemes.RegisterWindows(reg, Registration, @"C:\launch\start.exe");

        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", Ours, _ => true);

        Assert.False(reg.HasContent(Key));
    }

    [Fact]
    public void ValuesSomeoneElsePutInOurKeyStay()
    {
        var reg = new FakeRegistry();
        UrlSchemes.RegisterWindows(reg, Registration, Ours);
        reg.SetString(Key + @"\shell\edit\command", null, Theirs);

        UrlSchemes.UnregisterWindows(reg, "oneplatformtest", "Notes", Ours);

        Assert.Equal(Key + @"\shell\edit\command||" + Theirs, reg.Dump(Key));
    }
}
