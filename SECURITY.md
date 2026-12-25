# Security policy

## Supported versions

Only the [latest release](https://github.com/acidflash/dirttown-mod-manager/releases/latest) gets security fixes. The
program can update itself to it.

## Reporting a vulnerability

Please **do not open a public issue**. Use
[Report a vulnerability](https://github.com/acidflash/dirttown-mod-manager/security/advisories/new) instead, so that only
the maintainer can read it. You need a GitHub account.

Include the program version, what an attacker could do, and the steps or a file that shows the problem. This is a spare-time
project, so there is no guaranteed response time.

## What counts

Examples of problems to report:

- An archive that writes files outside the mod's folder, or gets past the limits when it is unpacked
- A way to make the program download or install something from the wrong place
- Problems in how the program updates itself or stores keys

Mods can contain program code (DLL files) that runs with the game. The program warns about this, but it cannot tell whether
a mod is safe. Report a harmful mod to the site where you found it, and problems in the loader to
[Dirt Town Mod Loader](https://github.com/veilednet/DirtTownModLoader).

Releases are not signed. See the [code signing policy](CODE_SIGNING.md).
