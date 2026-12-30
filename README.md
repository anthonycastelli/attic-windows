# Attic for Windows

Your files on your own [Attic server](https://github.com/anthonycastelli/attic-server), in File
Explorer. Attic sits by the clock and puts an Attic folder in Explorer's sidebar. Files take no
space until you open them.

> **Early days.** This app is being written and has no release yet. [docs/parity.md](docs/parity.md)
> lists what's written, what's tested and what's still missing next to the Mac app and Dropbox.

## What it does

- **File Explorer.** Everything in your Attic shows up at once and downloads when you open it.
  Right-click and choose *Always keep on this device* or *Free up space*.
- **Two-way sync**, with both versions kept when a file changes in two places.
- **Finds your server** on the network, signs in with a password, an invite, a passkey, or Apple or
  Google, and switches between home and public addresses as you move.
- **A window by the clock** with your storage, what's syncing and what happened lately.
- **Notifications** for comments, mentions and files added to folders you share.

## Building

Windows 10 version 2004 or later, x64 or ARM64. You need the .NET 10 SDK and, to run the app from
Visual Studio, its *Windows application development* workload, with Developer Mode on in Windows.

```powershell
dotnet test tests/Attic.Core.Tests
dotnet build src/Attic.App -p:Platform=x64
```

[docs/test-build.md](docs/test-build.md) has the steps for an installable test build.

| Project | What's in it |
| --- | --- |
| `src/Attic.Core` | The API client, sign-in, sync engine and settings. No Windows APIs, so its tests run against a simulated server and folder |
| `src/Attic.CloudFiles` | The Attic folder: Windows' Cloud Files API, which Explorer's online-only files use |
| `src/Attic.App` | The WinUI 3 app: tray window, setup, settings and notifications |
| `tests/Attic.Core.Tests` | Tests for the core |

## License

See [LICENSE.md](LICENSE.md).
