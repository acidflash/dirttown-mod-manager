using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using ModManager.Core;
using Xunit;

namespace ModManager.Tests;

public class GameLocatorTests
{
    [Fact] public void FindsGameInSecondLibrary()
    {
        using var s = new Sandbox();
        var steam = Path.Combine(s.Dir, "Steam");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"), $"\"libraryfolders\" {{ \"0\" {{ \"path\"  \"{s.Dir}\" }} }}");
        File.WriteAllText(Path.Combine(s.Dir, "steamapps", "appmanifest_5275590.acf"),
            "\"AppState\" { \"installdir\" \"Dirt Town\" \"buildid\" \"27601761\" \"UserConfig\" { \"BetaKey\" \"staging4\" } }");
        var game = GameLocator.Find([Path.Combine(s.Dir, "saknas"), steam]);
        Assert.Equal(s.Game.Root, game?.Root);
        var build = GameLocator.ReadBuild(game!);
        Assert.Equal(("27601761", "staging4", null), (build.SteamBuild, build.SteamBranch, build.Id));
    }

    [Fact] public void ReadsBuildIdFromExe()
    {
        // En riktig PE-fil med ID:t två gånger i skrivskyddade data, versionen bredvid, och ett lockbete en gång.
        var data = "\0c0b48cb517ec\00.2.0\0text\0deadbeef0000\0c0b48cb517ec\0\0"u8.ToArray();
        var (id, version) = GameLocator.ScanExe(Pe(data));
        Assert.Equal(("c0b48cb517ec", "0.2.0"), (id, version));
        Assert.Null(GameLocator.ScanExe(Pe("\0c0b48cb517ec\0\0\0\0\0"u8.ToArray())).Id);
    }

    static byte[] Pe(byte[] data)
    {
        var blob = new BlobBuilder();
        new Builder(data).Serialize(blob);
        return blob.ToArray();
    }

    sealed class Builder(byte[] data) : PEBuilder(new PEHeaderBuilder(), null)
    {
        protected override System.Collections.Immutable.ImmutableArray<Section> CreateSections() =>
            [new Section(".rdata", SectionCharacteristics.MemRead | SectionCharacteristics.ContainsInitializedData)];
        protected override BlobBuilder SerializeSection(string name, SectionLocation location) { var b = new BlobBuilder(); b.WriteBytes(data); return b; }
        protected override PEDirectoriesBuilder GetDirectories() => new();
    }
}

public class LoaderTests
{
    static byte[] Dll(string product, string version) => FakeDll.Create(product, version);

