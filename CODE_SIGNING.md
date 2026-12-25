# Code signing policy

Releases are **not signed**, so Windows SmartScreen may show a warning. Free code signing for open source projects requires
an established project, and this one is still new. Download only from this repository's releases, and compare the file with
`SHA256SUMS.txt` in the release.

## Roles

- Authors, reviewers and approvers: [acidflash](https://github.com/acidflash)

Changes from others are reviewed by the maintainer before they are merged. Every release is approved manually.

## Privacy

The program has no accounts, telemetry or advertising. It contacts these services:

| Service | When | Why |
| --- | --- | --- |
| GitHub (`api.github.com`, `github.com` and its download servers) | When the program starts, and when you ask it to check | Looks for new versions of this program and of [Dirt Town Mod Loader](https://github.com/veilednet/DirtTownModLoader) |
| GitHub | When you choose to install or update, or if you turned on automatic updates | Downloads the program or the loader |

No personal data or information about your mods is sent. As with any web request, GitHub sees your IP address and the
program's name and version. See [GitHub's privacy statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement).

The source code also contains a Nexus Mods feature. It is not active in the published releases.
