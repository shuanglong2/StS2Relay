$ErrorActionPreference = "Stop"

$script:RepoRoot = Split-Path $PSScriptRoot -Parent
$script:Sts2Root = Split-Path (Split-Path $script:RepoRoot -Parent) -Parent
$script:LiveRoot = Join-Path $script:RepoRoot "Build\origin-live"
$script:OriginDir = Join-Path $script:Sts2Root "Origin"
$script:GodotDir = Join-Path $script:Sts2Root "Tools\GoDot"
$script:OriginDebugDll = Join-Path $script:OriginDir ".godot\mono\temp\bin\Debug\sts2.dll"
$script:GodotExeName = "Godot_v4.5.1-stable_mono_win64.exe"
$script:GodotConsoleExeName = "Godot_v4.5.1-stable_mono_win64_console.exe"
$script:ServerPort = 39000
$script:GatewayPort = 39010
$script:DotnetInstall = Join-Path ${env:ProgramFiles} "dotnet"

function Write-Live([string]$Message)
{
    Write-Host $Message
}

function Fail-Live([string]$Message)
{
    throw $Message
}

function Get-HighestVersionDir([string]$Parent, [string]$Prefix)
{
    if (-not (Test-Path $Parent))
    {
        return $null
    }

    return Get-ChildItem $Parent -Directory |
        Where-Object { $_.Name -like "$Prefix*" } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1
}

function Copy-IfMissing([string]$Source, [string]$Destination)
{
    if (Test-Path $Destination)
    {
        return
    }

    $parent = Split-Path $Destination -Parent
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    Copy-Item $Source $Destination -Recurse -Force
}

function Ensure-Directory([string]$Path)
{
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
}

function Get-RoleDir([string]$Role)
{
    return Join-Path $script:LiveRoot $Role
}

function Get-RoleDataDir([string]$Role)
{
    return Join-Path $script:LiveRoot "$Role-data"
}

function Get-RoleExe([string]$Role)
{
    return Join-Path (Get-RoleDir $Role) $script:GodotExeName
}

function Get-ServerExe
{
    return Join-Path $script:LiveRoot "server\StS2Relay.Server.exe"
}

function Get-ServerConfigPath
{
    return Join-Path $script:LiveRoot "server\relay-config.json"
}

function Get-PublishClientDir
{
    return Join-Path $script:RepoRoot "Publish\client\sts2relay"
}

function Get-PublishServerExe
{
    return Join-Path $script:RepoRoot "Publish\server\windows-x64\StS2Relay.Server.exe"
}

function Get-GatewayExe
{
    return Join-Path $script:LiveRoot "gateway\StS2Relay.Gateway.exe"
}

function Get-PublishGatewayExe
{
    return Join-Path $script:RepoRoot "Publish\gateway\windows-x64\StS2Relay.Gateway.exe"
}

function Get-OriginLiveProcess([string]$ExePath)
{
    $full = [IO.Path]::GetFullPath($ExePath)
    $match = Get-CimInstance Win32_Process | Where-Object {
        $_.ExecutablePath -and ([IO.Path]::GetFullPath($_.ExecutablePath) -eq $full)
    } | Select-Object -First 1
    if (-not $match)
    {
        return $null
    }

    return Get-Process -Id $match.ProcessId -ErrorAction SilentlyContinue
}

function Test-PortInUse([int]$Port)
{
    $lines = netstat -ano | Select-String -Pattern ":$Port\s+.+LISTENING"
    return [bool]$lines
}

function Ensure-PrivateDotnet
{
    $dotnetRoot = Join-Path $script:LiveRoot "dotnet9"
    $fxr = Get-HighestVersionDir (Join-Path $script:DotnetInstall "host\fxr") "9."
    $runtime8 = Get-HighestVersionDir (Join-Path $script:DotnetInstall "shared\Microsoft.NETCore.App") "8."
    $runtime9 = Get-HighestVersionDir (Join-Path $script:DotnetInstall "shared\Microsoft.NETCore.App") "9."
    if (-not $fxr -or -not $runtime8 -or -not $runtime9)
    {
        Fail-Live "需要本机已安装 .NET 8 和 .NET 9 运行时, 以及 9.x host fxr."
    }

    Ensure-Directory (Join-Path $dotnetRoot "host\fxr")
    Ensure-Directory (Join-Path $dotnetRoot "shared\Microsoft.NETCore.App")
    Copy-IfMissing $fxr.FullName (Join-Path $dotnetRoot "host\fxr\$($fxr.Name)")
    Copy-IfMissing $runtime8.FullName (Join-Path $dotnetRoot "shared\Microsoft.NETCore.App\$($runtime8.Name)")
    Copy-IfMissing $runtime9.FullName (Join-Path $dotnetRoot "shared\Microsoft.NETCore.App\$($runtime9.Name)")
}

