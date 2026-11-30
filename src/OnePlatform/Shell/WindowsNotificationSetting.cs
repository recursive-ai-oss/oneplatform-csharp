using System.Runtime.InteropServices;

namespace OnePlatform.Shell;

/// <summary>
/// Whether Windows lets an app show notifications: the values of <c>Windows.UI.Notifications.NotificationSetting</c>
/// (Microsoft Learn, <c>ToastNotifier.Setting</c>), in the same order.
/// </summary>
public enum WindowsNotificationSetting
{
    /// <summary>Notifications are shown.</summary>
    Enabled = 0,

    /// <summary>The user turned notifications off for this app (Settings, System, Notifications).</summary>
    DisabledForApplication = 1,

    /// <summary>The user turned notifications off for their whole account.</summary>
    DisabledForUser = 2,

    /// <summary>A group policy turns notifications off.</summary>
    DisabledByGroupPolicy = 3,

    /// <summary>The app's manifest does not declare toast capability.</summary>
    DisabledByManifest = 4,
}

/// <summary>
/// Windows will not show this app's notifications because the user, a policy or the app's manifest turned them off. Windows itself accepts
/// such a notification without a word and shows nothing, so <see cref="WindowsDesktop.ShowAsync"/> reports it instead. <see cref="Setting"/>
/// says which switch applies.
/// </summary>
public sealed class NotificationsDisabledException : ShellUnavailableException
{
    /// <summary>Creates the exception for a setting other than <see cref="WindowsNotificationSetting.Enabled"/>.</summary>
    /// <param name="setting">What Windows reports.</param>
    public NotificationsDisabledException(WindowsNotificationSetting setting)
        : base("Notifications", Describe(setting))
    {
        Setting = setting;
    }

    /// <summary>The setting Windows reports for the app.</summary>
    public WindowsNotificationSetting Setting { get; }

    private static string Describe(WindowsNotificationSetting setting) => setting switch
    {
        WindowsNotificationSetting.DisabledForApplication => "Windows has notifications turned off for this app (DisabledForApplication); turn them on under Settings, System, Notifications",
        WindowsNotificationSetting.DisabledForUser => "Windows has notifications turned off for this user (DisabledForUser); turn them on under Settings, System, Notifications",
        WindowsNotificationSetting.DisabledByGroupPolicy => "a group policy turns notifications off (DisabledByGroupPolicy); only an administrator can change that",
        WindowsNotificationSetting.DisabledByManifest => "the app's manifest does not allow toast notifications (DisabledByManifest)",
        _ => $"Windows reports notifications as disabled ({(int)setting})",
    };

    /// <summary>The exception for a raw <c>NotificationSetting</c> value, or null when notifications are enabled.</summary>
    internal static NotificationsDisabledException? FromValue(int value) =>
        value == (int)WindowsNotificationSetting.Enabled ? null : new NotificationsDisabledException((WindowsNotificationSetting)value);
}

/// <summary>Asks the WinRT toast notifier for the app's setting. Only a packaged app has a notifier to ask.</summary>
internal static unsafe partial class ToastSettingProbe
{
    private const string ManagerClass = "Windows.UI.Notifications.ToastNotificationManager";

    // IToastNotificationManagerStatics and IToastNotifier (windows.ui.notifications.h). Vtable slots count IUnknown (3) and IInspectable (3).
    private static readonly Guid s_managerStatics = new("50ac103f-d235-4598-bbef-98fe4d1a3ad4");
    private const int Release = 2, CreateToastNotifier = 6, GetSetting = 8;

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint classId, in Guid iid, out nint factory);

    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string source, uint length, out nint hstring);

    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint hstring);

    /// <summary>
    /// The raw <c>NotificationSetting</c> for this process's own application id, or null when Windows has none to ask (an unpackaged app, or a
    /// Windows without the notification platform): the question cannot be answered, which is not the same as notifications being off.
    /// </summary>
    public static int? Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        nint hs = 0, factory = 0, notifier = 0;
        try
        {
            if (WindowsCreateString(ManagerClass, (uint)ManagerClass.Length, out hs) < 0
                || RoGetActivationFactory(hs, s_managerStatics, out factory) < 0 || factory == 0)
            {
                return null;
            }

            // CreateToastNotifier() fails for a process without a package identity; that is the "nothing to ask" answer.
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)factory)[CreateToastNotifier])(factory, &notifier) < 0 || notifier == 0)
            {
                return null;
            }

            int setting;
            if (((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)notifier)[GetSetting])(notifier, &setting) < 0)
            {
                return null;
            }

            return setting;
        }
        finally
        {
            if (notifier != 0)
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)notifier)[Release])(notifier);
            }

            if (factory != 0)
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)factory)[Release])(factory);
            }

            if (hs != 0)
            {
                _ = WindowsDeleteString(hs);
            }
        }
    }
}
