param([switch]$Offline)
$ErrorActionPreference = 'Stop'
$projectDirectory = $PSScriptRoot
if ($Offline) {
    $helper = Join-Path $projectDirectory 'artifacts\offline-publish\Publish-Offline.ps1'
    if (!(Test-Path -LiteralPath $helper)) { throw '当前机器没有离线运行时发布材料，请使用普通发布方式。' }
    & $helper -ProjectRoot $projectDirectory
    $published = Join-Path $projectDirectory 'artifacts\offline-dist\达文西的播放器.exe'
} else {
    & dotnet publish (Join-Path $projectDirectory '达文西的播放器.csproj') -c Release -r win-x64 --self-contained true -o (Join-Path $projectDirectory 'artifacts\publish')
    if ($LASTEXITCODE -ne 0) { throw "发布失败：$LASTEXITCODE" }
    $published = Join-Path $projectDirectory 'artifacts\publish\达文西的播放器.exe'
}
if (!(Test-Path -LiteralPath $published)) { throw '没有生成预期的 EXE。' }
$destination = Join-Path $projectDirectory 'release'
New-Item -ItemType Directory -Path $destination -Force | Out-Null
Copy-Item -LiteralPath $published -Destination $destination -Force
Get-Item -LiteralPath (Join-Path $destination '达文西的播放器.exe') | Select-Object FullName, Length
Get-FileHash -LiteralPath (Join-Path $destination '达文西的播放器.exe') -Algorithm SHA256
