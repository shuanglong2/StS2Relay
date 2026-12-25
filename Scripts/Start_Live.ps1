$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Set-LiveConsoleTitle "Start_Live"

Ensure-OriginLive
Write-Live "停止旧的 Origin 双开进程."
Stop-OriginLive
Ensure-OriginLive

Start-LiveWindow "Server" "Start_Server.ps1"
Wait-PortListen $ServerPort
Write-Live "Server 已监听 $ServerPort."

Start-LiveWindow "Gateway" "Start_Gateway.ps1"
Wait-PortListen $GatewayPort
Write-Live "Gateway 已监听 $GatewayPort."

Ensure-RelayConfig "client" "DebugClient" "10002" $GatewayPort

$hostExe = Get-RoleExe "host"
Start-LiveWindow "Host" "Start_Host.ps1"
$hostDeadline = [datetime]::UtcNow.AddSeconds(40)
$hostProcess = $null
while ([datetime]::UtcNow -lt $hostDeadline)
{
    $hostProcess = Get-OriginLiveProcess $hostExe
    if ($hostProcess -and $hostProcess.MainWindowHandle -ne [IntPtr]::Zero)
    {
        break
    }

    Start-Sleep -Milliseconds 250
}
if (-not $hostProcess -or $hostProcess.MainWindowHandle -eq [IntPtr]::Zero)
{
    Fail-Live "等待 Host 窗口超时."
}
Set-GameWindowTitle $hostProcess (Get-RoleWindowTitle "host")
Write-Live "Host 已启动, PID $($hostProcess.Id)."

$clientExe = Get-RoleExe "client"
Start-LiveWindow "Client" "Start_Client.ps1"
$clientDeadline = [datetime]::UtcNow.AddSeconds(40)
$clientProcess = $null
while ([datetime]::UtcNow -lt $clientDeadline)
{
    $clientProcess = Get-OriginLiveProcess $clientExe
    if ($clientProcess -and $clientProcess.MainWindowHandle -ne [IntPtr]::Zero)
    {
        break
    }

    Start-Sleep -Milliseconds 250
}
if (-not $clientProcess -or $clientProcess.MainWindowHandle -eq [IntPtr]::Zero)
{
    Fail-Live "等待 Client 窗口超时."
}
Set-GameWindowTitle $clientProcess (Get-RoleWindowTitle "client")
Write-Live "Client 已启动, PID $($clientProcess.Id)."
Write-Live "双开环境已按 Server -> Gateway -> Host -> Client 启动完成."
