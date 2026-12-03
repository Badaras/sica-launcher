using System.Text.Json;
using System.Text.RegularExpressions;

namespace SicaLauncher.Models;

public class SicaDsSettings
{
    public string ConnectionUrl { get; set; } = "";
    public string Host { get; set; } = "";
    public string Port { get; set; } = "1433";
    public string DatabaseName { get; set; } = "";
    public string ExtraParams { get; set; } = "";
    public bool EncryptTrustCert { get; set; }

    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string DriverName { get; set; } = "sqlserver";

    public int MinPoolSize { get; set; } = 10;
    public int MaxPoolSize { get; set; } = 30;
    public bool Prefill { get; set; } = true;

    public SicaDsSettings Clone() => new()
    {
        ConnectionUrl = ConnectionUrl,
        Host = Host,
        Port = Port,
        DatabaseName = DatabaseName,
        ExtraParams = ExtraParams,
        EncryptTrustCert = EncryptTrustCert,
        UserName = UserName,
        Password = Password,
        DriverName = DriverName,
        MinPoolSize = MinPoolSize,
        MaxPoolSize = MaxPoolSize,
        Prefill = Prefill
    };

    public string BuildConnectionUrl()
    {
        var host = string.IsNullOrWhiteSpace(Host) ? "localhost" : Host.Trim();
        var port = string.IsNullOrWhiteSpace(Port) ? "1433" : Port.Trim();
        var db = DatabaseName.Trim();

        var url = $"jdbc:sqlserver://{host}:{port}";
        if (!string.IsNullOrEmpty(db))
            url += $";DatabaseName={db}";

        var extra = ExtraParams.Trim().Trim(';');
        if (!string.IsNullOrEmpty(extra))
            url += ";" + extra;

        if (EncryptTrustCert &&
            !url.Contains("trustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            url += ";encrypt=true;trustServerCertificate=true";
        }

        return url;
    }

    public void ParseFromConnectionUrl(string url)
    {
        ConnectionUrl = url.Trim();
        if (string.IsNullOrWhiteSpace(ConnectionUrl)) return;

        // Ex: jdbc:sqlserver://servidor-dev:1433;DatabaseName=meu_banco;encrypt=true
        var mHost = Regex.Match(ConnectionUrl, @"^jdbc:sqlserver://([^:;/?]+)(?::(\d+))?", RegexOptions.IgnoreCase);
        if (mHost.Success)
        {
            Host = mHost.Groups[1].Value;
            Port = mHost.Groups[2].Success ? mHost.Groups[2].Value : "1433";
        }

        var parts = ConnectionUrl.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var extras = new List<string>();
        bool hasEncryptTrust = false;

        for (int i = 1; i < parts.Length; i++)
        {
            var kv = parts[i].Split('=', 2);
            if (kv.Length != 2) continue;
            var k = kv[0].Trim();
            var v = kv[1].Trim();

            if (k.Equals("DatabaseName", StringComparison.OrdinalIgnoreCase))
                DatabaseName = v;
            else if (k.Equals("trustServerCertificate", StringComparison.OrdinalIgnoreCase) &&
                     v.Equals("true", StringComparison.OrdinalIgnoreCase))
                hasEncryptTrust = true;
            else if (k.Equals("encrypt", StringComparison.OrdinalIgnoreCase) &&
                     v.Equals("true", StringComparison.OrdinalIgnoreCase))
                continue; // controlado junto com trustServerCertificate quando marcado
            else
                extras.Add($"{k}={v}");
        }

        EncryptTrustCert = hasEncryptTrust;
        ExtraParams = string.Join(";", extras);
    }

    public string BuildXmlPreview(bool maskPassword)
    {
        var url = string.IsNullOrWhiteSpace(ConnectionUrl) ? BuildConnectionUrl() : ConnectionUrl.Trim();
        var pass = maskPassword && !string.IsNullOrEmpty(Password) ? "••••••••" : Password;
        var prefillVal = Prefill ? "true" : "false";
        var drv = string.IsNullOrWhiteSpace(DriverName) ? "sqlserver" : DriverName.Trim();

        return $"""
<datasource jta="true" jndi-name="java:/SicaDS" pool-name="SicaDS" enabled="true" use-ccm="false">
    <connection-url>{url}</connection-url>
    <driver>{drv}</driver>
    <pool>
        <min-pool-size>{MinPoolSize}</min-pool-size>
        <max-pool-size>{MaxPoolSize}</max-pool-size>
        <prefill>{prefillVal}</prefill>
    </pool>
    <security>
        <user-name>{UserName.Trim()}</user-name>
        <password>{pass}</password>
    </security>
</datasource>
""";
    }
}

public class DbProfile
{
    public string Name { get; set; } = "";
    public SicaDsSettings Settings { get; set; } = new();

    public override string ToString() =>
        string.IsNullOrWhiteSpace(Settings.DatabaseName)
            ? Name
            : $"{Name}  ({Settings.DatabaseName})";
}

public static class DbProfileStore
{
    private static string StoreDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SicaLauncher");

    private static string StoreFile => Path.Combine(StoreDir, "db-profiles.json");

    public static List<DbProfile> LoadAll()
    {
        try
        {
            if (File.Exists(StoreFile))
            {
                var json = File.ReadAllText(StoreFile);
                var list = JsonSerializer.Deserialize<List<DbProfile>>(json);
                if (list != null) return list;
            }
        }
        catch { }
        return new List<DbProfile>();
    }

    public static void SaveAll(List<DbProfile> profiles)
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            var json = JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(StoreFile, json);
        }
        catch { }
    }
}
