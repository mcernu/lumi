<#
  Builds Lumi Supporter (DJ crossfade, colours from the cover, Soundroom) as Lumi-Supporter.exe.
  Output: artifacts\supporter\Lumi-Supporter.exe  (+ SHA-256 printed and saved next to it)
  This edition is distributed privately to supporters: never attach it to a public GitHub Release.
  Works from any folder.
#>
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build-common.ps1') -Edition 'Supporter'
