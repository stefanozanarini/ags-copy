namespace AgsCopy.Core;

public static class AppPaths
{
    public const string ServiceName = "AGS-Copy";

    /// <summary>%ProgramData%\AGS-Copy — jobs, history and logs, owned by the service.</summary>
    public static string DataDir { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AGS-Copy");

    /// <summary>The portable build: the engine runs inside the GUI and keeps its data in <see cref="DataDir"/>.</summary>
    public static bool Portable { get; private set; }

    public static void UsePortable(string dataDir)
    {
        DataDir = dataDir;
        Portable = true;
    }

    /// <summary>
    /// Where shadow copies are linked. Symbolic links need NTFS, which a portable data folder on a
    /// USB stick may not have: the portable build links them under the user's temp folder.
    /// </summary>
    public static string VssDir => Portable
        ? Path.Combine(Path.GetTempPath(), "AGS-Copy-vss")
        : Path.Combine(DataDir, "vss");

    public static string JobsFile => Path.Combine(DataDir, "jobs.json");
    public static string ServiceSettingsFile => Path.Combine(DataDir, "service.json");

    /// <summary>Microsoft 365 accounts, their token caches DPAPI-encrypted.</summary>
    public static string M365AccountsFile => Path.Combine(DataDir, "m365-accounts.json");
    /// <summary>Accounts for Windows shares, their passwords DPAPI-encrypted.</summary>
    public static string NetworkAccountsFile => Path.Combine(DataDir, "network-accounts.json");
    public static string ApiKeysFile => Path.Combine(DataDir, "api-keys.json");
    public static string HistoryDir => Path.Combine(DataDir, "history");

    /// <summary>Configurations (.agscopy) dropped here by a GPO or an RMM are applied by the service (<c>ConfigImporter</c>).</summary>
    public static string ImportDir => Path.Combine(DataDir, "import");
    public static string LogsDir => Path.Combine(DataDir, "logs");
    public static string TempDir => Path.Combine(DataDir, "temp");

    public static string JobLogDir(Guid jobId) => Path.Combine(LogsDir, jobId.ToString("N"));

    public static string ReportsDir => Path.Combine(DataDir, "reports");

    public static string JobReportDir(Guid jobId) => Path.Combine(ReportsDir, jobId.ToString("N"));

    /// <summary>%AppData%\AGS-Copy — per-user GUI settings.</summary>
    public static string UserDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AGS-Copy");
}
