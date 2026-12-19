$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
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

$publish = Get-PublishGatewayExe
if (-not (Test-Path $publish))
{
    Fail-Live "找不到网关产物: $publish. 请先完成 Release 编译."
}

$gatewayDir = Join-Path $LiveRoot "gateway"
Ensure-Directory $gatewayDir
Copy-Item $publish (Get-GatewayExe) -Force

Write-Live "启动弱网网关: 127.0.0.1:$GatewayPort -> 127.0.0.1:$ServerPort"
Write-Live "客机请把中继端口改成 $GatewayPort. 主机继续连 $ServerPort."
Write-Live "命令: loss / delay / jitter / rate / reorder / down / up / reset / status / quit"
Set-Location $gatewayDir
& (Get-GatewayExe) --listen $GatewayPort --upstream "127.0.0.1:$ServerPort"
exit $LASTEXITCODE
