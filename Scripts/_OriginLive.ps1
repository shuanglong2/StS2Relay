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
    $lines = netstat -ano | Select-String -Pattern ":$Port\s"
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

function Ensure-RelayConfig([string]$Role, [string]$Nickname, [string]$NetId)
{
    $configDir = Join-Path (Get-RoleDataDir $Role) "SlayTheSpire2\sts2_relay_optimizer"
    Ensure-Directory $configDir
    $configPath = Join-Path $configDir "config.json"
    $data = [ordered]@{
        Enabled = $true
        Mode = 3
        ServerHost = "127.0.0.1"
        ServerPort = $script:ServerPort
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
    Ensure-ClientMod "host"
    Ensure-ClientMod "client"
    Ensure-RelayConfig "host" "DebugHost" "10001"
    Ensure-RelayConfig "client" "DebugClient" "10002"
}

function Get-RoleLogPath([string]$Role)
{
    return Join-Path $script:LiveRoot "logs\$Role-godot.log"
}

function Follow-LiveLog([string]$LogFile, $Process)
{
    Write-Live "实时日志: $LogFile"
    Write-Live "关闭本窗口不会停止游戏. 按 Ctrl+C 只结束日志跟随."
    $offset = 0
    while ($true)
    {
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
    if ($running)
    {
        Write-Live "$Role 已在运行, PID $($running.Id)."
        Follow-LiveLog $logFile $running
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
        $process = Start-Process -FilePath $exe -WorkingDirectory (Get-RoleDir $Role) -PassThru -ArgumentList @(
            "--path", $script:OriginDir,
            "--windowed",
            "--resolution", "960x540",
            "--position", $Position,
            "--log-file", $logFile
        )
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
    Follow-LiveLog $logFile $process
    return $process
}
