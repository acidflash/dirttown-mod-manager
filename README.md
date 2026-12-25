# Dirt Town Mod Manager

Install and manage mods for [Dirt Town](https://store.steampowered.com/app/5275590) on Windows, without moving files by hand.

[**Download the latest version**](https://github.com/acidflash/dirttown-mod-manager/releases/latest) · [Svenska](#svenska)

![The mod list, with switches to turn each mod on or off](docs/screenshot.png)

## What it does

- Finds the game through Steam.
- Installs, updates, restores and removes [Dirt Town Mod Loader](https://github.com/veilednet/DirtTownModLoader) by veilednet.
  The loader is downloaded from its own GitHub page and checked before it is installed.
- Installs mods from a ZIP, 7z, RAR or folder. Drag them to the window or choose the file.
- Turns mods on and off, and moves removed mods to the Recycle Bin.
- Warns about missing dependencies, file conflicts, wrong game builds and mods that contain program code.
- Updates itself, if you want it to. In English and Swedish.

## Get started

1. Download `DirtTownModManager-win-Setup.exe` from the [latest release](https://github.com/acidflash/dirttown-mod-manager/releases/latest)
   and run it. No administrator rights are needed.
2. Windows SmartScreen may show a warning, because the program is [not signed yet](CODE_SIGNING.md).
3. Let the program install the mod loader.
4. Download a mod, for example with **Manual Download** on [Nexus Mods](https://www.nexusmods.com/dirttown), and drag the file to
   the window.

Quit the game before you change mods. Only install mods you trust: some contain program code that runs on your computer. Mods
that need the loader can keep you from playing with others.

To uninstall, open **Settings > Apps** in Windows. Your mods and the loader stay in the game folder, so remove them in the program
first if you want them gone.

## More

- [Code signing policy and privacy](CODE_SIGNING.md)
- [Security policy](SECURITY.md)
- [Build from source](BUILDING.md)
- [MIT License](LICENSE) and [third-party licences](THIRD-PARTY.md)

Found a problem? [Open an issue](https://github.com/acidflash/dirttown-mod-manager/issues) and include the error message and the text
from the Log page.

This is an unofficial program. It is not affiliated with the game's developer, Nexus Mods or veilednet.

---

## Svenska

Installera och hantera moddar till Dirt Town i Windows, utan att flytta filer för hand.

1. Ladda ner `DirtTownModManager-win-Setup.exe` från [senaste versionen](https://github.com/acidflash/dirttown-mod-manager/releases/latest)
   och kör den. Den kräver inga administratörsrättigheter.
2. Windows SmartScreen kan varna, eftersom programmet [inte är signerat än](CODE_SIGNING.md).
3. Låt programmet installera modladdaren.
4. Ladda ner en modd, till exempel med **Manual Download** på [Nexus Mods](https://www.nexusmods.com/dirttown), och dra filen till
   fönstret.

Sedan kan du slå av och på moddarna i listan. Borttagna moddar hamnar i Papperskorgen. Avsluta spelet innan du ändrar något, och
installera bara moddar du litar på: en del innehåller programkod som körs på din dator.

Avinstallera under **Inställningar > Appar** i Windows. Moddarna och laddaren ligger kvar i spelmappen, så ta bort dem i programmet
först om du vill bli av med dem.

Programmet är inofficiellt och har ingen koppling till spelets utvecklare, Nexus Mods eller veilednet.
