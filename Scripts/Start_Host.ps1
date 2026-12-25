$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Set-LiveConsoleTitle "Host"
Start-OriginRole "host" "40,40" | Out-Null
