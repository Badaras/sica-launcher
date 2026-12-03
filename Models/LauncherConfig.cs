using System.Text.Json;

namespace SicaLauncher.Models;

public enum CheckLevel
{
    Ok,
    Warning,
    Error,
    Info
}

public class LauncherConfig
{
    public string WorkspaceRoot { get; set; } = "";
    public string Jdk8Path { get; set; } = "";
    public string MavenPath { get; set; } = "";
    public string WildFlyPath { get; set; } = "";
    public string VsCodePath { get; set; } = "";
    public bool RunWildFlyInVsCodeTerminal { get; set; } = true;

    private static string ConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SicaLauncher");

    private static string ConfigFile => Path.Combine(ConfigDir, "config.json");

    public static LauncherConfig Load()
    {
        try
        {
            if (File.Exists(ConfigFile))
            {
                var json = File.ReadAllText(ConfigFile);
                var loaded = JsonSerializer.Deserialize<LauncherConfig>(json);
                if (loaded != null) return loaded;
            }
        }
        catch { /* ignore corrupt config */ }
        return new LauncherConfig();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigFile, json);
        }
        catch { /* ignore save error */ }
    }
}

public class CheckItem
{
    public CheckLevel Level { get; set; } = CheckLevel.Info;
    public string Summary { get; set; } = "";
    public string Detail { get; set; } = "";
}

public class EnvironmentReport
{
    public string ExeDirectory { get; set; } = "";

    // Resolved paths
    public string WorkspaceRoot { get; set; } = "";
    public string SicaWebDir { get; set; } = "";
    public bool IsDirectRepoLayout { get; set; }

    public string Jdk8Path { get; set; } = "";
    public string Jdk8Version { get; set; } = "";
    public bool Jdk8Is64Bit { get; set; }

    public string Jdk17Path { get; set; } = "";
    public string Jdk21Path { get; set; } = "";

    public string MavenPath { get; set; } = "";
    public string MavenVersion { get; set; } = "";

    public string WildFlyPath { get; set; } = "";
    public int HttpPort { get; set; } = 8080;
    public int ManagementPort { get; set; } = 9990;
    public int DebugPort { get; set; } = 8787;
    public bool HasSicaDS { get; set; }
    public string CurrentDbName { get; set; } = "";
    public string CurrentDbHost { get; set; } = "";
    public string CurrentDbUrl { get; set; } = "";
    public string AmbienteProp { get; set; } = "";
    public bool HasIgnorarTarefasPeriodicas { get; set; }
    public List<string> ActiveGerenciarFlags { get; set; } = new();

    public string VsCodeCmdPath { get; set; } = "";
    public bool HasJavaPack { get; set; }
    public bool HasRedhatJava { get; set; }
    public bool HasRedhatJavaBundledJre { get; set; }
    public bool HasXmlExtension { get; set; }
    public bool HasOracleJavaConflict { get; set; }
    public bool HasUpgradeExtensions { get; set; }

    public bool HasDeseApkDir { get; set; }
    public bool HasDeseSiscomexLogDir { get; set; }
    public bool HasVsCodeFolder { get; set; }
    public bool VsCodePathsUpToDate { get; set; }

    // Build / Deploy / Runtime state
    public string LatestEarPath { get; set; } = "";
    public DateTime? LatestEarTime { get; set; }
    public bool HasExplodedDeploy { get; set; }
    public string DeployMarkerState { get; set; } = "Nenhum";
    public bool IsWildFlyRunning { get; set; }
    public bool IsHttpPortListening { get; set; }
    public bool IsDebugPortListening { get; set; }

    // High-level check items for UI cards
    public CheckItem ProjectCheck { get; set; } = new();
    public CheckItem Jdk8Check { get; set; } = new();
    public CheckItem MavenCheck { get; set; } = new();
    public CheckItem WildFlyCheck { get; set; } = new();
    public CheckItem VsCodeCheck { get; set; } = new();
    public CheckItem WorkspaceSetupCheck { get; set; } = new();

    public bool CoreToolsReady =>
        ProjectCheck.Level != CheckLevel.Error &&
        Jdk8Check.Level != CheckLevel.Error &&
        MavenCheck.Level != CheckLevel.Error &&
        WildFlyCheck.Level != CheckLevel.Error;

    public bool NeedsAutoSetup =>
        !HasVsCodeFolder ||
        !VsCodePathsUpToDate ||
        !HasDeseApkDir ||
        !HasDeseSiscomexLogDir ||
        (VsCodeCmdPath.Length > 0 && (!HasJavaPack || !HasRedhatJava || !HasXmlExtension || HasOracleJavaConflict)) ||
        (WildFlyPath.Length > 0 && !HasIgnorarTarefasPeriodicas);
}
