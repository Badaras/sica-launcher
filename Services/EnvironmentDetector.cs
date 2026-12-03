using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SicaLauncher.Models;

namespace SicaLauncher.Services;

public static class EnvironmentDetector
{
    public static Task<EnvironmentReport> DetectAllAsync(LauncherConfig config)
        => Task.Run(() => DetectAll(config));

    public static EnvironmentReport DetectAll(LauncherConfig config)
    {
        var r = new EnvironmentReport
        {
            ExeDirectory = AppContext.BaseDirectory.TrimEnd('\\', '/')
        };

        // 1. Projeto SICA
        DetectProject(config, r);

        // 2. JDK 8 (+ opcionais 17/21)
        DetectJdks(config, r);

        // 3. Maven
        DetectMaven(config, r);

        // 4. WildFly 18
        DetectWildFly(config, r);

        // 5. VS Code + Extensões
        DetectVsCode(config, r);

        // 6. Pastas C:\DESE, .vscode, Build e Deploy
        DetectWorkspaceAndArtifacts(r);

        // 7. Portas ao vivo
        RefreshLiveStatus(r);

        return r;
    }

    public static void RefreshLiveStatus(EnvironmentReport r)
    {
        var activePorts = GetListeningPorts();
        r.IsWildFlyRunning = activePorts.Contains(r.ManagementPort);
        r.IsHttpPortListening = activePorts.Contains(r.HttpPort);
        r.IsDebugPortListening = activePorts.Contains(r.DebugPort);

        if (!string.IsNullOrWhiteSpace(r.WildFlyPath))
        {
            var depDir = Path.Combine(r.WildFlyPath, "standalone", "deployments");
            var appDir = Path.Combine(depDir, "SICA-ear.ear");
            r.HasExplodedDeploy = Directory.Exists(Path.Combine(appDir, "SicaWeb.war"));

            if (File.Exists(appDir + ".deployed")) r.DeployMarkerState = "Publicado (.deployed)";
            else if (File.Exists(appDir + ".isdeploying")) r.DeployMarkerState = "Publicando...";
            else if (File.Exists(appDir + ".dodeploy")) r.DeployMarkerState = "Aguardando WildFly (.dodeploy)";
            else if (File.Exists(appDir + ".failed")) r.DeployMarkerState = "Falhou (.failed)";
            else if (r.HasExplodedDeploy) r.DeployMarkerState = "Exploded pronto (sem marcador)";
            else r.DeployMarkerState = "Não publicado";
        }
    }

