<#
  Builds Lumi (Free edition) as a single self-contained Lumi.exe.
  Output: artifacts\free\Lumi.exe  (+ SHA-256 printed and saved next to it)
  Works from any folder.
#>
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build-common.ps1') -Edition 'Free'
