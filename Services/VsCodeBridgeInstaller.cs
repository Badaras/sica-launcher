using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SicaLauncher.Models;

namespace SicaLauncher.Services;

public static class VsCodeBridgeInstaller
{
    public const string ExtensionId = "sica-launcher.bridge";
    public const string ExtensionVersion = "2.4.0";
    public const string CommandFileName = ".sica-launcher-cmd.json";
    public const string AckFileName = ".sica-launcher-ack.json";

    private static string GetExtensionsRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".vscode", "extensions");

    public static bool IsInstalled()
    {
        var extDir = GetExtensionsRoot();
        if (!Directory.Exists(extDir)) return false;

        try
        {
            return Directory.GetDirectories(extDir, $"{ExtensionId}-{ExtensionVersion}*").Length > 0;
        }
        catch { return false; }
    }

    public static bool HasOlderVersionInstalled()
    {
        var extDir = GetExtensionsRoot();
        if (!Directory.Exists(extDir)) return false;

        try
        {
            var all = Directory.GetDirectories(extDir, $"{ExtensionId}-*");
            if (all.Length == 0) return false;
            return !IsInstalled();
        }
        catch { return false; }
    }

    private static void CleanupOlderVersions()
    {
        var extDir = GetExtensionsRoot();
        if (!Directory.Exists(extDir)) return;
        try
        {
            var currentPrefix = $"{ExtensionId}-{ExtensionVersion}";
            foreach (var dir in Directory.GetDirectories(extDir, $"{ExtensionId}-*"))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith(currentPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            }
        }
        catch { }
    }

    public static async Task<bool> EnsureInstalledAsync(
        string vsCodeCmdPath,
        ProcessRunner runner,
        Action<string, string> log,
        CancellationToken ct,
        bool forceReinstall = false)
    {
        if (string.IsNullOrWhiteSpace(vsCodeCmdPath) || !File.Exists(vsCodeCmdPath))
            return false;

        if (!forceReinstall && IsInstalled())
            return true;

        var vsixPath = Path.Combine(Path.GetTempPath(), $"sica-vscode-panel-{ExtensionVersion}.vsix");
        try
        {
            BuildVsixPackage(vsixPath);
            log("INFO", $"Instalando Painel SICA v{ExtensionVersion} no VS Code (barra lateral + troca de banco + botões)...");
            var rc = await runner.RunCommandAsync(
                "cmd.exe",
                $"/d /c \"\"{vsCodeCmdPath}\" --install-extension \"{vsixPath}\" --force\"",
                null,
                null,
                log,
                ct);

            if (rc == 0)
            {
                CleanupOlderVersions();
                log("OK", $"Painel SICA v{ExtensionVersion} instalado no VS Code! Clique no ícone SICA Dev na barra lateral esquerda do VS Code.");
                return true;
            }
            log("WARN", $"Instalação do Painel SICA no VS Code retornou código {rc}.");
            return false;
        }
        finally
        {
            try { if (File.Exists(vsixPath)) File.Delete(vsixPath); } catch { }
        }
    }

    public static async Task<bool> TriggerStartWildFlyInVsCodeAsync(
        EnvironmentReport r,
        Dictionary<string, string> envVars,
        ProcessRunner runner,
        Action<string, string> log,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.VsCodeCmdPath) || !File.Exists(r.VsCodeCmdPath) ||
            string.IsNullOrWhiteSpace(r.WorkspaceRoot) || !Directory.Exists(r.WorkspaceRoot))
            return false;

        bool wasAlreadyInstalled = IsInstalled();
        if (!wasAlreadyInstalled)
        {
            if (!await EnsureInstalledAsync(r.VsCodeCmdPath, runner, log, ct))
                return false;
        }

        var vscDir = Path.Combine(r.WorkspaceRoot, ".vscode");
        Directory.CreateDirectory(vscDir);

        var cmdId = Guid.NewGuid().ToString("N");
        var cmdPath = Path.Combine(vscDir, CommandFileName);
        var ackPath = Path.Combine(vscDir, AckFileName);

        try { if (File.Exists(ackPath)) File.Delete(ackPath); } catch { }

        var payload = new
        {
            id = cmdId,
            action = "start-wildfly",
            terminalName = "WildFly 18 (SICA)",
            binDir = Path.Combine(r.WildFlyPath, "bin"),
            command = $"\"{Path.Combine(r.WildFlyPath, "bin", "standalone.bat")}\" --debug {r.DebugPort}",
            env = envVars,
            createdAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(cmdPath, json, new UTF8Encoding(false), ct);

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /c \"\"{r.VsCodeCmdPath}\" \"{r.WorkspaceRoot}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });

        log("INFO", "Solicitando ao VS Code para iniciar o WildFly no terminal integrado...");

        int maxChecks = wasAlreadyInstalled ? 24 : 30;
        for (int i = 0; i < maxChecks; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(500, ct);
            if (File.Exists(ackPath))
            {
                try
                {
                    var ackTxt = await File.ReadAllTextAsync(ackPath, ct);
                    if (ackTxt.Contains(cmdId, StringComparison.OrdinalIgnoreCase))
                    {
                        log("OK", "WildFly iniciado no terminal integrado (cmd) do VS Code!");
                        try { File.Delete(ackPath); } catch { }
                        return true;
                    }
                }
                catch { }
            }
        }

        try { if (File.Exists(cmdPath)) File.Delete(cmdPath); } catch { }
        log("WARN", "VS Code não confirmou o terminal integrado a tempo (recarregue o VS Code uma vez com Ctrl+Shift+P > Reload Window se acabou de instalar). Usando fallback em janela cmd...");
        return false;
    }

    public static void BuildVsixPackage(string vsixPath)
    {
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        using var fs = new FileStream(vsixPath, FileMode.Create);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        void AddEntry(string entryName, string content)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            sw.Write(content);
        }

        AddEntry("[Content_Types].xml", ContentTypesXml);
        AddEntry("extension.vsixmanifest", VsixManifestXml);
        AddEntry("extension/package.json", ReadEmbedded("VsCodeExt.package.json"));
        AddEntry("extension/extension.js", ReadEmbedded("VsCodeExt.extension.js"));
        AddEntry("extension/webview.html", ReadEmbedded("VsCodeExt.webview.html"));
        AddEntry("extension/media/sica-icon.svg", ReadEmbedded("VsCodeExt.sica-icon.svg"));
    }

    private static string ReadEmbedded(string logicalName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException($"Recurso embutido não encontrado: {logicalName}");
        using var sr = new StreamReader(stream, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private const string ContentTypesXml = """
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/2006/content-types">
  <Default Extension=".json" ContentType="application/json"/>
  <Default Extension=".js" ContentType="application/javascript"/>
  <Default Extension=".html" ContentType="text/html"/>
  <Default Extension=".svg" ContentType="image/svg+xml"/>
  <Default Extension=".vsixmanifest" ContentType="text/xml"/>
</Types>
""";

    private const string VsixManifestXml = $"""
<?xml version="1.0" encoding="utf-8"?>
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity Language="en-US" Id="bridge" Version="{ExtensionVersion}" Publisher="sica-launcher"/>
    <DisplayName>SICA Dev Panel (WildFly, Maven &amp; Banco)</DisplayName>
    <Description xml:space="preserve">Painel integrado no VS Code para controlar WildFly 18, build Maven, ECJ, Update Projeto (Alt+F5), Clean Java Workspace, deploy exploded, debug e perfis de banco SicaDS.</Description>
    <Tags>sica,wildfly,java</Tags>
    <Categories>Other</Categories>
    <GalleryFlags>Private</GalleryFlags>
  </Metadata>
  <Installation>
    <InstallationTarget Id="Microsoft.VisualStudio.Code"/>
  </Installation>
  <Dependencies/>
  <Assets>
    <Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true"/>
  </Assets>
</PackageManifest>
""";
}
