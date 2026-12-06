namespace NetDash.Core;

public static class MacAddress
{
    /// <summary>Normalizes "AA-BB-CC..." / "aabbcc..." to "aa:bb:cc:dd:ee:ff". Returns null if invalid.</summary>
    public static string? Normalize(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        if (hex.Length != 12) return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    public static string FromBytes(ReadOnlySpan<byte> bytes) =>
        string.Join(':', bytes.ToArray().Select(b => b.ToString("x2")));

    /// <summary>
    /// Phones and modern PCs use "private"/randomized MACs. Those have the
    /// locally-administered bit (0x02) set in the first byte and have no vendor.
    /// </summary>
    public static bool IsRandomized(string mac) =>
        mac.Length >= 2 && (Convert.ToByte(mac[..2], 16) & 0x02) != 0;

    public static bool IsUsableUnicast(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 6) return false;
        if ((bytes[0] & 0x01) != 0) return false; // multicast / broadcast
        foreach (var b in bytes) if (b != 0) return true;
        return false; // all zeros
    }
}
