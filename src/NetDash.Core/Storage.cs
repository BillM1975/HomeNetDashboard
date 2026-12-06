using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetDash.Core;

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static T LoadOrNew<T>(string path) where T : new()
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T() : new T(); }
        catch (JsonException) { return new T(); }
    }

    public static void Save<T>(string path, T value)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Options));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>Remembered devices, keyed by MAC. This is what makes "new device" alerts possible.</summary>
public sealed class DeviceStore
{
    public sealed class KnownDevice
    {
        public string? CustomName { get; set; }
        public string? LastName { get; set; }
        /// <summary>Last name the router gave this device. Remembered so names survive when the router is unavailable.</summary>
        public string? LastRouterName { get; set; }
        public string? LastIp { get; set; }
        public string? Vendor { get; set; }
        public ConnectionKind Connection { get; set; }
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public bool Acknowledged { get; set; }
        public bool Watch { get; set; }
    }

    public Dictionary<string, KnownDevice> Devices { get; set; } = new();
    /// <summary>
    /// When monitoring began. A device is "new" only if it was first seen (by the app or the
    /// router's history) after this moment.
    /// </summary>
    public DateTimeOffset? MonitoringSince { get; set; }

    private static string FilePath => Path.Combine(AppPaths.DataDir, "devices.json");
    public static DeviceStore Load() => Json.LoadOrNew<DeviceStore>(FilePath);
    public void Save() => Json.Save(FilePath, this);
}

public sealed class AppSettings
{
    public string? UniFiHost { get; set; }
    /// <summary>API key encrypted with Windows DPAPI (only this Windows user can decrypt it).</summary>
    public string? UniFiApiKeyProtected { get; set; }
    /// <summary>SHA-256 of the console's self-signed certificate, pinned on first connect.</summary>
    public string? UniFiCertSha256 { get; set; }
    public int RefreshSeconds { get; set; } = 60;
    public bool NotifyNewDevices { get; set; } = true;
    /// <summary>How long a watched device must be gone before a "left" alert.</summary>
    public int AwayMinutes { get; set; } = 10;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HomeNetDashboard.v1");

    public string? GetUniFiApiKey()
    {
        if (string.IsNullOrEmpty(UniFiApiKeyProtected)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(UniFiApiKeyProtected), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (CryptographicException) { return null; }
    }

    public void SetUniFiApiKey(string? key) =>
        UniFiApiKeyProtected = string.IsNullOrEmpty(key) ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));

    public bool HasUniFi => !string.IsNullOrWhiteSpace(UniFiHost) && !string.IsNullOrEmpty(UniFiApiKeyProtected);

    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");
    public static AppSettings Load() => Json.LoadOrNew<AppSettings>(FilePath);
    public void Save() => Json.Save(FilePath, this);
}
