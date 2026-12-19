$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_OriginLive.ps1")
Ensure-OriginLive
Write-Live "Origin 双开环境已就绪: $LiveRoot"
