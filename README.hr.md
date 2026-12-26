# LocalShare

Povučeš datoteku na računalo i ona stigne na njega. Bez oblaka, računa i kabela.

## Instalacija

### Windows

Preuzmi **[LocalShare.exe](https://github.com/croivan/LocalShare/releases/latest/download/LocalShare.exe)**, stavi ga u mapu po želji i pokreni.
Instalacije nema. Program nema plaćeni potpis, pa Windows može upozoriti: *Dodatne informacije* → *Svejedno pokreni*.

### Mac

Treba macOS 14 ili noviji. Otvori Terminal i zalijepi jedan redak.

Za Apple čip (M1 i noviji):

```sh
curl -fL https://github.com/croivan/LocalShare/releases/latest/download/LocalShare-mac-arm64.tar.gz | tar -xz -C /Applications && open /Applications/LocalShare.app
```

Za Intel:

```sh
curl -fL https://github.com/croivan/LocalShare/releases/latest/download/LocalShare-mac-x64.tar.gz | tar -xz -C /Applications && open /Applications/LocalShare.app
```

Naredba preuzme aplikaciju, stavi je u Aplikacije i otvori. Možeš i dvaput kliknuti arhivu, povući LocalShare u Aplikacije i otvoriti ga ondje,
ali ako je preuzmeš preglednikom, macOS je neće odmah pustiti jer nema plaćeni Appleov potpis: *Postavke sustava* → *Privatnost i sigurnost* → *Svejedno otvori*. Kad Mac pita za lokalnu mrežu, dopusti.
Kasnije se to mijenja u Postavke sustava → Privatnost i sigurnost → Lokalna mreža.

### Prvo slanje

1. Otvori LocalShare na oba računala.
2. Ako na *Pregledu* piše da vatrozid ne pušta druga računala, klikni **Dopusti** (na oba računala).
3. Kad se drugo računalo pojavi, ondje klikni **Upari** i na oba potvrdi da je kod isti.
4. Povuci datoteke ili mapu bilo gdje u prozor, ili klikni **Pošalji datoteke**.

| Upari jednom | Povuci datoteke na računalo |
|---|---|
| ![Kod za uparivanje, isti na oba računala](docs/pairing.png) | ![Stranica Računala s poljem za povlačenje datoteka](docs/computers.png) |

Primljeno se sprema u `Preuzimanja\LocalShare`; mapa se mijenja u postavkama. LocalShare mora biti otvoren na oba računala.

## Sinkronizirane mape

Otvori *Sinkronizacija*, klikni **Nova sinkronizacija**, odaberi mapu, računalo i smjer (oba, samo šalje ili samo prima), pa na drugom računalu
odaberi mapu i potvrdi. Promjene se prenose same, i kad je prozor zatvoren (LocalShare ostaje kod sata, a na Macu u traci izbornika).
Ako drugo računalo nije upaljeno, promjene ga čekaju.

- **Brisanje:** u oba smjera se uvijek prenosi. U jednom smjeru samo ako uključiš *Prenesi i brisanje*.
- **Koš:** obrisane i zamijenjene datoteke stoje 30 dana u skrivenoj mapi `.slanje-kos` (izbornik ⋯ → *Obrisano i zamijenjeno*).
- **Sukob:** ako istu datoteku promijeniš na oba računala, ostaju obje verzije, jedna s imenom računala i vremenom.
- **Smjer** se mijenja tako da sinkronizaciju ukloniš na oba računala i postaviš ponovno; datoteke ostaju i ne šalju se iznova ako su iste.
- Ne prenose se poveznice, privremene datoteke (`~$…`, `.part`, `.crdownload`) i sistemske sitnice (`.DS_Store`, `Thumbs.db`).
- Ovo nije sigurnosna kopija: pogrešna izmjena prenese se i na drugo računalo, a koš se prazni.

## Nadogradnja

LocalShare povremeno pogleda ima li na GitHubu nova verzija. Kad je ima, na *Pregledu* (i u izborniku ikone kod sata) piše **Ažuriraj**.
Jedan klik: preuzme je, zatvori se, zamijeni i ponovno otvori. Uparivanje, postavke i sinkronizirane mape ostaju.

- Ako je novu verziju već preuzelo jedno tvoje računalo, ostala je uzimaju od njega, a ne s interneta.
- Provjera novih verzija jedino je što LocalShare radi na internetu. Isključuje se u postavkama; datoteke nikad ne izlaze iz kućne mreže.
- Bez interneta: paket `LocalShare.nadogradnja` iz [izdanja](https://github.com/croivan/LocalShare/releases) stavi uz LocalShare na jednom računalu.
- Prihvaća se samo paket s potpisom izdavača i samo novija verzija.
- Ako se nova verzija ne pokrene, vraća se stara. Ako usred zamjene nestane struje, stara je u istoj mapi pod imenom `~$LocalShare-staro`.
- Na Macu LocalShare mora biti u mapi u koju smiješ pisati (npr. Aplikacije). Ako macOS pita smije li mijenjati aplikacije, dopusti.
- Tko je imao stariji program, *Slanje*: LocalShare pri prvom pokretanju preuzme njegova uparena računala i postavke. Stari zatim obriši.

**Ne vidi drugo računalo?** Provjeri da su oba na istoj mreži (ne na gostujućem Wi-Fiju), pa u *Računalima* probaj *Dodaj po IP adresi*.

## Razvoj

Treba .NET 10 SDK.

| Što | Naredba |
|---|---|
| Testovi | `dotnet test tests/LocalShare.Tests` |
| Novo izdanje na GitHub | povećaj `Version` u `Directory.Build.props`, spremi i pošalji promjene, pa `.\objavi.ps1 -GitHub` |
| Izdanje samo u mapu `izdanje` | `.\objavi.ps1` |
| Samo arhive za Mac | `.\objavi-mac.ps1` |
| Dvije kopije na jednom računalu | `LocalShare.exe --profil a` i `LocalShare.exe --profil b` |

- `src/LocalShare.Core`: identitet, mDNS, uparivanje, prijenos i vatrozid, bez sučelja
- `src/LocalShare.App`: Avalonia sučelje
- `tests/LocalShare.Tests`: dva prava čvora preko TLS-a i cijeli tok kroz sučelje bez zaslona

### Ključ izdavača

Paket se potpisuje ključem `%USERPROFILE%\.slanje\kljuc-izdanja.pem`. **Spremi njegovu kopiju na sigurno i nikome je ne daj.**
Tko ima ključ, može tvojim računalima ponuditi svoju verziju; ako ga izgubiš, sljedeća verzija mora se opet instalirati ručno.
Novi ključ radi `dotnet run --project tools/LocalShare.Paket -- kljuc <datoteka>`, a ispisani javni dio ide u `UpdatePackage.PublisherKey`.

Oznake `slanje` u protokolu i skrivenim mapama ostale su iz vremena prije preimenovanja, da stara uparivanja i sinkronizirane mape rade dalje.

### Protokol

HTTPS na priključku 45870 (ako je zauzet, na slobodnom), oglas `_slanje._tcp` preko mDNS-a. Ako mDNS ne prolazi, aplikacija sama
pita adrese u istoj podmreži (najviše 254) sluša li na njima LocalShare: svakih 30 s dok nikoga ne vidi, inače svakih 5 min. Identitet uređaja je
SHA-256 otisak njegova certifikata; oba kraja ga moraju pokazati. Kod za uparivanje računa se iz oba otiska i dva
slučajna broja, a pokretač se na svoj obveže unaprijed, pa ga napadač u sredini ne može namjestiti.
Svaka datoteka ide kao jedan zahtjev sa SHA-256 zbrojem na kraju i na svoje mjesto dolazi tek nakon provjere.

Obrnute veze (`Links.cs`): ako se jedno računalo ne može samo spojiti (macOS bez dopuštenja za lokalnu mrežu, vatrozid), drugo mu drži
otvorene prazne veze pa ono kroz njih šalje. Unutar njih ide ista TLS sesija s provjerom oba certifikata.

Sinkronizacija (`Sync/`): svako računalo šalje samo svoje promjene u odnosu na zadnje usklađeno stanje, a u istom trenutku
mapu mijenja samo jedna strana. Datoteka `.slanje-mapa` potvrđuje da je to prava mapa, pa isključeni disk ne izgleda kao brisanje.

Nadogradnja (`UpdatePackage.cs`, `LocalShareNode.Updates.cs`, `Updater.cs`): računalo u javljanju navede verziju paketa koji ima, a upareno ga
preuzme s `/api/update`. Zadnju verziju na GitHubu (`OnlineReleases.cs`) otkriva preusmjeravanje s `releases/latest`. Zamjenu radi nova verzija pokrenuta sa strane (`--zamijeni`), jer se program ne može pouzdano zamijeniti dok radi.

Podaci aplikacije su u `%APPDATA%\LocalShare`; privatni ključ je zaštićen Windows računom (DPAPI).
Na Macu su u `~/Library/Application Support/LocalShare`, a ključ može čitati samo tvoj korisnički račun.

## Licence

Biblioteke koje program koristi popisane su u [LICENCE-BIBLIOTEKA.md](LICENCE-BIBLIOTEKA.md).
