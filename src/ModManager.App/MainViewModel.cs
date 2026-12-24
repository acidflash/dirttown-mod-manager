using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModManager.Core;

namespace ModManager.App;

public enum Page { Mods, Browse, Nexus, Loader, Log, Settings }
public sealed class NavItem(Page page, Texts t) : ObservableObject
{
    public Page Page { get; } = page;
    public string Title => t["nav." + Page.ToString().ToLowerInvariant()];
    /// <summary>Antal uppdateringar, visas som en bricka i menyn.</summary>
    int _count;
    public int Count { get => _count; set => SetProperty(ref _count, value); }
    public void Retranslate() => OnPropertyChanged(nameof(Title));
}

public sealed partial class Dialog(string title, string body, string ok, string cancel, string? check, bool danger) : ObservableObject
{
    readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Title { get; } = title;
    public string Body { get; } = body;
    public string Ok { get; } = ok;
    public string Cancel { get; } = cancel;
    public string? Check { get; } = check;
    public bool Danger { get; } = danger;
    [ObservableProperty] public partial bool Checked { get; set; }
    public Task<bool> Result => _done.Task;
    [RelayCommand] void Accept() => _done.TrySetResult(true);
    [RelayCommand] void Dismiss() => _done.TrySetResult(false);
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    readonly Services _services;
    readonly SemaphoreSlim _gate = new(1);
    GameContext? _game;
    GameLock? _lock;

    /// <summary>Tjänsterna för den valda spelmappen. Byts ut som en enhet när mappen byts.</summary>
    sealed record GameContext(GamePaths Paths, ModRepository Mods, ArchiveImporter Importer, LoaderService Loader, GameBuild Build);

    public MainViewModel(Services services)
    {
        _services = services;
        T = new Texts(services.State.Current.Language);
        Pages = Enum.GetValues<Page>().Where(p => p is not (Page.Browse or Page.Nexus) || services.Nexus is not null).Select(p => new NavItem(p, T)).ToArray();
        Current = Pages[0];
        LoaderStatus = new LoaderStatus(LoaderKind.Missing, null, null);
    }

