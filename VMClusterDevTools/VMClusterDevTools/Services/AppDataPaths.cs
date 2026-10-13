using System.IO;

namespace VMClusterDevTools.Services;

public static class AppDataPaths
{
    private static readonly string s_legacyDirectory = AppDomain.CurrentDomain.BaseDirectory;

    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VMClusterDevTools");

    public static string CacheDirectory { get; } = Path.Combine(DataDirectory, "cache");
    public static string ConfigPath { get; } = Path.Combine(DataDirectory, "appsettings.json");

    public static void Initialize()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CacheDirectory);

        MigrateFile("appsettings.json", ConfigPath);
        MigrateFile(".last-theme", Path.Combine(CacheDirectory, ".last-theme"));
        MigrateFile(".last-cluster", Path.Combine(CacheDirectory, ".last-cluster"));
        MigrateFile(".last-actions", Path.Combine(CacheDirectory, ".last-actions"));
        MigrateFile(".last-build-config", Path.Combine(CacheDirectory, ".last-build-config"));

        foreach (var path in Directory.EnumerateFiles(s_legacyDirectory, ".last-agents.*"))
            MigrateFile(Path.GetFileName(path), Path.Combine(CacheDirectory, Path.GetFileName(path)));
    }

    private static void MigrateFile(string sourceFileName, string destinationPath)
    {
        if (File.Exists(destinationPath))
            return;

        var sourcePath = Path.Combine(s_legacyDirectory, sourceFileName);
        if (File.Exists(sourcePath))
            File.Copy(sourcePath, destinationPath);
    }
}
