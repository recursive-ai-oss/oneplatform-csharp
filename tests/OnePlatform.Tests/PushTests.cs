using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

// How push messages and registration answers from the phone systems are read, and how the service relays a backend.
public class PushTests
{
    [Fact]
    public void AnApnsAlertWithCustomDataBecomesAMessage()
    {
        var m = PushMapping.FromApns("""
            {"aps":{"alert":{"title":"Standup","body":"In five minutes","subtitle":"x"},"badge":3,"sound":"chime.caf","content-available":1},
             "room":"blue","count":7,"nested":{"a":1},"gcm.message_id":"m-1","google.c.a.e":"1"}
            """)!;
        Assert.Equal("Standup", m.Title);
        Assert.Equal("In five minutes", m.Body);
        Assert.Equal(3, m.Badge);
        Assert.Equal("chime.caf", m.Sound);
        Assert.Equal("m-1", m.MessageId);
        Assert.False(m.IsSilent);
        Assert.Equal("blue", m.Data["room"]);
        Assert.Equal("7", m.Data["count"]);
        Assert.Equal("{\"a\":1}", m.Data["nested"]);
        Assert.Equal(3, m.Data.Count);
    }

    [Fact]
    public void AnApnsStringAlertIsTheBodyAndASilentPushIsSilent()
    {
        Assert.Equal("hello", PushMapping.FromApns("""{"aps":{"alert":"hello","sound":{"name":"a.caf"}}}""")!.Body);
        Assert.Equal("a.caf", PushMapping.FromApns("""{"aps":{"alert":"hello","sound":{"name":"a.caf"}}}""")!.Sound);
        var silent = PushMapping.FromApns("""{"aps":{"content-available":1},"job":"sync"}""")!;
        Assert.True(silent.IsSilent);
        Assert.Equal("sync", silent.Data["job"]);
    }

    [Fact]
    public void AnFcmBroadcastKeepsTheAppsDataAndDropsBookkeeping()
    {
        var m = PushMapping.FromFcmExtras("""
            {"from":"123","google.message_id":"0:1%2","collapse_key":"k","google.sent_time":5,"gcm.notification.title":"T","gcm.notification.body":"B",
             "room":"blue","n":3,"flag":true}
            """)!;
        Assert.Equal("T", m.Title);
        Assert.Equal("B", m.Body);
        Assert.Equal("0:1%2", m.MessageId);
        Assert.Equal("k", m.CollapseKey);
        Assert.Equal(new Dictionary<string, string> { ["room"] = "blue", ["n"] = "3", ["flag"] = "true" }, m.Data);
        Assert.True(PushMapping.FromFcmExtras("""{"from":"1","x":"y"}""")!.IsSilent);
    }

    [Fact]
    public void TheForegroundChoiceIsTheServicesAndStartsUnset()
    {
        using var service = new PushService(new FakeBackend());
        Assert.Null(service.ShowInForeground);
        Func<PushMessage, bool> choose = m => m.Data.ContainsKey("show");
        service.ShowInForeground = choose;
        Assert.Same(choose, service.ShowInForeground);
    }

    private sealed class FakeBackend : PushBackend
    {
        public override PushProvider Provider => PushProvider.Apns;

        public override Task<PushToken> Register(bool requestPermission, CancellationToken cancellation) => throw new NotSupportedException();

        public override Task Unregister(CancellationToken cancellation) => Task.CompletedTask;
    }

