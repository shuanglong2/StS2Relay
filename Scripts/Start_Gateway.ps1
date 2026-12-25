$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Set-LiveConsoleTitle "Gateway"
$env:STS2RELAY_CONSOLE_TITLE = "Gateway"
Ensure-OriginLive

$existing = Get-OriginLiveProcess (Get-GatewayExe)
if ($existing)
{
    Write-Live "网关已在运行, PID $($existing.Id)."
    exit 0
}

if (Test-PortInUse $GatewayPort)
{
    Fail-Live "端口 $GatewayPort 已被占用. 请先关掉占用该端口的进程."
}

Ensure-GatewayFiles
$gatewayDir = Join-Path $LiveRoot "gateway"
Write-Live "启动弱网网关: 127.0.0.1:$GatewayPort -> 127.0.0.1:$ServerPort"
Write-Live "客机请把中继端口改成 $GatewayPort. 主机继续连 $ServerPort."
Write-Live "命令: loss / delay / jitter / rate / reorder / down / up / reset / status / quit"
Set-Location $gatewayDir
& (Get-GatewayExe) --listen $GatewayPort --upstream "127.0.0.1:$ServerPort"
exit $LASTEXITCODE
