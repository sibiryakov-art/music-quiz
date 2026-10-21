# Run once in an elevated PowerShell if phones cannot connect.
param([int]$Port = 0)
$ErrorActionPreference = 'Stop'
if ($Port -eq 0) {
    $taskSettingsPath = Join-Path $PSScriptRoot 'appsettings.json'
    if (-not (Test-Path -LiteralPath $taskSettingsPath)) { $taskSettingsPath = Join-Path $PSScriptRoot 'MusicQuiz\appsettings.json' }
    $Port = (Get-Content -LiteralPath $taskSettingsPath -Raw | ConvertFrom-Json).Game.Port
}
if ($Port -lt 1 -or $Port -gt 65535) { throw 'Некорректный порт.' }
$taskIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
$taskPrincipal = [Security.Principal.WindowsPrincipal]::new($taskIdentity)
if (-not $taskPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Откройте PowerShell от имени администратора и запустите этот скрипт повторно.'
}
$taskRuleName = "MusicQuiz-LAN-$Port"
if (-not (Get-NetFirewallRule -Name $taskRuleName -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -Name $taskRuleName -DisplayName "Music Quiz LAN TCP $Port" -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Private -RemoteAddress LocalSubnet | Out-Null
}
Write-Host "Порт $Port открыт для локальной подсети в частной сети Windows."
