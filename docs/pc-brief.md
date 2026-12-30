# Brief for the Claude session on the PC

You're picking up Attic for Windows, a client for the self-hosted
[Attic server](https://github.com/anthonycastelli/attic-server). The goal is what the
[Mac app](https://github.com/anthonycastelli/attic-app) does, plus what people expect from Dropbox.

**All of this code was written on a Mac without a compiler. It has never been built, and no test
has ever run.** It was checked only by reading. Expect compile errors, above all in
`Attic.CloudFiles` and the XAML. Fix what's wrong; don't take a comment's word for how Windows
behaves.

Work on branches, rebase onto `main`, never merge. Read `CLAUDE.md` for the rules that protect files.

## 1. Build and test the core

1. Check `dotnet --version` is 10.0.100 or later. If anything needs installing, ask the person at
   the PC first.
2. `dotnet test tests/Attic.Core.Tests`. When a test fails, work out whether the engine or the
   simulated folder is wrong before changing either.
3. Build `src/Attic.CloudFiles`, then `src/Attic.App` for this PC's architecture. Package versions
   were looked up on nuget.org but never restored together.

Done when every test passes and the app builds. Commit that on its own.

## 2. Try it with files that don't matter

**Not with a real account first.** This code deletes and moves files. Ask for a test account on the
server, with nothing in it anyone needs, and let the person type its password themselves.

Turn on Developer Mode, run the packaged app (it can't run unpackaged: the sync root, the startup
task and notifications need the package), and go through these in order:

- Setup finds the server, or takes an address. Sign in with a password. Attic is in the sidebar.
- Files appear online-only. Open one, and a large one. Cancel a download. Unplug the network
  halfway through one: the app opening it must get an error, not hang.
- Make, edit, rename, move and delete files and folders both here and on the web.
- Save from Word, Excel and Notepad, which each save differently. The item must keep its versions
  and links: check Version History on the web.
- Edit the same file here and on the web while sync is paused, then resume. Both must survive.
- *Always keep on this device* and *Free up space*, on a file and on a folder.
- Quit, change files in the Attic folder, start again.
- Sign out with a file that hasn't uploaded yet. It must still be on the PC.
- Sleep and wake, and switch from Wi-Fi to a phone's hotspot.

Move a row in `docs/parity.md` to *Works* only after seeing it work.

## 3. Check these guesses first

Each is something the code relies on that couldn't be checked from a Mac:

| Guess | Where |
| --- | --- |
| Unregistering the sync root leaves downloaded files as ordinary files and removes online-only ones. If it doesn't, signing out could lose or strand files | `SyncRoot.Unregister`, `AppModel.EndAsync` |
| `CfUpdatePlaceholder` with `DEHYDRATE` works on an edited file once it's marked in sync, and on one that's already online-only | `LocalTree.SetRemoteContent` |
| An exclusive `CfOpenFileWithOplock` fails while an app has the file open | `LocalTree.SetRemoteContent`, `Dehydrate`, `Detach` |
| `AlwaysFull` population with every placeholder made up front never makes Explorer wait on a folder | `SyncRoot.RegisterAsync` |
| New placeholders take the pin state of a kept folder | `LocalTree.CreatePlaceholder` |
| Changing the pin in Explorer raises an attribute change the watcher sees | `FolderWatcher` |
| Office's save, which moves the old file aside, keeps the item's identity | `SyncEngine.ReconcileAsync` |
| Nothing can change a file between `Adopt`'s stamp check and marking it in sync. There's a small gap; a USN check or an exclusive handle would close it | `LocalTree.Adopt` |
| Windows' device watcher finds `_attic._tcp`, with its `url` text entry | `ServerDiscovery` |
| The tray icons, tray window position and focus behave, including on a second screen | `App`, `TrayWindow` |

## 4. Then, in this order

1. **Explorer's right-click menu**, the largest gap next to the Mac app: Copy Attic Link, Copy
   Private Link…, Share with…, View on Attic, File Info…, Version History… (the last off by
   default). Register the verbs through the package's Cloud Files extension
   (`desktop3:CloudFiles`), as `IExplorerCommand` handlers. The handler runs in Explorer, so keep it
   tiny: it passes the path to the app over a named pipe only this user can open, and the app does
   the work. It must never touch the sign-in token. The client calls are in `AtticClient`.
2. **Uploads that survive a restart**: keep `AtticClient.unfinished` in the database.
3. **Thumbnails** for online-only files, with a thumbnail provider in the same extension.
4. **Packaging.** The package needs a code-signing certificate whose subject matches `Publisher` in
   `Package.appxmanifest`. The owner chose a self-signed test certificate for now, for private
   builds on their own PCs: follow [test-build.md](test-build.md), and ask before making or
   trusting it. How to sign public releases is still their decision. Never commit a certificate, key
   or package, and don't publish a release.
5. The rest of `docs/parity.md`.

## Known limits

- **The server lists this PC as "other".** It refuses a platform it doesn't know, and older Apple
  apps may fail to read a device list with a new one. `DevicePlatform.Current` becomes `windows`
  once attic-api, the server and the Apple app are ready for it.
- The server's changes wait while a batch of uploads runs, so a long upload delays them.
- Links (symlinks) are skipped in both directions.
- *Copied links* has a switch in Settings but nothing to announce until the right-click menu exists.

## When you finish a stretch of work

Push a branch and say, in its description, what you built, what you saw working and what you
didn't get to. The session on the Mac reads it from GitHub.
