using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace SicaLauncher.Services;

public record OfficialToolInfo(
    string Key,
    string DisplayName,
    string SizeHint,
    string DownloadUrl,
    string OfficialPageUrl,
    string DestinationHint
);

public static class OfficialDownloader
{
    public const string ToolsRoot = @"C:\sica-tools";

    public static readonly OfficialToolInfo Jdk8Tool = new(
        Key: "jdk8",
        DisplayName: "JDK 8 (Eclipse Temurin 8 x64)",
        SizeHint: "~102 MB",
        DownloadUrl: "https://api.adoptium.net/v3/binary/latest/8/ga/windows/x64/jdk/hotspot/normal/eclipse?project=jdk",
        OfficialPageUrl: "https://adoptium.net/temurin/releases/?version=8",
        DestinationHint: @"C:\sica-tools\jdk8"
    );

    public static readonly OfficialToolInfo MavenTool = new(
        Key: "maven",
        DisplayName: "Apache Maven 3.9.9",
        SizeHint: "~9 MB",
        DownloadUrl: "https://archive.apache.org/dist/maven/maven-3/3.9.9/binaries/apache-maven-3.9.9-bin.zip",
        OfficialPageUrl: "https://maven.apache.org/download.cgi",
        DestinationHint: @"C:\sica-tools\apache-maven-3.9.9"
    );

    public static readonly OfficialToolInfo WildFlyTool = new(
        Key: "wildfly",
        DisplayName: "WildFly 18.0.1.Final + Driver SQL Server",
        SizeHint: "~179 MB",
        DownloadUrl: "https://download.jboss.org/wildfly/18.0.1.Final/wildfly-18.0.1.Final.zip",
        OfficialPageUrl: "https://www.wildfly.org/downloads/",
        DestinationHint: @"C:\sica-tools\wildfly-18.0.1.Final"
    );

    public static readonly OfficialToolInfo VsCodeTool = new(
        Key: "vscode",
        DisplayName: "Visual Studio Code (User Setup x64)",
        SizeHint: "~270 MB",
        DownloadUrl: "https://code.visualstudio.com/sha/download?build=stable&os=win32-x64-user",
        OfficialPageUrl: "https://code.visualstudio.com/download",
        DestinationHint: @"%LOCALAPPDATA%\Programs\Microsoft VS Code"
    );

