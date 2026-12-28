# Windows distribution

GitHub Actions publishes two unsigned previews for x64 and ARM64.

- **Portable** (`-portable.zip`) runs from the extracted folder without installation.
- **MSIX** (`-unsigned.zip` in Releases or `unsigned-dev` in CI) requires Administrator
  PowerShell. Extract the complete archive and follow `README-Windows.txt`.

Self-signing and Microsoft Store submission are research notes below. Neither runs in CI or Release.

## Portable ZIP

Run either command from the repository root in PowerShell 7.

```powershell
./scripts/package-portable.ps1 -Platform x64
./scripts/package-portable.ps1 -Platform ARM64
```

The archives in `artifacts/portable` contain the executable, compiled WinUI pages, .NET,
ASP.NET Core, Windows App SDK, SQLite, demo media, the SILK decoder and license notices.
Use a fresh `-OutputDirectory` to rebuild the same version. CI uploads the ZIP directly.
Release publishes both architectures alongside the two MSIX archives and a single
`SHA256SUMS` file.

Extract to a fresh directory. Launch `Asuka.exe --demo` on Windows 11 24H2 or later.
The unpackaged build uses `%LOCALAPPDATA%\Asuka`, shared with normal unpackaged launches
for that Windows user. Keep credentials and workspace backups private. Copying the
folder to another PC moves the app only. A checksum detects mismatches against a trusted
download record but does not prove publisher identity.

## Self-signed MSIX for a test machine

The [MSIX script](../scripts/package.ps1) already accepts a certificate thumbprint.
The subject must match `CN=Asuka Development` in the [manifest](../src/Asuka.App/Package.appxmanifest).
The unsigned installer uses a different publisher. Do not pass `-UnsignedInstallable`
when signing, or use the unsigned installer to install a signed build.

On a dedicated Windows test machine, use PowerShell to create a short-lived, non-exportable
code-signing key in the current user's personal store. The following example is based on
[Microsoft’s package certificate guide](https://learn.microsoft.com/en-us/windows/msix/package/create-certificate-package-signing).

```powershell
$cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=Asuka Development' `
    -FriendlyName 'Asuka local MSIX test' -CertStoreLocation Cert:\CurrentUser\My `
    -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -HashAlgorithm SHA256 `
    -NotAfter (Get-Date).AddDays(30) `
    -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
./scripts/package.ps1 -Platform x64 -CertificateThumbprint $cert.Thumbprint
Export-Certificate -Cert $cert -FilePath "$env:TEMP\Asuka-test.cer"
Get-FileHash "$env:TEMP\Asuka-test.cer" -Algorithm SHA256
```

Only the public `.cer` and the signed MSIX belong on the test PC. Verify the certificate
fingerprint with the signer through an independent channel. On an isolated test PC,
an administrator can explicitly trust the leaf certificate in **Local Computer → Trusted People**.
Keep it out of Trusted Root Certification Authorities. Verify the package with
`signtool verify /pa /v <package.msix>`, confirm its signer matches the test certificate,
then install it with App Installer. Remove that specific test certificate after testing.
See [Microsoft’s signing and trust instructions](https://learn.microsoft.com/en-us/windows/msix/package/sign-msix-package-guide).

Do not ship a private key, install a trust anchor from CI or ask public users to trust
a test certificate. MSIX signing covers the package. Portable executables would require
their own Authenticode signing process.

## Microsoft Store submission plan

1. **Register and reserve a name.** Use the [individual developer onboarding flow](https://learn.microsoft.com/en-us/windows/apps/publish/whats-new-individual-developer)
   if eligible. Microsoft offers free registration through that flow. Complete identity
   verification and reserve the product in Partner Center. Confirm the right to publish
   under the chosen name and account.
2. **Separate the Store identity.** Supply `Identity/Name`, `Identity/Publisher` and
   `Properties/PublisherDisplayName` from the Partner Center Product identity page in a
   dedicated Store build. The current MSIX verifier enforces the development identity.
   Keep that check for GitHub builds. Never submit the `AllowUnsigned` package or the
   portable ZIP. The Store signs the submitted MSIX for distribution.
3. **Allocate a Store version.** The GitHub version `0.1.0.1` starts with zero and uses
   the reserved revision field. Choose a monotonically increasing Store sequence such
   as `1.0.1.0`, with a nonzero major and a zero fourth component. Simply dropping the
   revision would give multiple previews the same version. See the
   [package requirements](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements?pivots=store-installer-msix).
4. **Prepare the listing and privacy policy.** Publish a privacy policy URL covering
   local chat storage, credential handling, optional MCP access, default Sentry reports,
   inferred location and the diagnostics opt-out. Review rights for the app artwork,
   demo media, third-party notices and source availability before submission.
5. **Explain the capabilities.** The desktop WinUI app uses `runFullTrust` for its
   desktop process and native media helper. Describe local bot listeners, reverse
   connections and optional network access. Review `internetClientServer` and
   `privateNetworkClientServer` against the actual use cases. Give reviewers instructions
   for using Demo mode without external accounts.
6. **Validate before automating.** Test clean installation, updates, uninstall and data
   migration on x64 and ARM64. Different package identities use separate app data.
   Run the Windows App Certification Kit. Submit the Store packages in Partner Center
   and verify the first submission before granting CI publishing access.

Use the [Microsoft Store readiness checklist](https://learn.microsoft.com/en-us/windows/apps/publish/store-readiness-checklist)
for identity, privacy, capabilities and certification. No Store account credentials or
signing keys are needed by the existing GitHub preview jobs.
