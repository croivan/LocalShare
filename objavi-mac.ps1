# Slaže LocalShare.app za Mac, i na Windowsu. Rezultat su dvije arhive u mapi "izdanje": arm64 za Apple (M) čipove, x64 za Intel.
# Sve odjednom, s paketom nadogradnje, slaže objavi.ps1.
param([string]$Verzija, [string]$Izdanje = "$PSScriptRoot\izdanje")
$ErrorActionPreference = 'Stop'
if (-not $Verzija) { $Verzija = ([xml](Get-Content -LiteralPath "$PSScriptRoot\Directory.Build.props" -Raw)).SelectSingleNode('//Version').InnerText }
$Izdanje = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Izdanje)
$local = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
$dotnet = if (Test-Path $local) { $local } else { 'dotnet' }
$work = Join-Path ([IO.Path]::GetTempPath()) ('localshare-mac-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $Izdanje | Out-Null

# Cijela se aplikacija mora potpisati (ad hoc, bez Appleova računa), inače je macOS ne otvara dvoklikom. Appleov codesign postoji samo na Macu,
# pa ovo radi rcodesign. Preuzima se jednom, i to samo točno ova verzija.
function Get-Potpisivac {
    $naziv = 'apple-codesign-0.29.0-x86_64-pc-windows-msvc'
    $mapa = Join-Path $env:LOCALAPPDATA 'LocalShare-alati'
    $zip = "$mapa\$naziv.zip"
    New-Item -ItemType Directory -Force $mapa | Out-Null
    if (-not (Test-Path -LiteralPath $zip)) { Invoke-WebRequest "https://github.com/indygreg/apple-platform-rs/releases/download/apple-codesign/0.29.0/$naziv.zip" -OutFile $zip }
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne '54bb500e2da7a8de02fcae0f331d1cac6e6d7173b4281042ff9c528ba3159aaa') {
        Remove-Item -LiteralPath $zip
        throw 'Preuzeti rcodesign nije onaj očekivani. Pokušaj ponovno.'
    }
    Expand-Archive -LiteralPath $zip "$work\alat"
    "$work\alat\$naziv\rcodesign.exe"
}

# Izvršne dozvole ne postoje na Windowsu, pa ih upisujemo izravno u arhivu.
$plain = [IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead'
$exec = $plain -bor [IO.UnixFileMode]'UserExecute, GroupExecute, OtherExecute'

try {
    $rcodesign = Get-Potpisivac
    foreach ($arch in 'arm64', 'x64') {
        $contents = "$work\$arch\LocalShare.app\Contents"
        & $dotnet publish "$PSScriptRoot\src\LocalShare.App" -c Release -r "osx-$arch" --self-contained --artifacts-path "$work\gradnja" -o "$contents\MacOS" "-p:Version=$Verzija" -p:PublishSingleFile=true -p:DebugType=none
        if ($LASTEXITCODE -ne 0) { throw 'Objava nije uspjela.' }
        Remove-Item "$contents\MacOS\*.pdb" -ErrorAction Ignore
        New-Item -ItemType Directory "$contents\Resources" | Out-Null
        $plist = [regex]::new('(?<=<key>CFBundle(ShortVersionString|Version)</key><string>)[^<]*')
        $text = [IO.File]::ReadAllText("$PSScriptRoot\mac\Info.plist")
        if ($plist.Count($text) -ne 2) { throw 'U Info.plist nisam našao oba zapisa verzije.' }
        [IO.File]::WriteAllText("$contents\Info.plist", $plist.Replace($text, $Verzija))
        Copy-Item "$PSScriptRoot\mac\localshare.icns" "$contents\Resources"

        # U mapi MacOS smije biti samo izvršni kod (zato jedna datoteka), inače se potpis cijele aplikacije ne da ispravno složiti.
        $visak = Get-ChildItem "$contents\MacOS" | Where-Object { $_.Name -ne 'LocalShare' -and $_.Extension -ne '.dylib' }
        if ($visak) { throw "Neočekivane datoteke u aplikaciji: $($visak.Name -join ', ')" }
        $ispis = & $rcodesign sign "$work\$arch\LocalShare.app" 2>&1
        if ($LASTEXITCODE -ne 0 -or "$ispis" -match 'do not know how') { throw "Potpisivanje nije uspjelo: $($ispis -join [Environment]::NewLine)" }

        $target = "$Izdanje\LocalShare-mac-$arch.tar.gz"
        $gzip = [IO.Compression.GZipStream]::new([IO.File]::Create($target), [IO.Compression.CompressionLevel]::Optimal)
        $tar = [Formats.Tar.TarWriter]::new($gzip, [Formats.Tar.TarEntryFormat]::Pax, $false)
        try {
            foreach ($item in Get-ChildItem "$work\$arch" -Recurse | Sort-Object FullName) {
                $name = [IO.Path]::GetRelativePath("$work\$arch", $item.FullName).Replace('\', '/')
                if ($item.PSIsContainer) {
                    $entry = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::Directory, "$name/")
                    $entry.Mode = $exec
                    $tar.WriteEntry($entry)
                    continue
                }
                $entry = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::RegularFile, $name)
                $entry.Mode = if ($item.Name -eq 'LocalShare' -or $item.Extension -eq '.dylib') { $exec } else { $plain }
                $entry.ModificationTime = $item.LastWriteTimeUtc
                $entry.DataStream = [IO.File]::OpenRead($item.FullName)
                try { $tar.WriteEntry($entry) } finally { $entry.DataStream.Dispose() }
            }
        }
        finally { $tar.Dispose(); $gzip.Dispose() }
    }
}
finally { Remove-Item $work -Recurse -Force -ErrorAction Ignore }
Get-ChildItem $Izdanje | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB) } }