    public static HashSet<int> GetListeningPorts()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Select(ep => ep.Port)
                .ToHashSet();
        }
        catch
        {
            return new HashSet<int>();
        }
    }

    private static void DetectProject(LauncherConfig config, EnvironmentReport r)
    {
        var candidates = new List<string>();

        // Prioriza a pasta escolhida explicitamente (ou definida no startup pela pasta do .exe)
        if (!string.IsNullOrWhiteSpace(config.WorkspaceRoot))
            candidates.Add(config.WorkspaceRoot);

        if (TryResolveSicaProject(r.ExeDirectory, out _, out _))
            candidates.Add(r.ExeDirectory);

        candidates.AddRange(new[]
        {
            @"D:\fabrica\projetos\sica",
            @"D:\git\sica",
            @"C:\fabrica\projetos\sica",
            @"C:\git\sica",
            @"C:\dese\sica",
            @"D:\dese\sica",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos", "sica")
        });

        foreach (var cand in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (TryResolveSicaProject(cand, out var wsRoot, out var sicaWeb))
            {
                r.WorkspaceRoot = wsRoot;
                r.SicaWebDir = sicaWeb;
                r.IsDirectRepoLayout = string.Equals(wsRoot, sicaWeb, StringComparison.OrdinalIgnoreCase);

                var layoutDesc = r.IsDirectRepoLayout
                    ? "Repositório direto (raiz = código SICA)"
                    : "Workspace com subpasta sica-web/";

                r.ProjectCheck = new CheckItem
                {
                    Level = CheckLevel.Ok,
                    Summary = "Projeto SICA encontrado",
                    Detail = $"{layoutDesc} • EAR + Web + EJB + Commons OK"
                };
                return;
            }
        }

        r.WorkspaceRoot = !string.IsNullOrWhiteSpace(config.WorkspaceRoot) ? config.WorkspaceRoot : "";
        r.ProjectCheck = new CheckItem
        {
            Level = CheckLevel.Error,
            Summary = "Projeto SICA não encontrado",
            Detail = "Selecione a pasta do repositório SICA (com pom.xml e SICA-ear) ou a pasta pai contendo sica-web."
        };
    }

    public static bool TryResolveSicaProject(string? folder, out string workspaceRoot, out string sicaWebDir)
    {
        workspaceRoot = "";
        sicaWebDir = "";
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return false;

        var full = Path.GetFullPath(folder).TrimEnd('\\', '/');

        // Caso 1: pasta é a própria raiz do repo Git do SICA (tem pom.xml e SICA-ear)
        if (IsSicaCodeRoot(full))
        {
            // Se esta pasta se chama "sica-web" e o pai tem ".vscode" ou "wildfly-Final-1", usa o pai como workspace!
            var dirName = Path.GetFileName(full);
            var parent = Directory.GetParent(full)?.FullName;
            if (string.Equals(dirName, "sica-web", StringComparison.OrdinalIgnoreCase) &&
                parent != null &&
                (Directory.Exists(Path.Combine(parent, ".vscode")) || Directory.Exists(Path.Combine(parent, "wildfly-Final-1"))))
            {
                workspaceRoot = parent;
                sicaWebDir = full;
                return true;
            }

            workspaceRoot = full;
            sicaWebDir = full;
            return true;
        }

        // Caso 2: pasta pai contendo sica-web/
        var subSicaWeb = Path.Combine(full, "sica-web");
        if (IsSicaCodeRoot(subSicaWeb))
        {
            workspaceRoot = full;
            sicaWebDir = subSicaWeb;
            return true;
        }

        // Caso 3: pasta pai contendo sica/
        var subSica = Path.Combine(full, "sica");
        if (IsSicaCodeRoot(subSica))
        {
            workspaceRoot = full;
            sicaWebDir = subSica;
            return true;
        }

        return false;
    }

    private static bool IsSicaCodeRoot(string path) =>
        File.Exists(Path.Combine(path, "pom.xml")) &&
        Directory.Exists(Path.Combine(path, "SICA-ear")) &&
        Directory.Exists(Path.Combine(path, "SICA-web")) &&
        Directory.Exists(Path.Combine(path, "SICA-ejb")) &&
        Directory.Exists(Path.Combine(path, "SICA-commons"));

    private static void DetectJdks(LauncherConfig config, EnvironmentReport r)
    {
        var roots = new[]
        {
            @"C:\sica-tools\jdk8",
            @"C:\sica-tools",
            @"C:\Program Files\Java",
            @"D:\Program Files\Java",
            @"C:\Java",
            @"D:\Java",
            @"C:\Program Files\Eclipse Adoptium",
            @"C:\Program Files\Zulu",
            @"C:\Program Files\Amazon Corretto",
            @"C:\Program Files (x86)\Java"
        };

        var jdk8Candidates = new List<(string Path, int Score)>();

        if (!string.IsNullOrWhiteSpace(config.Jdk8Path) && IsValidJdk8(config.Jdk8Path))
            jdk8Candidates.Add((config.Jdk8Path, 10000));

        var envJavaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(envJavaHome) && IsValidJdk8(envJavaHome))
            jdk8Candidates.Add((envJavaHome, 5000));

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            bool is64 = !root.Contains("(x86)", StringComparison.OrdinalIgnoreCase);
            try
            {
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (IsValidJdk(dir))
                    {
                        if (Regex.IsMatch(name, @"^(jdk1\.8|jdk-?8|zulu-?8|corretto-?1\.8)", RegexOptions.IgnoreCase))
                        {
                            var upd = ExtractJdk8Update(name);
                            var score = (is64 ? 2000 : 100) + upd;
                            jdk8Candidates.Add((dir, score));
                        }
                        else if (string.IsNullOrEmpty(r.Jdk21Path) && Regex.IsMatch(name, @"jdk-?21", RegexOptions.IgnoreCase))
                        {
                            r.Jdk21Path = dir;
                        }
                        else if (string.IsNullOrEmpty(r.Jdk17Path) && Regex.IsMatch(name, @"jdk-?17", RegexOptions.IgnoreCase))
                        {
                            r.Jdk17Path = dir;
                        }
                    }
                }
            }
            catch { /* ignore access errors */ }
        }

        var best = jdk8Candidates
            .GroupBy(c => Path.GetFullPath(c.Path).TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Score).First())
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(best.Path))
        {
            r.Jdk8Path = best.Path;
            var (ver, is64) = ProbeJavaVersion(best.Path);
            r.Jdk8Version = ver;
            r.Jdk8Is64Bit = is64;

            r.Jdk8Check = new CheckItem
            {
                Level = is64 ? CheckLevel.Ok : CheckLevel.Warning,
                Summary = $"JDK 8 encontrado ({ver})",
                Detail = is64
                    ? "64-bit • Compatível com Maven, WildFly 18 e SICA"
                    : "Atenção: JDK 8 de 32-bit detectado (recomendado 64-bit para -Xmx2048M)"
            };
        }
        else
        {
            r.Jdk8Path = config.Jdk8Path;
            r.Jdk8Check = new CheckItem
            {
                Level = CheckLevel.Error,
                Summary = "JDK 8 (1.8) não encontrado",
                Detail = "O SICA exige JDK 1.8 (64-bit) com javac.exe. Aponte a pasta ou instale o JDK 8."
            };
        }
    }

    private static bool IsValidJdk(string path) =>
        File.Exists(Path.Combine(path, "bin", "java.exe")) &&
        File.Exists(Path.Combine(path, "bin", "javac.exe"));

    private static bool IsValidJdk8(string path)
    {
        if (!IsValidJdk(path)) return false;
        var releaseFile = Path.Combine(path, "release");
        if (File.Exists(releaseFile))
        {
            var txt = File.ReadAllText(releaseFile);
            if (txt.Contains("JAVA_VERSION=\"1.8.")) return true;
        }
        var (ver, _) = ProbeJavaVersion(path);
        return ver.StartsWith("1.8.", StringComparison.OrdinalIgnoreCase);
    }

    private static int ExtractJdk8Update(string name)
    {
        var m = Regex.Match(name, @"[_u](\d{2,4})");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    private static (string Version, bool Is64Bit) ProbeJavaVersion(string jdkPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(jdkPath, "bin", "java.exe"),
                Arguments = "-version",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return ("1.8", true);
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(3000);
            var m = Regex.Match(stderr, "\"([^\"]+)\"");
            var ver = m.Success ? m.Groups[1].Value : "1.8";
            var is64 = stderr.Contains("64-Bit", StringComparison.OrdinalIgnoreCase) ||
                       !jdkPath.Contains("(x86)", StringComparison.OrdinalIgnoreCase);
            return (ver, is64);
        }
        catch
        {
            return ("1.8", !jdkPath.Contains("(x86)", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void DetectMaven(LauncherConfig config, EnvironmentReport r)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(config.MavenPath)) candidates.Add(config.MavenPath);

        foreach (var envVar in new[] { "MAVEN_HOME", "M2_HOME" })
        {
            var v = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(v)) candidates.Add(v);
        }

        // PATH
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var seg in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var s = seg.Trim().Trim('"');
            if (File.Exists(Path.Combine(s, "mvn.cmd")))
            {
                var parent = Directory.GetParent(s)?.FullName;
                if (parent != null) candidates.Add(parent);
            }
        }

        var searchBases = new[]
        {
            @"C:\sica-tools",
            @"D:\DESE\ambiente",
            @"D:\fabrica\ambiente",
            @"C:\DESE\ambiente",
            @"C:\fabrica\ambiente",
            Path.Combine(userProfile, "Documents"),
            @"C:\",
            @"D:\",
            @"C:\Program Files\Apache"
        };

        foreach (var b in searchBases)
        {
            if (!Directory.Exists(b)) continue;
            try
            {
                foreach (var dir in Directory.GetDirectories(b, "*maven*"))
                    candidates.Add(dir);
            }
            catch { }
        }

        foreach (var cand in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cand)) continue;
            var full = cand.TrimEnd('\\');
            if (File.Exists(Path.Combine(full, "bin", "mvn.cmd")))
            {
                r.MavenPath = full;
                r.MavenVersion = ReadMavenVersion(full);
                r.MavenCheck = new CheckItem
                {
                    Level = CheckLevel.Ok,
                    Summary = $"Maven encontrado ({r.MavenVersion})",
                    Detail = "bin\\mvn.cmd validado • Pronto para build offline/online"
                };
                return;
            }
        }

        r.MavenPath = config.MavenPath;
        r.MavenCheck = new CheckItem
        {
            Level = CheckLevel.Error,
            Summary = "Apache Maven não encontrado",
            Detail = "Selecione a pasta do Apache Maven (ex.: apache-maven-3.9.5 ou 3.9.9)."
        };
    }

    private static string ReadMavenVersion(string mavenHome)
    {
        try
        {
            var lib = Path.Combine(mavenHome, "lib");
            if (Directory.Exists(lib))
            {
                var core = Directory.GetFiles(lib, "maven-core-*.jar").FirstOrDefault();
                if (core != null)
                {
                    var name = Path.GetFileNameWithoutExtension(core);
                    return name.Replace("maven-core-", "");
                }
            }
        }
        catch { }
        return Path.GetFileName(mavenHome);
    }

    private static void DetectWildFly(LauncherConfig config, EnvironmentReport r)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(config.WildFlyPath))
            candidates.Add(config.WildFlyPath);

        // Prioridade: wildfly-Final-1 dentro do workspace atual
        if (!string.IsNullOrWhiteSpace(r.WorkspaceRoot))
            candidates.Add(Path.Combine(r.WorkspaceRoot, "wildfly-Final-1"));

        // Procura em locais comuns no C: e D:
        var searchBases = new[]
        {
            @"C:\sica-tools",
            @"D:\fabrica\projetos\sica",
            @"C:\dese\servers",
            @"D:\dese\servers",
            @"C:\servers",
            @"D:\servers",
            desktop,
            @"C:\",
            @"D:\"
        };

        foreach (var b in searchBases)
        {
            if (!Directory.Exists(b)) continue;
            try
            {
                foreach (var dir in Directory.GetDirectories(b, "*wildfly*"))
                {
                    candidates.Add(dir);
                    // Alguns zips extraem pasta duplicada (wildfly-18...\wildfly-18...)
                    foreach (var sub in Directory.GetDirectories(dir, "*wildfly*"))
                        candidates.Add(sub);
                }
            }
            catch { }
        }

        // Também consulta preferências de workspaces Eclipse conhecidos
        foreach (var eclipseWs in new[] { @"C:\SICA-SOMENTE", Path.Combine(userProfile, "eclipse-workspace") })
        {
            var prefs = Path.Combine(eclipseWs, @".metadata\.plugins\org.eclipse.core.runtime\.settings\org.eclipse.wst.server.core.prefs");
            if (File.Exists(prefs))
            {
                try
                {
                    var txt = File.ReadAllText(prefs);
                    foreach (Match m in Regex.Matches(txt, @"location\\=""([^""]+)"""))
                    {
                        var loc = m.Groups[1].Value.Replace(@"\:", ":").Replace("/", @"\");
                        candidates.Add(loc);
                    }
                }
                catch { }
            }
        }

        foreach (var cand in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsValidWildFly(cand))
            {
                r.WildFlyPath = Path.GetFullPath(cand).TrimEnd('\\');
                InspectWildFlyXml(r);

                var warnings = new List<string>();
                if (!r.HasSicaDS) warnings.Add("SicaDS não encontrado no standalone.xml");
                if (!string.Equals(r.AmbienteProp, "DESE", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"AMBIENTE={(string.IsNullOrEmpty(r.AmbienteProp) ? "não definido" : r.AmbienteProp)} (recomendado DESE)");
                if (!r.HasIgnorarTarefasPeriodicas) warnings.Add("IGNORAR_TAREFAS_PERIODICAS não definido");
                if (r.ActiveGerenciarFlags.Count > 0)
                    warnings.Add($"Flags físicas ativas: {string.Join(", ", r.ActiveGerenciarFlags)}");

                var dbLabel = string.IsNullOrWhiteSpace(r.CurrentDbName)
                    ? "SicaDS OK"
                    : $"Banco: {r.CurrentDbName} ({r.CurrentDbHost})";

                r.WildFlyCheck = new CheckItem
                {
                    Level = !r.HasSicaDS || string.Equals(r.AmbienteProp, "PROD", StringComparison.OrdinalIgnoreCase)
                        ? CheckLevel.Warning
                        : (warnings.Count > 0 ? CheckLevel.Warning : CheckLevel.Ok),
                    Summary = $"WildFly 18 encontrado (HTTP :{r.HttpPort} • CLI :{r.ManagementPort})",
                    Detail = warnings.Count == 0
                        ? $"{dbLabel} • AMBIENTE={r.AmbienteProp} • Timers desabilitados"
                        : $"{dbLabel} • {string.Join(" • ", warnings)}"
                };
                return;
            }
        }

        r.WildFlyPath = config.WildFlyPath;
        r.WildFlyCheck = new CheckItem
        {
            Level = CheckLevel.Error,
            Summary = "WildFly 18 não encontrado",
            Detail = "Selecione a pasta do WildFly (que contém bin\\standalone.bat e standalone\\configuration\\standalone.xml)."
        };
    }

    public static bool IsValidWildFly(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        File.Exists(Path.Combine(path, "bin", "standalone.bat")) &&
        File.Exists(Path.Combine(path, "bin", "jboss-cli.bat")) &&
        File.Exists(Path.Combine(path, "standalone", "configuration", "standalone.xml"));

    private static void InspectWildFlyXml(EnvironmentReport r)
    {
        var xmlPath = Path.Combine(r.WildFlyPath, "standalone", "configuration", "standalone.xml");
        try
        {
            var doc = XDocument.Load(xmlPath);

            // Socket bindings & port-offset
            var sbg = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "socket-binding-group");
            int offset = ParsePortExpression(sbg?.Attribute("port-offset")?.Value, 0);

            var httpBinding = sbg?.Elements().FirstOrDefault(e =>
                e.Name.LocalName == "socket-binding" && e.Attribute("name")?.Value == "http");
            var mgmtBinding = sbg?.Elements().FirstOrDefault(e =>
                e.Name.LocalName == "socket-binding" && e.Attribute("name")?.Value == "management-http");

            r.HttpPort = ParsePortExpression(httpBinding?.Attribute("port")?.Value, 8080) + offset;
            r.ManagementPort = ParsePortExpression(mgmtBinding?.Attribute("port")?.Value, 9990) + offset;

            // SicaDS (lê apenas URL/host/databaseName, nunca senha)
            var sicaDs = doc.Descendants().FirstOrDefault(e =>
                e.Name.LocalName == "datasource" &&
                (string.Equals(e.Attribute("pool-name")?.Value, "SicaDS", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.Attribute("jndi-name")?.Value, "java:/SicaDS", StringComparison.OrdinalIgnoreCase)));

            r.HasSicaDS = sicaDs != null;
            if (sicaDs != null)
            {
                var connUrl = sicaDs.Elements().FirstOrDefault(e => e.Name.LocalName == "connection-url")?.Value?.Trim() ?? "";
                r.CurrentDbUrl = connUrl;
                var parsed = new SicaDsSettings();
                parsed.ParseFromConnectionUrl(connUrl);
                r.CurrentDbName = parsed.DatabaseName;
                r.CurrentDbHost = string.IsNullOrWhiteSpace(parsed.Host) ? "" : $"{parsed.Host}:{parsed.Port}";
            }

            // System properties (sem ler ou expor senhas)
            var sysProps = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "system-properties");
            if (sysProps != null)
            {
                foreach (var prop in sysProps.Elements().Where(e => e.Name.LocalName == "property"))
                {
                    var name = prop.Attribute("name")?.Value ?? "";
                    var val = prop.Attribute("value")?.Value ?? "";
                    if (string.Equals(name, "AMBIENTE", StringComparison.OrdinalIgnoreCase))
                        r.AmbienteProp = val;
                    else if (string.Equals(name, "IGNORAR_TAREFAS_PERIODICAS", StringComparison.OrdinalIgnoreCase))
                        r.HasIgnorarTarefasPeriodicas = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                    else if (name.StartsWith("GERENCIAR_", StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(val, "true", StringComparison.OrdinalIgnoreCase))
                        r.ActiveGerenciarFlags.Add(name);
                }
            }
        }
        catch { /* fallback defaults */ }
    }

    private static int ParsePortExpression(string? expr, int fallback)
    {
        if (string.IsNullOrWhiteSpace(expr)) return fallback;
        // "${jboss.http.port:8083}" -> 8083
        var m = Regex.Match(expr, @":(\d+)\}");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var p1)) return p1;
        if (int.TryParse(expr.Trim(), out var p2)) return p2;
        return fallback;
    }

    private static void DetectVsCode(LauncherConfig config, EnvironmentReport r)
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.VsCodePath)) candidates.Add(config.VsCodePath);

        candidates.Add(Path.Combine(localApp, @"Programs\Microsoft VS Code\bin\code.cmd"));
        candidates.Add(@"C:\Program Files\Microsoft VS Code\bin\code.cmd");
        candidates.Add(@"C:\Program Files (x86)\Microsoft VS Code\bin\code.cmd");

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var seg in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var c = Path.Combine(seg.Trim().Trim('"'), "code.cmd");
            if (File.Exists(c)) candidates.Add(c);
        }

        r.VsCodeCmdPath = candidates.FirstOrDefault(File.Exists) ?? "";

        // Checa extensões instaladas em ~/.vscode/extensions (instantâneo!)
        var extDir = Path.Combine(userProfile, ".vscode", "extensions");
        if (Directory.Exists(extDir))
        {
            try
            {
                var dirs = Directory.GetDirectories(extDir).Select(Path.GetFileName).Where(n => n != null).ToList();
                r.HasJavaPack = dirs.Any(d => d!.StartsWith("vscjava.vscode-java-pack-", StringComparison.OrdinalIgnoreCase));
                r.HasRedhatJava = dirs.Any(d => d!.StartsWith("redhat.java-", StringComparison.OrdinalIgnoreCase));
                r.HasXmlExtension = dirs.Any(d => d!.StartsWith("redhat.vscode-xml-", StringComparison.OrdinalIgnoreCase));
                r.HasOracleJavaConflict = dirs.Any(d => d!.StartsWith("oracle.oracle-java-", StringComparison.OrdinalIgnoreCase));
                r.HasUpgradeExtensions = dirs.Any(d =>
                    d!.StartsWith("vscjava.vscode-java-upgrade-", StringComparison.OrdinalIgnoreCase) ||
                    d!.StartsWith("vscjava.migrate-java-to-azure-", StringComparison.OrdinalIgnoreCase));

                var redhatDir = Directory.GetDirectories(extDir, "redhat.java-*").FirstOrDefault();
                if (redhatDir != null)
                    r.HasRedhatJavaBundledJre = Directory.Exists(Path.Combine(redhatDir, "jre"));
            }
            catch { }
        }

        if (string.IsNullOrEmpty(r.VsCodeCmdPath))
        {
            r.VsCodeCheck = new CheckItem
            {
                Level = CheckLevel.Warning,
                Summary = "VS Code (code.cmd) não encontrado",
                Detail = "Instale o VS Code ou aponte o arquivo code.cmd para habilitar instalação automática de extensões."
            };
            return;
        }

        var issues = new List<string>();
        if (!r.HasJavaPack || !r.HasRedhatJava) issues.Add("Falta Extension Pack for Java");
        if (!r.HasXmlExtension) issues.Add("Falta redhat.vscode-xml");
        if (r.HasOracleJavaConflict) issues.Add("Conflito: oracle.oracle-java instalada");

        r.VsCodeCheck = new CheckItem
        {
            Level = issues.Count == 0 ? CheckLevel.Ok : CheckLevel.Warning,
            Summary = issues.Count == 0
                ? "VS Code + Extensões Java/XML OK"
                : "VS Code encontrado (ajustes pendentes)",
            Detail = issues.Count == 0
                ? (r.HasRedhatJavaBundledJre
                    ? "Java Pack + XML OK • JRE embutido do Language Server ativo"
                    : "Java Pack + XML instalados • Sem conflitos")
                : string.Join(" • ", issues)
        };
    }

    private static void DetectWorkspaceAndArtifacts(EnvironmentReport r)
    {
        r.HasDeseApkDir = Directory.Exists(@"C:\DESE\apk");
        r.HasDeseSiscomexLogDir = Directory.Exists(@"C:\DESE\log\siscomex");

        if (!string.IsNullOrWhiteSpace(r.SicaWebDir))
        {
            var earTarget = Path.Combine(r.SicaWebDir, "SICA-ear", "target");
            if (Directory.Exists(earTarget))
            {
                var ear = new DirectoryInfo(earTarget)
                    .GetFiles("SICA-ear-*.ear")
                    .OrderByDescending(f => f.LastWriteTime)
                    .FirstOrDefault();
                if (ear != null)
                {
                    r.LatestEarPath = ear.FullName;
                    r.LatestEarTime = ear.LastWriteTime;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(r.WorkspaceRoot))
        {
            var vscDir = Path.Combine(r.WorkspaceRoot, ".vscode");
            var tasksPath = Path.Combine(vscDir, "tasks.json");
            var settingsPath = Path.Combine(vscDir, "settings.json");
            var deployScript = Path.Combine(vscDir, "scripts", "sica-deploy.ps1");

            r.HasVsCodeFolder = File.Exists(tasksPath) && File.Exists(settingsPath) && File.Exists(deployScript);
            if (r.HasVsCodeFolder)
            {
                try
                {
                    var tasksTxt = File.ReadAllText(tasksPath);
                    var jdkEsc = r.Jdk8Path.Replace(@"\", @"\\");
                    var wfEsc = r.WildFlyPath.Replace(@"\", @"\\");
                    var mvnEsc = Path.Combine(r.MavenPath, "bin", "mvn.cmd").Replace(@"\", @"\\");

                    bool jdkMatch = string.IsNullOrEmpty(r.Jdk8Path) || tasksTxt.Contains(jdkEsc, StringComparison.OrdinalIgnoreCase);
                    bool mvnMatch = string.IsNullOrEmpty(r.MavenPath) || tasksTxt.Contains(mvnEsc, StringComparison.OrdinalIgnoreCase);
                    bool wfMatch = string.IsNullOrEmpty(r.WildFlyPath) ||
                                   tasksTxt.Contains(wfEsc, StringComparison.OrdinalIgnoreCase) ||
                                   (tasksTxt.Contains("${workspaceFolder}\\\\wildfly-Final-1") &&
                                    string.Equals(r.WildFlyPath, Path.Combine(r.WorkspaceRoot, "wildfly-Final-1"), StringComparison.OrdinalIgnoreCase));

                    r.VsCodePathsUpToDate = jdkMatch && mvnMatch && wfMatch;
                }
                catch { r.VsCodePathsUpToDate = false; }
            }
        }

        var missing = new List<string>();
        if (!r.HasVsCodeFolder) missing.Add("Pasta .vscode não configurada");
        else if (!r.VsCodePathsUpToDate) missing.Add("Caminhos em .vscode desatualizados");
        if (!r.HasDeseApkDir) missing.Add(@"Falta C:\DESE\apk");
        if (!r.HasDeseSiscomexLogDir) missing.Add(@"Falta C:\DESE\log\siscomex");

        var earInfo = r.LatestEarTime.HasValue
            ? $"EAR pronto ({r.LatestEarTime.Value:dd/MM HH:mm})"
            : "EAR ainda não compilado";

        r.WorkspaceSetupCheck = new CheckItem
        {
            Level = missing.Count == 0 ? CheckLevel.Ok : CheckLevel.Warning,
            Summary = missing.Count == 0
                ? $"Configuração .vscode & C:\\DESE OK"
                : "Configuração do workspace pendente",
            Detail = missing.Count == 0
                ? $"{earInfo} • Pronto para usar no VS Code"
                : $"{string.Join(" • ", missing)} • {earInfo}"
        };
    }
}
