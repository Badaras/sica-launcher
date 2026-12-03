<#
  Compila e publica o SicaLauncher.exe em arquivo único.

  Uso:
    .\build.ps1          -> gera publish\SicaLauncher.exe portátil (self-contained, sem exigir .NET na máquina destino)
    .\build.ps1 -Leve    -> gera publish\SicaLauncher.exe leve (~300 KB, exige .NET 8 Desktop Runtime instalado)
#>
param(
    [switch]$Leve
)

$ErrorActionPreference = 'Stop'
$selfContained = if ($Leve) { 'false' } else { 'true' }

Write-Host "Publicando SicaLauncher.exe (SelfContained=$selfContained)..." -ForegroundColor Cyan
dotnet publish -c Release -r win-x64 --self-contained $selfContained -o ".\publish"

if ($LASTEXITCODE -ne 0) {
    throw "Falha ao publicar o SicaLauncher."
}

$exe = Get-Item ".\publish\SicaLauncher.exe"
$mb = [math]::Round($exe.Length / 1MB, 2)
Write-Host ""
Write-Host "Pronto! Gerado em: $($exe.FullName) ($mb MB)" -ForegroundColor Green

& (Join-Path $PSScriptRoot "build-vsix.ps1")
