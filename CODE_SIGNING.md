# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

> **Status:** the application to SignPath Foundation is pending. Releases up to and including v1.5.0 are **not** signed. Verify them with the SHA-256 file published next to each download. This page will say which release is the first signed one.

## What is signed

- `X3DCorePinner.exe` (the app, in the installer and in both ZIP downloads)
- `X3DCorePinner-vX.Y.Z-setup.exe` (the installer)

Only files built from this repository's source code are signed. Every signed file is produced by the GitHub Actions workflow in [`.github/workflows/build.yml`](.github/workflows/build.yml) on GitHub-hosted runners, from a tagged commit. Nothing built on a personal machine is ever signed.

Files from other projects are not signed with this certificate:
- the .NET runtime files included in the self-contained ZIP (already signed by Microsoft);
- Intel PresentMon, which the app downloads separately from Intel's GitHub releases when you first use Frame analysis.

## Team roles

X3D Core Pinner is maintained by one person.

| Role | Member |
|---|---|
| Committers and reviewers | [riversde](https://github.com/riversde) |
| Approvers | [riversde](https://github.com/riversde) |

- **Committers** may change the source code in this repository.
- **Reviewers:** every pull request from anyone else is reviewed by a committer before it is merged.
- **Approvers:** every signing request is approved by hand for each release.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it. The details are in [PRIVACY.md](PRIVACY.md): what the app stores on your PC, and the two optional features that contact GitHub (the PresentMon download for Frame analysis, and the update check, which is off by default).

## Verifying a download

- **Signed releases:** right-click the file → *Properties* → *Digital Signatures*. The signer is **SignPath Foundation**.
- **Every release, signed or not:** compare the file's SHA-256 with the `.sha256` file published next to it:
  ```powershell
  Get-FileHash .\X3DCorePinner-vX.Y.Z-setup.exe -Algorithm SHA256
  ```
- **Or build it yourself** from the tagged source (see *Build from source* in the [README](README.md)).

## Reporting misuse

If you believe a file signed for this project is malicious or violates this policy, report it to SignPath at support@signpath.io, and open an issue here or follow [SECURITY.md](SECURITY.md).
