#!/bin/bash
# Isprobava složenu aplikaciju na Macu: dvoklik na arhivu, pokretanje i zamjenu novijom verzijom.
# isprobaj.sh <arhiva> <novija arhiva> <mapa za slike>
set -uo pipefail
arhiva=$(realpath "$1"); novija=$(realpath "$2"); mkdir -p "$3"; slike=$(realpath "$3")
podaci="$HOME/Library/Application Support/LocalShare/profil-proba"
radi() { pgrep -f "$1/Contents/MacOS/LocalShare" >/dev/null; }
nema() { ! pgrep -f MacOS/LocalShare >/dev/null; }
ugasi() { pkill -f MacOS/LocalShare; cekaj 15 nema || pad "ne gasi se na nalog sustava"; }
cekaj() { local i; for i in $(seq "$1"); do "${@:2}" && return 0; sleep 1; done; return 1; }
pad() {
  echo "::error::$1"
  screencapture -x "$slike/greska.png"
  cat "$podaci/greske.log" "$podaci/nadogradnja/greska.txt" 2>/dev/null
  log show --last 3m --style compact --predicate 'eventMessage CONTAINS[c] "localshare"' | grep -vE 'so_error|SYN_SENT' | grep -iE 'error|den(y|ied)|fail|invalid|reject' | tail -40 | cut -c1-300
  exit 1
}
inacica() { plutil -extract CFBundleShortVersionString raw "$1/Contents/Info.plist"; }

pokreni() { # opis, aplikacija
  echo "--- $1"
  codesign --verify --deep --strict --verbose=2 "$2" || pad "$1: potpis nije ispravan"
  open "$2" --args --profil proba || pad "$1: ne otvara se"
  cekaj 30 radi "$2" || pad "$1: ne radi"
  sleep 8
  radi "$2" || pad "$1: ugasila se nakon pokretanja"
  screencapture -x "$slike/$1.png"
}

sw_vers; uname -m
for nacin in terminal dvoklik; do
  mapa="$HOME/proba-$nacin"; mkdir "$mapa"; cp "$arhiva" "$mapa/LocalShare.tar.gz"
  if [ $nacin = terminal ]; then tar -xzf "$mapa/LocalShare.tar.gz" -C "$mapa"
  else open -g -a "Archive Utility" "$mapa/LocalShare.tar.gz"; cekaj 60 test -d "$mapa/LocalShare.app" || pad "arhiva se ne raspakirava"; sleep 5; fi
  pokreni "$nacin" "$mapa/LocalShare.app"
  ugasi
done

echo "--- nadogradnja"
aplikacija="$HOME/proba-dvoklik/LocalShare.app"; stara=$(inacica "$aplikacija")
pokreni "prije nadogradnje" "$aplikacija"
sprema="$podaci/nadogradnja/novo"; mkdir -p "$sprema"; tar -xzf "$novija" -C "$sprema"
pid=$(pgrep -f "$aplikacija/Contents/MacOS/LocalShare" | head -1)
"$sprema/LocalShare.app/Contents/MacOS/LocalShare" --zamijeni "$pid" "$aplikacija" proba &
zamjena=$!
cekaj 30 test -f "$podaci/nadogradnja/spreman" || pad "pomoćni program se nije javio"
kill "$pid"
wait $zamjena || pad "zamjena nije uspjela"
nova=$(inacica "$aplikacija"); echo "$stara -> $nova"
[ "$nova" != "$stara" ] || pad "ostala je stara verzija"
cekaj 30 radi "$aplikacija" || pad "nova verzija ne radi"
sleep 5; screencapture -x "$slike/poslije nadogradnje.png"
codesign --verify --deep --strict "$aplikacija" || pad "potpis nakon nadogradnje nije ispravan"
ls -A "$HOME/proba-dvoklik"
ugasi
echo "Sve radi."
