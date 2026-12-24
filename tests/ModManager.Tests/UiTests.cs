using System.Net;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModManager.App;
using ModManager.Core;
using ModManager.Tests;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(TestApp))]

namespace ModManager.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public class UiTests
{
    static (MainWindow Window, MainViewModel Model) Open(Sandbox s, GamePaths? game, bool loader = true, string language = "sv")
    {
        s.State.Update(x => x.Language = language);
        if (loader) File.WriteAllBytes(s.Game.LoaderDll, FakeDll.Create(LoaderService.Product, "4.1.2"));
        var model = new MainViewModel(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => game, Open = _ => { },
            Http = new HttpClient(new FakeHttp(_ => new(HttpStatusCode.NotFound))), Profiles = Path.Combine(s.Dir, "profiles"),
        });
        var window = new MainWindow { DataContext = model };
        window.Show();
        return (window, model);
    }

    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
        Assert.True(done());
        Dispatcher.UIThread.RunJobs();
    }

    static void Shot(Window w, string name)
    {
        if (Environment.GetEnvironmentVariable("SHOTS") is not { } dir) return;
        Directory.CreateDirectory(dir);
        Dispatcher.UIThread.RunJobs();
        w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [AvaloniaFact] public async Task FirstStartAsksForGameThenLoader()
    {
        using var s = new Sandbox();
        var (w, m) = Open(s, null, loader: false);
        using var _ = m;
        await m.StartAsync();
        Assert.True(m.NeedsSetup && m.NeedsGame);
        Shot(w, "1-start");
        m.PickFolder = () => Task.FromResult<string?>(s.Dir);
        await m.ChooseGameCommand.ExecuteAsync(null);
        Assert.Equal(m.T["err.notGame"], m.Message);
        m.PickFolder = () => Task.FromResult<string?>(s.Game.Root);
        await m.ChooseGameCommand.ExecuteAsync(null);
        Assert.True(m.NeedsSetup && m.HasGame);
        m.SkipSetupCommand.Execute(null);
        Assert.True(m.OnMods);
        Assert.Equal(s.Game.Root, new StateStore(s.State.Folder).Current.GamePath);
    }

    [AvaloniaFact] public async Task InstallToggleAndRemove()
    {
        using var s = new Sandbox();
        var (w, m) = Open(s, s.Game);
        using var _ = m;
        await m.StartAsync();
        Assert.True(m.OnMods && m.NoMods);
        Shot(w, "2-tom");

        var import = m.ImportAsync([s.Zip("smoke.zip", ("smoke/mod.toml", "name='Diesel Smoke'\nversion='2.1.8'"), ("smoke/smoke.dll", "x"))]);
        await Until(() => m.Dialog is not null);
        Assert.Contains("smoke.dll", m.Dialog!.Body);
        Assert.False(s.HasMod("smoke")); // inget installeras före godkännandet
        await Until(() => w.GetVisualDescendants().OfType<Button>().Any(b => b is { Name: "DialogCancel", IsFocused: true }));
        Shot(w, "3-installera");
        m.Dialog.AcceptCommand.Execute(null);
        await import;
        var row = Assert.Single(m.Rows);

        Dispatcher.UIThread.RunJobs();
        w.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.IsEffectivelyVisible).Command!.Execute(null);
        await Until(() => s.HasMod("_smoke") && !m.Busy);
        Assert.Same(row, Assert.Single(m.Rows));
        Assert.False(row.Enabled);

        s.Process.IsRunning = true;
        await row.ToggleCommand.ExecuteAsync(null);
        Assert.Equal(m.T["err.gameRunning"], m.Message);
        s.Process.IsRunning = false;

        var remove = row.RemoveCommand.ExecuteAsync(null);
        await Until(() => m.Dialog is not null);
        m.Dialog!.DismissCommand.Execute(null);
        await remove;
        Assert.Single(m.Rows);
        remove = row.RemoveCommand.ExecuteAsync(null);
        await Until(() => m.Dialog is not null);
        m.Dialog!.AcceptCommand.Execute(null);
        await remove;
        Assert.Empty(m.Rows);
    }

    [AvaloniaFact] public async Task PagesRenderInBothThemesAndLanguages()
    {
        using var s = new Sandbox();
        s.Mod("cab_screen", ("mod.toml", "name='Cab Screen'\nversion='2.5.0'\nrequires=['base_pack']"));
        s.Mod("dozer", ("mod.toml", "name='Big Dozer'\nversion='1.2'"), ("official/dozer/mod.toml", "format=2"));
        s.Mod("paint_a", ("mod.toml", "name='Yellow Paint'"), ("ui/a.jpg", ""));
        s.Mod("paint_b", ("mod.toml", "name='Orange Paint'"), ("ui/a.jpg", ""));
        s.Mod("_smoke", ("mod.toml", "name='Diesel Smoke'\nversion='2.1.8'"), ("smoke.dll", ""));
        File.WriteAllText(s.Game.Log, "Dirt Town Mod Loader 4.1.2\nready dozer\n");
        var (w, m) = Open(s, s.Game);
        using var _ = m;
        await m.StartAsync();
        Assert.Equal(5, m.Rows.Count);
        Shot(w, "4-moddar-ljus");
        m.LanguageIndex = 1;
        Shot(w, "0-readme");
        m.LanguageIndex = 0;
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        Shot(w, "5-moddar-mork");
        m.LanguageIndex = 1;
        Assert.Equal("Mods", m.Pages[0].Title);
        foreach (var page in m.Pages.Skip(1)) { m.Current = page; await Until(() => !m.Busy); Shot(w, "6-" + page.Title); }
        Assert.Contains("ready dozer", m.LogText);
        // Reglagen ska synas även i minsta fönstret.
        (w.Width, w.Height) = (w.MinWidth, w.MinHeight);
        Dispatcher.UIThread.RunJobs();
        Shot(w, "9-minsta");
        foreach (var toggle in w.GetVisualDescendants().OfType<ToggleSwitch>().Where(t => t.IsEffectivelyVisible))
            Assert.InRange(toggle.TranslatePoint(new Point(toggle.Bounds.Width, 0), w)!.Value.X, 0, w.MinWidth);
        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        m.Search = "PAINT";
        Assert.Equal(2, m.Rows.Count);
    }

    [AvaloniaFact] public async Task NexusLinkIsRefusedInPublicBuild()
    {
        using var s = new Sandbox();
        var (w, m) = Open(s, s.Game);
        using var _ = m;
        await m.StartAsync();
        Assert.Equal(4, m.Pages.Count);
        await m.OpenLinkAsync("nxm://dirttown/mods/1/files/2");
        Assert.Equal(m.T["err.nexusOff"], m.Message);
    }

    [AvaloniaFact] public async Task NexusDownloadIsConfirmedDeduplicatedAndInstalled()
    {
        using var s = new Sandbox();
        var zip = File.ReadAllBytes(s.Zip("n.zip", ("truck/mod.toml", "version='1'")));
        var http = new FakeHttp(r => r.RequestUri!.Host == "cdn" ? FakeHttp.Bytes(zip) : FakeHttp.Json(r.RequestUri.AbsolutePath switch
        {
            "/v1/users/validate.json" => """{"user_id":42,"name":"Test","is_premium":false}""",
            var p when p.EndsWith("download_link.json") => """[{"URI":"https://cdn/f"}]""",
            _ => """{"file_id":2,"name":"T","version":"1","file_name":"truck-1-1-1700000000.zip"}""",
        }));
        File.WriteAllBytes(s.Game.LoaderDll, [1]);
        using var m = new MainViewModel(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => s.Game, Open = _ => { }, Http = new HttpClient(http),
            Nexus = new NexusClient(new HttpClient(http), new HttpClient(http), new MemorySecrets { Value = "k" }, "1"), Profiles = s.Dir,
        });
        await m.StartAsync();
        Assert.True(m.LoggedIn);
        var link = $"nxm://dirttown/mods/1/files/2?key=a&expires={DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}&user_id=42";
        var first = m.OpenLinkAsync(link);
        await m.OpenLinkAsync(link);
        await Until(() => m.Dialog is not null);
        Assert.Single(m.Downloads);
        Assert.False(m.PlayCommand.CanExecute(null));
        m.Dialog!.AcceptCommand.Execute(null);
        await first;
        Assert.True(s.HasMod("truck/mod.toml"));
        Assert.Equal(2, s.State.Current.Origins["truck"].NexusFileId);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(s.State.Folder, "downloads")));
        Assert.True(m.PlayCommand.CanExecute(null));
    }

    [AvaloniaTheory] [InlineData(true)] [InlineData(false)]
    public async Task BrowseInstallAndUpdate(bool premium)
    {
        using var s = new Sandbox();
        var opened = new List<string>();
        var old = File.ReadAllBytes(s.Zip("1.zip", ("truck/mod.toml", "name='Truck'\nversion='1'")));
        var updated = File.ReadAllBytes(s.Zip("2.zip", ("truck/mod.toml", "name='Truck'\nversion='2'")));
        var hasNew = false;
        var http = new FakeHttp(r => r.RequestUri!.Host == "cdn" ? FakeHttp.Bytes(r.RequestUri.AbsolutePath == "/5" ? updated : old) : FakeHttp.Json(r.RequestUri.AbsolutePath switch
        {
            "/v2/graphql" => """{"data":{"mods":{"totalCount":21,"nodes":[{"modId":87,"name":"Loader","downloads":9,"updatedAt":"2026-12-22T23:28:40Z"},{"modId":1,"name":"Big Truck","summary":"A &amp; B","version":"1","author":"me","downloads":27384,"updatedAt":"2026-12-22T23:28:40Z"}]}}}""",
            "/v1/users/validate.json" => $$"""{"user_id":42,"name":"Test","is_premium":{{(premium ? "true" : "false")}}}""",
            "/v1/games/dirttown/mods/1/files.json" => hasNew
                ? """{"files":[{"file_id":2,"name":"T","version":"1","file_name":"T-1-1-1700000000.zip","category_id":4},{"file_id":5,"name":"T","version":"2","file_name":"T-1-2-1700000009.zip","category_id":1}],"file_updates":[]}"""
                : """{"files":[{"file_id":2,"name":"T","version":"1","file_name":"T-1-1-1700000000.zip","category_id":1}],"file_updates":[]}""",
            var p when p.EndsWith("5/download_link.json") => """[{"URI":"https://cdn/5"}]""",
            var p when p.EndsWith("download_link.json") => """[{"URI":"https://cdn/2"}]""",
            var p when p.EndsWith("/5.json") => """{"file_id":5,"name":"T","version":"2","file_name":"T-1-2-1700000009.zip"}""",
            _ => """{"file_id":2,"name":"T","version":"1","file_name":"T-1-1-1700000000.zip"}""",
        }));
        File.WriteAllBytes(s.Game.LoaderDll, [1]);
        s.State.Update(x => x.Language = "sv");
        using var m = new MainViewModel(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => s.Game, Open = opened.Add, Http = new HttpClient(http),
            Nexus = new NexusClient(new HttpClient(http), new HttpClient(http), new MemorySecrets { Value = "k" }, "1"), Profiles = s.Dir,
        });
        var w = new MainWindow { DataContext = m };
        w.Show();
        await m.StartAsync();
        m.Current = m.Pages.Single(p => p.Page == App.Page.Browse);
        await Until(() => m.Results.Count > 0 && !m.Searching);
        var hit = Assert.Single(m.Results); // laddaren visas inte
        Assert.True(m.HasMore && hit.CanInstall);
        Assert.Equal("A & B", hit.Summary);
        Assert.DoesNotContain(http.Requests, r => r.RequestUri!.AbsolutePath == "/v2/graphql" && r.Headers.Contains("apikey"));

        async Task Accept(Task running) { await Until(() => m.Dialog is not null); m.Dialog!.AcceptCommand.Execute(null); await running; }
        if (premium) await Accept(hit.InstallCommand.ExecuteAsync(null));
        else
        {
            await hit.InstallCommand.ExecuteAsync(null);
            Assert.Equal([NexusClient.FilesPage(1)], opened);
            // Filen laddas ner i webbläsaren och släpps i programmet.
            var file = Path.Combine(s.Dir, "T-1-1-1700000000 (1).zip");
            File.WriteAllBytes(file, old);
            await Accept(m.ImportAsync([file]));
        }
        Assert.True(hit.Installed);
        var row = Assert.Single(m.Rows);
        await m.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.False(row.HasUpdate);

        hasNew = true;
        await m.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.True(row.HasUpdate);
        Assert.Equal(1, m.Pages[0].Count);
        m.Current = m.Pages[0];
        Shot(w, "7-uppdatering");
        if (premium)
        {
            await Accept(row.GetUpdateCommand.ExecuteAsync(null));
            Assert.Equal("2", Assert.Single(m.Rows).Mod.Version);
            Assert.False(m.Rows[0].HasUpdate);
            Assert.Equal(0, m.Pages[0].Count);
        }
        else
        {
            await row.GetUpdateCommand.ExecuteAsync(null);
            Assert.Equal(NexusClient.FilePage(1, 5), opened[^1]);
        }
    }

    [AvaloniaFact] public async Task FailedMoreDoesNotSkipAPage()
    {
        using var s = new Sandbox();
        var failedOnce = false;
        var http = new FakeHttp(r =>
        {
            if (r.RequestUri!.Host == "cdn") return FakeHttp.Bytes([1]);
            var body = r.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            var secondPage = body.Contains("\"offset\":20");
            if (secondPage && !failedOnce) { failedOnce = true; return new(HttpStatusCode.InternalServerError); }
            var id = secondPage ? 2 : 1;
            return FakeHttp.Json("{\"data\":{\"mods\":{\"totalCount\":21,\"nodes\":[{\"modId\":" + id + ",\"name\":\"M" + id + "\",\"summary\":\"\",\"version\":\"1\",\"author\":\"a\",\"downloads\":0,\"updatedAt\":\"2026-01-01T00:00:00Z\",\"thumbnailUrl\":null}]}}}");
        });
        File.WriteAllBytes(s.Game.LoaderDll, FakeDll.Create(LoaderService.Product, "4.1.2"));
        using var m = new MainViewModel(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => s.Game, Open = _ => { }, Http = new HttpClient(http),
            Nexus = new NexusClient(new HttpClient(http), new HttpClient(http), new MemorySecrets { Value = "k" }, "1"), Profiles = s.Dir,
        });
        await m.StartAsync();
        m.Current = m.Pages.Single(p => p.Page == App.Page.Browse);
        await Until(() => m.Results.Count > 0 && !m.Searching);
        Assert.Equal([1], m.Results.Select(r => r.Mod.Id).ToArray());

        await m.MoreCommand.ExecuteAsync(null);
        await Until(() => !m.Searching);
        Assert.Equal([1], m.Results.Select(r => r.Mod.Id).ToArray()); // sidan äts inte upp av felet

        await m.MoreCommand.ExecuteAsync(null);
        await Until(() => m.Results.Count == 2 && !m.Searching);
        Assert.Equal([1, 2], m.Results.Select(r => r.Mod.Id).ToArray());
    }

    /// <summary>Automatiken: installerar och uppdaterar utan dialog, men aldrig när spelet körs, på okända länkar eller vid ny programkod.</summary>
    [AvaloniaFact] public async Task AutomaticInstallAndUpdate()
    {
        using var s = new Sandbox();
        var zips = new Dictionary<string, byte[]>
        {
            ["2"] = File.ReadAllBytes(s.Zip("1.zip", ("truck/mod.toml", "version='1'"))),
            ["5"] = File.ReadAllBytes(s.Zip("2.zip", ("truck/mod.toml", "version='2'"))),
            ["6"] = File.ReadAllBytes(s.Zip("3.zip", ("truck/mod.toml", "version='3'"), ("truck/x.dll", ""))),
        };
        var newest = 2;
        string File_(int id, int category) => $$"""{"file_id":{{id}},"name":"T","version":"{{id}}","file_name":"T-1-{{id}}-1700000000.zip","category_id":{{category}}}""";
        var http = new FakeHttp(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (r.RequestUri.Host == "cdn") return FakeHttp.Bytes(zips[p[1..]]);
            if (p.EndsWith("validate.json")) return FakeHttp.Json("""{"user_id":42,"name":"Test","is_premium":true}""");
            if (p.EndsWith("/files.json")) return FakeHttp.Json("{\"files\":[" + string.Join(",", new[] { 2, 5, 6 }.Where(i => i <= newest).Select(i => File_(i, i == newest ? 1 : 4))) + "]}");
            if (p.EndsWith("download_link.json")) return FakeHttp.Json($$"""[{"URI":"https://cdn/{{p.Split('/')[^2]}}"}]""");
            if (p.Contains("/files/")) return FakeHttp.Json(File_(int.Parse(Path.GetFileNameWithoutExtension(p)), 1));
            return new(HttpStatusCode.NotFound);
        });
        File.WriteAllBytes(s.Game.LoaderDll, [1]);
        MainViewModel Start() => new(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => s.Game, Open = _ => { }, Http = new HttpClient(http),
            Nexus = new NexusClient(new HttpClient(http), new HttpClient(http), new MemorySecrets { Value = "k" }, "1"), Profiles = s.Dir,
        });
        string? Installed(MainViewModel m) => Assert.Single(m.Rows).Mod.Version;

        using (var m = Start())
        {
            await m.StartAsync();
            m.AutoInstall = true;
            // En premiumlänk som användaren inte bett om kan komma från vilken sida som helst.
            var stray = m.OpenLinkAsync("nxm://dirttown/mods/1/files/2?key=x&expires=9999999999&user_id=42");
            await Until(() => m.Dialog is not null);
            m.Dialog!.DismissCommand.Execute(null);
            await stray;
            Assert.Empty(m.Rows);
            var hit = new BrowseRow(m, new NexusMod(1, "T", null, null, null, 0, default, null));
            await hit.InstallCommand.ExecuteAsync(null); // skulle hänga här om en dialog visades
            Assert.Equal("1", Installed(m));
            m.AutoUpdate = true;
        }
        newest = 5;
        s.Process.IsRunning = true;
        using (var m = Start()) { await m.StartAsync(); Assert.Equal("1", Installed(m)); Assert.True(m.Rows[0].HasUpdate); }
        s.Process.IsRunning = false;
        using (var m = Start())
        {
            await m.StartAsync();
            Assert.Equal("2", Installed(m));
            Assert.False(m.Rows[0].HasUpdate || m.MessageIsError);
            Assert.True(m.OnMods);
            Assert.Contains("T 5", m.Message);
        }
        newest = 6;
        using (var m = Start())
        {
            var start = m.StartAsync();
            await Until(() => m.Dialog is not null);
            Assert.StartsWith(m.T["import.newCode"], m.Dialog!.Body);
            m.Dialog.DismissCommand.Execute(null);
            await start;
            Assert.False(m.MessageIsError);
            Assert.Equal("2", Installed(m));
        }
    }

    [AvaloniaFact] public async Task TellsOnceAfterProgramUpdate()
    {
        using var s = new Sandbox();
        async Task<string?> Start() { var (_, m) = Open(s, s.Game); using (m) { await m.StartAsync(); return m.Message; } }
        Assert.Null(await Start()); // första gången någonsin
        s.State.Update(x => x.LastVersion = null); // kommer från 0.4.0
        Assert.Contains(BuildInfo.Version, await Start());
        Assert.Null(await Start());
        s.State.Update(x => x.LastVersion = "0.0.1");
        Assert.Contains(BuildInfo.Version, await Start());
    }

    sealed class FakeUpdater : IAppUpdater
    {
        public string? Good, Key, Version = "9.0.0"; public int Applied;
        public bool HasKey => Key is not null;
        public Task<string?> CheckAsync() => Key == Good ? Task.FromResult(Version) : throw new UserException("err.updateAccess");
        public Func<Task>? OnApply;
        public async Task ApplyAsync() { Applied++; if (OnApply is not null) await OnApply(); }
        public void SetKey(string? key) => Key = key;
    }

    /// <summary>Ett publikt repo behöver ingen nyckel, och då ska användaren aldrig se frågan om en.</summary>
    [AvaloniaFact] public async Task PublicRepoNeedsNoKey()
    {
        using var s = new Sandbox();
        File.WriteAllBytes(s.Game.LoaderDll, [1]);
        using var m = new MainViewModel(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => s.Game, Open = _ => { },
            Http = new HttpClient(new FakeHttp(_ => new(HttpStatusCode.NotFound))), Profiles = s.Dir, Updater = new FakeUpdater(),
        });
        await m.StartAsync();
        Assert.Equal(("9.0.0", false, true), (m.NewVersion, m.NeedsUpdateKey, m.CanCheckApp));
    }

    [AvaloniaFact] public async Task ProgramUpdatesItself()
    {
        using var s = new Sandbox();
        File.WriteAllBytes(s.Game.LoaderDll, [1]);
        s.State.Update(x => x.Language = "sv");
        var updater = new FakeUpdater { Good = "rätt" };
        MainViewModel Start(bool link = false) => new(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => s.Game, Open = _ => { },
            Http = new HttpClient(new FakeHttp(_ => new(HttpStatusCode.NotFound))), Profiles = s.Dir, Updater = updater,
        }) { HoldRestart = link };

        using (var m = Start())
        {
            var w = new MainWindow { DataContext = m };
            w.Show();
            await m.StartAsync(); // nekad åtkomst får inte störa starten
            Assert.True(m.NewVersion is null && m.Message is null && m.NeedsUpdateKey);
            Assert.False(m.CanCheckApp);
            m.UpdateKey = "fel";
            await m.SaveUpdateKeyCommand.ExecuteAsync(null);
            Assert.Equal(m.T["err.updateAccess"], m.Message);
            Assert.Null(updater.Key);
            m.Current = m.Pages.Single(p => p.Page == App.Page.Settings);
            m.ClearMessageCommand.Execute(null);
            Shot(w, "10-nyckel");
            m.UpdateKey = " rätt ";
            await m.SaveUpdateKeyCommand.ExecuteAsync(null);
            Assert.Equal(("9.0.0", "", true), (m.NewVersion, m.UpdateKey, m.HasUpdateKey));
            Assert.Equal(0, updater.Applied); // avstängt från början: bara en knapp
            await m.ApplyUpdateCommand.ExecuteAsync(null);
            Assert.Equal(1, updater.Applied);
            m.AutoUpdateApp = true;
        }
        using (var m = Start(link: true)) { await m.StartAsync(); Assert.Equal(1, updater.Applied); }
        using (var m = Start()) { await m.StartAsync(); Assert.Equal(2, updater.Applied); }
        using (var m = Start()) { await m.StartAsync(); Assert.Equal(2, updater.Applied); Assert.Equal("9.0.0", m.NewVersion); } // ingen slinga
        updater.Version = "9.0.1";
        using (var m = Start()) { await m.StartAsync(); Assert.Equal(3, updater.Applied); }

        // Programmet håller kön under uppdateringen, så att ingen modd kan installeras när det startar om.
        updater.Version = "9.0.2";
        var gate = new TaskCompletionSource();
        updater.OnApply = () => gate.Task;
        using (var m = Start())
        {
            var start = m.StartAsync();
            await Until(() => updater.Applied == 4);
            Assert.True(m.Busy);
            var import = m.ImportAsync([s.Zip("ny.zip", ("ny/mod.toml", ""))]);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Null(m.Dialog);
            gate.SetException(new HttpRequestException("nere"));
            await Until(() => m.Dialog is not null);
            m.Dialog!.DismissCommand.Execute(null);
            await Task.WhenAll(start, import);
            Assert.Null(s.State.Current.AppUpdateTried); // nästa start får försöka igen
        }
    }

    /// <summary>Riktig sökning på Nexus. Körs bara med LIVE=1.</summary>
    [AvaloniaFact] public async Task LiveSearch()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LIVE") == "1", "LIVE är inte satt");
        using var s = new Sandbox();
        File.WriteAllBytes(s.Game.LoaderDll, [1]);
        s.State.Update(x => x.Language = "sv");
        using var http = new HttpClient();
        using var m = new MainViewModel(new Services
        {
            State = s.State, Process = s.Process, Recycler = s.Bin, FindGame = () => s.Game, Open = _ => { }, Http = http,
            Nexus = new NexusClient(http, http, new MemorySecrets(), "0.2.0"), Profiles = s.Dir,
        });
        var w = new MainWindow { DataContext = m };
        w.Show();
        await m.StartAsync();
        m.Current = m.Pages.Single(p => p.Page == App.Page.Browse);
        await Until(() => m.Results.Count > 10 && !m.Searching);
        await Until(() => m.Results.Take(5).All(r => r.Image is not null));
        Shot(w, "8-hitta");
        m.BrowseSort = 1;
        await Until(() => !m.Searching && m.Results.Count > 10);
        Assert.True(m.Results.Zip(m.Results.Skip(1)).All(p => p.First.Mod.UpdatedAt >= p.Second.Mod.UpdatedAt));
        m.BrowseText = "smoke";
        await m.FindCommand.ExecuteAsync(null);
        Assert.All(m.Results, r => Assert.Contains("smoke", r.Name, StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(m.Results);
        await m.Results[0].InstallCommand.ExecuteAsync(null);
        Assert.True(m.OnNexus); // utan inloggning visas kontosidan
    }

    [AvaloniaFact] public async Task SecondCopyCannotUseSameGameFolder()
    {
        using var s = new Sandbox();
        var (w, m) = Open(s, s.Game);
        using var _ = m;
        await m.StartAsync();
        Assert.Equal("err.locked", Assert.Throws<UserException>(() => new GameLock(s.Game)).Key);
        m.Dispose();
        new GameLock(s.Game).Dispose();
    }

    /// <summary>Varje textnyckel i koden ska finnas, och båda språken ska ha samma platshållare.</summary>
    [Fact] public void TextsAreComplete()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "compose.yaml"))) root = Path.GetDirectoryName(root)!;
        var used = Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("/obj/") && !f.Contains("/bin/") && (f.EndsWith(".cs") || f.EndsWith(".axaml")) && !f.EndsWith("Texts.cs"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "(?:\"|T\\[)((?:nav|setup|mods|browse|links|auto|import|loader|game|nexus|log|settings|update|issue|err)\\.[a-zA-Z]+)[\"\\]]").Select(x => x.Groups[1].Value))
            .Where(k => k is not "nexus.key").ToHashSet();
        Assert.DoesNotContain(used, k => !Texts.All.ContainsKey(k));
        foreach (var (key, (sv, en)) in Texts.All)
            Assert.True(Regex.Matches(sv, @"\{\d\}").Select(x => x.Value).Order().SequenceEqual(Regex.Matches(en, @"\{\d\}").Select(x => x.Value).Order()), key);
    }
}
