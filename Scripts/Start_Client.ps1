$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Start-OriginRole "client" "1040,40" | Out-Null