    static (LoaderService Service, FakeHttp Http) Make(Sandbox s, byte[] dll, string? digest = null)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        using (var e = z.CreateEntry("version.dll").Open()) e.Write(dll);
        var zip = ms.ToArray();
        var http = new FakeHttp(r => r.RequestUri!.Host == "api.github.com"
            ? FakeHttp.Json($$"""
              {"tag_name":"v4.1.2","html_url":"https://x/","assets":[
              {"name":"DirtTownModLoader_4.1.2.sha256","browser_download_url":"https://dl/no","digest":null},
              {"name":"DirtTownModLoader_SDK_4.1.2.zip","browser_download_url":"https://dl/no","digest":null},
              {"name":"DirtTownModLoader_4.1.2.zip","browser_download_url":"https://dl/zip","digest":"{{digest ?? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(zip))}}"}]}
              """)
            : r.RequestUri.AbsolutePath == "/zip" ? FakeHttp.Bytes(zip) : new(HttpStatusCode.NotFound));
        return (new LoaderService(s.Game, new HttpClient(http), s.Process, s.State, Path.Combine(s.Dir, "profiles")), http);
    }

    [Fact] public async Task InstallBackupAndRestore()
    {
        using var s = new Sandbox();
        File.WriteAllBytes(s.Game.LoaderDll, Dll("Annan laddare", "1.0"));
        var (loader, _) = Make(s, Dll(LoaderService.Product, "4.1.2"));
        Assert.Equal(LoaderKind.Other, loader.Status().Kind);
        await loader.InstallAsync(await loader.LatestAsync());
        Assert.Equal(new LoaderStatus(LoaderKind.Known, "4.1.2", LoaderService.Product), loader.Status());
        loader.Restore();
        Assert.Equal("Annan laddare", loader.Status().Product);
        loader.Uninstall();
        Assert.Equal(LoaderKind.Missing, loader.Status().Kind);
    }

    [Theory]
    [InlineData("sha256:0000", "err.loaderChecksum")]
    [InlineData("", "err.loaderChecksum")]
    public async Task BadChecksumLeavesGameUntouched(string digest, string error)
    {
        using var s = new Sandbox();
        var (loader, _) = Make(s, Dll(LoaderService.Product, "4.1.2"), digest);
        var e = await Assert.ThrowsAsync<UserException>(async () => await loader.InstallAsync(await loader.LatestAsync()));
        Assert.Equal(error, e.Key);
        Assert.False(File.Exists(s.Game.LoaderDll));
    }

    [Fact] public void RemovalWaitsForGameToCleanUp()
    {
        using var s = new Sandbox();
        var (loader, _) = Make(s, []);
        s.Mod("a", ("mod.toml", ""));
        var marker = Path.Combine(s.Dir, "profiles", "123", "mods", "dozer");
        Directory.CreateDirectory(marker);
        File.WriteAllText(Path.Combine(marker, ".modloader"), "");
        s.Mods.SetEnabled(s.Mods.Scan()[0], false);
        Assert.Equal(new LoaderRemoval(0, 1, true), loader.CheckRemoval(s.Mods.Scan()));
        Directory.Delete(marker, true);
        File.WriteAllText(s.Game.Log, "");
        File.SetLastWriteTimeUtc(s.Game.Log, DateTime.UtcNow.AddMinutes(1));
        Assert.True(loader.CheckRemoval(s.Mods.Scan()).IsClean);
    }

    [Fact] public async Task FailedInstallMoveLeavesNoTempFile()
    {
        using var s = new Sandbox();
        // En katalog på version.dll-platsen gör File.Move omöjlig.
        Directory.CreateDirectory(s.Game.LoaderDll);
        var (loader, _) = Make(s, Dll(LoaderService.Product, "4.1.2"));
        var e = await Record.ExceptionAsync(async () => await loader.InstallAsync(await loader.LatestAsync()));
        Assert.True(e is IOException or UnauthorizedAccessException, e?.ToString());
        Assert.False(File.Exists(s.Game.LoaderDll + ".new"));
    }

    [Fact] public async Task FailedRestoreMoveLeavesNoTempFile()
    {
        using var s = new Sandbox();
        File.WriteAllBytes(s.Game.LoaderDll, Dll("Annan laddare", "1.0"));
        var (loader, _) = Make(s, Dll(LoaderService.Product, "4.1.2"));
        await loader.InstallAsync(await loader.LatestAsync());
        File.Delete(s.Game.LoaderDll);
        Directory.CreateDirectory(s.Game.LoaderDll);
        var e = Record.Exception(loader.Restore);
        Assert.True(e is IOException or UnauthorizedAccessException, e?.ToString());
        Assert.False(File.Exists(s.Game.LoaderDll + ".new"));
    }

    [Fact] public void VersionStringIgnoresOverlayString()
    {
        // En ProductName inbakad EFTER den riktiga resursen (overlay) får aldrig vinna över resursen.
        var dll = Dll(LoaderService.Product, "4.1.2").Concat(Encoding.Unicode.GetBytes("ProductName\0Bogus\0\0")).ToArray();
        Assert.Equal(LoaderService.Product, LoaderService.VersionString(dll, "ProductName"));
        Assert.Equal("4.1.2", LoaderService.VersionString(dll, "FileVersion"));
        // Och utan någon resurs alls: ingen gissning från lösa strängar.
        Assert.Null(LoaderService.VersionString(Encoding.Unicode.GetBytes("ProductName\0Bogus\0"), "ProductName"));
    }

    [Fact] public async Task DecompressedDllOverCapIsRejected()
    {
        using var s = new Sandbox();
        var big = new byte[LoaderService.MaxDll + 1];
        var (loader, _) = Make(s, big);
        var e = await Assert.ThrowsAsync<UserException>(async () => await loader.InstallAsync(await loader.LatestAsync()));
        Assert.Equal("err.archiveTooBig", e.Key);
        Assert.False(File.Exists(s.Game.LoaderDll));
    }

    /// <summary>Hämtar den riktiga laddaren från GitHub. Körs bara med LIVE=1.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task SilentServerTimesOut(bool headers)
    {
        using var s = new Sandbox();
        var http = new HttpClient(new SilentHttp(headers)) { Timeout = Timeout.InfiniteTimeSpan };
        var limit = TimeSpan.FromMilliseconds(50);
        var stop = TestContext.Current.CancellationToken;
        var loader = new LoaderService(s.Game, http, s.Process, s.State, s.Dir) { ReplyTimeout = limit };
        await Assert.ThrowsAsync<HttpRequestException>(() => loader.LatestAsync(stop).WaitAsync(TimeSpan.FromSeconds(10), stop));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Downloads.CopyAsync(http, "https://x/y", new MemoryStream(), 100, null, stop, idle: limit).WaitAsync(TimeSpan.FromSeconds(10), stop));
        // Användarens eget avbrott ska fortfarande vara ett avbrott.
        using var user = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Downloads.CopyAsync(http, "https://x/y", new MemoryStream(), 100, null, user.Token));
    }

    [Fact] public async Task InstallsFromGitHub()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LIVE") == "1", "LIVE är inte satt");
        using var s = new Sandbox();
        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DirtTownModManager/test");
        var loader = new LoaderService(s.Game, http, s.Process, s.State, s.Dir);
        var release = await loader.LatestAsync();
        await loader.InstallAsync(release);
        Assert.Equal(new LoaderStatus(LoaderKind.Known, release.Version, LoaderService.Product), loader.Status());
    }

    /// <summary>Körs mot laddarens riktiga DLL när den finns, se README.</summary>
    [Fact] public void ReadsRealLoaderVersion()
    {
        var path = Environment.GetEnvironmentVariable("REAL_LOADER_DLL");
        Assert.SkipWhen(path is null, "REAL_LOADER_DLL är inte satt");
        var dll = File.ReadAllBytes(path!);
        Assert.Equal(LoaderService.Product, LoaderService.VersionString(dll, "ProductName"));
        // Verifiera formen, inte exakt version: uppströms släpper nya versioner och testet ska inte gå sönder av det.
        Assert.True(Versions.Parse(LoaderService.VersionString(dll, "FileVersion")) >= new Version(1, 0, 0));
    }
}
