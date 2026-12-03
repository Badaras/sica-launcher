using System.Diagnostics;
using System.Text;
using SicaLauncher.Models;

namespace SicaLauncher.Services;

public class ProcessRunner
{
    private const string DefaultJavaOpts =
        "-Xms256M -Xmx2048M -XX:MetaspaceSize=96M -XX:MaxMetaspaceSize=512m -Djava.net.preferIPv4Stack=true -Djboss.modules.system.pkgs=org.jboss.byteman";

    private Process? _autoSyncProcess;
    public bool IsAutoSyncRunning => _autoSyncProcess is { HasExited: false };

    public static Dictionary<string, string> BuildWildFlyEnv(EnvironmentReport r) => new()
    {
        ["JAVA_HOME"] = r.Jdk8Path,
        ["JBOSS_HOME"] = r.WildFlyPath,
        ["NOPAUSE"] = "true",
        ["JAVA_OPTS"] = DefaultJavaOpts
    };

    public async Task<int> RunCommandAsync(
        string fileName,
        string arguments,
        string? workingDirectory,
        Dictionary<string, string>? envVars,
        Action<string, string> log,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? AppContext.BaseDirectory : workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (envVars != null)
        {
            foreach (var kv in envVars)
                psi.Environment[kv.Key] = kv.Value;
        }

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                var level = ClassifyLine(e.Data, isErr: false);
                log(level, e.Data);
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                // Ignore harmless Node DEP0169 warnings from code.cmd
                if (e.Data.Contains("DEP0169") || e.Data.Contains("trace-deprecation"))
                    return;
                var level = ClassifyLine(e.Data, isErr: true);
                log(level, e.Data);
            }
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        try
        {
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            log("WARN", "Operação cancelada pelo usuário.");
            return -1;
        }
    }

    public async Task<bool> FixVsCodeExtensionsAsync(EnvironmentReport r, Action<string, string> log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.VsCodeCmdPath) || !File.Exists(r.VsCodeCmdPath))
        {
            log("WARN", "VS Code (code.cmd) não encontrado; pulando ajuste de extensões.");
            return false;
        }

        if (r.HasOracleJavaConflict)
        {
            log("INFO", "Removendo extensão conflitante oracle.oracle-java...");
            await RunCommandAsync("cmd.exe", $"/d /c \"\"{r.VsCodeCmdPath}\" --uninstall-extension oracle.oracle-java\"", null, null, log, ct);
        }

        if (!r.HasJavaPack || !r.HasRedhatJava)
        {
            log("INFO", "Instalando Extension Pack for Java (vscjava.vscode-java-pack)...");
            var rc = await RunCommandAsync("cmd.exe", $"/d /c \"\"{r.VsCodeCmdPath}\" --install-extension vscjava.vscode-java-pack\"", null, null, log, ct);
            if (rc != 0) log("WARN", $"Instalação de vscode-java-pack retornou código {rc}.");
        }

        if (!r.HasXmlExtension)
        {
            log("INFO", "Instalando suporte a XML (redhat.vscode-xml)...");
            var rc = await RunCommandAsync("cmd.exe", $"/d /c \"\"{r.VsCodeCmdPath}\" --install-extension redhat.vscode-xml\"", null, null, log, ct);
            if (rc != 0) log("WARN", $"Instalação de redhat.vscode-xml retornou código {rc}.");
        }

        await VsCodeBridgeInstaller.EnsureInstalledAsync(r.VsCodeCmdPath, this, log, ct);

        log("OK", "Extensões do VS Code verificadas/atualizadas.");
        return true;
    }

    public async Task<bool> BuildMavenAsync(EnvironmentReport r, Action<string, string> log, CancellationToken ct)
    {
        var mvn = Path.Combine(r.MavenPath, "bin", "mvn.cmd");
        log("INFO", $"Iniciando build Maven em {r.SicaWebDir} com JDK 8 ({r.Jdk8Version})...");
        var rc = await RunCommandAsync(
            "cmd.exe",
            $"/d /c \"\"{mvn}\" -B clean install -DskipTests\"",
            r.SicaWebDir,
            BuildWildFlyEnv(r),
            log,
            ct);

        if (rc == 0)
        {
            log("OK", "Build Maven concluído com BUILD SUCCESS!");
            return true;
        }
        log("ERR", $"Build Maven falhou (exit {rc}).");
        return false;
    }

    public async Task<bool> RunDeployScriptAsync(EnvironmentReport r, string modo, Action<string, string> log, CancellationToken ct)
    {
        var script = Path.Combine(r.WorkspaceRoot, ".vscode", "scripts", "sica-deploy.ps1");
        if (!File.Exists(script))
        {
            log("INFO", "Scripts .vscode ainda não existem; gerando automaticamente...");
            VsCodeConfigGenerator.GenerateAll(r, log);
        }

        var depDir = Path.Combine(r.WildFlyPath, "standalone", "deployments");
        var args = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Modo {modo} " +
                   $"-SicaWebDir \"{r.SicaWebDir}\" -Deployments \"{depDir}\" " +
                   $"-HttpPort {r.HttpPort} -ManagementPort {r.ManagementPort}";

        log("INFO", $"Executando sica-deploy.ps1 -Modo {modo}...");
        var rc = await RunCommandAsync("powershell.exe", args, r.WorkspaceRoot, BuildWildFlyEnv(r), log, ct);
        return rc == 0;
    }

    public async Task<bool> StartWildFlyAsync(
        EnvironmentReport r,
        bool waitForDeploy,
        bool openInVsCodeTerminal,
        Action<string, string> log,
        CancellationToken ct)
    {
        EnvironmentDetector.RefreshLiveStatus(r);
        if (r.IsWildFlyRunning)
        {
            log("WARN", $"WildFly já está rodando na porta {r.ManagementPort}.");
            return true;
        }

        var envVars = BuildWildFlyEnv(r);
        bool startedInVsCode = false;

        if (openInVsCodeTerminal && !string.IsNullOrWhiteSpace(r.VsCodeCmdPath) && File.Exists(r.VsCodeCmdPath))
        {
            startedInVsCode = await VsCodeBridgeInstaller.TriggerStartWildFlyInVsCodeAsync(r, envVars, this, log, ct);
        }

        if (!startedInVsCode)
        {
            var standaloneBat = Path.Combine(r.WildFlyPath, "bin", "standalone.bat");
            var binDir = Path.Combine(r.WildFlyPath, "bin");

            // Fallback: lança WildFly desacoplado em janela cmd minimizada
            var cmdArgs = $"/d /c start \"WildFly 18 SICA (Debug {r.DebugPort})\" /MIN cmd.exe /d /c \"\"{standaloneBat}\" --debug {r.DebugPort}\"";
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = cmdArgs,
                WorkingDirectory = binDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var kv in envVars)
                psi.Environment[kv.Key] = kv.Value;

            Process.Start(psi);
            log("INFO", $"WildFly iniciado em janela cmd minimizada (--debug {r.DebugPort}). Aguardando inicialização...");
        }
        else
        {
            log("INFO", $"Aguardando inicialização do WildFly no terminal do VS Code (--debug {r.DebugPort})...");
        }

        var startTime = DateTime.Now;
        var maxWait = TimeSpan.FromSeconds(waitForDeploy ? 210 : 90);
        bool serverUpLogged = false;

        while (DateTime.Now - startTime < maxWait)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(1500, ct);
            EnvironmentDetector.RefreshLiveStatus(r);

            if (!serverUpLogged && r.IsWildFlyRunning && r.IsDebugPortListening)
            {
                serverUpLogged = true;
                var sec = (int)(DateTime.Now - startTime).TotalSeconds;
                log("OK", $"WildFly ativo após {sec}s (CLI :{r.ManagementPort}, Debug :{r.DebugPort}, HTTP :{r.HttpPort}).");
                if (!waitForDeploy) return true;

                // Se não há deploy pendente, já está pronto
                var appDir = Path.Combine(r.WildFlyPath, "standalone", "deployments", "SICA-ear.ear");
                if (!File.Exists(appDir + ".dodeploy") && !File.Exists(appDir + ".isdeploying"))
                {
                    if (File.Exists(appDir + ".deployed"))
                    {
                        log("OK", $"SICA já publicado em http://localhost:{r.HttpPort}/");
                    }
                    return true;
                }
                log("INFO", "Aguardando publicação de SICA-ear.ear...");
            }

            if (waitForDeploy && serverUpLogged)
            {
                var appDir = Path.Combine(r.WildFlyPath, "standalone", "deployments", "SICA-ear.ear");
                if (File.Exists(appDir + ".deployed"))
                {
                    var sec = (int)(DateTime.Now - startTime).TotalSeconds;
                    log("OK", $"SICA-ear.ear publicado com sucesso em {sec}s! Acesse http://localhost:{r.HttpPort}/");
                    return true;
                }
                if (File.Exists(appDir + ".failed"))
                {
                    var errTxt = await File.ReadAllTextAsync(appDir + ".failed", ct);
                    log("ERR", "Deploy FALHOU: " + errTxt);
                    return false;
                }
            }
        }

        log("WARN", "Tempo limite atingido aguardando o WildFly. Verifique o server.log.");
        return serverUpLogged;
    }

    public async Task<bool> StopWildFlyAsync(EnvironmentReport r, Action<string, string> log, CancellationToken ct)
    {
        EnvironmentDetector.RefreshLiveStatus(r);
        if (!r.IsWildFlyRunning)
        {
            log("INFO", "WildFly já está parado.");
            return true;
        }

        var cli = Path.Combine(r.WildFlyPath, "bin", "jboss-cli.bat");
        log("INFO", "Enviando comando :shutdown para o WildFly...");
        await RunCommandAsync(
            "cmd.exe",
            $"/d /c \"\"{cli}\" --connect --controller=localhost:{r.ManagementPort} --command=:shutdown\"",
            Path.Combine(r.WildFlyPath, "bin"),
            BuildWildFlyEnv(r),
            log,
            ct);

        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(1000, ct);
            EnvironmentDetector.RefreshLiveStatus(r);
            if (!r.IsWildFlyRunning && !r.IsDebugPortListening)
            {
                log("OK", "WildFly encerrado com sucesso.");
                return true;
            }
        }
        log("WARN", "WildFly ainda respondendo após 30s; verifique a janela do servidor.");
        return false;
    }

    public async Task<bool> TestSicaDSAsync(EnvironmentReport r, Action<string, string> log, CancellationToken ct)
    {
        EnvironmentDetector.RefreshLiveStatus(r);
        if (!r.IsWildFlyRunning)
        {
            log("WARN", "WildFly precisa estar rodando para testar o SicaDS.");
            return false;
        }

        var cli = Path.Combine(r.WildFlyPath, "bin", "jboss-cli.bat");
        log("INFO", "Testando pool de conexão java:/SicaDS...");
        var output = new StringBuilder();
        var rc = await RunCommandAsync(
            "cmd.exe",
            $"/d /c \"\"{cli}\" --connect --controller=localhost:{r.ManagementPort} --command=/subsystem=datasources/data-source=SicaDS:test-connection-in-pool\"",
            Path.Combine(r.WildFlyPath, "bin"),
            BuildWildFlyEnv(r),
            (lvl, line) =>
            {
                output.AppendLine(line);
                log(lvl, line);
            },
            ct);

        bool ok = rc == 0 && output.ToString().Contains("\"success\"");
        log(ok ? "OK" : "ERR", ok ? "Conexão SicaDS validada com sucesso!" : "Falha no teste de conexão SicaDS.");
        return ok;
    }

    public async Task<bool> ApplySicaDSViaCliAndReloadAsync(
        EnvironmentReport r,
        SicaDsSettings s,
        Action<string, string> log,
        CancellationToken ct)
    {
        var cli = Path.Combine(r.WildFlyPath, "bin", "jboss-cli.bat");
        var connUrl = string.IsNullOrWhiteSpace(s.ConnectionUrl) ? s.BuildConnectionUrl() : s.ConnectionUrl.Trim();
        var drv = string.IsNullOrWhiteSpace(s.DriverName) ? "sqlserver" : s.DriverName.Trim();

        static string EscCli(string v) => v.Replace("\\", "\\\\").Replace("\"", "\\\"");

        // Usa arquivo temporário (apagado imediatamente no finally) para não expor senha em argumentos de processo
        var tmpCli = Path.Combine(Path.GetTempPath(), $"sica-ds-{Guid.NewGuid():N}.cli");
        try
        {
            var sb = new StringBuilder();
            if (r.HasSicaDS)
            {
                sb.AppendLine("batch");
                sb.AppendLine($"/subsystem=datasources/data-source=SicaDS:write-attribute(name=connection-url,value=\"{EscCli(connUrl)}\")");
                sb.AppendLine($"/subsystem=datasources/data-source=SicaDS:write-attribute(name=user-name,value=\"{EscCli(s.UserName.Trim())}\")");
                sb.AppendLine($"/subsystem=datasources/data-source=SicaDS:write-attribute(name=password,value=\"{EscCli(s.Password)}\")");
                sb.AppendLine($"/subsystem=datasources/data-source=SicaDS:write-attribute(name=min-pool-size,value={s.MinPoolSize})");
                sb.AppendLine($"/subsystem=datasources/data-source=SicaDS:write-attribute(name=max-pool-size,value={s.MaxPoolSize})");
                sb.AppendLine($"/subsystem=datasources/data-source=SicaDS:write-attribute(name=pool-prefill,value={(s.Prefill ? "true" : "false")})");
                sb.AppendLine("run-batch");
            }
            else
            {
                sb.AppendLine($"/subsystem=datasources/data-source=SicaDS:add(jndi-name=\"java:/SicaDS\",driver-name=\"{EscCli(drv)}\",jta=true,use-ccm=false,connection-url=\"{EscCli(connUrl)}\",user-name=\"{EscCli(s.UserName.Trim())}\",password=\"{EscCli(s.Password)}\",min-pool-size={s.MinPoolSize},max-pool-size={s.MaxPoolSize},pool-prefill={(s.Prefill ? "true" : "false")},validate-on-match=true,check-valid-connection-sql=\"SELECT 1\")");
            }
            sb.AppendLine(":reload");

            await File.WriteAllTextAsync(tmpCli, sb.ToString(), new UTF8Encoding(false), ct);
            log("INFO", $"Aplicando SicaDS via CLI (URL={connUrl}, user={s.UserName.Trim()}) e recarregando WildFly...");

            var rc = await RunCommandAsync(
                "cmd.exe",
                $"/d /c \"\"{cli}\" --connect --controller=localhost:{r.ManagementPort} --file=\"{tmpCli}\"\"",
                Path.Combine(r.WildFlyPath, "bin"),
                BuildWildFlyEnv(r),
                log,
                ct);

            if (rc == 0)
            {
                log("OK", "SicaDS atualizado no standalone.xml e WildFly recarregado com sucesso!");
                return true;
            }
            log("ERR", $"Falha ao aplicar SicaDS via CLI (exit {rc}).");
            return false;
        }
        finally
        {
            try { if (File.Exists(tmpCli)) File.Delete(tmpCli); } catch { }
        }
    }

    public async Task<bool> SwitchDatabaseAndRestartAsync(
        EnvironmentReport r,
        SicaDsSettings newSettings,
        string? profileName,
        bool openInVsCodeTerminal,
        Action<string, string> log,
        CancellationToken ct)
    {
        var label = string.IsNullOrWhiteSpace(profileName) ? newSettings.DatabaseName : $"{profileName} ({newSettings.DatabaseName})";
        log("INFO", $"=== TROCANDO BANCO PARA: {label} ===");

        // 1. Se WildFly estiver rodando, para primeiro de forma limpa
        EnvironmentDetector.RefreshLiveStatus(r);
        if (r.IsWildFlyRunning)
        {
            log("INFO", "Passo 1/3: Parando WildFly atual...");
            var stopped = await StopWildFlyAsync(r, log, ct);
            if (!stopped)
            {
                log("ERR", "Não foi possível parar o WildFly antes de trocar o banco.");
                return false;
            }
            // Pequena folga para liberar arquivo standalone.xml
            await Task.Delay(800, ct);
        }
        else
        {
            log("INFO", "Passo 1/3: WildFly já estava parado.");
        }

        // 2. Grava novo SicaDS no standalone.xml
        log("INFO", $"Passo 2/3: Gravando datasource SicaDS ({newSettings.DatabaseName}) no standalone.xml...");
        OfficialDownloader.ConfigureSicaDS(r.WildFlyPath, newSettings, log);

        // 3. Sobe o WildFly novamente já apontando para o banco certo
        log("INFO", "Passo 3/3: Subindo WildFly novamente com o novo banco...");
        return await StartWildFlyAsync(r, waitForDeploy: true, openInVsCodeTerminal, log, ct);
    }

    public async Task<bool> CleanServerAsync(EnvironmentReport r, Action<string, string> log, CancellationToken ct)
    {
        EnvironmentDetector.RefreshLiveStatus(r);
        if (r.IsWildFlyRunning)
        {
            log("ERR", "Pare o WildFly antes de limpar o servidor.");
            return false;
        }

        var script = Path.Combine(r.WorkspaceRoot, ".vscode", "scripts", "wildfly-limpar.ps1");
        if (!File.Exists(script))
            VsCodeConfigGenerator.GenerateAll(r, log);

        var args = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -JbossHome \"{r.WildFlyPath}\" -ManagementPort {r.ManagementPort} -Confirmacao Sim";
        log("INFO", "Limpando deployments, log, tmp, timer-service-data e wsdl...");
        var rc = await RunCommandAsync("powershell.exe", args, r.WorkspaceRoot, BuildWildFlyEnv(r), log, ct);
        return rc == 0;
    }

    public async Task<bool> GenerateMetamodeloAsync(EnvironmentReport r, Action<string, string> log, CancellationToken ct)
    {
        var script = Path.Combine(r.WorkspaceRoot, ".vscode", "scripts", "sica-metamodelo.ps1");
        if (!File.Exists(script))
            VsCodeConfigGenerator.GenerateAll(r, log);

        var mvn = Path.Combine(r.MavenPath, "bin", "mvn.cmd");
        var args = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -SicaWebDir \"{r.SicaWebDir}\" -MavenCmd \"{mvn}\" -JavaHome \"{r.Jdk8Path}\"";
        log("INFO", "Gerando metamodelo JPA (SICA-commons)...");
        var rc = await RunCommandAsync("powershell.exe", args, r.WorkspaceRoot, BuildWildFlyEnv(r), log, ct);
        return rc == 0;
    }

    public void ToggleAutoSync(EnvironmentReport r, Action<string, string> log, Action onStateChanged)
    {
        if (IsAutoSyncRunning)
        {
            StopAutoSync(log);
            onStateChanged();
            return;
        }

        var script = Path.Combine(r.WorkspaceRoot, ".vscode", "scripts", "sica-deploy.ps1");
        if (!File.Exists(script))
            VsCodeConfigGenerator.GenerateAll(r, log);

        var depDir = Path.Combine(r.WildFlyPath, "standalone", "deployments");
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Modo Watch " +
                        $"-SicaWebDir \"{r.SicaWebDir}\" -Deployments \"{depDir}\" " +
                        $"-HttpPort {r.HttpPort} -ManagementPort {r.ManagementPort}",
            WorkingDirectory = r.WorkspaceRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) log("SYNC", e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) log("ERR", e.Data); };
        proc.Exited += (_, _) =>
        {
            log("INFO", "Auto-sync encerrado.");
            onStateChanged();
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _autoSyncProcess = proc;
        log("OK", "Auto-sync iniciado (observando webapp e classes de SICA-web/SICA-ejb).");
        onStateChanged();
    }

    public void StopAutoSync(Action<string, string>? log = null)
    {
        try
        {
            if (_autoSyncProcess is { HasExited: false })
            {
                _autoSyncProcess.Kill(entireProcessTree: true);
                log?.Invoke("INFO", "Auto-sync parado.");
            }
        }
        catch { }
        finally
        {
            _autoSyncProcess?.Dispose();
            _autoSyncProcess = null;
        }
    }

    public static void OpenVsCode(EnvironmentReport r, Action<string, string> log)
    {
        if (string.IsNullOrWhiteSpace(r.VsCodeCmdPath) || !File.Exists(r.VsCodeCmdPath))
        {
            log("ERR", "VS Code (code.cmd) não encontrado.");
            return;
        }
        if (string.IsNullOrWhiteSpace(r.WorkspaceRoot) || !Directory.Exists(r.WorkspaceRoot))
        {
            log("ERR", "Pasta do projeto SICA não definida.");
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /c \"\"{r.VsCodeCmdPath}\" \"{r.WorkspaceRoot}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        log("OK", $"VS Code aberto em {r.WorkspaceRoot}");
    }

    public static void OpenBrowser(EnvironmentReport r, Action<string, string> log)
    {
        var url = $"http://localhost:{r.HttpPort}/";
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        log("INFO", $"Abrindo navegador em {url}");
    }

    public static void OpenFolder(string path, Action<string, string> log)
    {
        if (!Directory.Exists(path))
        {
            log("WARN", $"Pasta não existe: {path}");
            return;
        }
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
    }

    private static string ClassifyLine(string line, bool isErr)
    {
        if (line.Contains("BUILD SUCCESS") || line.Contains("Publicado:") || line.Contains("\"success\""))
            return "OK";
        if (line.Contains("[ERROR]") || line.Contains("BUILD FAILURE") || line.Contains("FALHOU") || line.Contains("Exception"))
            return "ERR";
        if (line.Contains("[WARNING]") || line.Contains("ATENÇÃO") || line.Contains("Dica:") || line.Contains("Yellow"))
            return "WARN";
        return isErr ? "WARN" : "RAW";
    }
}
