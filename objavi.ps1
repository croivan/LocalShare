# Slaže cijelo izdanje u mapu "izdanje": LocalShare.exe, dvije arhive za Mac i potpisani paket nadogradnje za sve njih.
# Verzija se mijenja samo u Directory.Build.props. -Verzija i -Izdanje služe za probna izdanja.
# -GitHub ga i objavi (treba program gh i prijava: gh auth login). -Opis je tekst uz izdanje.
param([switch]$GitHub, [string]$Opis, [string]$Verzija, [string]$Izdanje = "$PSScriptRoot\izdanje")
$ErrorActionPreference = 'Stop'
$kljuc = Join-Path $env:USERPROFILE '.slanje\kljuc-izdanja.pem'
if (-not (Test-Path -LiteralPath $kljuc -PathType Leaf)) {
    throw "Nema privatnog ključa izdavača ($kljuc), a bez njega se nadogradnja ne može potpisati. Vrati ga iz sigurnosne kopije; novi ključ postojeće instalacije ne bi prihvatile."
}
if (-not $Verzija) { $Verzija = ([xml](Get-Content -LiteralPath "$PSScriptRoot\Directory.Build.props" -Raw)).SelectSingleNode('//Version').InnerText }
if ($Verzija -notmatch '^\d+\.\d+\.\d+$') { throw "Verzija mora biti oblika 1.2.3, a ne '$Verzija'." }
if ($GitHub) {
    # Objavljuje se samo ono što je u repozitoriju, i svaka verzija samo jednom.
    $repo = 'croivan/LocalShare'
    git -C $PSScriptRoot fetch --quiet origin
    if (git -C $PSScriptRoot status --porcelain) { throw 'Imaš nespremljene promjene. Prvo ih spremi u git (commit) i pošalji (push).' }
    $commit = git -C $PSScriptRoot rev-parse HEAD
    if ($commit -ne (git -C $PSScriptRoot rev-parse origin/main)) { throw 'Zadnje promjene nisu na GitHubu. Prvo ih pošalji (git push).' }
    if (git -C $PSScriptRoot ls-remote --tags origin "v$Verzija") { throw "Verzija $Verzija već je objavljena. Povećaj Version u Directory.Build.props." }
}
$Izdanje = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Izdanje)
$local = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
$dotnet = if (Test-Path $local) { $local } else { 'dotnet' }
$work = Join-Path ([IO.Path]::GetTempPath()) ('localshare-izdanje-' + [guid]::NewGuid().ToString('N'))
$gotovo = "$work\gotovo"

# Uz odredište pa preimenovanje, da nitko ne vidi napola zapisanu datoteku. Staru zna držati otvorenom sinkronizacija ili netko tko je upravo preuzima.
function Copy-Finished([string]$Name, [int]$Seconds = 60) {
    $target = Join-Path $Izdanje $Name
    try {
        Copy-Item -LiteralPath "$gotovo\$Name" "$target.part"
        for ($i = 1; ; $i++) {
            try {
                # Replace radi i dok netko čita staru datoteku, ali ne smije na pokrenuti program.
                if ($Name -ne 'LocalShare.exe' -and (Test-Path -LiteralPath $target)) { [IO.File]::Replace("$target.part", $target, [NullString]::Value) }
                else { [IO.File]::Move("$target.part", $target, $true) }
                return
            }
            catch { if ($i -ge $Seconds) { throw }; Start-Sleep 1 }
        }
    }
    finally { Remove-Item -LiteralPath "$target.part" -ErrorAction Ignore }
}

try {
    & $dotnet publish "$PSScriptRoot\src\LocalShare.App" -c Release -r win-x64 --self-contained --artifacts-path "$work\win" -o "$work\exe" "-p:Version=$Verzija" `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none
    if ($LASTEXITCODE -ne 0) { throw 'Objava nije uspjela.' }
    New-Item -ItemType Directory $gotovo | Out-Null
    Move-Item "$work\exe\LocalShare.exe" $gotovo
    & "$PSScriptRoot\objavi-mac.ps1" -Verzija $Verzija -Izdanje $gotovo | Out-Null

    & $dotnet build "$PSScriptRoot\tools\LocalShare.Paket" -c Release --artifacts-path "$work\alat" -o "$work\paket"
    if ($LASTEXITCODE -ne 0) { throw 'Alat za potpisivanje se ne može složiti.' }
    & $dotnet "$work\paket\LocalShare.Paket.dll" slozi $kljuc "$gotovo\LocalShare.nadogradnja" $Verzija "win-x64=$gotovo\LocalShare.exe" `
        "osx-arm64=$gotovo\LocalShare-mac-arm64.tar.gz" "osx-x64=$gotovo\LocalShare-mac-x64.tar.gz"
    if ($LASTEXITCODE -ne 0) { throw 'Paket nadogradnje nije složen.' }

    # Tek sad, kad je sve uspjelo, diramo mapu izdanja. Paket ide zadnji: čim se pojavi, pokrenuti programi ga nude.
    New-Item -ItemType Directory -Force $Izdanje | Out-Null
    Copy-Finished 'LocalShare-mac-arm64.tar.gz'
    Copy-Finished 'LocalShare-mac-x64.tar.gz'
    $zauzet = $false
    try { Copy-Finished 'LocalShare.exe' 5 }
    catch {
        if (-not (Test-Path -LiteralPath "$Izdanje\LocalShare.exe")) { throw }
        $zauzet = $true
    }
    Copy-Finished 'LocalShare.nadogradnja'
    if ($zauzet) { Write-Host "LocalShare.exe je pokrenut pa je ostao kakav jest. Pokrenuti LocalShare sam će ponuditi nadogradnju na $Verzija." -ForegroundColor Yellow }

    if ($GitHub) {
        $tekst = if ($Opis) { $Opis } else { "LocalShare $Verzija" }
        # Iz radne mape, jer je LocalShare.exe u mapi izdanja možda ostao stari.
        # gh izdanje učini vidljivim tek kad su sve datoteke gore, pa programi ne vide napola objavljenu verziju.
        $datoteke = 'LocalShare.exe', 'LocalShare-mac-arm64.tar.gz', 'LocalShare-mac-x64.tar.gz', 'LocalShare.nadogradnja' | ForEach-Object { "$gotovo\$_" }
        gh release create "v$Verzija" @datoteke --repo $repo --target $commit --title "LocalShare $Verzija" --notes $tekst
        if ($LASTEXITCODE -ne 0) { throw 'Objava na GitHub nije uspjela.' }
    }
}
finally { Remove-Item $work -Recurse -Force -ErrorAction Ignore }
Write-Host "Izdanje $Verzija je u mapi $Izdanje"
Get-ChildItem -LiteralPath $Izdanje -File | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB) } }
