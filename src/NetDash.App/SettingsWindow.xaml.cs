using System.Windows;
using System.Windows.Media;
using NetDash.Core;
using NetDash.UniFi;

namespace NetDash.App;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private string? _testedCertSha256;
    private string? _testedHost;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        HostBox.Text = settings.UniFiHost ?? "192.168.1.1";
        RemoveButton.IsEnabled = settings.HasUniFi;
        if (settings.HasUniFi) KeyHint.Text = "A key is saved. Leave blank to keep it, or paste a new one.";
    }

    private string Host => HostBox.Text.Trim();
    private string? EnteredKey => KeyBox.Password.Length > 0 ? KeyBox.Password.Trim() : _settings.GetUniFiApiKey();

    private async void Test_Click(object sender, RoutedEventArgs e) => await TestAsync();

    private async Task<bool> TestAsync()
    {
        if (Host.Length == 0 || EnteredKey is not { Length: > 0 } key) { ShowResult(false, "Enter the console address and an API key."); return false; }
        TestButton.IsEnabled = SaveButton.IsEnabled = false;
        ShowResult(null, "Connecting…");
        // A changed address means a new certificate to trust; same address keeps the existing pin.
        var pin = Host == _settings.UniFiHost ? _settings.UniFiCertSha256 : null;
        using var p = new UniFiProvider(Host, key, pin);
        try
        {
            var clients = await p.GetClientsAsync();
            _testedCertSha256 = p.ObservedCertSha256;
            _testedHost = Host;
            ShowResult(true, $"Connected. The console reports {clients.Count} devices online right now.");
            return true;
        }
        catch (Exception ex) { ShowResult(false, ex.Message); return false; }
        finally { TestButton.IsEnabled = SaveButton.IsEnabled = true; }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_testedHost != Host && !await TestAsync()) return; // always verify before saving
        if (KeyBox.Password.Length > 0) _settings.SetUniFiApiKey(KeyBox.Password.Trim());
        if (_settings.UniFiHost != Host) _settings.UniFiCertSha256 = null;
        _settings.UniFiHost = Host;
        _settings.UniFiCertSha256 ??= _testedCertSha256;
        _settings.Save();
        DialogResult = true;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        _settings.UniFiHost = null;
        _settings.SetUniFiApiKey(null);
        _settings.UniFiCertSha256 = null;
        _settings.Save();
        DialogResult = true;
    }

    private void ShowResult(bool? ok, string message)
    {
        ResultBox.Visibility = Visibility.Visible;
        ResultBox.Background = new SolidColorBrush(ok switch
        {
            true => Color.FromRgb(0xDC, 0xFC, 0xE7),
            false => Color.FromRgb(0xFE, 0xE2, 0xE2),
            null => Color.FromRgb(0xE5, 0xE7, 0xEB),
        });
        ResultText.Text = message;
    }
}
