<#
  Empacota a extensão "SICA Panel" em publish\sica-vscode-panel.vsix (UTF-8 puro, sem corromper acentos/emojis).
  Para instalar em qualquer VS Code:
    code --install-extension publish\sica-vscode-panel.vsix --force
#>
param(
    [string]$Saida = ".\publish\sica-vscode-panel.vsix",
    [switch]$Instalar
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$extDir = Join-Path $PSScriptRoot "VsCodeExtension"
$utf8 = New-Object System.Text.UTF8Encoding($false)
$pkg = ([IO.File]::ReadAllText((Join-Path $extDir "package.json"), $utf8)) | ConvertFrom-Json
$ver = $pkg.version

$outDir = Split-Path -Parent (Join-Path $PSScriptRoot $Saida)
New-Item -ItemType Directory -Force $outDir | Out-Null
$vsixPath = Join-Path $PSScriptRoot $Saida
if (Test-Path $vsixPath) { Remove-Item $vsixPath -Force }

$contentTypes = @"
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension=".json" ContentType="application/json"/>
  <Default Extension=".js" ContentType="application/javascript"/>
  <Default Extension=".html" ContentType="text/html"/>
  <Default Extension=".svg" ContentType="image/svg+xml"/>
  <Default Extension=".vsixmanifest" ContentType="text/xml"/>
</Types>
"@

$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity Language="en-US" Id="bridge" Version="$ver" Publisher="sica-launcher"/>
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
"@

$fs = [IO.File]::Open($vsixPath, [IO.FileMode]::Create)
$zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    function Add-Utf8Text([string]$name, [string]$text) {
        $e = $zip.CreateEntry($name)
        $sw = New-Object System.IO.StreamWriter($e.Open(), $utf8)
        $sw.Write($text)
        $sw.Dispose()
    }
    function Add-FileBytes([string]$entryName, [string]$filePath) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $filePath, $entryName) | Out-Null
    }

    Add-Utf8Text "[Content_Types].xml" $contentTypes
    Add-Utf8Text "extension.vsixmanifest" $manifest
    Add-FileBytes "extension/package.json" (Join-Path $extDir "package.json")
    Add-FileBytes "extension/extension.js" (Join-Path $extDir "extension.js")
    Add-FileBytes "extension/webview.html" (Join-Path $extDir "webview.html")
    Add-FileBytes "extension/media/sica-icon.svg" (Join-Path $extDir "media\sica-icon.svg")
} finally {
    $zip.Dispose()
    $fs.Dispose()
}

$kb = [math]::Round((Get-Item $vsixPath).Length / 1KB, 1)
Write-Host "VSIX gerado (UTF-8): $vsixPath ($kb KB)" -ForegroundColor Green

if ($Instalar) {
    $code = Get-Command code.cmd -ErrorAction SilentlyContinue
    if (-not $code) { $code = Get-Item "$env:LOCALAPPDATA\Programs\Microsoft VS Code\bin\code.cmd" -ErrorAction SilentlyContinue }
    if ($code) {
        $codePath = if ($code.Source) { $code.Source } else { $code.FullName }
        Write-Host "Instalando no VS Code..." -ForegroundColor Cyan
        & $codePath --install-extension $vsixPath --force
    }
}
