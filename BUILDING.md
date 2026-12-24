# Building

Only Docker is needed.

```
cp .env.example .env                         # set HOST_UID and HOST_GID to your own, see `id`
docker compose run --rm test                 # tests on Linux
docker compose run --rm wine-test            # the same tests as a Windows program in Wine
docker compose run --rm package-no-nexus     # dist/no-nexus/release/DirtTownModManager-win-Setup.exe
docker compose run --rm wine docker/wine-smoke.sh dist/no-nexus/release/DirtTownModManager-win-Setup.exe
```

The last command installs and starts the program in Wine and saves a screenshot as `dist/wine.png`. Set `SHOTS=/src/dist/shots`
to save screenshots from the interface tests, and `REAL_LOADER_DLL` to the loader's `version.dll` to test against the real file.

## Nexus Mods

`docker compose run --rm package` builds a variant that signs in to Nexus Mods with a personal API key. Nexus allows that for
personal use and testing only, so **do not distribute that variant**. Published releases use `package-no-nexus` until the
program is registered with Nexus.

## Releasing

Raise `Version` in `Directory.Build.props`, then push a tag with the same number, such as `v1.2.3`. GitHub Actions tests, builds
and publishes the release. Installed copies find the latest release by themselves.

Test the self-update in Wine:

```
UPDATE_URL=http://localhost:8099 APP_VERSION=0.0.1 OUT=dist/upd-old docker compose run --rm package
UPDATE_URL=http://localhost:8099 APP_VERSION=0.0.2 OUT=dist/upd-new docker compose run --rm package
docker compose run --rm wine-update
```

Set `SIGN_TEMPLATE` in `.env` to sign the files. `docker/package.sh` adds the licence texts of all included libraries and stops if
one is missing.
