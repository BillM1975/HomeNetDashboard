using System.ComponentModel;
using System.Runtime.CompilerServices;
using NetDash.Core;

namespace NetDash.App;

/// <summary>What one line of the device grid binds to.</summary>
public sealed class DeviceRow : INotifyPropertyChanged
{
    private readonly Action<DeviceInfo, string?> _rename;
    private DeviceInfo _d;

    public DeviceRow(DeviceInfo d, Action<DeviceInfo, string?> rename) { _d = d; _rename = rename; }

    public DeviceInfo Info => _d;
    public string Mac => _d.Mac;
    public bool IsWatched => _d.IsWatched;
    public bool IsPaused => _d.Pause is not null;
    public bool CanPause => !_d.IsGateway && !_d.IsThisPc;
    public bool CanWatch => !_d.IsGateway && !_d.IsThisPc;
    public string WatchTip => _d.IsWatched ? "Alerts on: you'll be told when this arrives or leaves. Click to turn off."
                                           : "Click to get an alert when this device arrives or leaves.";
    public void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public bool IsOnline => _d.IsOnline;
    public bool IsNew => _d.IsNew;
    public string? IpAddress => _d.IpAddress;

    /// <summary>Editable in the grid; saving sets the custom name (blank reverts to the detected name).</summary>
    public string Name
    {
        get => _d.DisplayName;
        set
        {
            if (value == _d.DisplayName) return;
            _rename(_d, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (_d.Pause is { } p) parts.Add($"Internet paused until {p.Until:h:mm tt}");
            if (_d.IsThisPc) parts.Add("This PC");
            if (_d.IsGateway) parts.Add("Not counted as a device");
            if (_d.Vendor is not null) parts.Add(_d.Vendor);
            else if (_d.IsRandomizedMac) parts.Add("Private Wi-Fi address (normal for phones)");
            if (_d.CustomName is not null && (_d.RouterName ?? _d.HostName) is { } detected && detected != _d.CustomName)
                parts.Add($"detected as \"{detected}\"");
            return string.Join(" · ", parts);
        }
    }

    public string Connection => _d.Connection switch
    {
        ConnectionKind.Wired => "Wired",
        ConnectionKind.Wireless => "Wi-Fi",
        ConnectionKind.Vpn => "VPN",
        _ => "—",
    };

    public string SeenBy => (_d.SeenByScan, _d.SeenByRouter) switch
    {
        (true, true) => "Scan + router",
        (true, false) => "Scan",
        (false, true) => "Router",
        _ => "—",
    };

    public string FirstSeen => Friendly(_d.FirstSeen);
    public string LastSeen => _d.IsOnline ? "Now" : Friendly(_d.LastSeen);

    public void Update(DeviceInfo d)
    {
        _d = d;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // refresh all bindings
    }

    private static string Friendly(DateTimeOffset t)
    {
        var ago = DateTimeOffset.Now - t;
        if (ago < TimeSpan.FromMinutes(1)) return "Just now";
        if (ago < TimeSpan.FromHours(1)) return $"{(int)ago.TotalMinutes} min ago";
        if (t.Date == DateTime.Today) return $"Today {t:h:mm tt}";
        if (t.Date == DateTime.Today.AddDays(-1)) return $"Yesterday {t:h:mm tt}";
        return t.ToString("MMM d, h:mm tt");
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
