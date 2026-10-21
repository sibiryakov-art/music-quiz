param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'publish\win-x64'),
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$DotNetPath = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$taskOutput = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath (Join-Path $taskOutput 'data')) -or (Test-Path -LiteralPath (Join-Path $taskOutput 'quiz.db'))) {
    throw 'В папке публикации есть данные сервера. Выберите новую папку через -OutputDirectory. Данные автоматически не удаляются.'
}
& $DotNetPath publish (Join-Path $PSScriptRoot 'MusicQuiz\MusicQuiz.csproj') -c Release -r $RuntimeIdentifier --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=true -o $taskOutput
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE. Требуется SDK из global.json." }
if ($RuntimeIdentifier.StartsWith('win-')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'setup-firewall.ps1') -Destination $taskOutput }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $taskOutput
Write-Host "Готово: $taskOutput"
Write-Host 'Перенесите всю папку. После первого запуска откройте http://localhost:5000/admin и создайте аккаунт ведущего.'
