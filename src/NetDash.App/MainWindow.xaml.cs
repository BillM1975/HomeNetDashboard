using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetDash.Core;
using NetDash.UniFi;

namespace NetDash.App;

public sealed record ActivityRow(string Title, string? Detail, string When, Brush Dot);
public sealed record ScheduleRow(string Name, string Who, string What, string Status, Brush PillBg, Brush PillFg,
    RouterSchedule Schedule, List<ChangeRow> Changes, bool CanChange, bool CanStartEarly,
    bool CanStartLater, bool CanEndEarly, bool CanSkip);
public sealed record ChangeRow(string Text, ActivePause Rule);
public sealed record PauseRow(string Title, string Detail, ActivePause Pause);
public enum DashView { Devices, Activity, Schedules }

public partial class MainWindow : Window
{
    private readonly DeviceStore _store = DeviceStore.Load();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ActivityLog _activity = ActivityLog.Load();
    private readonly PresenceTracker _presence = new();
    private readonly DashboardService _service;
    private readonly ObservableCollection<DeviceRow> _rows = new();
    private readonly ICollectionView _view;
    private readonly DispatcherTimer _timer = new();
    private readonly string? _screenshotPath;
    private readonly TrayIcon? _tray;
    private UniFiProvider? _unifi;
    private bool _busy, _editing, _exiting, _toldAboutTray;

    public MainWindow(string[] args)
    {
        InitializeComponent();
        _service = new DashboardService(_store);
        _presence.AwayAfter = TimeSpan.FromMinutes(Math.Max(1, _settings.AwayMinutes));
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => Matches((DeviceRow)o);
        Grid.ItemsSource = _view;
        Grid.BeginningEdit += (_, _) => _editing = true;
        Grid.CellEditEnding += (_, _) => _editing = false;

        // Hidden test mode: --screenshot <file.png> renders the window after the first scan, then exits.
        var i = Array.IndexOf(args, "--screenshot");
        if (i >= 0 && i + 1 < args.Length)
        {
            _screenshotPath = args[i + 1];
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -20000; Top = 0; ShowActivated = false; ShowInTaskbar = false;
            if (args.Contains("--activity")) ShowView(DashView.Activity);
            if (args.Contains("--schedules")) ShowView(DashView.Schedules);
        }
        else
        {
            _tray = new TrayIcon(_settings.NotifyNewDevices);
            Icon = _tray.WindowIcon;
            _tray.OpenRequested += ShowFromTray;
            _tray.ScanRequested += async () => await RefreshAsync();
            _tray.ExitRequested += ExitApp;
            _tray.NewDeviceAlertsToggled += on => { _settings.NotifyNewDevices = on; _settings.Save(); };
            if (args.Contains("--test-alert"))
                _tray.Notify("Test alert", "If you can see this, alerts are working.");
        }

        ConfigureRouter();
        ShowActivity();
        _timer.Interval = TimeSpan.FromSeconds(Math.Max(15, _settings.RefreshSeconds));
        _timer.Tick += async (_, _) => { if (!_editing) await RefreshAsync(); };

        // Start scanning right away, even when launched minimized to the tray.
        Dispatcher.InvokeAsync(async () =>
        {
            await _service.InitializeAsync();
            await RefreshAsync();
            if (_screenshotPath is not null) { await SaveScreenshotAsync(_screenshotPath); ExitApp(); return; }
            _timer.Start();
        });
    }