    private const string MssqlJdbcUrl =
        "https://repo1.maven.org/maven2/com/microsoft/sqlserver/mssql-jdbc/13.2.1.jre8/mssql-jdbc-13.2.1.jre8.jar";
    private const string MssqlJdbcJarName = "mssql-jdbc-13.2.1.jre8.jar";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SicaLauncher/1.1");
        return c;
    }

    public static void OpenOfficialPage(OfficialToolInfo tool, Action<string, string> log)
    {
        Process.Start(new ProcessStartInfo { FileName = tool.OfficialPageUrl, UseShellExecute = true });
        log("INFO", $"Abrindo página oficial de {tool.DisplayName}: {tool.OfficialPageUrl}");
    }

    public static async Task DownloadFileAsync(
        string url,
        string destFile,
        string label,
        Action<string, string> log,
        Action<int, string> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
        var tmpFile = destFile + ".part";
        if (File.Exists(tmpFile)) File.Delete(tmpFile);

        log("INFO", $"Baixando {label} de {url}...");
        progress(0, $"Conectando para baixar {label}...");

        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using var srcStream = await resp.Content.ReadAsStreamAsync(ct);
            await using var dstStream = new FileStream(tmpFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long downloaded = 0;
            int lastPercent = -1;
            var sw = Stopwatch.StartNew();

            while (true)
            {
                int read = await srcStream.ReadAsync(buffer, ct);
                if (read == 0) break;

                await dstStream.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;

                if (totalBytes > 0)
                {
                    int pct = (int)Math.Clamp(downloaded * 100 / totalBytes, 0, 100);
                    if (pct != lastPercent && (sw.ElapsedMilliseconds >= 150 || pct == 100))
                    {
                        lastPercent = pct;
                        sw.Restart();
                        double dlMb = downloaded / 1048576.0;
                        double totMb = totalBytes / 1048576.0;
                        progress(pct, $"Baixando {label}: {dlMb:N1} / {totMb:N1} MB ({pct}%)");
                    }
                }
                else if (sw.ElapsedMilliseconds >= 300)
                {
                    sw.Restart();
                    progress(50, $"Baixando {label}: {downloaded / 1048576.0:N1} MB...");
                }
            }
        }
        catch
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
            throw;
        }

        if (File.Exists(destFile)) File.Delete(destFile);
        File.Move(tmpFile, destFile);
        log("OK", $"Download concluído: {Path.GetFileName(destFile)}");
    }

    public static async Task<string> InstallJdk8Async(
        Action<string, string> log,
        Action<int, string> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsRoot);
        var zipPath = Path.Combine(ToolsRoot, "_downloads", "temurin-jdk8-win-x64.zip");
        await DownloadFileAsync(Jdk8Tool.DownloadUrl, zipPath, Jdk8Tool.DisplayName, log, progress, ct);

        var extractBase = Path.Combine(ToolsRoot, "jdk8");
        if (Directory.Exists(extractBase)) Directory.Delete(extractBase, true);
        Directory.CreateDirectory(extractBase);

        progress(95, "Extraindo JDK 8 em C:\\sica-tools\\jdk8...");
        log("INFO", $"Extraindo {Jdk8Tool.DisplayName} em {extractBase}...");
        await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, extractBase, true), ct);
        try { File.Delete(zipPath); } catch { }

        // Localiza a pasta que contém bin\javac.exe
        var javac = Directory.GetFiles(extractBase, "javac.exe", SearchOption.AllDirectories).FirstOrDefault();
        var jdkHome = javac != null ? Directory.GetParent(Path.GetDirectoryName(javac)!)!.FullName : extractBase;

        progress(100, "JDK 8 instalado!");
        log("OK", $"JDK 8 oficial instalado em: {jdkHome}");
        return jdkHome;
    }

    public static async Task<string> InstallMavenAsync(
        Action<string, string> log,
        Action<int, string> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsRoot);
        var zipPath = Path.Combine(ToolsRoot, "_downloads", "apache-maven-3.9.9-bin.zip");
        await DownloadFileAsync(MavenTool.DownloadUrl, zipPath, MavenTool.DisplayName, log, progress, ct);

        progress(95, "Extraindo Apache Maven 3.9.9 em C:\\sica-tools...");
        log("INFO", $"Extraindo Maven 3.9.9 em {ToolsRoot}...");
        await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, ToolsRoot, true), ct);
        try { File.Delete(zipPath); } catch { }

        var mavenHome = Path.Combine(ToolsRoot, "apache-maven-3.9.9");
        if (!File.Exists(Path.Combine(mavenHome, "bin", "mvn.cmd")))
        {
            var found = Directory.GetFiles(ToolsRoot, "mvn.cmd", SearchOption.AllDirectories).FirstOrDefault();
            if (found != null) mavenHome = Directory.GetParent(Path.GetDirectoryName(found)!)!.FullName;
        }

        progress(100, "Apache Maven 3.9.9 instalado!");
        log("OK", $"Apache Maven 3.9.9 oficial instalado em: {mavenHome}");
        return mavenHome;
    }

    public static async Task<string> InstallWildFlyAsync(
        Action<string, string> log,
        Action<int, string> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsRoot);
        var zipPath = Path.Combine(ToolsRoot, "_downloads", "wildfly-18.0.1.Final.zip");
        await DownloadFileAsync(WildFlyTool.DownloadUrl, zipPath, "WildFly 18.0.1.Final", log, progress, ct);

        progress(88, "Extraindo WildFly 18.0.1.Final em C:\\sica-tools...");
        log("INFO", $"Extraindo WildFly 18.0.1.Final em {ToolsRoot}...");
        await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, ToolsRoot, true), ct);
        try { File.Delete(zipPath); } catch { }

        var wfHome = Path.Combine(ToolsRoot, "wildfly-18.0.1.Final");

        // Baixa e instala o módulo JDBC oficial da Microsoft (mssql-jdbc-13.2.1.jre8.jar)
        var modDir = Path.Combine(wfHome, "modules", "com", "microsoft", "main");
        Directory.CreateDirectory(modDir);
        var jarPath = Path.Combine(modDir, MssqlJdbcJarName);
        await DownloadFileAsync(MssqlJdbcUrl, jarPath, "Driver SQL Server (mssql-jdbc 13.2.1)", log, progress, ct);

        var moduleXml = $"""
<?xml version="1.0" encoding="UTF-8"?>
<module xmlns="urn:jboss:module:1.8" name="com.microsoft">
    <resources>
        <resource-root path="{MssqlJdbcJarName}"/>
    </resources>
    <dependencies>
        <module name="javax.api"/>
        <module name="javax.transaction.api"/>
        <module name="javax.xml.bind.api"/>
    </dependencies>
</module>
""";
        await File.WriteAllTextAsync(Path.Combine(modDir, "module.xml"), moduleXml, new UTF8Encoding(false), ct);
        log("OK", "Módulo JDBC com.microsoft (mssql-jdbc-13.2.1.jre8.jar) instalado no WildFly.");

        // Pré-configura driver sqlserver + system-properties obrigatórias no standalone.xml
        PrepareFreshWildFlyStandaloneXml(wfHome, log);

        progress(100, "WildFly 18.0.1.Final pronto!");
        log("OK", $"WildFly 18.0.1.Final oficial instalado em: {wfHome}");
        return wfHome;
    }

    public static async Task<string> InstallVsCodeAsync(
        Action<string, string> log,
        Action<int, string> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsRoot);
        var exePath = Path.Combine(ToolsRoot, "_downloads", "VSCodeUserSetup-x64.exe");
        await DownloadFileAsync(VsCodeTool.DownloadUrl, exePath, VsCodeTool.DisplayName, log, progress, ct);

        progress(95, "Executando instalador oficial do VS Code...");
        log("INFO", "Instalando Visual Studio Code (User Setup, sem exigir admin)...");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "/SILENT /NORESTART /MERGETASKS=!runcode,addtopath",
            UseShellExecute = true
        };
        using var proc = Process.Start(psi);
        if (proc != null) await proc.WaitForExitAsync(ct);

        try { File.Delete(exePath); } catch { }

        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var codeCmd = Path.Combine(localApp, @"Programs\Microsoft VS Code\bin\code.cmd");
        progress(100, "VS Code instalado!");
        log("OK", File.Exists(codeCmd) ? $"VS Code instalado em {codeCmd}" : "Instalador do VS Code finalizado.");
        return File.Exists(codeCmd) ? codeCmd : "";
    }

    private static void PrepareFreshWildFlyStandaloneXml(string wfHome, Action<string, string> log)
    {
        var xmlPath = Path.Combine(wfHome, "standalone", "configuration", "standalone.xml");
        if (!File.Exists(xmlPath)) return;

        var backup = xmlPath + ".bak-original";
        if (!File.Exists(backup)) File.Copy(xmlPath, backup);

        var doc = XDocument.Load(xmlPath, LoadOptions.PreserveWhitespace);
        var root = doc.Root;
        if (root == null) return;
        var ns = root.Name.Namespace;

        // 1. System properties (AMBIENTE=DESE, IGNORAR_TAREFAS_PERIODICAS=true, allowMultipleLastResources=true)
        var sysProps = root.Elements().FirstOrDefault(e => e.Name.LocalName == "system-properties");
        if (sysProps == null)
        {
            sysProps = new XElement(ns + "system-properties");
            var ext = root.Elements().FirstOrDefault(e => e.Name.LocalName == "extensions");
            if (ext != null) ext.AddAfterSelf(new XText("\n\n    "), sysProps);
            else root.AddFirst(sysProps);
        }

        void SetProp(string name, string val)
        {
            var p = sysProps.Elements().FirstOrDefault(e =>
                e.Name.LocalName == "property" &&
                string.Equals(e.Attribute("name")?.Value, name, StringComparison.OrdinalIgnoreCase));
            if (p != null) p.SetAttributeValue("value", val);
            else sysProps.Add(new XText("\n        "), new XElement(ns + "property", new XAttribute("name", name), new XAttribute("value", val)));
        }

        SetProp("AMBIENTE", "DESE");
        SetProp("IGNORAR_TAREFAS_PERIODICAS", "true");
        SetProp("APK_URL", @"C:\DESE\apk");
        SetProp("com.arjuna.ats.arjuna.allowMultipleLastResources", "true");
        sysProps.Add(new XText("\n    "));

        // 2. Driver JDBC sqlserver
        var drivers = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "drivers");
        if (drivers != null)
        {
            var dsNs = drivers.Name.Namespace;
            bool hasSqlDriver = drivers.Elements().Any(e =>
                e.Name.LocalName == "driver" &&
                string.Equals(e.Attribute("name")?.Value, "sqlserver", StringComparison.OrdinalIgnoreCase));
            if (!hasSqlDriver)
            {
                drivers.Add(
                    new XText("\n                    "),
                    new XElement(dsNs + "driver",
                        new XAttribute("name", "sqlserver"),
                        new XAttribute("module", "com.microsoft"),
                        new XText("\n                        "),
                        new XElement(dsNs + "driver-class", "com.microsoft.sqlserver.jdbc.SQLServerDriver"),
                        new XText("\n                    ")),
                    new XText("\n                "));
            }
        }

        // 3. Handlers e loggers por categoria do SICA (respeitando a ordem do XSD logging:8.0)
        var logSub = doc.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "subsystem" &&
            e.Name.NamespaceName.Contains("domain:logging", StringComparison.OrdinalIgnoreCase));

        if (logSub != null)
        {
            var lns = logSub.Name.Namespace;
            var sicaLogs = new (string Name, string File, string Suffix)[]
            {
                ("ACESSO",       "acesso.log",       ".yyyy-MM-dd HH"),
                ("REST",         "rest.log",         ".yyyy-MM-dd"),
                ("BALANCA",      "balanca.log",      ".yyyy-MM-dd"),
                ("CERTISIGNER",  "certisigner.log",  ".yyyy-MM-dd"),
                ("MOVIMENTACAO", "movimentacao.log", ".yyyy-MM-dd"),
                ("VIAGEM",       "viagem.log",       ".yyyy-MM-dd"),
                ("WEBSERVICE",   "webservice.log",   ".yyyy-MM-dd HH")
            };

            var lastFileHandler = logSub.Elements().LastOrDefault(e => e.Name.LocalName == "periodic-rotating-file-handler");
            var firstLogger = logSub.Elements().FirstOrDefault(e => e.Name.LocalName == "logger");
            var rootLogger = logSub.Elements().FirstOrDefault(e => e.Name.LocalName == "root-logger");

            foreach (var item in sicaLogs)
            {
                bool hasHandler = logSub.Elements().Any(e =>
                    e.Name.LocalName == "periodic-rotating-file-handler" &&
                    string.Equals(e.Attribute("name")?.Value, item.Name, StringComparison.OrdinalIgnoreCase));

                if (!hasHandler)
                {
                    var handlerEl = new XElement(lns + "periodic-rotating-file-handler",
                        new XAttribute("name", item.Name),
                        new XText("\n                "),
                        new XElement(lns + "level", new XAttribute("name", "DEBUG")),
                        new XText("\n                "),
                        new XElement(lns + "formatter",
                            new XText("\n                    "),
                            new XElement(lns + "pattern-formatter", new XAttribute("pattern", "%d{HH:mm:ss,SSS} %-5p [%c] (%t) %s%E%n")),
                            new XText("\n                ")),
                        new XText("\n                "),
                        new XElement(lns + "file",
                            new XAttribute("relative-to", "jboss.server.log.dir"),
                            new XAttribute("path", item.File)),
                        new XText("\n                "),
                        new XElement(lns + "suffix", new XAttribute("value", item.Suffix)),
                        new XText("\n                "),
                        new XElement(lns + "append", new XAttribute("value", "true")),
                        new XText("\n            "));

                    if (lastFileHandler != null)
                    {
                        lastFileHandler.AddAfterSelf(new XText("\n            "), handlerEl);
                        lastFileHandler = handlerEl;
                    }
                    else
                    {
                        logSub.AddFirst(handlerEl);
                    }
                }

                bool hasLogger = logSub.Elements().Any(e =>
                    e.Name.LocalName == "logger" &&
                    string.Equals(e.Attribute("category")?.Value, item.Name, StringComparison.OrdinalIgnoreCase));

                if (!hasLogger)
                {
                    var loggerEl = new XElement(lns + "logger",
                        new XAttribute("category", item.Name),
                        new XText("\n                "),
                        new XElement(lns + "handlers",
                            new XText("\n                    "),
                            new XElement(lns + "handler", new XAttribute("name", item.Name)),
                            new XText("\n                ")),
                        new XText("\n            "));

                    if (firstLogger != null)
                        firstLogger.AddBeforeSelf(loggerEl, new XText("\n            "));
                    else if (rootLogger != null)
                        rootLogger.AddBeforeSelf(loggerEl, new XText("\n            "));
                    else
                        logSub.Add(loggerEl);
                }
            }
        }

        doc.Save(xmlPath);
        log("OK", "standalone.xml pré-configurado com AMBIENTE=DESE, IGNORAR_TAREFAS_PERIODICAS=true, driver sqlserver e 7 logs por categoria do SICA.");
    }

    public static Models.SicaDsSettings? ReadSicaDS(string wfHome)
    {
        var xmlPath = Path.Combine(wfHome, "standalone", "configuration", "standalone.xml");
        if (!File.Exists(xmlPath)) return null;

        try
        {
            var doc = XDocument.Load(xmlPath);
            var ds = doc.Descendants().FirstOrDefault(e =>
                e.Name.LocalName == "datasource" &&
                (string.Equals(e.Attribute("pool-name")?.Value, "SicaDS", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.Attribute("jndi-name")?.Value, "java:/SicaDS", StringComparison.OrdinalIgnoreCase)));
            if (ds == null) return null;

            var s = new Models.SicaDsSettings();
            var url = ds.Elements().FirstOrDefault(e => e.Name.LocalName == "connection-url")?.Value?.Trim() ?? "";
            s.ParseFromConnectionUrl(url);
            s.DriverName = ds.Elements().FirstOrDefault(e => e.Name.LocalName == "driver")?.Value?.Trim() ?? "sqlserver";

            var pool = ds.Elements().FirstOrDefault(e => e.Name.LocalName == "pool");
            if (pool != null)
            {
                if (int.TryParse(pool.Elements().FirstOrDefault(e => e.Name.LocalName == "min-pool-size")?.Value, out var minP))
                    s.MinPoolSize = minP;
                if (int.TryParse(pool.Elements().FirstOrDefault(e => e.Name.LocalName == "max-pool-size")?.Value, out var maxP))
                    s.MaxPoolSize = maxP;
                var prefillStr = pool.Elements().FirstOrDefault(e => e.Name.LocalName == "prefill")?.Value;
                if (!string.IsNullOrWhiteSpace(prefillStr))
                    s.Prefill = string.Equals(prefillStr.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            }

            var sec = ds.Elements().FirstOrDefault(e => e.Name.LocalName == "security");
            if (sec != null)
            {
                s.UserName = sec.Elements().FirstOrDefault(e => e.Name.LocalName == "user-name")?.Value?.Trim() ?? "";
                s.Password = sec.Elements().FirstOrDefault(e => e.Name.LocalName == "password")?.Value ?? "";
            }
            return s;
        }
        catch
        {
            return null;
        }
    }

    public static void ConfigureSicaDS(
        string wfHome,
        Models.SicaDsSettings settings,
        Action<string, string> log)
    {
        var xmlPath = Path.Combine(wfHome, "standalone", "configuration", "standalone.xml");
        if (!File.Exists(xmlPath))
            throw new FileNotFoundException("standalone.xml não encontrado no WildFly.", xmlPath);

        var backup = xmlPath + ".bak-pre-sicads";
        if (!File.Exists(backup)) File.Copy(xmlPath, backup);

        var doc = XDocument.Load(xmlPath, LoadOptions.PreserveWhitespace);
        var datasources = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "datasources")
            ?? throw new InvalidOperationException("Seção <datasources> não encontrada no standalone.xml.");

        var dsNs = datasources.Name.Namespace;
        var connUrl = string.IsNullOrWhiteSpace(settings.ConnectionUrl)
            ? settings.BuildConnectionUrl()
            : settings.ConnectionUrl.Trim();
        var drv = string.IsNullOrWhiteSpace(settings.DriverName) ? "sqlserver" : settings.DriverName.Trim();

        // Remove SicaDS antigo se existir
        var existing = datasources.Elements().FirstOrDefault(e =>
            e.Name.LocalName == "datasource" &&
            (string.Equals(e.Attribute("pool-name")?.Value, "SicaDS", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(e.Attribute("jndi-name")?.Value, "java:/SicaDS", StringComparison.OrdinalIgnoreCase)));
        existing?.Remove();

        var sicaDs = new XElement(dsNs + "datasource",
            new XAttribute("jta", "true"),
            new XAttribute("jndi-name", "java:/SicaDS"),
            new XAttribute("pool-name", "SicaDS"),
            new XAttribute("enabled", "true"),
            new XAttribute("use-ccm", "false"),
            new XText("\n                    "),
            new XElement(dsNs + "connection-url", connUrl),
            new XText("\n                    "),
            new XElement(dsNs + "driver", drv),
            new XText("\n                    "),
            new XElement(dsNs + "pool",
                new XText("\n                        "),
                new XElement(dsNs + "min-pool-size", settings.MinPoolSize.ToString()),
                new XText("\n                        "),
                new XElement(dsNs + "max-pool-size", settings.MaxPoolSize.ToString()),
                new XText("\n                        "),
                new XElement(dsNs + "prefill", settings.Prefill ? "true" : "false"),
                new XText("\n                    ")),
            new XText("\n                    "),
            new XElement(dsNs + "security",
                new XText("\n                        "),
                new XElement(dsNs + "user-name", settings.UserName.Trim()),
                new XText("\n                        "),
                new XElement(dsNs + "password", settings.Password),
                new XText("\n                    ")),
            new XText("\n                    "),
            new XElement(dsNs + "validation",
                new XText("\n                        "),
                new XElement(dsNs + "check-valid-connection-sql", "SELECT 1"),
                new XText("\n                        "),
                new XElement(dsNs + "validate-on-match", "true"),
                new XText("\n                    ")),
            new XText("\n                "));

        var drivers = datasources.Elements().FirstOrDefault(e => e.Name.LocalName == "drivers");
        if (drivers != null) drivers.AddBeforeSelf(sicaDs, new XText("\n                "));
        else datasources.Add(sicaDs);

        doc.Save(xmlPath);
        // Nunca loga a senha!
        log("OK", $"Datasource java:/SicaDS salvo no standalone.xml (URL={connUrl}, user={settings.UserName.Trim()}, pool={settings.MinPoolSize}-{settings.MaxPoolSize}).");
    }
}
