namespace NetDash.Core;

public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\HomeNetDashboard (overridable via NETDASH_DATA_DIR for testing).</summary>
    public static string DataDir
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("NETDASH_DATA_DIR");
            if (string.IsNullOrWhiteSpace(dir))
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeNetDashboard");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
