using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace NetDash.App;

/// <summary>
/// Modern Windows notifications for an unpackaged desktop app: register an AppUserModelID
/// (name + icon) under HKCU once, then send toasts under that ID. They show the app's name
/// and stay in the notification center if missed.
/// </summary>
internal static class Toasts
{
    public const string AppId = "HomeNetDashboard.App";
    private const string DisplayName = "Home Network Dashboard";

    [DllImport("shell32.dll")]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    public static void Register(string iconPngPath)
    {
        using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}"))
        {
            key.SetValue("DisplayName", DisplayName);
            key.SetValue("IconUri", iconPngPath);
        }
        SetCurrentProcessExplicitAppUserModelID(AppId);
    }

    /// <param name="lines">Title first; a toast shows up to three lines of text.</param>
    public static void Show(IReadOnlyList<string> lines, Action? onClick)
    {
        var texts = lines.Take(2).ToList();
        if (lines.Count > 2) texts.Add(string.Join(" · ", lines.Skip(2)));
        var xml = new XmlDocument();
        xml.LoadXml("<toast><visual><binding template=\"ToastGeneric\">"
            + string.Concat(texts.Select(t => $"<text>{SecurityElement.Escape(t)}</text>"))
            + "</binding></visual></toast>");
        var toast = new ToastNotification(xml);
        if (onClick is not null) toast.Activated += (_, _) => onClick();
        ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
    }
}
