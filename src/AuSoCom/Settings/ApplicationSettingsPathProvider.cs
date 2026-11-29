namespace AuSoCom.Settings;

public static class ApplicationSettingsPathProvider
{
    public static string GetPath()
    {
        return OperatingSystem.IsMacOS()
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library",
                "Application Support",
                "AuSoCom",
                "AuSoCom.appsettings.json")
            : Path.Combine(AppContext.BaseDirectory, "AuSoCom.appsettings.json");
    }
}