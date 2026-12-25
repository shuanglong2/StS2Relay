$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Set-LiveConsoleTitle "Server"
$env:STS2RELAY_CONSOLE_TITLE = "Server"
Ensure-OriginLive

$existing = Get-OriginLiveProcess (Get-ServerExe)
if ($existing)
{
    Write-Live "服务端已在运行, PID $($existing.Id)."
    Follow-LiveLog (Join-Path $LiveRoot "logs\server.out.log") $existing
    exit 0
}

if (Test-PortInUse $ServerPort)
{
    Fail-Live "端口 $ServerPort 已被占用. 请先关掉占用该端口的进程."
}

$serverDir = Join-Path $LiveRoot "server"
$logFile = Join-Path $LiveRoot "logs\server.out.log"
Write-Live "启动中继服务端: 127.0.0.1:$ServerPort"
Write-Live "配置: $(Get-ServerConfigPath)"
Write-Live "实时日志同时写入: $logFile"
Write-Live "按 Ctrl+C 停止."
Set-Location $serverDir
& (Get-ServerExe) --port $ServerPort --config (Get-ServerConfigPath) 2>&1 |
    Tee-Object -FilePath $logFile
exit $LASTEXITCODE
