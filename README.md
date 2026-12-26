# LocalShare

**English** · [Hrvatski](README.hr.md)

Drag a file onto a computer and it arrives there. No cloud, no account, no cable.

LocalShare sends files and keeps folders in sync between Windows and Mac computers on your home network.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/overview-dark.png">
  <img src="docs/overview.png" alt="Overview page: a transfer in progress, recent activity and a computer waiting to be paired">
</picture>

- **Send anything** by dragging files or folders into the window. Size is limited only by disk space.
- **Sync folders** in both directions or just one, in the background.
- **Private:** files go straight from one computer to the other over an encrypted connection and never leave your network.
- **Pair once** by comparing a six-digit code. Strangers on the same network can't send you anything.
- **One-click updates**, checked against the publisher's signature.

> [!NOTE]
> The app's interface is currently in Croatian only. The instructions below give the Croatian labels with their meaning, and there is a [short glossary](#whats-what-in-the-app).

## Install

### Windows

Download **[LocalShare.exe](https://github.com/croivan/LocalShare/releases/latest/download/LocalShare.exe)**, put it in any folder and run it.
There is no installer. The app has no paid code-signing certificate, so Windows may warn you: click *More info* → *Run anyway*.

### Mac

Requires macOS 14 or later. Open Terminal and paste one line.

Apple silicon (M1 and later):

```sh
curl -fL https://github.com/croivan/LocalShare/releases/latest/download/LocalShare-mac-arm64.tar.gz | tar -xz -C /Applications && open /Applications/LocalShare.app
```

Intel:

```sh
curl -fL https://github.com/croivan/LocalShare/releases/latest/download/LocalShare-mac-x64.tar.gz | tar -xz -C /Applications && open /Applications/LocalShare.app
```

This downloads the app, puts it in Applications and opens it. You can also double-click the archive and drag LocalShare to Applications yourself.
If you downloaded it with a browser, macOS will block it at first because it has no paid Apple signature: go to *System Settings* → *Privacy & Security* → *Open Anyway*.

When the Mac asks about the local network, allow it. You can change this later in *System Settings* → *Privacy & Security* → *Local Network*.

## Send your first file

1. Open LocalShare on both computers.
2. If *Pregled* (Overview) says the firewall is blocking other computers, click **Dopusti** (Allow). Do this on both.
3. When the other computer appears, click **Upari** (Pair) and confirm on both that the code is the same.
4. Drag files or a folder anywhere into the window, or click **Pošalji datoteke** (Send files).

| Pair once | Drop files on a computer |
|---|---|
| ![Pairing code, identical on both computers](docs/pairing.png) | ![Computers page with a drop area](docs/computers.png) |

Received files go to a `LocalShare` folder inside Downloads, which you can change in the settings. LocalShare must be running on both computers.

**Can't see the other computer?** Make sure both are on the same network (not guest Wi-Fi), then try *Računala* (Computers) → **Dodaj po IP adresi** (Add by IP address).

## Synced folders

![Sync page with two folders](docs/sync.png)

Open *Sinkronizacija* (Sync), click **Nova sinkronizacija** (New sync), choose a folder, a computer and a direction (both ways, send only or receive only). Then pick a folder on the other computer and confirm.
Changes transfer on their own, even with the window closed: LocalShare stays in the system tray, or in the menu bar on a Mac. If the other computer is off, changes wait for it.

- **Deletions** always carry over in two-way sync. In one-way sync they do so only if you turn on *Prenesi i brisanje* (Also transfer deletions).
- **Trash:** deleted and replaced files are kept for 30 days in a hidden `.slanje-kos` folder (menu ⋯ → *Obrisano i zamijenjeno*).
- **Conflicts:** if you change the same file on both computers, both versions are kept, one marked with the computer's name and the time.
- **Changing direction:** remove the sync on both computers and set it up again. Files stay, and identical ones are not sent again.
- **Not synced:** links, temporary files (`~$…`, `.part`, `.crdownload`) and system files such as `.DS_Store` and `Thumbs.db`.
- **This is not a backup.** A bad edit is copied to the other computer too, and the trash is emptied over time.

## Updates

LocalShare occasionally checks GitHub for a new version. When there is one, **Ažuriraj** (Update) appears on *Pregled* and in the tray menu.
One click downloads it, closes the app, replaces it and opens it again. Pairings, settings and synced folders are kept.

- Once one of your computers has the new version, the others get it from that computer instead of the internet.
- This check is the only thing LocalShare does on the internet, and you can turn it off in the settings.
- To update offline, put `LocalShare.nadogradnja` from [Releases](https://github.com/croivan/LocalShare/releases) next to LocalShare on one computer.
- Only newer versions signed by the publisher are accepted.
- If the new version doesn't start, the old one is restored. If the power fails halfway, the old one is in the same folder as `~$LocalShare-staro`.
- On a Mac, LocalShare must be in a folder you can write to, such as Applications. If macOS asks whether it may modify apps, allow it.

## What's what in the app

| Croatian | English |
|---|---|
| Pregled | Overview |
| Računala | Computers |
| Prijenosi | Transfers |
| Sinkronizacija | Sync |
| Primljene datoteke | Received files |
| Postavke | Settings |
| Pomoć | Help |
| Pošalji datoteke / Pošalji mapu | Send files / Send folder |
| Upari | Pair |
| Da, isti je / Odbij | Yes, it matches / Reject |
| Prihvati | Accept |
| Dopusti | Allow |
| Ažuriraj / Kasnije | Update / Later |
| Treba tvoju pažnju | Needs your attention |

## Development

Requires the .NET 10 SDK. Release scripts run in PowerShell 7 on Windows, including the Mac builds.

| Task | Command |
|---|---|
| Run the tests | `dotnet test tests/LocalShare.Tests` |
| Publish a release to GitHub | raise `Version` in `Directory.Build.props`, commit and push, then `.\objavi.ps1 -GitHub` |
| Build a release into `izdanje` only | `.\objavi.ps1` |
| Build only the Mac archives | `.\objavi-mac.ps1` |
| Run two copies on one computer | `LocalShare.exe --profil a` and `LocalShare.exe --profil b` |

- `src/LocalShare.Core`: identity, discovery, pairing, transfers, sync and firewall, with no UI
- `src/LocalShare.App`: the [Avalonia](https://avaloniaui.net) UI
- `tests/LocalShare.Tests`: real nodes talking over TLS, and the whole UI flow run headless

GitHub Actions opens and updates every build on macOS 15 and 26 (Apple silicon) and macOS 15 (Intel).

### Publisher key

The update package is signed with `%USERPROFILE%\.slanje\kljuc-izdanja.pem`, which is never part of the repository. Whoever holds this key can offer their own version to installed copies; if it is lost, the next version must be installed by hand.
To create one for a fork, run `dotnet run --project tools/LocalShare.Paket -- kljuc <file>` and put the printed public part in `UpdatePackage.PublisherKey`.

### How it works

**Discovery.** Computers announce themselves as `_slanje._tcp` over mDNS and listen for HTTPS on port 45870, or on a free port if that one is taken. If mDNS doesn't get through, LocalShare asks the addresses in its own subnet (at most 254) whether it is running there.

**Identity and pairing.** A device is identified by the SHA-256 fingerprint of its certificate, and both ends must present theirs. The pairing code is derived from both fingerprints and two random numbers. The initiator commits to its number in advance, so someone in the middle can't force a matching code.

**Transfers.** Each file is one request with a SHA-256 checksum at the end, and is moved into place only after it has been verified.

**Reverse connections** (`Links.cs`). If one computer can't connect out, for example a Mac without local network permission, the other keeps idle connections open for it to send through. They carry the same TLS session, with both certificates checked.

**Sync** (`Sync/`). Each computer sends only its own changes since the last agreed state, and only one side modifies the folder at a time. A `.slanje-mapa` file marks the real folder, so an unplugged drive doesn't look like a mass deletion.

**Updates** (`UpdatePackage.cs`, `Updater.cs`). A paired computer advertises the package it has, and others fetch it from there. The new version itself performs the replacement, because a running app can't reliably replace itself.

**Data** is stored in `%APPDATA%\LocalShare`, with the private key protected by your Windows account (DPAPI). On a Mac it is in `~/Library/Application Support/LocalShare`, and only your user can read the key.

The `slanje` names in the protocol and hidden folders come from the app's original name and are kept so that existing pairings and synced folders keep working.

## Licences

The libraries LocalShare uses are listed in [LICENCE-BIBLIOTEKA.md](LICENCE-BIBLIOTEKA.md) (in Croatian).
