using System.Text;
using System.Xml.Linq;
using SicaLauncher.Models;

namespace SicaLauncher.Services;

public static class VsCodeConfigGenerator
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static void GenerateAll(EnvironmentReport report, Action<string, string> log)
    {
        if (string.IsNullOrWhiteSpace(report.WorkspaceRoot) || string.IsNullOrWhiteSpace(report.SicaWebDir))
            throw new InvalidOperationException("Pasta do projeto SICA não definida.");
        if (string.IsNullOrWhiteSpace(report.Jdk8Path))
            throw new InvalidOperationException("Caminho do JDK 8 não definido.");
        if (string.IsNullOrWhiteSpace(report.MavenPath))
            throw new InvalidOperationException("Caminho do Maven não definido.");
        if (string.IsNullOrWhiteSpace(report.WildFlyPath))
            throw new InvalidOperationException("Caminho do WildFly não definido.");

        // 1. Pastas C:\DESE auxiliares
        Directory.CreateDirectory(@"C:\DESE\apk");
        Directory.CreateDirectory(@"C:\DESE\log\siscomex");
        log("OK", @"Pastas auxiliares garantidas: C:\DESE\apk e C:\DESE\log\siscomex");

        // 2. Estrutura .vscode\scripts
        var vscDir = Path.Combine(report.WorkspaceRoot, ".vscode");
        var scriptsDir = Path.Combine(vscDir, "scripts");
        Directory.CreateDirectory(scriptsDir);

        // 3. Scripts PowerShell adaptados
        File.WriteAllText(Path.Combine(scriptsDir, "sica-deploy.ps1"), BuildDeployScript(report), Utf8NoBom);
        File.WriteAllText(Path.Combine(scriptsDir, "sica-metamodelo.ps1"), BuildMetamodeloScript(report), Utf8NoBom);
        File.WriteAllText(Path.Combine(scriptsDir, "wildfly-limpar.ps1"), BuildLimparScript(report), Utf8NoBom);
        log("OK", @"Scripts gerados em .vscode\scripts (sica-deploy.ps1, sica-metamodelo.ps1, wildfly-limpar.ps1)");

        // 4. Arquivos JSON do VS Code
        File.WriteAllText(Path.Combine(vscDir, "settings.json"), BuildSettingsJson(report), Utf8NoBom);
        File.WriteAllText(Path.Combine(vscDir, "tasks.json"), BuildTasksJson(report), Utf8NoBom);
        File.WriteAllText(Path.Combine(vscDir, "launch.json"), BuildLaunchJson(), Utf8NoBom);
        File.WriteAllText(Path.Combine(vscDir, "extensions.json"), BuildExtensionsJson(), Utf8NoBom);
        log("OK", $"Arquivos .vscode gerados em {vscDir} (WildFly em {report.WildFlyPath}, HTTP :{report.HttpPort})");

        // 5. Proteção local do Git (.git/info/exclude) caso a raiz do workspace seja o próprio repo Git
        ProtectGitLocalExclude(report.WorkspaceRoot, log);
    }

    public static void EnsureIgnorarTarefasPeriodicasInXml(EnvironmentReport report, Action<string, string> log)
    {
        if (string.IsNullOrWhiteSpace(report.WildFlyPath)) return;
        var xmlPath = Path.Combine(report.WildFlyPath, "standalone", "configuration", "standalone.xml");
        if (!File.Exists(xmlPath)) return;

        var doc = XDocument.Load(xmlPath, LoadOptions.PreserveWhitespace);
        var root = doc.Root;
        if (root == null) return;
        var ns = root.Name.Namespace;

        var sysProps = root.Elements().FirstOrDefault(e => e.Name.LocalName == "system-properties");
        var existing = sysProps?.Elements().FirstOrDefault(e =>
            e.Name.LocalName == "property" &&
            string.Equals(e.Attribute("name")?.Value, "IGNORAR_TAREFAS_PERIODICAS", StringComparison.OrdinalIgnoreCase));

        if (existing != null && string.Equals(existing.Attribute("value")?.Value, "true", StringComparison.OrdinalIgnoreCase))
        {
            log("INFO", "IGNORAR_TAREFAS_PERIODICAS=true já estava configurado no standalone.xml.");
            return;
        }

        var backup = xmlPath + ".bak-sicalauncher";
        if (!File.Exists(backup))
        {
            File.Copy(xmlPath, backup);
            log("INFO", $"Backup do standalone.xml criado em {backup}");
        }

        if (sysProps == null)
        {
            sysProps = new XElement(ns + "system-properties");
            var extensions = root.Elements().FirstOrDefault(e => e.Name.LocalName == "extensions");
            if (extensions != null) extensions.AddAfterSelf(new XText("\n\n    "), sysProps);
            else root.AddFirst(sysProps);
        }

        if (existing != null)
        {
            existing.SetAttributeValue("value", "true");
        }
        else
        {
            sysProps.Add(
                new XText("\n        "),
                new XElement(ns + "property",
                    new XAttribute("name", "IGNORAR_TAREFAS_PERIODICAS"),
                    new XAttribute("value", "true")),
                new XText("\n    "));
        }

        doc.Save(xmlPath);
        log("OK", "Propriedade IGNORAR_TAREFAS_PERIODICAS=true adicionada ao standalone.xml.");
    }

    private static void ProtectGitLocalExclude(string workspaceRoot, Action<string, string> log)
    {
        var gitDir = Path.Combine(workspaceRoot, ".git");
        if (!Directory.Exists(gitDir)) return;

        var infoDir = Path.Combine(gitDir, "info");
        Directory.CreateDirectory(infoDir);
        var excludeFile = Path.Combine(infoDir, "exclude");

        var current = File.Exists(excludeFile) ? File.ReadAllText(excludeFile) : "";
        var exeName = Path.GetFileName(Environment.ProcessPath ?? "SicaLauncher.exe");
        var entries = new[] { ".vscode/", exeName };

        var toAdd = entries
            .Where(e => !current.Split('\n').Any(line => line.Trim().Equals(e, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (toAdd.Count > 0)
        {
            var sb = new StringBuilder(current);
            if (sb.Length > 0 && !current.EndsWith('\n')) sb.AppendLine();
            sb.AppendLine("# Adicionado localmente pelo SicaLauncher (não altera .gitignore)");
            foreach (var item in toAdd) sb.AppendLine(item);
            File.WriteAllText(excludeFile, sb.ToString(), Utf8NoBom);
            log("OK", $"Proteção Git local atualizada em .git\\info\\exclude ({string.Join(", ", toAdd)})");
        }
    }

    private static string Esc(string path) => path.Replace(@"\", @"\\");

    private static string BuildSettingsJson(EnvironmentReport r)
    {
        var mvnCmd = Path.Combine(r.MavenPath, "bin", "mvn.cmd");
        var runtimes = new List<string>
        {
            $"    {{\n      \"name\": \"JavaSE-1.8\",\n      \"path\": \"{Esc(r.Jdk8Path)}\",\n      \"default\": true\n    }}"
        };
        if (!string.IsNullOrWhiteSpace(r.Jdk17Path))
            runtimes.Add($"    {{\n      \"name\": \"JavaSE-17\",\n      \"path\": \"{Esc(r.Jdk17Path)}\"\n    }}");
        if (!string.IsNullOrWhiteSpace(r.Jdk21Path))
            runtimes.Add($"    {{\n      \"name\": \"JavaSE-21\",\n      \"path\": \"{Esc(r.Jdk21Path)}\"\n    }}");

        var lsJavaLine = (!r.HasRedhatJavaBundledJre && !string.IsNullOrWhiteSpace(r.Jdk21Path))
            ? $"  \"java.jdt.ls.java.home\": \"{Esc(r.Jdk21Path)}\",\n"
            : "  // Language server (redhat.java) usa o JRE embutido da extensão; o projeto compila/roda em Java 8.\n";

        var confExcl = r.IsDirectRepoLayout ? "**/conf/**" : "**/sica-web/conf/**";
        var repoLocalExcl = r.IsDirectRepoLayout ? "repositorio-local" : "sica-web/repositorio-local";

        return $$"""
{
{{lsJavaLine}}  "java.configuration.runtimes": [
{{string.Join(",\n", runtimes)}}
  ],

  // Importação: somente Maven (pom.xml). O build.gradle do SICA-commons-mobile é do lado Android.
  "java.import.maven.enabled": true,
  "java.import.gradle.enabled": false,
  "java.import.exclusions": [
    "**/node_modules/**",
    "**/.metadata/**",
    "**/archetype-resources/**",
    "**/META-INF/maven/**",
    "**/target/**",
    "**/wildfly-Final-1/**",
    "**/repositorio-local/**",
    "{{confExcl}}"
  ],
  "java.import.generatesMetadataFilesAtProjectRoot": false,
  "java.configuration.updateBuildConfiguration": "interactive",
  "java.jdt.ls.vmargs": "-XX:+UseParallelGC -XX:GCTimeRatio=4 -XX:AdaptiveSizePolicyWeight=90 -Dsun.zip.disableMemoryMapping=true -Xmx3G -Xms256m",

  // Maven
  "maven.executable.path": "{{Esc(mvnCmd)}}",
  "maven.terminal.customEnv": [
    {
      "environmentVariable": "JAVA_HOME",
      "value": "{{Esc(r.Jdk8Path)}}"
    }
  ],

  // Debug
  "java.debug.settings.hotCodeReplace": "auto",

  "files.encoding": "utf8",
  "files.exclude": {
    "**/.classpath": true,
    "**/.project": true,
    "**/.settings": true,
    "**/.factorypath": true
  },
  "files.watcherExclude": {
    "**/wildfly-Final-1/standalone/deployments/**": true,
    "**/wildfly-Final-1/standalone/tmp/**": true,
    "**/wildfly-Final-1/standalone/data/**": true,
    "**/wildfly-Final-1/standalone/log/**": true,
    "**/wildfly-Final-1/modules/**": true,
    "**/target/*.ear": true
  },
  "search.exclude": {
    "**/target": true,
    "wildfly-Final-1/modules": true,
    "wildfly-Final-1/standalone/data": true,
    "wildfly-Final-1/standalone/tmp": true,
    "{{repoLocalExcl}}": true
  },
  "java.compile.nullAnalysis.mode": "disabled"
}
""";
    }

    private static string BuildTasksJson(EnvironmentReport r)
    {
        var mvnCmd = Path.Combine(r.MavenPath, "bin", "mvn.cmd");
        var deployDir = Path.Combine(r.WildFlyPath, "standalone", "deployments");
        var standaloneBat = Path.Combine(r.WildFlyPath, "bin", "standalone.bat");
        var cliBat = Path.Combine(r.WildFlyPath, "bin", "jboss-cli.bat");
        var serverLog = Path.Combine(r.WildFlyPath, "standalone", "log", "server.log");

        return $$"""
{
  "version": "2.0.0",
  "options": {
    "env": {
      "JAVA_HOME": "{{Esc(r.Jdk8Path)}}",
      "JBOSS_HOME": "{{Esc(r.WildFlyPath)}}",
      "NOPAUSE": "true",
      "JAVA_OPTS": "-Xms256M -Xmx2048M -XX:MetaspaceSize=96M -XX:MaxMetaspaceSize=512m -Djava.net.preferIPv4Stack=true -Djboss.modules.system.pkgs=org.jboss.byteman"
    },
    "shell": {
      "executable": "cmd.exe",
      "args": ["/d", "/c"]
    }
  },
  "tasks": [
    {
      "label": "SICA: build (mvn clean install)",
      "type": "shell",
      "command": "\"{{Esc(mvnCmd)}}\" -B clean install -DskipTests",
      "options": { "cwd": "{{Esc(r.SicaWebDir)}}" },
      "group": { "kind": "build", "isDefault": true },
      "problemMatcher": []
    },
    {
      "label": "SICA: deploy (exploded)",
      "type": "shell",
      "command": "powershell.exe",
      "args": [
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "${workspaceFolder}\\.vscode\\scripts\\sica-deploy.ps1",
        "-Modo", "Completo",
        "-SicaWebDir", "{{Esc(r.SicaWebDir)}}",
        "-Deployments", "{{Esc(deployDir)}}",
        "-HttpPort", "{{r.HttpPort}}",
        "-ManagementPort", "{{r.ManagementPort}}"
      ],
      "problemMatcher": []
    },
    {
      "label": "SICA: recompilar no VS Code (ECJ)",
      "type": "shell",
      "command": "echo",
      "args": ["Compilacao completa do VS Code concluida (status ${input:compilarVSCode})."],
      "problemMatcher": []
    },
    {
      "label": "SICA: gerar metamodelo JPA (SICA-commons)",
      "type": "shell",
      "command": "powershell.exe",
      "args": [
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "${workspaceFolder}\\.vscode\\scripts\\sica-metamodelo.ps1",
        "-SicaWebDir", "{{Esc(r.SicaWebDir)}}"
      ],
      "problemMatcher": []
    },
    {
      "label": "SICA: build + deploy",
      "dependsOrder": "sequence",
      "dependsOn": ["SICA: build (mvn clean install)", "SICA: recompilar no VS Code (ECJ)", "SICA: deploy (exploded)"],
      "problemMatcher": []
    },
    {
      "label": "SICA: redeploy rápido (sem Maven)",
      "type": "shell",
      "command": "powershell.exe",
      "args": [
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "${workspaceFolder}\\.vscode\\scripts\\sica-deploy.ps1",
        "-Modo", "Redeploy",
        "-SicaWebDir", "{{Esc(r.SicaWebDir)}}",
        "-Deployments", "{{Esc(deployDir)}}",
        "-HttpPort", "{{r.HttpPort}}",
        "-ManagementPort", "{{r.ManagementPort}}"
      ],
      "problemMatcher": []
    },
    {
      "label": "SICA: iniciar desenvolvimento",
      "dependsOn": ["WildFly: iniciar (se necessário)", "SICA: auto-sync (web + java)"],
      "problemMatcher": []
    },
    {
      "label": "WildFly: iniciar (se necessário)",
      "type": "shell",
      "command": "powershell.exe",
      "args": [
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "${workspaceFolder}\\.vscode\\scripts\\sica-deploy.ps1",
        "-Modo", "Iniciar",
        "-SicaWebDir", "{{Esc(r.SicaWebDir)}}",
        "-Deployments", "{{Esc(deployDir)}}",
        "-HttpPort", "{{r.HttpPort}}",
        "-ManagementPort", "{{r.ManagementPort}}"
      ],
      "isBackground": true,
      "problemMatcher": {
        "owner": "wildfly",
        "pattern": { "regexp": "^__nunca__$" },
        "background": {
          "activeBegins": true,
          "beginsPattern": ".",
          "endsPattern": "Listening for transport dt_socket|SICA-INICIO-OK"
        }
      },
      "presentation": { "panel": "dedicated", "reveal": "always" }
    },
    {
      "label": "SICA: auto-sync (web + java)",
      "type": "shell",
      "command": "powershell.exe",
      "args": [
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "${workspaceFolder}\\.vscode\\scripts\\sica-deploy.ps1",
        "-Modo", "Watch",
        "-SicaWebDir", "{{Esc(r.SicaWebDir)}}",
        "-Deployments", "{{Esc(deployDir)}}",
        "-HttpPort", "{{r.HttpPort}}",
        "-ManagementPort", "{{r.ManagementPort}}"
      ],
      "isBackground": true,
      "problemMatcher": {
        "owner": "sica-sync",
        "pattern": { "regexp": "^__nunca__$" },
        "background": { "activeBegins": true, "beginsPattern": ".", "endsPattern": "Observando" }
      },
      "presentation": { "panel": "dedicated", "reveal": "silent" }
    },
    {
      "label": "WildFly: iniciar (debug 8787)",
      "type": "shell",
      "command": "\"{{Esc(standaloneBat)}}\" --debug 8787",
      "isBackground": true,
      "problemMatcher": {
        "owner": "wildfly",
        "pattern": { "regexp": "^__nunca__$" },
        "background": {
          "activeBegins": true,
          "beginsPattern": "Calling|JBoss Bootstrap Environment",
          "endsPattern": "Listening for transport dt_socket"
        }
      },
      "presentation": { "panel": "dedicated", "reveal": "always" }
    },
    {
      "label": "WildFly: parar",
      "type": "shell",
      "command": "\"{{Esc(cliBat)}}\" --connect --command=:shutdown",
      "problemMatcher": []
    },
    {
      "label": "WildFly: acompanhar server.log",
      "type": "shell",
      "command": "powershell.exe",
      "args": [
        "-NoProfile",
        "-Command",
        "Get-Content '{{Esc(serverLog)}}' -Tail 200 -Wait"
      ],
      "isBackground": true,
      "problemMatcher": [],
      "presentation": { "panel": "dedicated", "reveal": "always" }
    },
    {
      "label": "WildFly: limpar servidor",
      "type": "shell",
      "command": "powershell.exe",
      "args": [
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "${workspaceFolder}\\.vscode\\scripts\\wildfly-limpar.ps1",
        "-JbossHome", "{{Esc(r.WildFlyPath)}}",
        "-Confirmacao", "${input:confirmarLimpeza}"
      ],
      "problemMatcher": []
    }
  ],
  "inputs": [
    {
      "id": "compilarVSCode",
      "type": "command",
      "command": "java.workspace.compile",
      "args": true
    },
    {
      "id": "confirmarLimpeza",
      "type": "pickString",
      "description": "Apagar deployments, log, tmp, timer-service-data e wsdl do WildFly? (o servidor precisa estar parado)",
      "options": ["Não", "Sim"],
      "default": "Não"
    }
  ]
}
""";
    }

    private static string BuildLaunchJson() => """
{
  "version": "0.2.0",
  "configurations": [
    {
      "name": "SICA: desenvolver",
      "type": "java",
      "request": "attach",
      "hostName": "localhost",
      "port": 8787,
      "timeout": 120000,
      "preLaunchTask": "SICA: iniciar desenvolvimento"
    },
    {
      "name": "WildFly: iniciar + debug (8787)",
      "type": "java",
      "request": "attach",
      "hostName": "localhost",
      "port": 8787,
      "preLaunchTask": "WildFly: iniciar (debug 8787)"
    },
    {
      "name": "WildFly: anexar debug + auto-sync",
      "type": "java",
      "request": "attach",
      "hostName": "localhost",
      "port": 8787,
      "preLaunchTask": "SICA: auto-sync (web + java)"
    },
    {
      "name": "WildFly: anexar debug (servidor já iniciado)",
      "type": "java",
      "request": "attach",
      "hostName": "localhost",
      "port": 8787
    },
    {
      "name": "Executar arquivo atual (testes REST manuais)",
      "type": "java",
      "request": "launch",
      "mainClass": "${file}"
    }
  ]
}
""";

    private static string BuildExtensionsJson() => """
{
  "recommendations": [
    "vscjava.vscode-java-pack",
    "redhat.java",
    "vscjava.vscode-java-debug",
    "vscjava.vscode-maven",
    "vscjava.vscode-java-dependency",
    "redhat.vscode-xml"
  ],
  "unwantedRecommendations": [
    "vscjava.vscode-gradle",
    "oracle.oracle-java"
  ]
}
""";

    private static string BuildDeployScript(EnvironmentReport r)
    {
        var defSica = r.SicaWebDir.Replace("'", "''");
        var defDep = Path.Combine(r.WildFlyPath, "standalone", "deployments").Replace("'", "''");
        return $$"""
param(
    [ValidateSet('Completo', 'Sync', 'Redeploy', 'Iniciar', 'Watch')]
    [string]$Modo = 'Completo',
    [string]$Deployments = '{{defDep}}',
    [int]$TimeoutSegundos = 300,
    [switch]$SemAguardar,
    [switch]$AutoRedeploy,
    [int]$DebounceMs = 1500,
    [int]$LimiteLote = 300,
    [string]$SicaWebDir = '{{defSica}}',
    [int]$HttpPort = {{r.HttpPort}},
    [int]$ManagementPort = {{r.ManagementPort}},
    [switch]$SemCommons
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$SicaWeb     = $SicaWebDir
$NomeApp     = 'SICA-ear.ear'
$App         = Join-Path $Deployments $NomeApp
$War         = Join-Path $App 'SicaWeb.war'
$Ejb         = Join-Path $App 'SicaServer.jar'
$WebappSrc   = Join-Path $SicaWeb 'SICA-web\src\main\webapp'
$WebClasses  = Join-Path $SicaWeb 'SICA-web\target\classes'
$EjbClasses  = Join-Path $SicaWeb 'SICA-ejb\target\classes'

function Escrever([string]$msg, [string]$cor = 'Gray') { Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $msg) -ForegroundColor $cor }

function Test-ServidorAtivo {
    if ($SemAguardar) { return $false }
    return [bool](Get-NetTCPConnection -State Listen -LocalPort $ManagementPort -ErrorAction SilentlyContinue)
}

function Aguardar-Marcador([string[]]$sufixos) {
    $limite = (Get-Date).AddSeconds($TimeoutSegundos)
    while ((Get-Date) -lt $limite) {
        foreach ($s in $sufixos) { if (Test-Path "$App$s") { return $s } }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

function Repetir([scriptblock]$acao, [string]$descricao) {
    for ($i = 1; $i -le 20; $i++) {
        try { & $acao; return } catch {
            if ($i -eq 20) { throw "Falha ao $descricao após $i tentativas: $($_.Exception.Message)" }
            Start-Sleep -Milliseconds 500
        }
    }
}

function Expandir-Arquivo([string]$arquivo) {
    $zip = "$arquivo.zip-tmp"
    Repetir { Move-Item -LiteralPath $arquivo -Destination $zip -Force -ErrorAction Stop } "renomear $(Split-Path $arquivo -Leaf)"
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $arquivo)
    Repetir { Remove-Item -LiteralPath $zip -Force -ErrorAction Stop } "remover $(Split-Path $arquivo -Leaf)"
}

function Ativar-RefreshFacelets {
    $webXml = Join-Path $War 'WEB-INF\web.xml'
    $conteudo = [IO.File]::ReadAllText($webXml)
    if ($conteudo -match 'javax\.faces\.FACELETS_REFRESH_PERIOD') { return }
    $param = "<context-param>`r`n`t`t<!-- adicionado pelo deploy de desenvolvimento (SicaLauncher) -->`r`n`t`t<param-name>javax.faces.FACELETS_REFRESH_PERIOD</param-name>`r`n`t`t<param-value>0</param-value>`r`n`t</context-param>`r`n`t"
    $regex = New-Object System.Text.RegularExpressions.Regex('<context-param>')
    $conteudo = $regex.Replace($conteudo, $param + '<context-param>', 1)
    [IO.File]::WriteAllText($webXml, $conteudo, (New-Object System.Text.UTF8Encoding($false)))
    Escrever 'web.xml publicado: FACELETS_REFRESH_PERIOD=0 (recarga imediata de .xhtml no servidor)'
}

function Copiar([string]$origem, [string]$destino, [string[]]$excluirArquivos = @()) {
    if (-not (Test-Path $origem)) { Escrever "Origem inexistente, ignorada: $origem" 'Yellow'; return }
    $roboArgs = @($origem, $destino, '/E', '/XO', '/NJH', '/NJS', '/NP', '/NDL', '/R:1', '/W:1')
    if ($excluirArquivos.Count -gt 0) { $roboArgs += '/XF'; $roboArgs += $excluirArquivos }
    $saida = & robocopy @roboArgs
    if ($LASTEXITCODE -ge 8) { throw "robocopy falhou ($LASTEXITCODE): $origem -> $destino" }
    $copiados = @($saida | Where-Object { $_ -match '\S' }).Count
    Escrever ("{0} arquivo(s) atualizado(s) em {1}" -f $copiados, (Split-Path $destino -Leaf))
}

function Get-Compilador([string]$dir) {
    $r = @{ ECJ = 0; Javac = 0; ComErro = @() }
    if (-not (Test-Path $dir)) { return $r }
    foreach ($f in Get-ChildItem $dir -Recurse -Filter '*.class' -File) {
        $txt = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($f.FullName))
        if ($txt.Contains('ENUM$VALUES')) { $r.ECJ++ } elseif ($txt.Contains('$VALUES')) { $r.Javac++ }
        if ($txt.Contains('Unresolved compilation')) { $r.ComErro += $f.FullName.Substring($dir.Length).TrimStart('\') }
    }
    return $r
}

function Verificar-ClassesVSCode {
    $ok = $true
    foreach ($m in 'SICA-web', 'SICA-ejb', 'SICA-commons') {
        $c = Get-Compilador (Join-Path $SicaWeb "$m\target\classes")
        if ($c.Javac -gt 0) {
            $ok = $false
            Escrever ("{0}: {1} enum(s) compilada(s) pelo Maven (javac) em target\classes." -f $m, $c.Javac) 'Yellow'
        }
    }
    if (-not $ok) {
        Escrever 'Dica: rode a task "SICA: recompilar no VS Code (ECJ)" e depois "SICA: redeploy rápido" para hot code replace.' 'Yellow'
    }
    return $ok
}

function Montar-Jar([string]$origem, [string]$jar) {
    $tmp = "$jar.novo"
    if (Test-Path $tmp) { Remove-Item $tmp -Force }
    $zip = [IO.Compression.ZipFile]::Open($tmp, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $base = (Resolve-Path $origem).Path.TrimEnd('\') + '\'
        foreach ($d in Get-ChildItem $origem -Recurse -Directory) {
            $zip.CreateEntry($d.FullName.Substring($base.Length).Replace('\', '/') + '/') | Out-Null
        }
        foreach ($f in Get-ChildItem $origem -Recurse -File) {
            $nome = $f.FullName.Substring($base.Length).Replace('\', '/')
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $f.FullName, $nome) | Out-Null
        }
    } finally { $zip.Dispose() }
    Repetir { Move-Item -LiteralPath $tmp -Destination $jar -Force -ErrorAction Stop } "substituir $(Split-Path $jar -Leaf)"
}

function Sobrepor-ClassesVSCode {
    $erros = @()
    foreach ($m in 'SICA-web', 'SICA-ejb', 'SICA-commons') {
        $erros += (Get-Compilador (Join-Path $SicaWeb "$m\target\classes")).ComErro | ForEach-Object { "$m\$_" }
    }
    if ($erros.Count -gt 0) {
        Escrever "$($erros.Count) classe(s) compilada(s) COM ERRO pelo VS Code. Classes do Maven mantidas:" 'Red'
        $erros | Select-Object -First 10 | ForEach-Object { Escrever "  $_" 'Red' }
        return
    }
    Escrever 'Sobrepondo classes compiladas (SICA-web, SICA-ejb, SICA-commons)...'
    foreach ($par in @(@($WebClasses, (Join-Path $War 'WEB-INF\classes')), @($EjbClasses, $Ejb))) {
        if (-not (Test-Path $par[0])) { continue }
        & robocopy $par[0] $par[1] /E /IS /IT /NJH /NJS /NP /NDL /NFL /R:1 /W:1 | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy falhou ($LASTEXITCODE): $($par[0])" }
    }
    if (-not $SemCommons) {
        $commonsClasses = Join-Path $SicaWeb 'SICA-commons\target\classes'
        $jar = Get-ChildItem (Join-Path $App 'lib') -Filter 'SICA-commons-*.jar' -ErrorAction SilentlyContinue |
               Where-Object { $_.Name -match '^SICA-commons-\d' } | Select-Object -First 1
        if ($jar -and (Test-Path (Join-Path $commonsClasses 'META-INF\persistence.xml'))) {
            Montar-Jar $commonsClasses $jar.FullName
            Escrever "lib\$($jar.Name) remontado a partir de SICA-commons\target\classes"
        }
    }
    Verificar-ClassesVSCode | Out-Null
}

function Exigir-Exploded {
    if (-not (Test-Path $War -PathType Container)) {
        throw "Deploy exploded não encontrado em $App. Rode antes o Deploy Exploded."
    }
}

function Sincronizar {
    Exigir-Exploded
    Copiar $WebappSrc $War @('web.xml')
    Copiar $WebClasses (Join-Path $War 'WEB-INF\classes')
    Copiar $EjbClasses $Ejb
}

function Redeploy-Marcador([switch]$NaoEncerrar) {
    $ativo = Test-ServidorAtivo
    foreach ($m in '.deployed', '.failed', '.undeployed', '.skipdeploy') { Remove-Item "$App$m" -Force -ErrorAction SilentlyContinue }
    Set-Content -Path "$App.dodeploy" -Value $NomeApp -Encoding ASCII
    if (-not $ativo) { Escrever 'Servidor parado: o deploy ocorrerá quando o WildFly iniciar.' 'Yellow'; return }
    Escrever 'Aguardando o WildFly publicar...'
    $r = Aguardar-Marcador @('.deployed', '.failed')
    switch ($r) {
        '.deployed' { Escrever "Publicado: http://localhost:$HttpPort/" 'Green' }
        '.failed'   { Escrever ("FALHOU: " + (Get-Content "$App.failed" -Raw)) 'Red'; if (-not $NaoEncerrar) { exit 1 } }
        default     { Escrever "Tempo esgotado ($TimeoutSegundos s). Verifique o server.log." 'Yellow'; if (-not $NaoEncerrar) { exit 1 } }
    }
}

switch ($Modo) {
    'Completo' {
        $ear = Get-ChildItem (Join-Path $SicaWeb 'SICA-ear\target\SICA-ear-*.ear') -ErrorAction SilentlyContinue |
               Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if (-not $ear) { throw "EAR não encontrado em $SicaWeb\SICA-ear\target. Rode o build antes." }
        Escrever "EAR de origem: $($ear.Name) ($($ear.LastWriteTime))"
        $ativo = Test-ServidorAtivo

        # Remove deploys antigos (tanto arquivos .ear quanto pastas SICA-ear-*.ear do Eclipse) e o exploded atual.
        $antigos = @(Get-ChildItem $Deployments -Filter 'SICA-ear-*.ear' -ErrorAction SilentlyContinue)
        if (Test-Path $App) { $antigos += Get-Item $App }
        foreach ($a in $antigos) {
            $marc = "$($a.FullName).deployed"
            if ($ativo -and (Test-Path $marc)) {
                Escrever "Desinstalando $($a.Name)..."
                Remove-Item $marc -Force
                $limite = (Get-Date).AddSeconds($TimeoutSegundos)
                while (-not (Test-Path "$($a.FullName).undeployed") -and (Get-Date) -lt $limite) { Start-Sleep -Milliseconds 500 }
            }
            Repetir { Remove-Item -LiteralPath $a.FullName -Recurse -Force -ErrorAction Stop } "remover $($a.Name)"
            Get-ChildItem $Deployments -Filter "$($a.Name).*" -File -ErrorAction SilentlyContinue | Remove-Item -Force
        }
        Get-ChildItem $Deployments -Filter "$NomeApp.*" -File -ErrorAction SilentlyContinue | Remove-Item -Force

        Escrever "Descompactando em $App ..."
        [IO.Compression.ZipFile]::ExtractToDirectory($ear.FullName, $App)
        Expandir-Arquivo (Join-Path $App 'SicaWeb.war')
        Expandir-Arquivo (Join-Path $App 'SicaServer.jar')
        Ativar-RefreshFacelets
        Sobrepor-ClassesVSCode
        Redeploy-Marcador
    }
    'Sync'     { Sincronizar; Escrever 'Sincronizado. XHTML/JS/CSS valem no próximo request (F5 no navegador).' 'Green' }
    'Redeploy' {
        Exigir-Exploded
        # Se o WildFly estiver rodando com a app publicada, faz undeploy ANTES de remontar lib\SICA-commons-*.jar
        # (no Windows, o WildFly mantém lock no JAR enquanto a app está publicada).
        if ((Test-ServidorAtivo) -and (Test-Path "$App.deployed")) {
            Escrever 'Desinstalando SICA-ear.ear antes de atualizar SICA-commons.jar...' 'Cyan'
            Remove-Item "$App.deployed" -Force -ErrorAction SilentlyContinue
            $lim = (Get-Date).AddSeconds(60)
            while (-not (Test-Path "$App.undeployed") -and (Get-Date) -lt $lim) { Start-Sleep -Milliseconds 300 }
            Start-Sleep -Milliseconds 400
        }
        Sobrepor-ClassesVSCode
        Sincronizar
        Redeploy-Marcador
    }
    'Iniciar' {
        if (Test-ServidorAtivo) {
            Escrever "SICA-INICIO-OK: WildFly já em execução (porta $ManagementPort); anexando debugger." 'Green'
            return
        }
        $wfHome = Split-Path (Split-Path $Deployments -Parent) -Parent
        if (-not (Test-Path $War -PathType Container)) {
            & $PSCommandPath -Modo Completo -SicaWebDir $SicaWeb -Deployments $Deployments -HttpPort $HttpPort -ManagementPort $ManagementPort
        } else {
            # Se SICA-commons\target\classes estiver mais novo que o JAR publicado, remonta automaticamente antes de subir!
            $commonsClasses = Join-Path $SicaWeb 'SICA-commons\target\classes'
            $jarCommons = Get-ChildItem (Join-Path $App 'lib') -Filter 'SICA-commons-*.jar' -ErrorAction SilentlyContinue |
                          Where-Object { $_.Name -match '^SICA-commons-\d' } | Select-Object -First 1
            $precisaCommons = $false
            if ($jarCommons -and (Test-Path $commonsClasses)) {
                $maisNovo = Get-ChildItem $commonsClasses -Recurse -File -ErrorAction SilentlyContinue |
                            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
                if ($maisNovo -and $maisNovo.LastWriteTimeUtc -gt $jarCommons.LastWriteTimeUtc) { $precisaCommons = $true }
            }
            if ($precisaCommons) {
                Escrever 'SICA-commons desatualizado detectado — remontando lib\SICA-commons-*.jar antes de iniciar...' 'Cyan'
                Sobrepor-ClassesVSCode
            }
            Sincronizar
            foreach ($m in '.failed', '.undeployed', '.skipdeploy') { Remove-Item "$App$m" -Force -ErrorAction SilentlyContinue }
            if (-not (Test-Path "$App.deployed")) { Set-Content -Path "$App.dodeploy" -Value $NomeApp -Encoding ASCII }
        }
        Escrever "Iniciando WildFly em debug (porta 8787)..." 'Cyan'
        & (Join-Path $wfHome 'bin\standalone.bat') --debug 8787
        exit $LASTEXITCODE
    }
    'Watch' {
        Escrever "Observando $WebappSrc (Ctrl+C para parar)..." 'Cyan'
        if (-not (Test-Path $War -PathType Container)) {
            Escrever "Deploy exploded ainda não existe em $App. Aguardando..." 'Yellow'
            while (-not (Test-Path $War -PathType Container)) { Start-Sleep -Seconds 2 }
            Escrever 'Deploy exploded encontrado. Auto-sync ativo.' 'Green'
        }
        $fontes = @(
            @{ Id = 'web';         Origem = $WebappSrc;  Destino = $War;                               Classe = $false },
            @{ Id = 'classes-web'; Origem = $WebClasses; Destino = (Join-Path $War 'WEB-INF\classes'); Classe = $true },
            @{ Id = 'classes-ejb'; Origem = $EjbClasses; Destino = $Ejb;                               Classe = $true }
        )
        $watchers = @()
        foreach ($f in $fontes) {
            if (-not (Test-Path $f.Origem)) { Escrever "Origem inexistente, não observada: $($f.Origem)" 'Yellow'; continue }
            $w = New-Object IO.FileSystemWatcher $f.Origem
            $w.IncludeSubdirectories = $true
            $w.InternalBufferSize = 65536
            $w.NotifyFilter = [IO.NotifyFilters]'FileName, LastWrite, Size'
            foreach ($tipo in 'Changed', 'Created', 'Renamed') {
                Register-ObjectEvent -InputObject $w -EventName $tipo -SourceIdentifier "sica-$($f.Id)-$tipo" -MessageData $f | Out-Null
            }
            $w.EnableRaisingEvents = $true
            $watchers += $w
        }
        Escrever "Auto-sync ativo: webapp + classes de SICA-web e SICA-ejb." 'Cyan'
        try {
            while ($true) {
                $ev = Wait-Event -Timeout 1
                if (-not $ev) { continue }
                $pend = @{}
                $quieto = [Diagnostics.Stopwatch]::StartNew()
                while ($quieto.ElapsedMilliseconds -lt $DebounceMs) {
                    if ($ev) {
                        if ($ev.SourceIdentifier -like 'sica-*') { $pend[$ev.SourceEventArgs.FullPath] = $ev.MessageData; $quieto.Restart() }
                        Remove-Event -EventIdentifier $ev.EventIdentifier
                    }
                    $ev = Wait-Event -Timeout 0.2
                }
                if (-not (Test-Path $War -PathType Container)) { continue }
                if ($pend.Count -gt $LimiteLote) {
                    Escrever "$($pend.Count) arquivos alterados de uma vez (build Maven?). Nada copiado." 'Yellow'
                    continue
                }
                $copiadasClasses = 0
                foreach ($caminho in $pend.Keys) {
                    $f = $pend[$caminho]
                    if (-not (Test-Path -LiteralPath $caminho -PathType Leaf)) { continue }
                    $rel = $caminho.Substring($f.Origem.Length).TrimStart('\')
                    if (-not $f.Classe -and [IO.Path]::GetFileName($rel) -ieq 'web.xml') { continue }
                    $dest = Join-Path $f.Destino $rel
                    New-Item -ItemType Directory -Force (Split-Path $dest -Parent) | Out-Null
                    try {
                        Repetir { Copy-Item -LiteralPath $caminho -Destination $dest -Force -ErrorAction Stop } "copiar $rel"
                        if ($f.Classe) { $copiadasClasses++ } else { Escrever "sync: $rel" 'Green' }
                    } catch { Escrever $_.Exception.Message 'Red' }
                }
                if ($copiadasClasses -gt 0) {
                    Escrever "sync: $copiadasClasses classe(s) copiada(s) para o deploy." 'Green'
                }
            }
        } finally {
            Get-EventSubscriber | Where-Object { $_.SourceIdentifier -like 'sica-*' } | Unregister-Event
            $watchers | ForEach-Object { $_.Dispose() }
        }
    }
}
""";
    }

    private static string BuildMetamodeloScript(EnvironmentReport r)
    {
        var defSica = r.SicaWebDir.Replace("'", "''");
        var defMvn = Path.Combine(r.MavenPath, "bin", "mvn.cmd").Replace("'", "''");
        var defJdk = r.Jdk8Path.Replace("'", "''");
        return $$"""
param(
    [switch]$Simular,
    [string]$VersaoGerador = '4.3.5.Final',
    [string]$SicaWebDir = '{{defSica}}',
    [string]$MavenCmd = '{{defMvn}}',
    [string]$JavaHome = '{{defJdk}}'
)

$ErrorActionPreference = 'Stop'
$modulo   = Join-Path $SicaWebDir 'SICA-commons'
$fontes   = Join-Path $modulo 'src\main\java'
$mvn      = $MavenCmd
$jh       = if ($env:JAVA_HOME) { $env:JAVA_HOME } else { $JavaHome }
$javac    = Join-Path $jh 'bin\javac.exe'
$repoM2   = Join-Path $env:USERPROFILE '.m2\repository'
$gerador  = Join-Path $repoM2 "org\hibernate\hibernate-jpamodelgen\$VersaoGerador\hibernate-jpamodelgen-$VersaoGerador.jar"
$temp     = Join-Path $modulo 'target\metamodelo-gerado'

if (-not (Test-Path $javac)) { throw "javac não encontrado em $javac (JAVA_HOME deve apontar para o JDK 8)." }

if (-not (Test-Path $gerador)) {
    Write-Host "Baixando org.hibernate:hibernate-jpamodelgen:$VersaoGerador ..."
    & $mvn -B -q dependency:get "-Dartifact=org.hibernate:hibernate-jpamodelgen:$VersaoGerador"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $gerador)) { throw "Não foi possível obter o hibernate-jpamodelgen $VersaoGerador." }
}

New-Item -ItemType Directory -Force $temp | Out-Null
Get-ChildItem $temp -Recurse -Force | Remove-Item -Recurse -Force
$arqCp = Join-Path $temp '..\metamodelo-classpath.txt'
Write-Host 'Resolvendo o classpath do SICA-commons (Maven)...'
Push-Location $modulo
try {
    & $mvn -B -q -o dependency:build-classpath "-Dmdep.outputFile=$arqCp" | Out-Null
    if ($LASTEXITCODE -ne 0) { & $mvn -B -q dependency:build-classpath "-Dmdep.outputFile=$arqCp" | Out-Host }
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao resolver o classpath do SICA-commons.' }
} finally { Pop-Location }
$classpath = (Get-Content $arqCp -Raw).Trim()

$listaFontes = Get-ChildItem $fontes -Recurse -Filter *.java | Where-Object { $_.Name -notmatch '_\.java$' }
$argFile = Join-Path $temp '..\metamodelo-javac.args'
$linhas = @(
    '-proc:only', '-nowarn', '-encoding', 'UTF-8', '-source', '1.8', '-target', '1.8',
    '-processor', 'org.hibernate.jpamodelgen.JPAMetaModelEntityProcessor',
    '-processorpath', ('"' + ($gerador -replace '\\', '/') + '"'),
    '-cp', ('"' + ($classpath -replace '\\', '/') + '"'),
    '-s', ('"' + ($temp -replace '\\', '/') + '"')
) + ($listaFontes | ForEach-Object { '"' + ($_.FullName -replace '\\', '/') + '"' })
[IO.File]::WriteAllLines($argFile, $linhas)

Write-Host "Gerando o metamodelo de $($listaFontes.Count) fontes com hibernate-jpamodelgen $VersaoGerador..."
$ErrorActionPreference = 'Continue'
$saida = & $javac '-J-Dfile.encoding=UTF-8' "@$argFile" 2>&1 | ForEach-Object { "$_" }
$codigoJavac = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
$gerados = @(Get-ChildItem $temp -Recurse -Filter *_.java)
if ($gerados.Count -eq 0) {
    $saida | Out-Host
    throw 'Nenhum metamodelo foi gerado.'
}

$reAtributo = '(?m)^[ \t]*public\s+static\s+volatile\s+(\w+)Attribute<.*?>\s+(\w+)\s*;[ \t]*\r?\n'
function Get-Atributos([string]$texto) {
    $mapa = [ordered]@{}
    foreach ($m in [regex]::Matches($texto, $reAtributo)) { $mapa[$m.Groups[2].Value] = $m }
    $mapa
}
function Test-ListaSemRelacionamento([string]$entidade, [string]$tipo, [string]$nome) {
    if ($tipo -eq 'Singular' -or -not $entidade) { return $false }
    $m = [regex]::Match($entidade, '(?:private|protected|public)[^;=(\r\n]*\b' + $nome + '\s*[;=]')
    if (-not $m.Success) { return $false }
    $antes = $entidade.Substring(0, $m.Index)
    $anotacoes = $antes.Substring($antes.LastIndexOf(';') + 1)
    return ($anotacoes -notmatch '@(OneToMany|ManyToMany|ElementCollection)\b')
}

$utf8 = New-Object System.Text.UTF8Encoding($false)
$novos = @(); $atualizados = @(); $ignorados = @()
foreach ($g in $gerados) {
    $relativo = $g.FullName.Substring($temp.Length).TrimStart('\')
    $destino  = Join-Path $fontes $relativo
    $arqEntidade = $destino -replace '_\.java$', '.java'
    $entidade = if (Test-Path $arqEntidade) { [IO.File]::ReadAllText($arqEntidade, $utf8) } else { '' }
    $gerado = ([IO.File]::ReadAllText($g.FullName, $utf8)) -replace "`r?`n", "`r`n"

    $attrGerados = Get-Atributos $gerado
    foreach ($nome in @($attrGerados.Keys)) {
        if (Test-ListaSemRelacionamento $entidade $attrGerados[$nome].Groups[1].Value $nome) {
            $ignorados += "$relativo  $nome"
            $gerado = $gerado.Replace($attrGerados[$nome].Value, '')
            $attrGerados.Remove($nome)
        }
    }

    if (-not (Test-Path $destino)) {
        $novos += $relativo
        if (-not $Simular) { [IO.File]::WriteAllText($destino, $gerado, $utf8) }
        continue
    }

    $atual = [IO.File]::ReadAllText($destino, $utf8)
    $attrAtuais = Get-Atributos $atual
    $incluir = @($attrGerados.Keys | Where-Object { -not $attrAtuais.Contains($_) })
    $remover = @($attrAtuais.Keys  | Where-Object { -not $attrGerados.Contains($_) })
    if ($incluir.Count -eq 0 -and $remover.Count -eq 0) { continue }

    foreach ($nome in $remover) { $atual = $atual.Replace($attrAtuais[$nome].Value, '') }
    if ($incluir.Count -gt 0) {
        $linhasNovas = ($incluir | ForEach-Object { $attrGerados[$_].Value -replace '^[ \t]*', "`t" }) -join ''
        $fim = $atual.LastIndexOf('}')
        $atual = $atual.Substring(0, $fim) + $linhasNovas + $atual.Substring($fim)
        $faltando = @([regex]::Matches($gerado, '(?m)^import\s+[\w.]+\s*;') | ForEach-Object { $_.Value } |
            Where-Object { $atual -notmatch ('(?m)^' + [regex]::Escape($_)) -and $_ -notmatch '\.Generated\s*;' })
        if ($faltando.Count -gt 0) {
            $ultimo = [regex]::Matches($atual, '(?m)^import\s+[\w.]+\s*;[ \t]*\r?\n') | Select-Object -Last 1
            $pos = $ultimo.Index + $ultimo.Length
            $atual = $atual.Substring(0, $pos) + (($faltando | ForEach-Object { "$_`r`n" }) -join '') + $atual.Substring($pos)
        }
    }
    $atualizados += "$relativo  " + ((@($incluir | ForEach-Object { "+$_" }) + @($remover | ForEach-Object { "-$_" })) -join ' ')
    if (-not $Simular) { [IO.File]::WriteAllText($destino, $atual, $utf8) }
}

Write-Host "Metamodelos gerados: $($gerados.Count). Novos: $($novos.Count). Atualizados: $($atualizados.Count)."
$novos       | ForEach-Object { Write-Host "  [novo] $_" }
$atualizados | ForEach-Object { Write-Host "  [atualizado] $_" }
""";
    }

    private static string BuildLimparScript(EnvironmentReport r)
    {
        var defWf = r.WildFlyPath.Replace("'", "''");
        return $$"""
param(
    [string]$Confirmacao,
    [switch]$Simular,
    [string]$JbossHome = '{{defWf}}',
    [int]$ManagementPort = {{r.ManagementPort}}
)

$ErrorActionPreference = 'Stop'
$JbossHome = (Resolve-Path $JbossHome).Path
$Standalone = Join-Path $JbossHome 'standalone'

$Alvos = @(
    @{ Pasta = 'deployments';             Preservar = @('README.txt') },
    @{ Pasta = 'log';                     Preservar = @() },
    @{ Pasta = 'tmp';                     Preservar = @() },
    @{ Pasta = 'data\timer-service-data'; Preservar = @() },
    @{ Pasta = 'data\wsdl';               Preservar = @() }
)

function Escrever([string]$msg, [string]$cor = 'Gray') { Write-Host $msg -ForegroundColor $cor }

$processos = @(Get-CimInstance Win32_Process -Filter "Name='java.exe' OR Name='javaw.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -and $_.CommandLine -match 'jboss-modules' -and $_.CommandLine.Replace('/', '\') -like "*$JbossHome*" })
if ($processos.Count -gt 0) {
    Escrever ("O WildFly está em execução (PID {0}). Pare o servidor antes de limpar." -f ($processos.ProcessId -join ', ')) 'Red'
    exit 1
}
if (Get-NetTCPConnection -State Listen -LocalPort $ManagementPort -ErrorAction SilentlyContinue) {
    Escrever "A porta $ManagementPort está em uso por outro processo." 'Yellow'
}

if (-not $Simular -and $Confirmacao -ne 'Sim') {
    Escrever 'Limpeza cancelada.' 'Yellow'
    exit 0
}

$totalArquivos = 0; $totalBytes = 0
foreach ($alvo in $Alvos) {
    $caminho = Join-Path $Standalone $alvo.Pasta
    if (-not (Test-Path $caminho)) { continue }
    $itens = @(Get-ChildItem $caminho -Force | Where-Object { $alvo.Preservar -notcontains $_.Name })
    $arquivos = @($itens | ForEach-Object { if ($_.PSIsContainer) { Get-ChildItem $_.FullName -Recurse -File -Force } else { $_ } })
    $bytes = ($arquivos | Measure-Object Length -Sum).Sum
    $totalArquivos += $arquivos.Count; $totalBytes += $bytes
    if (-not $Simular) {
        foreach ($i in $itens) {
            try { Remove-Item $i.FullName -Recurse -Force -ErrorAction Stop }
            catch { Escrever ("  não foi possível apagar {0}: {1}" -f $i.Name, $_.Exception.Message) 'Red' }
        }
    }
    Escrever ("{0,-26} {1,6} arquivo(s)  {2,8:N1} MB" -f $alvo.Pasta, $arquivos.Count, ($bytes / 1MB)) 'Gray'
}
Escrever ("Total: {0} arquivo(s), {1:N1} MB apagados." -f $totalArquivos, ($totalBytes / 1MB)) 'Green'
""";
    }
}
