# A private test build

How to make an installable `.msix` signed with a test certificate, for trying Attic on PCs you own.
This isn't a release: don't put the package or the certificate on GitHub or send them to other
people. How public releases will be signed isn't decided yet.

**These steps were written on a Mac and haven't been run.** The signing steps follow
[Microsoft's guide](https://learn.microsoft.com/windows/msix/package/create-certificate-package-signing).
Correct this page when something differs.

## Before you start

- Step 1 of [pc-brief.md](pc-brief.md) is done: every test passes and the app builds.
- To run Attic on the PC that builds it, you don't need any of this. Turn on Developer Mode and run
  it from Visual Studio.
- Before installing on a second PC, finish step 2 of the brief with a test account. This app deletes
  and moves files.
- If Claude is doing this, it asks the person at the PC before making the certificate, and again
  before trusting it on any PC.

Use one PowerShell window, opened in the repo's folder, for steps 1 to 3.

## 1. Make the certificate, once

The subject must match `Publisher` in `src/Attic.App/Package.appxmanifest` exactly. The private key
can't be exported, so it stays on this PC and there is no `.pfx` to lose.

```powershell
[xml]$manifest = Get-Content src/Attic.App/Package.appxmanifest
$cert = New-SelfSignedCertificate -Type Custom `
  -Subject $manifest.Package.Identity.Publisher `
  -FriendlyName "Attic test builds" `
  -KeyUsage DigitalSignature `
  -KeyExportPolicy NonExportable `
  -NotAfter (Get-Date).AddMonths(6) `
  -CertStoreLocation "Cert:\CurrentUser\My" `
  -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
```

The two extensions limit it to signing code, and stop it from issuing other certificates.

In a later window, find it again instead of making another:

```powershell
$cert = Get-ChildItem Cert:\CurrentUser\My |
  Where-Object FriendlyName -eq "Attic test builds" |
  Sort-Object NotAfter -Descending | Select-Object -First 1
```

## 2. Build the package

For each new test build, first raise the last number of `Version` in `Package.appxmanifest`
(0.1.0.0, 0.1.0.1, …). Windows won't replace a package with different contents under the same
version.

Microsoft documents this with `msbuild`, so use Visual Studio's *Developer PowerShell*. Use `ARM64`
in place of `x64` for an ARM PC.

```powershell
$out = "$PWD/AppPackages/"
msbuild src/Attic.App/Attic.App.csproj -restore `
  -p:Configuration=Release -p:Platform=x64 `
  -p:GenerateAppxPackageOnBuild=true -p:AppxBundle=Never `
  -p:UapAppxPackageBuildMode=SideloadOnly `
  -p:AppxPackageSigningEnabled=false `
  "-p:AppxPackageDir=$out"
```

## 3. Sign it

`signtool` comes with the Windows SDK, and is on the path in Developer PowerShell.

```powershell
$package = Get-ChildItem AppPackages -Recurse -Filter Attic*.msix |
  Sort-Object LastWriteTime -Descending | Select-Object -First 1
signtool sign /fd SHA256 /sha1 $cert.Thumbprint $package.FullName
Export-Certificate -Cert $cert -FilePath AppPackages/attic-test.cer
$cert.Thumbprint
```

The `.cer` holds only the public half. Write down the thumbprint for the next step.

## 4. Install it on a test PC

Copy the `.msix` and `attic-test.cer` over yourself, on a USB stick or a private folder. Check that
this prints the thumbprint from step 3:

```powershell
(Get-PfxCertificate ./attic-test.cer).Thumbprint
```

Then, in a PowerShell window **run as administrator**, trust it:

```powershell
Import-Certificate -FilePath ./attic-test.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
```

This makes the PC accept any app signed with that key, for everyone who uses the PC. Use *Trusted
People* only, never *Trusted Root Certification Authorities*.

Install from an ordinary window, with the package's real name:

```powershell
Add-AppxPackage ./Attic_0.1.0.0_x64.msix
```

A newer test build installs over the old one the same way.

## 5. Clean up when testing ends

1. In Attic, let uploads finish, then sign out. Check that your files are on the server before
   going on.
2. Uninstall Attic in Settings › Apps.
3. On each test PC, as administrator, stop trusting the certificate:

   ```powershell
   Remove-Item Cert:\LocalMachine\TrustedPeople\<thumbprint>
   ```

4. On the PC that built it, delete the certificate and its key:

   ```powershell
   Remove-Item Cert:\CurrentUser\My\<thumbprint> -DeleteKey
   ```

Do this before the first public release too. If the certificate for releases has a different
subject, `Publisher` changes, and Windows treats that build as a different app: it won't replace a
test build, and the two would run side by side.
