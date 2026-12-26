# Upisuje LocalShareov vlastiti LC_UUID u izvršnu datoteku. Tvornički .NET pokretač ima isti UUID u svim aplikacijama,
# a macOS po njemu (uz potpis) razlikuje kome je dopuštena lokalna mreža (Apple TN3179).
param([string]$Source, [string]$Target, [string]$Rid)
$ErrorActionPreference = 'Stop'
$bytes = [IO.File]::ReadAllBytes($Source)
if ([BitConverter]::ToUInt32($bytes, 0) -ne 0xFEEDFACFL) { throw 'Nije 64-bitna Mach-O datoteka.' }
$hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("io.github.croivan.localshare/$Rid"))
$hash[6] = ($hash[6] -band 0x0F) -bor 0x40
$hash[8] = ($hash[8] -band 0x3F) -bor 0x80
$at = 32
$done = $false
for ($i = [BitConverter]::ToUInt32($bytes, 16); $i -gt 0; $i--) {
    if ([BitConverter]::ToUInt32($bytes, $at) -eq 0x1B) { [Array]::Copy($hash, 0, $bytes, $at + 8, 16); $done = $true }
    $at += [BitConverter]::ToUInt32($bytes, $at + 4)
}
if (-not $done) { throw 'Datoteka nema LC_UUID.' }
New-Item -ItemType Directory -Force (Split-Path $Target) | Out-Null
[IO.File]::WriteAllBytes($Target, $bytes)