    [Fact]
    public void NoticesAboutThePushServiceAreNotMessages()
    {
        Assert.Null(PushMapping.FromFcmExtras("""{"message_type":"deleted_messages"}"""));
        Assert.NotNull(PushMapping.FromFcmExtras("""{"message_type":"gcm","x":"y"}"""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"a\":")]
    public void MalformedMessagesAreDropped(string json)
    {
        Assert.Null(PushMapping.FromApns(json));
        Assert.Null(PushMapping.FromFcmExtras(json));
    }

    [Fact]
    public void ABombIsDropped()
    {
        Assert.Null(PushMapping.FromApns("{\"a\":" + new string('[', 200) + new string(']', 200) + "}"));
        Assert.Null(PushMapping.FromApns("{\"a\":\"" + new string('x', PushMapping.MaxJsonLength) + "\"}"));
        var many = "{" + string.Join(",", Enumerable.Range(0, 300).Select(i => $"\"k{i}\":\"v\"")) + "}";
        Assert.Null(PushMapping.FromFcmExtras(many));
        Assert.Null(PushMapping.FromApns(many));
        Assert.Null(PushMapping.FromFcmExtras("""{"nested":{"a":1}}"""));
    }

    [Theory]
    [InlineData("SERVICE_NOT_AVAILABLE", PushFailure.Temporary)]
    [InlineData("INVALID_SENDER", PushFailure.NotConfigured)]
    [InlineData("DEPRECATED_ENDPOINT", PushFailure.NotAvailable)]
    [InlineData("ACCOUNT_MISSING", PushFailure.NotAvailable)]
    [InlineData("AUTHENTICATION_FAILED", PushFailure.NotAvailable)]
    [InlineData("TOO_MANY_REGISTRATIONS", PushFailure.Rejected)]
    [InlineData("FIREBASE_NOT_CONFIGURED", PushFailure.NotConfigured)]
    [InlineData("SOMETHING_NEW", PushFailure.Rejected)]
    public void AndroidRegistrationErrorsMapToFailures(string code, PushFailure expected)
    {
        var e = PushMapping.FromAndroidError(code);
        Assert.Equal(expected, e.Failure);
        Assert.Equal(code, e.Code);
    }

    [Fact]
    public void TheAndroidRegistrationRequestCarriesTheSenderThenTheFirebaseValues()
    {
        var spec = AndroidPush.RegisterSpec(new PushConfiguration { SenderId = "123", FirebaseApplicationId = "1:123:android:abc", FirebaseApiKey = "key", FirebaseProjectId = "proj" });
        Assert.Equal(["123", "1:123:android:abc", "key", "proj"], spec.Split('\u001f'));
        // Without Firebase values the fields are empty, so the adapter (when present) can say what is missing.
        Assert.Equal(["123", "", "", ""], AndroidPush.RegisterSpec(new PushConfiguration { SenderId = "123" }).Split('\u001f'));
        // A value holding the separator would shift every field after it: it counts as missing.
        Assert.Equal(["123", "", "key", ""], AndroidPush.RegisterSpec(new PushConfiguration { SenderId = "123", FirebaseApplicationId = "a\u001fb", FirebaseApiKey = "key" }).Split('\u001f'));
    }

    [Fact]
    public void AMissingEntitlementIsNotAvailable()
    {
        Assert.Equal(PushFailure.NotAvailable, IosPush.FromError("NSCocoaErrorDomain:3000", "no valid aps-environment").Failure);
        Assert.Equal(PushFailure.Rejected, IosPush.FromError("NSURLErrorDomain:-1009", "offline").Failure);
    }

    [Fact]
    public void TokenBytesAreLowerCaseHex() => Assert.Equal("00ff10ab", PushService.Hex([0x00, 0xFF, 0x10, 0xAB]));

    [Fact]
    public async Task TheServiceRelaysTokensAndMessagesAndKeepsTheToken()
    {
        var backend = new FakePush();
        using var service = new PushService(backend);
        var tokens = new List<PushToken>();
        var received = new List<PushMessage>();
        var opened = new List<PushMessage>();
        service.TokenChanged += tokens.Add;
        service.MessageReceived += received.Add;
        service.MessageOpened += opened.Add;
        Assert.Null(service.Token);

        var token = await service.RegisterAsync(true, TestContext.Current.CancellationToken);
        Assert.Equal(new PushToken("abc", PushProvider.Fcm), token);
        Assert.Equal(token, service.Token);

        backend.Emit(new PushToken("def", PushProvider.Fcm));
        Assert.Equal("def", service.Token?.Value);
        backend.EmitReceived(new PushMessage { Body = "b" });
        backend.EmitOpened(new PushMessage { Body = "o" });
        Assert.Equal(["def"], tokens.Select(t => t.Value));
        Assert.Equal(["b"], received.Select(m => m.Body));
        Assert.Equal(["o"], opened.Select(m => m.Body));

        await service.UnregisterAsync(TestContext.Current.CancellationToken);
        Assert.Null(service.Token);
    }

    [Fact]
    public async Task ARefusedPermissionAndAFailureSurfaceAsTypedExceptions()
    {
        var backend = new FakePush { Throw = new NotificationPermissionException(PermissionStatus.Denied) };
        using var service = new PushService(backend);
        await Assert.ThrowsAsync<NotificationPermissionException>(() => service.RegisterAsync(true, TestContext.Current.CancellationToken));
        backend.Throw = new PushException(PushFailure.NotConfigured, "no sender");
        var e = await Assert.ThrowsAsync<PushException>(() => service.RegisterAsync(true, TestContext.Current.CancellationToken));
        Assert.Equal(PushFailure.NotConfigured, e.Failure);
        Assert.Null(service.Token);
    }

    [Fact]
    public void OpenOutsideAPhoneSaysSo() => Assert.Throws<MobileCapabilityException>(() => PushService.Open());

    private sealed class FakePush : PushBackend
    {
        public Exception? Throw { get; set; }

        public override PushProvider Provider => PushProvider.Fcm;

        public void Emit(PushToken t) => RaiseToken(t);

        public void EmitReceived(PushMessage m) => RaiseReceived(m);

        public void EmitOpened(PushMessage m) => RaiseOpened(m);

        public override Task<PushToken> Register(bool requestPermission, CancellationToken cancellation) =>
            Throw is { } e ? Task.FromException<PushToken>(e) : Task.FromResult(new PushToken("abc", PushProvider.Fcm));

        public override Task Unregister(CancellationToken cancellation) => Task.CompletedTask;
    }
}