function Ensure-GodotRole([string]$Role)
{
    $roleDir = Get-RoleDir $Role
    Ensure-Directory $roleDir
    $godotExe = Join-Path $script:GodotDir $script:GodotExeName
    $godotConsole = Join-Path $script:GodotDir $script:GodotConsoleExeName
    $godotSharp = Join-Path $script:GodotDir "GodotSharp"
    if (-not (Test-Path $godotExe) -or -not (Test-Path $godotSharp))
    {
        Fail-Live "找不到 Godot: $godotExe"
    }

    $destExe = Join-Path $roleDir $script:GodotExeName
    $destConsole = Join-Path $roleDir $script:GodotConsoleExeName
    $running = Get-OriginLiveProcess $destExe
    if (-not (Test-Path $destExe))
    {
        Copy-Item $godotExe $destExe -Force
    }
    elseif (-not $running)
    {
        Copy-Item $godotExe $destExe -Force
    }

    if (Test-Path $godotConsole)
    {
        if (-not (Test-Path $destConsole) -or -not $running)
        {
            Copy-Item $godotConsole $destConsole -Force
        }
    }

    $destSharp = Join-Path $roleDir "GodotSharp"
    if (-not (Test-Path $destSharp))
    {
        Copy-Item $godotSharp $destSharp -Recurse -Force
    }
}

function Get-PreferredClientPort
{
    if ((Get-OriginLiveProcess (Get-GatewayExe)) -or (Test-PortInUse $script:GatewayPort))
    {
        return $script:GatewayPort
    }

    return $script:ServerPort
}

