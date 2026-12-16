namespace DbDeck.Core.Persistence;

/// <summary>DbDeck 本地数据目录（对齐 dbx 的 app data dir 语义：配置、历史、保存的 SQL、记录用配置数据库）。</summary>
public sealed class AppPaths
{
    public string DataDir { get; }

    public string ConfigDbPath => Path.Combine(DataDir, "dbdeck.db");

    public string BackupsDir => Path.Combine(DataDir, "backups");

    public string LogsDir => Path.Combine(DataDir, "logs");

    public string ExportsDir => Path.Combine(DataDir, "exports");

    public AppPaths(string? dataDir = null)
    {
        DataDir = dataDir ?? DefaultDataDir();
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(BackupsDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(ExportsDir);
    }

    public static string DefaultDataDir()
    {
        // 对齐 dbx：Windows %APPDATA%\dbx；这里用独立子目录 dbdeck。
        string? env = Environment.GetEnvironmentVariable("DBDECK_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(baseDir)) baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(baseDir, "dbdeck");
    }
}