    public Texts T { get; }
    public IReadOnlyList<NavItem> Pages { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OnMods), nameof(OnBrowse), nameof(OnNexus), nameof(OnLoader), nameof(OnLog), nameof(OnSettings))]
    public partial NavItem Current { get; set; }
    bool On(Page page) => !NeedsSetup && Current?.Page == page;
    public bool OnMods => On(Page.Mods);
    public bool OnBrowse => On(Page.Browse);
    public bool OnNexus => On(Page.Nexus);
    public bool OnLoader => On(Page.Loader);
    public bool OnLog => On(Page.Log);
    public bool OnSettings => On(Page.Settings);

    [ObservableProperty] public partial Dialog? Dialog { get; set; }
    [ObservableProperty] public partial string? Message { get; set; }
    [ObservableProperty] public partial bool MessageIsError { get; set; }
    [ObservableProperty,
     NotifyCanExecuteChangedFor(nameof(PlayCommand)), NotifyCanExecuteChangedFor(nameof(ChooseGameCommand)),
     NotifyCanExecuteChangedFor(nameof(RefreshCommand)), NotifyCanExecuteChangedFor(nameof(CheckLoaderCommand)),
     NotifyCanExecuteChangedFor(nameof(InstallLoaderCommand)), NotifyCanExecuteChangedFor(nameof(RestoreLoaderCommand)),
     NotifyCanExecuteChangedFor(nameof(DisableAllCommand)), NotifyCanExecuteChangedFor(nameof(RemoveLoaderCommand)),
     NotifyCanExecuteChangedFor(nameof(AddModsCommand)), NotifyCanExecuteChangedFor(nameof(CheckUpdatesCommand)),
     NotifyCanExecuteChangedFor(nameof(LoginCommand)), NotifyCanExecuteChangedFor(nameof(FindCommand)),
     NotifyCanExecuteChangedFor(nameof(MoreCommand)), NotifyCanExecuteChangedFor(nameof(CheckAppCommand)),
     NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand)), NotifyCanExecuteChangedFor(nameof(SaveUpdateKeyCommand))]
    public partial bool Busy { get; set; }

    /// <summary>Knappar som ändrar filer/nät gated mot Busy, så klick inte köas obegränsat bakom en långsamm dialog.</summary>
    public bool CanRun => !Busy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UpdateText))] public partial string? NewVersion { get; set; }
    public string UpdateText => T.Format("update.ready", NewVersion ?? "");
    [ObservableProperty] public partial string LogText { get; set; } = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsSetup), nameof(OnMods), nameof(OnBrowse), nameof(OnNexus), nameof(OnLoader), nameof(OnLog), nameof(OnSettings))]
    public partial bool SetupSkipped { get; set; }
    public bool HasGame => _game is not null;
    public bool NeedsGame => _game is null;
    public string GameFolder => _game?.Paths.Root ?? "";
    public bool NeedsSetup => _game is null || (LoaderStatus.Kind == LoaderKind.Missing && !SetupSkipped);
    public string GameText => _game is null ? "" : T.Format("game.build", _game.Build.Version ?? T["game.unknown"], _game.Build.Id ?? T["game.unknown"], _game.Build.SteamBranch ?? T["game.unknown"]);
    public string About => T.Format("settings.about", BuildInfo.Version);

    /// <summary>Sätts av fönstret, som äger Windows filväljare.</summary>
    public Func<Task<string?>> PickFolder { get; set; } = () => Task.FromResult<string?>(null);
    public Func<Task<IReadOnlyList<string>>> PickArchives { get; set; } = () => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>Sätts från App när programmet startades av en nxm-länk: hanteras direkt efter inloggningen, före övriga bakgrundskontroller.</summary>
    public Func<Task>? StartupLink { get; set; }

    public async Task StartAsync()
    {
        await Quiet(() => { TellIfUpdated(); return Task.CompletedTask; });
        await Run(async () =>
        {
            var saved = _services.State.Current.GamePath is { } path ? new GamePaths(path) : null;
            var game = saved?.IsValid == true ? saved : await Task.Run(_services.FindGame);
            if (game is not null) await UseGame(game);
        });
        // Nätet får aldrig hindra programmet från att starta.
        // Programmet först: startar det om ska inget annat ha hunnit börja.
        await Quiet(CheckAppAtStart);
        await QuietVisible(ResumeNexus);
        // En nxm-länk som startade programmet ska inte vänta på uppdateringssökningar och autouppdateringar.
        if (StartupLink is { } link) await Quiet(link);
        await QuietVisible(FindUpdates);
        await QuietVisible(async () => { if (_game is { } g) Found(await g.Loader.LatestAsync(_cancelAll.Token)); });
        await Quiet(AutoUpdateAsync);
    }

    async Task UseGame(GamePaths game)
    {
        // Bygg allt först och byt lås+kontext som en enhet sist: fallerar något på vägen ska gamla mappen
        // inte stå upplåst medan gränssnittet fortfarande visar den.
        var switching = _game?.Paths.Root != game.Root;
        GameLock? taken = switching ? new GameLock(game) : null;
        GameContext context;
        try
        {
            var mods = new ModRepository(game, _services.Process, _services.Recycler, _services.State);
            var loader = new LoaderService(game, _services.StreamingHttp, _services.Process, _services.State, _services.Profiles);
            var build = await Task.Run(() => GameLocator.ReadBuild(game));
            context = new GameContext(game, mods, new ArchiveImporter(game, mods), loader, build);
        }
        catch
        {
            taken?.Dispose();
            throw;
        }
        if (taken is not null)
        {
            _lock?.Dispose();
            _lock = taken;
        }
        _game = context;
        if (_services.State.Current.GamePath != game.Root) _services.State.Update(s => s.GamePath = game.Root);
        if (!_services.Process.IsRunning) await Task.Run(context.Mods.CleanStaging);
        await Reload();
    }

    async Task Reload()
    {
        if (_game is not { } game) return;
        var (status, mods, issues, backup) = await Task.Run(() =>
        {
            var s = game.Loader.Status();
            var m = game.Mods.Scan();
            return (s, m, ModAnalyzer.Analyze(m, game.Build.Id, s.Kind == LoaderKind.Known ? s.Version : null), game.Loader.LatestBackup() is not null);
        });
        LoaderStatus = status;
        HasBackup = backup;
        ShowMods(mods, issues);
        foreach (var name in new[] { nameof(HasGame), nameof(NeedsGame), nameof(GameFolder), nameof(NeedsSetup), nameof(GameText),
                     nameof(OnMods), nameof(OnBrowse), nameof(OnNexus), nameof(OnLoader), nameof(OnLog), nameof(OnSettings) }) OnPropertyChanged(name);
        PlayCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Kör en åtgärd i taget och visar fel som begriplig text.</summary>
    async Task Run(Func<Task> action)
    {
        await _gate.WaitAsync();
        Busy = true;
        try { await action(); }
        catch (Exception e) { ShowError(e); }
        finally { Busy = false; _gate.Release(); }
    }

    /// <summary>För kontroller i bakgrunden. Vad som än kommer tillbaka från nätet ska programmet starta.</summary>
    static async Task Quiet(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); }
    }

    /// <summary>Som Quiet, men konfigurationsfel (utgången nyckel, nekad åtkomst) visas: tysta fel vid start hittas aldrig av användaren.</summary>
    async Task QuietVisible(Func<Task> action)
    {
        try { await action(); }
        catch (UserException e) { ShowError(e); }
        catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); }
    }

    /// <summary>Reload efter en lyckad åtgärd får aldrig maskera resultatet med sitt eget fel.</summary>
    async Task SafeReload()
    {
        try { await Reload(); }
        catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); }
    }

    string Describe(Exception e) => e switch
    {
        UserException u => T.Format(u.Key, u.Args),
        // HttpClient-timeout är också en TaskCanceledException men med TimeoutException innanför.
        OperationCanceledException when e.InnerException is TimeoutException => T.Format("err.network", e.Message),
        OperationCanceledException => T["err.cancelled"],
        HttpRequestException => T.Format("err.network", e.Message),
        IOException or UnauthorizedAccessException => T.Format("err.io", e.Message),
        _ => T.Format("err.unknown", e.Message),
    };

    void ShowError(Exception e) { MessageIsError = true; Message = Describe(e); }
    void Say(string text) { MessageIsError = false; Message = text; }
    [RelayCommand] void ClearMessage() => Message = null;

    async Task<Dialog?> Ask(string title, string body, string ok, string? check = null, bool danger = false)
    {
        var dialog = new Dialog(title, body, ok, T["cancel"], check, danger);
        Dialog = dialog;
        try { return await dialog.Result ? dialog : null; }
        finally { if (Dialog == dialog) Dialog = null; }
    }

    // Väljaren utanför kön: annars hålls _gate av en filväljare och allt annat köas bakom den.
    [RelayCommand(CanExecute = nameof(CanRun))] async Task ChooseGame()
    {
        string? folder;
        try { folder = await PickFolder(); }
        catch (Exception e) { ShowError(e); return; }
        if (folder is null) return;
        var switched = false;
        await Run(async () =>
        {
            var game = new GamePaths(folder);
            if (!game.IsValid) throw new UserException("err.notGame");
            await UseGame(game);
            switched = true;
        });
        if (!switched || _disposed) return;
        // Ny spelkontext: gamla uppdateringsfynd gäller inte längre.
        _updatesGeneration++;
        _updates.Clear();
        _updatesLoaded = false;
        RefreshUpdates();
        // Saknas laddarinformationen (t.ex. offline vid start) hämta den så Loader-sidan får sin knapp.
        if (_latest is null && _game is { } g)
            await QuietVisible(async () => Found(await g.Loader.LatestAsync(_cancelAll.Token)));
        await QuietVisible(FindUpdates);
    }

    bool CanPlay => HasGame && !Busy;
    // Genom kön, så att spelet inte startar medan filer flyttas.
    [RelayCommand(CanExecute = nameof(CanPlay))] Task Play() => Run(() => { Open("steam://rungameid/" + GameLocator.AppId); return Task.CompletedTask; });
    bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Dialog?.DismissCommand.Execute(null);
        foreach (var row in Results) row.DisposeImage();
        // Bara avbryt: bakgrundsoperationer kan fortfarande läsa token/semafören. De släpps av GC när de är klara.
        _cancelAll.Cancel();
        _search.Cancel();
        _lock?.Dispose();
    }
    [RelayCommand] void OpenMods()
    {
        if (_game is not { } g) return;
        try { Directory.CreateDirectory(g.Paths.Mods); _services.Open(g.Paths.Mods); }
        catch (Exception e) { ShowError(e); }
    }
    [RelayCommand] void SkipSetup() => SetupSkipped = true;
    void Open(string target) { try { _services.Open(target); } catch (Exception e) { ShowError(e); } }

    [RelayCommand(CanExecute = nameof(CanRun))] Task Refresh() => Run(async () => { await Reload(); await LoadLog(); });

    partial void OnCurrentChanged(NavItem value)
    {
        if (value?.Page == Page.Log) _ = Run(LoadLog);
        if (value?.Page == Page.Browse && Results.Count == 0) _ = SearchNexusAsync(false);
    }
    void SetCount(Page page, int count) { if (Pages.FirstOrDefault(p => p.Page == page) is { } item) item.Count = count; }

    async Task LoadLog()
    {
        if (_game is not { } game) return;
        LogText = await Task.Run(() =>
        {
            if (!File.Exists(game.Paths.Log)) return "";
            // Spelet kan ha filen öppen. Visa slutet om den är mycket stor.
            using var file = new FileStream(game.Paths.Log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 1 << 20) file.Seek(-(1 << 20), SeekOrigin.End);
            return new StreamReader(file).ReadToEnd();
        });
    }

    public bool AutoInstall
    {
        get => _services.State.Current.AutoInstall;
        set { if (value != AutoInstall) { _services.State.Update(s => s.AutoInstall = value); OnPropertyChanged(); } }
    }
    public bool AutoUpdate
    {
        get => _services.State.Current.AutoUpdate;
        set
        {
            if (value == AutoUpdate) return;
            _services.State.Update(s => s.AutoUpdate = value);
            OnPropertyChanged();
            if (value) _ = Quiet(AutoUpdateAsync);
        }
    }
    public bool HasNexus => _services.Nexus is not null;

    public IReadOnlyList<string> Languages { get; } = ["Svenska", "English"];
    public int LanguageIndex
    {
        get => T.Language == "sv" ? 0 : 1;
        set
        {
            if (value is not (0 or 1) || value == LanguageIndex) return;
            T.Set(value == 0 ? "sv" : "en");
            _services.State.Update(s => s.Language = T.Language);
            foreach (var row in _all) row.Retranslate();
            foreach (var page in Pages) page.Retranslate();
            foreach (var result in Results) result.Refresh();
            OnPropertyChanged(string.Empty);
        }
    }
}
