using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace NetDash.App;

/// <summary>System tray icon, its menu, and pop-up alerts (shown by Windows as notifications).</summary>
public sealed class TrayIcon : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "HomeNetDashboard";

    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _newAlerts, _startup;
    private readonly IntPtr _hIcon;

    public event Action? OpenRequested;
    public event Action? ScanRequested;
    public event Action? ExitRequested;
    public event Action<bool>? NewDeviceAlertsToggled;

    /// <summary>Set if the modern notification path failed (then the legacy balloon is used).</summary>
    public string? ToastError { get; private set; }

    public TrayIcon(bool notifyNewDevices)
    {
        using (var art = DrawIcon())
        {
            _hIcon = art.GetHicon();
            try
            {
                var png = Path.Combine(NetDash.Core.AppPaths.DataDir, "icon.png");
                art.Save(png, Drawing.Imaging.ImageFormat.Png);
                Toasts.Register(png);
            }
            catch (Exception ex) { ToastError = ex.Message; }
        }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open dashboard", null, (_, _) => OpenRequested?.Invoke()).Font =
            new Drawing.Font(menu.Font, Drawing.FontStyle.Bold);
        menu.Items.Add("Scan now", null, (_, _) => ScanRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        _newAlerts = new Forms.ToolStripMenuItem("Alert me about new devices") { Checked = notifyNewDevices, CheckOnClick = true };
        _newAlerts.CheckedChanged += (_, _) => NewDeviceAlertsToggled?.Invoke(_newAlerts.Checked);
        menu.Items.Add(_newAlerts);
        _startup = new Forms.ToolStripMenuItem("Start with Windows") { Checked = StartsWithWindows, CheckOnClick = true };
        _startup.CheckedChanged += (_, _) => SetStartWithWindows(_startup.Checked);
        menu.Items.Add(_startup);
        menu.Items.Add("Send test alert", null, (_, _) =>
            Notify("Test alert", "If you can see this, alerts are working."));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());

        _icon = new Forms.NotifyIcon
        {
            Icon = Drawing.Icon.FromHandle(_hIcon),
            Text = "Home Network Dashboard",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke(); };
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();
    }

    /// <summary>Same artwork for the window/taskbar icon.</summary>
    public BitmapSource WindowIcon =>
        Imaging.CreateBitmapSourceFromHIcon(_hIcon, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

    public void SetStatus(string text) => _icon.Text = text.Length > 63 ? text[..63] : text; // Windows limit

    public void Notify(string title, string message)
    {
        if (ToastError is null)
        {
            try
            {
                var lines = new List<string> { title };
                lines.AddRange(message.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                // Clicking the notification opens the dashboard (Activated arrives on a background thread).
                Toasts.Show(lines, () => System.Windows.Application.Current.Dispatcher.Invoke(() => OpenRequested?.Invoke()));
                return;
            }
            catch (Exception ex) { ToastError = ex.Message; }
        }
        _icon.ShowBalloonTip(5000, title, message, Forms.ToolTipIcon.None); // legacy fallback
    }

    // ---- Start with Windows (per-user Run key; no admin rights needed) ----

    public static bool StartsWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
    }

    private static void SetStartWithWindows(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    // ---- Icon: blue circle with white Wi-Fi arcs, drawn in code so there's no asset file ----

    private static Drawing.Bitmap DrawIcon()
    {
        var bmp = new Drawing.Bitmap(32, 32);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Drawing.Color.Transparent);
        using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(37, 99, 235));
        g.FillEllipse(bg, 0, 0, 31, 31);
        using var pen = new Drawing.Pen(Drawing.Color.White, 2.6f) { StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round };
        foreach (var r in new[] { 11f, 7f })
            g.DrawArc(pen, 16 - r, 21 - r, r * 2, r * 2, 225, 90);
        using var white = new Drawing.SolidBrush(Drawing.Color.White);
        g.FillEllipse(white, 13.5f, 18.5f, 5, 5);
        return bmp;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        _icon.Visible = false; // otherwise a "ghost" icon lingers until you hover over it
        _icon.Dispose();
        DestroyIcon(_hIcon);
    }
}