    // ---- Tray behavior ----

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _tray is not null)
        {
            e.Cancel = true; // closing the window keeps monitoring in the tray
            Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                _tray.Notify("Still watching your network", "The dashboard is running in the system tray. Right-click its icon to exit.");
            }
            return;
        }
        base.OnClosing(e);
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _timer.Stop();
        _tray?.Dispose();
        _unifi?.Dispose();
        Application.Current.Shutdown();
    }

    // ---- Refresh ----

    private void ConfigureRouter()
    {
        _unifi?.Dispose();
        _unifi = null;
        if (_settings.HasUniFi && _settings.GetUniFiApiKey() is { } key)
            _unifi = new UniFiProvider(_settings.UniFiHost!, key, _settings.UniFiCertSha256);
        _service.Router = _unifi;
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        ScanButton.IsEnabled = false;
        ScanButton.Content = "Scanning…";
        try
        {
            var r = await _service.RefreshAsync();

            // Pin the console certificate after the first successful connection.
            if (r.RouterOk && _settings.UniFiCertSha256 is null && _unifi?.ObservedCertSha256 is { } fp)
            {
                _settings.UniFiCertSha256 = fp;
                _settings.Save();
            }

            var events = _presence.Update(r.Devices, DateTimeOffset.Now);
            if (events.Count > 0)
            {
                _activity.Add(events);
                ShowActivity();
                SendAlerts(events, r.Devices);
            }
            Show(r);
        }
        catch (Exception ex)
        {
            SummaryText.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            _busy = false;
            ScanButton.IsEnabled = true;
            ScanButton.Content = "Scan now";
        }
    }

    /// <summary>New devices alert (if enabled); arrived/left alert only for devices with the bell on.</summary>
    private void SendAlerts(IReadOnlyList<PresenceEvent> events, IReadOnlyList<DeviceInfo> devices)
    {
        if (_tray is null) return;
        var watched = devices.Where(d => d.IsWatched).Select(d => d.Mac).ToHashSet();
        var alerts = events.Where(e => e.Kind == PresenceEventKind.NewDevice ? _settings.NotifyNewDevices : watched.Contains(e.Mac)).ToList();
        if (alerts.Count == 0) return;
        if (alerts.Count == 1)
        {
            var e = alerts[0];
            var (title, body) = e.Kind switch
            {
                PresenceEventKind.NewDevice => ("New device on your network", $"{e.Name}{(e.Detail is null ? "" : $"\n{e.Detail}")}"),
                PresenceEventKind.Arrived => ($"{e.Name} arrived", $"Connected at {e.Time:h:mm tt}"),
                _ => ($"{e.Name} left", $"Last seen at {e.Time:h:mm tt}"),
            };
            _tray.Notify(title, body);
        }
        else
        {
            _tray.Notify($"{alerts.Count} network changes",
                string.Join("\n", alerts.Take(4).Select(a => $"{a.Summary} ({a.Time:h:mm tt})")) + (alerts.Count > 4 ? "\n…" : ""));
        }
    }

    private void Show(RefreshResult r)
    {
        ShowSchedules(r);
        var selected = (Grid.SelectedItem as DeviceRow)?.Mac;
        _rows.Clear();
        foreach (var d in r.Devices) _rows.Add(new DeviceRow(d, _service.Rename));
        if (selected is not null) Grid.SelectedItem = _rows.FirstOrDefault(x => x.Mac == selected);

        int online = r.Devices.Count(d => d.IsOnline && !d.IsGateway), fresh = r.Devices.Count(d => d.IsNew);
        OnlineCount.Text = online.ToString();
        NewCount.Text = fresh.ToString();
        NewCount.Foreground = fresh > 0 ? (Brush)FindResource("Warn") : (Brush)FindResource("Text");
        var offline = r.Devices.Count(d => !d.IsOnline);
        OfflineCount.Text = offline.ToString();
        ShowOffline.Content = $"Show offline devices ({offline})";
        RouterText.Text = _unifi is null ? "Not connected" : r.RouterOk ? "UniFi · connected" : "UniFi · error";
        RouterText.Foreground = _unifi is not null && !r.RouterOk ? (Brush)FindResource("Warn") : (Brush)FindResource("Text");
        RouterText.ToolTip = r.RouterStatus;
        _tray?.SetStatus($"Home Network: {online} online" + (fresh > 0 ? $", {fresh} new" : ""));

        SummaryText.Text = $"Last scan {DateTime.Now:h:mm tt} · took {r.Elapsed.TotalSeconds:F1}s · refreshes every {_timer.Interval.TotalSeconds:F0}s";

        NewBanner.Visibility = fresh > 0 ? Visibility.Visible : Visibility.Collapsed;
        NewBannerText.Text = fresh == 1 ? "1 new device joined your network since you last checked."
                                        : $"{fresh} new devices joined your network since you last checked.";

        var subnets = string.Join(", ", r.ScannedSubnets);
        if (_unifi is null)
        {
            ScopeBanner.Visibility = Visibility.Visible;
            ScopeBannerText.Text = $"Showing only devices on this PC's part of the network ({subnets}). Connect your router to see every device on every network.";
        }
        else if (!r.RouterOk)
        {
            ScopeBanner.Visibility = Visibility.Visible;
            ScopeBannerText.Text = $"Couldn't read the router, so only local devices are shown. {r.RouterStatus}";
        }
        else ScopeBanner.Visibility = Visibility.Collapsed;

        var vendors = _service.VendorCount > 0 ? $"{_service.VendorCount:N0} device makers known" : $"vendor list unavailable ({OuiDatabase.LastError})";
        var alerts = _tray?.ToastError is { } err ? $" · alerts using fallback ({err})" : "";
        FooterText.Text = $"Local scan: {subnets} · {vendors} · data in {AppPaths.DataDir}{alerts}";
    }

    // ---- Activity view ----

    private void ShowActivity()
    {
        var green = (Brush)FindResource("Online");
        var gray = (Brush)FindResource("Offline");
        var amber = (Brush)FindResource("Warn");
        var red = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
        ActivityList.ItemsSource = _activity.Events.Take(300).Select(e => new ActivityRow(
            e.Summary,
            e.Kind == PresenceEventKind.Left ? "Last seen at this time" : e.Detail,
            Friendly(e.Time),
            e.Kind switch
            {
                PresenceEventKind.Arrived or PresenceEventKind.Resumed => green,
                PresenceEventKind.Left => gray,
                PresenceEventKind.Paused => red,
                _ => amber,
            })).ToList();
        ActivityEmpty.Visibility = _activity.Events.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ActivityTab.Content = _activity.Events.Count == 0 ? "Activity" : $"Activity ({Math.Min(_activity.Events.Count, 999)})";
    }

    private static string Friendly(DateTimeOffset t)
    {
        if (t.Date == DateTime.Today) return $"Today {t:h:mm tt}";
        if (t.Date == DateTime.Today.AddDays(-1)) return $"Yesterday {t:h:mm tt}";
        return t.ToString("ddd MMM d, h:mm tt");
    }

    private void ShowView(DashView view)
    {
        foreach (var (v, panel, tab) in new (DashView, FrameworkElement, Button)[]
                 { (DashView.Devices, DevicesPanel, DevicesTab), (DashView.Activity, ActivityPanel, ActivityTab), (DashView.Schedules, SchedulesPanel, SchedulesTab) })
        {
            panel.Visibility = v == view ? Visibility.Visible : Visibility.Collapsed;
            tab.Style = (Style)FindResource(v == view ? "PrimaryBtn" : "Btn");
            tab.Padding = new Thickness(14, 5, 14, 5);
        }
        SearchArea.Visibility = ShowOffline.Visibility = view == DashView.Devices ? Visibility.Visible : Visibility.Hidden;
    }

    private void DevicesTab_Click(object sender, RoutedEventArgs e) => ShowView(DashView.Devices);
    private void ActivityTab_Click(object sender, RoutedEventArgs e) => ShowView(DashView.Activity);
    private void SchedulesTab_Click(object sender, RoutedEventArgs e) => ShowView(DashView.Schedules);

    // ---- Schedules view ----

    private void ShowSchedules(RefreshResult r)
    {
        var names = r.Devices.ToDictionary(d => d.Mac, d => d.DisplayName);
        var now = DateTime.Now;
        var activeBg = new SolidColorBrush(Color.FromRgb(0xFE, 0xF3, 0xC7));
        var activeFg = new SolidColorBrush(Color.FromRgb(0x92, 0x40, 0x0E));
        var idleBg = new SolidColorBrush(Color.FromRgb(0xE8, 0xEE, 0xF8));
        var idleFg = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
        var offBg = new SolidColorBrush(Color.FromRgb(0xEE, 0xF0, 0xF3));
        var offFg = (Brush)FindResource("Muted");

        var rows = r.Schedules.Select(s =>
        {
            var changes = ChangesFor(r, s, now);
            var st = Status(s, now, changes);
            var (bg, fg) = !s.Enabled ? (offBg, offFg) : st.InEffect ? (activeBg, (Brush)activeFg) : (idleBg, (Brush)idleFg);
            var what = $"{char.ToUpper(s.Destination[0])}{s.Destination[1..]} {(s.Blocks ? "blocked" : "allowed")} · {s.WhenText()}";
            var changeRows = changes.Select(c => new ChangeRow(ScheduleChanges.Describe(c.Kind, c.Start, c.Until, now), c)).ToList();
            return new ScheduleRow(s.Name, s.WhoText(m => names.GetValueOrDefault(MacAddress.Normalize(m) ?? m)), what, st.Text, bg, fg,
                s, changeRows, CanChange: _service.CanPause && ScheduleChanges.EndLater(s, now).Any(),
                CanStartEarly: ScheduleChanges.StartEarly(s, now).Any() || ScheduleTimes.Range(s, TempRuleKind.StartEarly, now) is not null,
                CanStartLater: ScheduleChanges.StartLater(s, now).Any() || ScheduleTimes.Range(s, TempRuleKind.StartLate, now) is not null,
                CanEndEarly: ScheduleChanges.EndEarly(s, now).Any() || ScheduleTimes.Range(s, TempRuleKind.EndEarly, now) is not null,
                CanSkip: ScheduleChanges.SkipTonight(s, now) is not null && !changes.Any(c => c.Kind == TempRuleKind.SkipTonight));
        }).ToList();
        ScheduleList.ItemsSource = rows;

        var pauses = r.Pauses.Where(p => p.Kind == TempRuleKind.Pause && p.Until > now).OrderBy(p => p.Until).Select(p => new PauseRow(
            names.GetValueOrDefault(MacAddress.Normalize(p.Target) ?? p.Target, p.Label),
            $"Internet paused until {p.Until:h:mm tt} ({Remaining(p.Until - now)} left) · ends automatically, even if this PC is off",
            p)).ToList();
        PauseList.ItemsSource = pauses;
        PausesSection.Visibility = pauses.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var active = r.Schedules.Count(s => s.Enabled && Status(s, now, ChangesFor(r, s, now)).InEffect);
        var parts = new List<string>();
        if (active > 0) parts.Add($"{active} active");
        if (pauses.Count > 0) parts.Add($"{pauses.Count} paused");
        SchedulesTab.Content = parts.Count > 0 ? $"Schedules ({string.Join(" · ", parts)})" : "Schedules";

        SchedulesEmpty.Text = _unifi is null ? "Connect your router to see its schedules."
            : r.ScheduleError is { } err ? $"Couldn't read schedules from the router: {err}"
            : "No time-based rules found on your router.";
        SchedulesEmpty.Visibility = rows.Count == 0 && pauses.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static List<ActivePause> ChangesFor(RefreshResult r, RouterSchedule s, DateTime now) =>
        r.Pauses.Where(p => p.Kind != TempRuleKind.Pause && p.Target == s.Id && p.Until > now).OrderBy(p => p.Start).ToList();

    private static ScheduleStatus Status(RouterSchedule s, DateTime now, List<ActivePause> changes) =>
        ScheduleStatus.For(s, now,
            changes.Where(c => !c.Kind.IsException()).Select(c => (c.Start, c.Until)),
            changes.Where(c => c.Kind.IsException()).Select(c => (c.Start, c.Until)));

    private static string Remaining(TimeSpan d) =>
        d.TotalMinutes < 60 ? $"{Math.Max(1, (int)Math.Ceiling(d.TotalMinutes))} min" : $"{(int)d.TotalHours}h {d.Minutes}m";

    // ---- Pause / resume ----

    private void Grid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var hit = e.OriginalSource as DependencyObject;
        while (hit is not null and not DataGridRow) hit = VisualTreeHelper.GetParent(hit);
        if (hit is not DataGridRow { Item: DeviceRow row }) { e.Handled = true; return; }
        Grid.SelectedItem = row;

        var menu = Grid.ContextMenu!;
        menu.Items.Clear();
        MenuItem Item(string text, Func<Task> action, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += async (_, _) => await action();
            return mi;
        }

        if (!row.CanPause)
            menu.Items.Add(Item("Pausing isn't available for the router or this PC", () => Task.CompletedTask, enabled: false));
        else if (!_service.CanPause)
            menu.Items.Add(Item("Connect your router to pause devices", () => Task.CompletedTask, enabled: false));
        else
        {
            if (row.Info.Pause is { } current)
                menu.Items.Add(Item($"Resume internet now (paused until {current.Until:h:mm tt})", () => ResumeAsync(current, row.Name)));
            var pause = new MenuItem { Header = row.IsPaused ? "Change pause end time" : "Pause internet" };
            foreach (var (label, until) in PauseChoices(DateTime.Now))
                pause.Items.Add(Item(label, () => PauseDeviceAsync(row, until)));
            menu.Items.Add(pause);
        }
        menu.Items.Add(new Separator());
        if (row.CanWatch)
            menu.Items.Add(Item(row.IsWatched ? "Turn off arrive/leave alerts" : "Alert me when it arrives or leaves", () =>
            {
                _service.SetWatched(row.Info, !row.IsWatched);
                row.Changed();
                return Task.CompletedTask;
            }));
        menu.Items.Add(Item("Rename…", () =>
        {
            Grid.CurrentCell = new DataGridCellInfo(row, Grid.Columns[1]);
            Grid.BeginEdit();
            return Task.CompletedTask;
        }));
    }

    private static IEnumerable<(string Label, DateTime Until)> PauseChoices(DateTime now)
    {
        var start = now.AddSeconds(-now.Second).AddMilliseconds(-now.Millisecond);
        foreach (var (label, span) in new[] { ("15 minutes", TimeSpan.FromMinutes(15)), ("30 minutes", TimeSpan.FromMinutes(30)),
                                               ("1 hour", TimeSpan.FromHours(1)), ("2 hours", TimeSpan.FromHours(2)) })
            yield return ($"{label}  (until {start + span:h:mm tt})", start + span);
        var morning = now.Date.AddHours(7);
        if (morning <= now.AddMinutes(30)) morning = morning.AddDays(1);
        if (morning - start < TimeSpan.FromHours(23))
            yield return ($"Until 7 AM{(morning.Date > now.Date ? " tomorrow" : "")}", morning);
    }

    private async Task PauseDeviceAsync(DeviceRow row, DateTime until)
    {
        var when = $"{until:h:mm tt}{(until.Date > DateTime.Today ? " tomorrow" : "")}";
        var ok = MessageBox.Show(this,
            $"Pause internet for {row.Name} until {when}?\n\n" +
            "This adds a temporary rule to your UniFi router. The router ends it on time by itself, " +
            "even if this PC is off. Your other rules (like BedTime) aren't changed.",
            "Pause internet?", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;

        try
        {
            await _service.PauseAsync(row.Info, until);
            _activity.Add([new PresenceEvent(DateTimeOffset.Now, PresenceEventKind.Paused, row.Mac, row.Name, $"Until {when}")]);
            ShowActivity();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't pause {row.Name}.\n\n{ex.Message}", "Pause failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshAsync();
    }

    private async Task ResumeAsync(ActivePause pause, string name)
    {
        try
        {
            await _service.ResumeAsync(pause);
            _activity.Add([new PresenceEvent(DateTimeOffset.Now, PresenceEventKind.Resumed, pause.Target, name, null)]);
            ShowActivity();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't resume {name}.\n\n{ex.Message}", "Resume failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshAsync();
    }

    // ---- Schedule one-off changes (start early / end later) ----

    private void StartEarly_Click(object sender, RoutedEventArgs e) =>
        ShowChoices(sender, TempRuleKind.StartEarly, s => ScheduleChanges.StartEarly(s, DateTime.Now));

    private void EndLater_Click(object sender, RoutedEventArgs e) =>
        ShowChoices(sender, TempRuleKind.EndLate, s => ScheduleChanges.EndLater(s, DateTime.Now));

    private void StartLater_Click(object sender, RoutedEventArgs e) =>
        ShowChoices(sender, TempRuleKind.StartLate, s => ScheduleChanges.StartLater(s, DateTime.Now));

    private void EndEarly_Click(object sender, RoutedEventArgs e) =>
        ShowChoices(sender, TempRuleKind.EndEarly, s => ScheduleChanges.EndEarly(s, DateTime.Now));

    private async void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RouterSchedule s } && ScheduleChanges.SkipTonight(s, DateTime.Now) is { } c)
            await ChangeScheduleAsync(s, c);
    }

    private void ShowChoices(object sender, TempRuleKind kind, Func<RouterSchedule, IEnumerable<ScheduleChanges.Choice>> choices)
    {
        if (sender is not Button { Tag: RouterSchedule s } btn) return;
        var menu = new ContextMenu { PlacementTarget = btn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var c in choices(s))
        {
            var mi = new MenuItem { Header = c.Label };
            mi.Click += async (_, _) => await ChangeScheduleAsync(s, c);
            menu.Items.Add(mi);
        }
        if (ScheduleTimes.Range(s, kind, DateTime.Now) is not null)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            var pick = new MenuItem { Header = "Pick a time…" };
            pick.Click += async (_, _) =>
            {
                var dialog = new PickTimeWindow(s, kind) { Owner = this };
                if (dialog.ShowDialog() == true && dialog.Choice is { } c) await ChangeScheduleAsync(s, c);
            };
            menu.Items.Add(pick);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No options right now", IsEnabled = false });
        menu.IsOpen = true;
    }

    private async Task ChangeScheduleAsync(RouterSchedule s, ScheduleChanges.Choice c)
    {
        var now = DateTime.Now;
        var who = s.WhoText();
        string W(DateTime t) => ScheduleStatus.WhenText(t, now);
        string T(DateTime t) => RouterSchedule.Fmt(TimeOnly.FromDateTime(t));
        var (question, logText) = c.Kind switch
        {
            TempRuleKind.StartEarly => ($"Start {s.Name} early?\n\n{who} will lose internet {W(c.Start)} instead of {W(c.Until)}.",
                                        $"{s.Name} set to start early, {W(c.Start)}"),
            TempRuleKind.EndLate => ($"Keep {s.Name} on longer?\n\n{who} will stay offline until {W(c.Until)} instead of {T(c.Start)}.",
                                     $"{s.Name} extended until {W(c.Until)}"),
            TempRuleKind.StartLate => ($"Start {s.Name} later?\n\n{who} keeps internet until {W(c.Until)}" +
                                       (c.Start > now ? $" instead of losing it at {T(c.Start)}." : " (it's back on now)."),
                                       $"{s.Name} starts later, {W(c.Until)}"),
            TempRuleKind.EndEarly => ($"End {s.Name} early?\n\n{who} gets internet back {(c.Start <= now.AddMinutes(1) ? "now" : W(c.Start))} instead of {W(c.Until)}.",
                                      $"{s.Name} ends early, {W(c.Start)}"),
            TempRuleKind.SkipTonight => (c.Start <= now.AddMinutes(1)
                                            ? $"Turn {s.Name} off for the rest of tonight?\n\n{who} gets internet back now, until {s.Name} next starts."
                                            : $"Skip {s.Name} tonight?\n\n{who} keeps internet from {W(c.Start)} to {W(c.Until)}. It runs as usual after that.",
                                         $"{s.Name} skipped ({T(c.Start)} – {T(c.Until)})"),
            _ => ("", ""),
        };
        var note = c.Kind.IsException()
            ? "\n\nThis is a one-off: it adds a temporary rule to your router that lifts " +
              $"{s.Name} for that time only, and doesn't edit {s.Name} itself. Device pauses still work during it. " +
              "It ends automatically, even if this PC is off."
            : "\n\nThis is a one-off: it adds a temporary rule to your router and doesn't edit " +
              $"{s.Name} itself. It ends automatically, even if this PC is off.";
        var ok = MessageBox.Show(this, question + note,
            "Change tonight's schedule?", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;

        try
        {
            await _service.ExtendAsync(s, c);
            _activity.Add([new PresenceEvent(DateTimeOffset.Now, PresenceEventKind.RuleChanged, s.Id, logText, "One-off change; the rule itself wasn't edited")]);
            ShowActivity();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't change {s.Name}.\n\n{ex.Message}", "Change failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshAsync();
    }

    private async void CancelChange_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ActivePause rule }) return;
        try
        {
            await _service.ResumeAsync(rule);
            var what = rule.Kind switch
            {
                TempRuleKind.StartEarly => "early start",
                TempRuleKind.EndLate => "extension",
                TempRuleKind.StartLate => "late start",
                TempRuleKind.EndEarly => "early end",
                _ => "skip",
            };
            _activity.Add([new PresenceEvent(DateTimeOffset.Now, PresenceEventKind.RuleChanged, rule.Target, $"{rule.Label} {what} canceled", null)]);
            ShowActivity();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't cancel the change.\n\n{ex.Message}", "Cancel failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RefreshAsync();
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ActivePause p, DataContext: PauseRow row }) await ResumeAsync(p, row.Title);
    }

    // ---- Grid actions ----

    private bool Matches(DeviceRow row)
    {
        if (ShowOffline.IsChecked != true && !row.IsOnline) return false;
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return true;
        return new[] { row.Name, row.Details, row.IpAddress, row.Mac }
            .Any(s => s?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (SearchHint is null || _view is null) return; // during InitializeComponent
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _view.Refresh();
    }

    private void Watch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mac } || _rows.FirstOrDefault(r => r.Mac == mac) is not { } row) return;
        _service.SetWatched(row.Info, !row.IsWatched);
        row.Changed();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_settings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            ConfigureRouter();
            await RefreshAsync();
        }
    }

    private async void Ack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mac }) { _service.Acknowledge([mac]); await RefreshAsync(); }
    }

    private async void AckAll_Click(object sender, RoutedEventArgs e)
    {
        _service.Acknowledge(_rows.Where(r => r.IsNew).Select(r => r.Mac).ToList());
        await RefreshAsync();
    }

    private void EditBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb) { tb.Focus(); tb.SelectAll(); }
    }

    private async Task SaveScreenshotAsync(string path)
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle); // let layout/render settle
        var content = (FrameworkElement)Content;
        var m = content.Margin;
        int w = (int)(content.ActualWidth + m.Left + m.Right), h = (int)(content.ActualHeight + m.Top + m.Bottom);
        var dv = new DrawingVisual();
        using (var ctx = dv.RenderOpen())
        {
            ctx.DrawRectangle(Background, null, new Rect(0, 0, w, h));
            ctx.DrawRectangle(new VisualBrush(content), null, new Rect(m.Left, m.Top, content.ActualWidth, content.ActualHeight));
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        await using var fs = File.Create(path);
        enc.Save(fs);
    }
}
