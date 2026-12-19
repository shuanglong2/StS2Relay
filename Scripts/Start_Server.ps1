$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Ensure-OriginLive

$existing = Get-OriginLiveProcess (Get-ServerExe)
if ($existing)
{
    Write-Live "服务端已在运行, PID $($existing.Id)."
    exit 0
}

if (Test-PortInUse $ServerPort)
{
    Fail-Live "端口 $ServerPort 已被占用. 请先关掉占用该端口的进程."
}

$serverDir = Join-Path $LiveRoot "server"
Write-Live "启动中继服务端: 127.0.0.1:$ServerPort"
Write-Live "配置: $(Get-ServerConfigPath)"
Write-Live "按 Ctrl+C 停止."
Set-Location $serverDir
& (Get-ServerExe) --port $ServerPort --config (Get-ServerConfigPath)
exit $LASTEXITCODE
