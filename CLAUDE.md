# Attic for Windows

- **Builds and tests run on the Windows PC only.** On any other machine, edit and read; don't
  install an SDK or restore packages.
- Starting on the PC? Read [docs/pc-brief.md](docs/pc-brief.md) first.
- This repo is public. No addresses, hostnames, tokens, certificates or logs from a real server.

## Conventions

- Every fix or feature commit adds a line to `CHANGELOG.md` under `## [Unreleased]`, written for
  people using the app. When it changes what's done, update `docs/parity.md` too.
- Rebase, never merge: land a branch by rebasing it onto `main` and fast-forwarding.
- Package versions live in `Directory.Packages.props`; the app's version in `Directory.Build.props`
  and `Package.appxmanifest`.
- Follow Windows' names and controls, not the Mac's: File Explorer, *Always keep on this device*,
  Recycle Bin. Otherwise use the Mac app's words.

## Where things belong

- `Attic.Core` has no Windows APIs. A sync decision goes in `SyncEngine`, with a test in
  `SyncEngineTests` against `FakeServer` and `FakeTree`.
- `Attic.CloudFiles` only carries out what the engine decides. Call Windows through CsWin32
  (`NativeMethods.txt`), never handwritten structs.
- `ILocalTree` methods throw `IOException` for a file that's in use; the engine tries again later.

## Rules that protect files

- Never delete local content the server doesn't have. Detach it, or keep it as a conflicted copy.
- A missing Attic folder means "stop", never "everything was deleted".
- Every write to the server carries the version this PC last saw.
- `LocalTree.Delete` is never recursive.
- Only the app refreshes the sign-in: each refresh replaces the token. Anything else that needs the
  server asks the app.
