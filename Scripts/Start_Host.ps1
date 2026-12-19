$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Start-OriginRole "host" "40,40" | Out-Null