function Ensure-RelayConfig([string]$Role, [string]$Nickname, [string]$NetId, [int]$Port)
{
    $configDir = Join-Path (Get-RoleDataDir $Role) "SlayTheSpire2\sts2_relay_optimizer"
    Ensure-Directory $configDir
    $configPath = Join-Path $configDir "config.json"
    $data = [ordered]@{
        Enabled = $true
        Mode = 3
        ServerHost = "127.0.0.1"
        ServerPort = $Port
        DirectHost = ""
        DirectPort = 39002
        Nickname = $Nickname
        ClientNetId = $NetId
    }

    if (Test-Path $configPath)
    {
        try
        {
            $existing = Get-Content $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($existing.Nickname)
            {
                $data.Nickname = [string]$existing.Nickname
            }
            if ($existing.ClientNetId)
            {
                $data.ClientNetId = [string]$existing.ClientNetId
            }
        }
        catch
        {
        }
    }

    [IO.File]::WriteAllText($configPath, ($data | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
}

function Ensure-ServerFiles
{
    $publish = Get-PublishServerExe
    if (-not (Test-Path $publish))
    {
        Fail-Live "找不到服务端产物: $publish. 请先完成 Release 编译."
    }

    $serverDir = Join-Path $script:LiveRoot "server"
    Ensure-Directory $serverDir
    if (-not (Get-OriginLiveProcess (Get-ServerExe)))
    {
        Copy-Item $publish (Get-ServerExe) -Force
    }

    $configPath = Get-ServerConfigPath
    if (-not (Test-Path $configPath))
    {
        $config = [ordered]@{
            ListenPort = $script:ServerPort
            BindAddress = "127.0.0.1"
            GraceSeconds = 300
            DegradedAfterMilliseconds = 1500
            MaxRooms = 16
        }
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
    }
}

function Ensure-GatewayFiles
{
    $publish = Get-PublishGatewayExe
    if (-not (Test-Path $publish))
    {
        Fail-Live "找不到网关产物: $publish. 请先完成 Release 编译."
    }

    $gatewayDir = Join-Path $script:LiveRoot "gateway"
    Ensure-Directory $gatewayDir
    if (-not (Get-OriginLiveProcess (Get-GatewayExe)))
    {
        Copy-Item $publish (Get-GatewayExe) -Force
    }
}

function Ensure-ClientMod([string]$Role)
{
    $publish = Get-PublishClientDir
    $dll = Join-Path $publish "sts2relay.dll"
    $json = Join-Path $publish "sts2relay.json"
    if (-not (Test-Path $dll) -or -not (Test-Path $json))
    {
        Fail-Live "找不到客户端模组产物: $publish. 请先完成 Release 编译."
    }

    $running = Get-OriginLiveProcess (Get-RoleExe $Role)
    if ($running)
    {
        return
    }

    $modDir = Join-Path (Get-RoleDir $Role) "mods\sts2relay"
    Ensure-Directory $modDir
    Copy-Item (Join-Path $publish "*") $modDir -Force
}

function Ensure-OriginLive
{
    if (-not (Test-Path (Join-Path $script:OriginDir "project.godot")))
    {
        Fail-Live "找不到 Origin 工程: $($script:OriginDir)"
    }

    if (-not (Test-Path $script:OriginDebugDll))
    {
        Fail-Live "找不到 Origin Debug 的 sts2.dll: $($script:OriginDebugDll). 请先用 Godot 编译 Origin."
    }

    Ensure-Directory $script:LiveRoot
    Ensure-Directory (Join-Path $script:LiveRoot "logs")
    Ensure-Directory (Get-RoleDataDir "host")
    Ensure-Directory (Get-RoleDataDir "client")
    Ensure-PrivateDotnet
    Ensure-GodotRole "host"
    Ensure-GodotRole "client"
    Ensure-ServerFiles
    Ensure-GatewayFiles
    Ensure-ClientMod "host"
    Ensure-ClientMod "client"
    Ensure-RelayConfig "host" "DebugHost" "10001" $script:ServerPort
    Ensure-RelayConfig "client" "DebugClient" "10002" (Get-PreferredClientPort)
}

function Get-RoleLogPath([string]$Role)
{
    return Join-Path $script:LiveRoot "logs\$Role-godot.log"
}

function Set-LiveConsoleTitle([string]$Title)
{
    try
    {
        $Host.UI.RawUI.WindowTitle = $Title
    }
    catch
    {
    }
}

function Ensure-LiveWinApi
{
    if ("StS2RelayLiveWin" -as [type])
    {
        return
    }

    Add-Type @"
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class StS2RelayLiveWin {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool SetWindowText(IntPtr hWnd, string lpString);
    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static List<IntPtr> FindByTitle(string title) {
        var found = new List<IntPtr>();
        EnumWindows((hWnd, lParam) => {
            if (!IsWindowVisible(hWnd)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(hWnd, sb, sb.Capacity);
            if (sb.ToString() == title) found.Add(hWnd);
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@
}

function Close-LiveConsoleWindows
{
    Ensure-LiveWinApi
    foreach ($title in @(
        "Server",
        "Gateway",
        "Host",
        "Client",
        "杀戮尖塔 2 联机优化服务器",
        "杀戮尖塔 2 联机弱网网关"
    ))
    {
        foreach ($hwnd in [StS2RelayLiveWin]::FindByTitle($title))
        {
            [void][StS2RelayLiveWin]::PostMessage($hwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
        }
    }
}

function Get-RoleWindowTitle([string]$Role)
{
    if ($Role -eq "host")
    {
        return "Slay the Spire 2 [Host]"
    }

    return "Slay the Spire 2 [Client]"
}

function Set-GameWindowTitle($Process, [string]$Title)
{
    if (-not $Process)
    {
        return
    }

    $live = Get-Process -Id $Process.Id -ErrorAction SilentlyContinue
    if (-not $live -or $live.MainWindowHandle -eq [IntPtr]::Zero)
    {
        return
    }

    Ensure-LiveWinApi
    [void][StS2RelayLiveWin]::SetWindowText($live.MainWindowHandle, $Title)
}

function Wait-GameWindow($Process, [int]$TimeoutSeconds = 30)
{
    $deadline = [datetime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([datetime]::UtcNow -lt $deadline)
    {
        $live = Get-Process -Id $Process.Id -ErrorAction SilentlyContinue
        if (-not $live)
        {
            Fail-Live "游戏进程已退出, PID $($Process.Id)."
        }

        if ($live.MainWindowHandle -ne [IntPtr]::Zero)
        {
            return $live
        }

        Start-Sleep -Milliseconds 200
    }

    Fail-Live "等待游戏窗口超时, PID $($Process.Id)."
}

function Wait-PortListen([int]$Port, [int]$TimeoutSeconds = 15)
{
    $deadline = [datetime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([datetime]::UtcNow -lt $deadline)
    {
        if (Test-PortInUse $Port)
        {
            return
        }

        Start-Sleep -Milliseconds 200
    }

    Fail-Live "等待端口 $Port 监听超时."
}

function Wait-PortFree([int]$Port, [int]$TimeoutSeconds = 8)
{
    $deadline = [datetime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([datetime]::UtcNow -lt $deadline)
    {
        if (-not (Test-PortInUse $Port))
        {
            return
        }

        Start-Sleep -Milliseconds 200
    }

    Fail-Live "端口 $Port 仍被占用."
}

function Stop-OriginLiveProcess([string]$ExePath, [string]$Label)
{
    $process = Get-OriginLiveProcess $ExePath
    if (-not $process)
    {
        return
    }

    Write-Live "停止旧的 $Label, PID $($process.Id)."
    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    try
    {
        $process.WaitForExit(5000) | Out-Null
    }
    catch
    {
    }
}

function Stop-OriginLive
{
    Stop-OriginLiveProcess (Get-RoleExe "client") "Client"
    Stop-OriginLiveProcess (Get-RoleExe "host") "Host"
    Stop-OriginLiveProcess (Get-GatewayExe) "Gateway"
    Stop-OriginLiveProcess (Get-ServerExe) "Server"
    Close-LiveConsoleWindows
    Wait-PortFree $script:GatewayPort
    Wait-PortFree $script:ServerPort
}

function Start-LiveWindow([string]$Title, [string]$ScriptName)
{
    $scriptPath = Join-Path $PSScriptRoot $ScriptName
    Start-Process -FilePath "powershell.exe" -WorkingDirectory $script:RepoRoot -ArgumentList @(
        "-NoExit",
        "-NoProfile",
        "-ExecutionPolicy", "Bypass",
        "-File", $scriptPath
    ) | Out-Null
    Write-Live "已打开 $Title 窗口."
}

function Follow-LiveLog([string]$LogFile, $Process, [string]$GameTitle = "")
{
    Write-Live "实时日志: $LogFile"
    Write-Live "关闭本窗口不会停止游戏. 按 Ctrl+C 只结束日志跟随."
    $offset = 0
    while ($true)
    {
        if ($GameTitle)
        {
            Set-GameWindowTitle $Process $GameTitle
        }

        if (Test-Path $LogFile)
        {
            $stream = [IO.File]::Open($LogFile, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
            try
            {
                if ($stream.Length -lt $offset)
                {
                    $offset = 0
                }

                $stream.Seek($offset, [IO.SeekOrigin]::Begin) | Out-Null
                $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8, $true, 4096, $true)
                $chunk = $reader.ReadToEnd()
                if ($chunk.Length -gt 0)
                {
                    Write-Host $chunk -NoNewline
                }

                $offset = $stream.Position
                $reader.Dispose()
            }
            finally
            {
                $stream.Dispose()
            }
        }

        if ($Process -and $Process.HasExited)
        {
            break
        }

        Start-Sleep -Milliseconds 250
    }
}

function Start-OriginRole([string]$Role, [string]$Position)
{
    Ensure-OriginLive
    $exe = Get-RoleExe $Role
    $running = Get-OriginLiveProcess $exe
    $logFile = Get-RoleLogPath $Role
    $gameTitle = Get-RoleWindowTitle $Role
    Set-LiveConsoleTitle $(if ($Role -eq "host") { "Host" } else { "Client" })
    if ($running)
    {
        Write-Live "$Role 已在运行, PID $($running.Id)."
        Set-GameWindowTitle $running $gameTitle
        Follow-LiveLog $logFile $running $gameTitle
        return $running
    }

    Ensure-ClientMod $Role
    Remove-Item $logFile -ErrorAction SilentlyContinue

    $oldAppData = $env:APPDATA
    $oldLocal = $env:LOCALAPPDATA
    $oldDotnet = $env:DOTNET_ROOT
    $oldLookup = $env:DOTNET_MULTILEVEL_LOOKUP
    try
    {
        $env:APPDATA = Get-RoleDataDir $Role
        $env:LOCALAPPDATA = Get-RoleDataDir $Role
        $env:DOTNET_ROOT = Join-Path $script:LiveRoot "dotnet9"
        $env:DOTNET_MULTILEVEL_LOOKUP = "0"
        $gameArgs = @(
            "--path", $script:OriginDir,
            "--windowed",
            "--resolution", "960x540",
            "--position", $Position,
            "--log-file", $logFile
        )
        if ($env:STS2RELAY_LIVE_TEST -eq "1")
        {
            $statusFile = Join-Path $script:LiveRoot "logs\$Role-status.json"
            $cmdFile = Join-Path $script:LiveRoot "logs\$Role-cmd.txt"
            $gameArgs += @(
                "--relay-debug",
                "--relay-role=$Role",
                "--relay-drive=manual",
                "--relay-status=$statusFile",
                "--relay-cmd=$cmdFile"
            )
        }

        $process = Start-Process -FilePath $exe -WorkingDirectory (Get-RoleDir $Role) -PassThru -ArgumentList $gameArgs
    }
    finally
    {
        $env:APPDATA = $oldAppData
        $env:LOCALAPPDATA = $oldLocal
        if ($null -eq $oldDotnet)
        {
            Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue
        }
        else
        {
            $env:DOTNET_ROOT = $oldDotnet
        }

        if ($null -eq $oldLookup)
        {
            Remove-Item Env:DOTNET_MULTILEVEL_LOOKUP -ErrorAction SilentlyContinue
        }
        else
        {
            $env:DOTNET_MULTILEVEL_LOOKUP = $oldLookup
        }
    }

    Write-Live "$Role 已启动, PID $($process.Id)."
    $process = Wait-GameWindow $process
    Set-GameWindowTitle $process $gameTitle
    Follow-LiveLog $logFile $process $gameTitle
    return $process
}
