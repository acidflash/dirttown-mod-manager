using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModManager.Core;

namespace ModManager.App;

public sealed partial class DownloadRow(string name) : ObservableObject
{
    [ObservableProperty] public partial string Name { get; set; } = name;
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";
}

public sealed partial class BrowseRow(MainViewModel owner, NexusMod mod) : ObservableObject
{
    public Texts T => owner.T;
    public NexusMod Mod { get; } = mod;
    public string Name => Mod.Name;
    public string Summary => System.Net.WebUtility.HtmlDecode(Mod.Summary ?? "");
    public string Detail => T.Format("browse.detail", Mod.Version ?? "", Mod.Author ?? "", Mod.Downloads);
    public bool Installed => owner.IsInstalled(Mod.Id);
    public bool CanInstall => !Installed;
    public string InstallLabel => T.Format("browse.installName", Name);
    public string PageLabel => T.Format("browse.pageName", Name);
    [ObservableProperty] public partial Avalonia.Media.Imaging.Bitmap? Image { get; set; }
    public void Refresh() => OnPropertyChanged(string.Empty);
    public void DisposeImage() { Image?.Dispose(); Image = null; }
    [RelayCommand] Task Install() => owner.InstallFromNexusAsync(this);
    [RelayCommand] void OpenPage() => owner.OpenModPage(Mod.Id);
}

public sealed partial class MainViewModel
{
    readonly SemaphoreSlim _downloads = new(1);
    readonly HashSet<string> _active = [];
    /// <summary>Avbryter alla pågående/tvungna nätoperationer. Återskapas av CancelDownloads efter avbrott.</summary>
    CancellationTokenSource _cancelAll = new();
    int _updatesGeneration;
    bool _findingUpdates;
    bool _updatesLoaded;
    /// <summary>Moddar användaren bett om i programmet och som väntar på ett klick på Nexus webbplats.</summary>
    readonly HashSet<long> _requested = [];
    public ObservableCollection<DownloadRow> Downloads { get; } = [];
    readonly Dictionary<ModOrigin, NexusUpdate> _updates = [];
    public ObservableCollection<BrowseRow> Results { get; } = [];
    [ObservableProperty] public partial string BrowseText { get; set; } = "";
    [ObservableProperty] public partial int BrowseSort { get; set; }
    [ObservableProperty] public partial bool Searching { get; set; }
    [ObservableProperty] public partial bool HasMore { get; set; }
    [ObservableProperty] public partial bool NoResults { get; set; }
    [ObservableProperty] public partial string BrowseCount { get; set; } = "";
    CancellationTokenSource _search = new();
    [ObservableProperty] public partial string ApiKey { get; set; } = "";
    public bool LoggedIn => _services.Nexus?.User is not null;
    public bool LoggedOut => !LoggedIn;
    public string UserText => _services.Nexus?.User is { } user ? T.Format("nexus.user", user.Name) : "";
    public bool LinksHere => _services.NxmLinks?.IsRegistered == true;

    void NexusChanged() { foreach (var n in new[] { nameof(LoggedIn), nameof(LoggedOut), nameof(UserText), nameof(LinksHere) }) OnPropertyChanged(n); }

    async Task ResumeNexus()
    {
        if (_services.Nexus is { } nexus) await nexus.ResumeAsync(_cancelAll.Token);
        NexusChanged();
    }

    [RelayCommand] void OpenApiPage() => Open(NexusClient.ApiKeyPage);

    [RelayCommand(CanExecute = nameof(CanRun))] Task Login() => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return;
        await _services.Nexus!.LoginAsync(ApiKey, _cancelAll.Token);
        ApiKey = "";
        // Annat konto: gamla länkförtroenden och uppdateringsfynd gäller inte längre.
        _updatesGeneration++;
        _requested.Clear();
        _updates.Clear();
        _updatesLoaded = false;
        NexusChanged();
        await FindUpdates();
    });

    [RelayCommand] void Logout()
    {
        _updatesGeneration++;
        try { _services.Nexus?.Logout(); }
        catch (Exception e) { ShowError(e); }
        _updates.Clear();
        _requested.Clear();
        _updatesLoaded = false;
        RefreshUpdates();
        NexusChanged();
    }

    /// <summary>Avbryter pågående nedladdning/login/sök. En ny källa skapas så nästa operation får ett färskt token.</summary>
    [RelayCommand] void CancelDownloads()
    {
        // Den gamla källan får inte disposas direkt: pågående operationer kan fortfarande läsa/registrera på dess token.
        var old = _cancelAll;
        _cancelAll = new CancellationTokenSource();
        old.Cancel();
    }

    [RelayCommand] void ToggleLinks()
    {
        try { if (LinksHere) _services.NxmLinks!.Unregister(); else _services.NxmLinks!.Register(); }
        catch (Exception e) { ShowError(e); }
        NexusChanged();
    }

    public async Task OpenLinkAsync(string text)
    {
        try
        {
            if (_services.Nexus is null) throw new UserException("err.nexusOff");
            var link = NxmLink.TryParse(text) ?? throw new UserException("err.nxmBad");
            // Vilken webbsida som helst kan skicka en länk. Hoppa bara över frågan om användaren bett om modden här,
            // eller om länken har en nyckel som Nexus måste godkänna (gratiskonton).
            var user = _services.Nexus.User;
            var trusted = _requested.Remove(link.ModId) || (user is { IsPremium: false } && link.Key is not null);
            await Download(link, ask: !(trusted && AutoInstall), cancel: _cancelAll.Token);
        }
        catch (Exception e) { ShowError(e); }
    }

    /// <summary>Hämtar utanför kön, så att övriga knappar fungerar under en lång nedladdning. Installationen köas.</summary>
    async Task<bool> Download(NxmLink link, bool ask, bool show = true, CancellationToken cancel = default)
    {
        // En i taget, och samma fil bara en gång: en webbsida kan skicka hur många länkarna som helst.
        if (!_active.Add(link.ToString())) return false;
        var queued = false;
        try
        {
            await _downloads.WaitAsync(cancel);
            queued = true;
            return await DownloadNow(link, ask, show, cancel);
        }
        finally
        {
            _active.Remove(link.ToString());
            if (queued) _downloads.Release();
        }
    }

    async Task<bool> DownloadNow(NxmLink link, bool ask, bool show, CancellationToken cancel)
    {
        if (show && Pages.FirstOrDefault(p => p.Page == Page.Nexus) is { } page) Current = page;
        var pinned = _game;
        var row = new DownloadRow(link.ToString()) { Status = T["nexus.waiting"] };
        Downloads.Insert(0, row);
        while (Downloads.Count > 20) Downloads.RemoveAt(Downloads.Count - 1);
        var folder = Path.Combine(_services.State.Folder, "downloads", Guid.NewGuid().ToString("N"));
        try
        {
            // Stryp progressuppdateringar: raka callbacken per 80 KB-bufer sveper UI-tråden i onödan.
            var shown = -1.0;
            var shownAt = DateTime.MinValue;
            var progress = new Progress<double>(p =>
            {
                var now = DateTime.UtcNow;
                if (p >= 1 || p - shown >= 0.02 || (now - shownAt).TotalMilliseconds > 250)
                {
                    shown = p;
                    shownAt = now;
                    row.Progress = p;
                }
            });
            var (path, origin) = await Task.Run(() => _services.Nexus!.DownloadAsync(link, folder, progress, cancel), cancel);
            row.Name = Path.GetFileName(path);
            row.Progress = 1;
            row.Status = T["nexus.ready"];
            var installed = false;
            await Run(async () => installed = await Import(path, origin, ask, pinned));
            return installed;
        }
        catch { row.Status = T["nexus.failed"]; throw; }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [RelayCommand(CanExecute = nameof(CanRun))] Task CheckUpdates() => Run(async () =>
    {
        if (LoggedOut) { NeedLogin(); return; }
        await FindUpdates();
        Say(_updates.Count == 0 ? T["nexus.noUpdates"] : T.Format("mods.updatesFound", _updates.Count));
    });

    async Task FindUpdates()
    {
        if (_game is not { } game || LoggedOut || _findingUpdates) return;
        _findingUpdates = true;
        var generation = _updatesGeneration;
        try
        {
            var found = new Dictionary<ModOrigin, NexusUpdate>();
            // En ZIP med flera moddar ger samma ursprung flera gånger. Fråga bara Nexus en gång.
            foreach (var origin in _all.Select(r => game.Mods.OriginOf(r.Mod)).OfType<ModOrigin>().Where(o => o.NexusModId is not null).Distinct().ToArray())
            {
                // Logout/login hinner ikapp under den sekventiella rundan: sluta och kasta fynden.
                if (generation != _updatesGeneration) return;
                _cancelAll.Token.ThrowIfCancellationRequested();
                try { if (await _services.Nexus!.FindUpdateAsync(origin, _cancelAll.Token) is { } update) found[origin] = update; }
                catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { /* modden är borttagen från Nexus */ }
            }
            if (generation != _updatesGeneration) return;
            _updates.Clear();
            foreach (var (origin, update) in found) _updates[origin] = update;
            _updatesLoaded = true;
            RefreshUpdates();
        }
        finally { _findingUpdates = false; }
    }

    /// <summary>Uppdaterar det som går utan användaren. Resten ligger kvar med Uppdatera-knapp.</summary>
    async Task AutoUpdateAsync()
    {
        if (!AutoUpdate || _game is not { } game || _services.Process.IsRunning) return;
        List<string> done = [], failed = [];
        // Aktiverad innan bakgrundskontrollerna hunnit fylla på: hämta själv i stället för tyst no-op.
        if (!_updatesLoaded && LoggedIn) { try { await FindUpdates(); } catch (Exception) { } }
        if (_latest is null && LoaderStatus.Kind == LoaderKind.Known)
        {
            try { Found(await game.Loader.LatestAsync(_cancelAll.Token)); }
            catch (Exception) { /* nästa start provar igen */ }
        }
        if (LoaderStatus.Kind == LoaderKind.Known && CanInstallLoader && _latest is { } release)
        {
            var name = T["loader.title"] + " " + release.Version;
            await Run(async () =>
            {
                try { await Task.Run(() => game.Loader.InstallAsync(release, _cancelAll.Token)); done.Add(name); }
                catch (Exception) { failed.Add(name); }
                finally { await SafeReload(); }
            });
        }
        if (_services.Nexus?.User?.IsPremium == true)
            foreach (var (mod, file) in _all.Select(r => r.Available).OfType<NexusUpdate>().Select(u => (u.Installed.NexusModId!.Value, u.Latest)).Distinct().ToArray())
            {
                // Spelet kan ha startats under tiden.
                if (_services.Process.IsRunning) break;
                var name = $"{file.Name} {file.Version}";
                // Falskt betyder att användaren tackade nej eller att felet redan visas.
                try { if (await Download(new NxmLink(NexusClient.GameDomain, mod, file.Id, null, null, null), ask: false, show: false, cancel: _cancelAll.Token)) done.Add(name); }
                catch (Exception) { failed.Add(name); }
            }
        if (failed.Count > 0) { MessageIsError = true; Message = T.Format("auto.failed", string.Join(", ", failed)); }
        else if (done.Count > 0 && !(MessageIsError && Message is not null)) Say(T.Format("auto.done", string.Join(", ", done)));
    }

    void RefreshUpdates() { foreach (var row in _all) row.Retranslate(); CountUpdates(); }
    void CountUpdates() => SetCount(Page.Mods, _all.Count(r => r.HasUpdate));

    /// <summary>Kopplad till ursprunget: när en ny fil installerats gäller den gamla uppdateringen inte längre.</summary>
    internal NexusUpdate? UpdateFor(InstalledMod mod) => _game?.Mods.OriginOf(mod) is { } origin ? _updates.GetValueOrDefault(origin) : null;
    internal bool IsInstalled(long nexusMod) => _game is { } game && _all.Any(r => game.Mods.OriginOf(r.Mod)?.NexusModId == nexusMod);

    void NeedLogin()
    {
        if (Pages.FirstOrDefault(p => p.Page == Page.Nexus) is { } page) Current = page;
        Say(T["browse.login"]);
    }

    internal Task GetUpdateAsync(ModRow row) => row.Available is { } update
        ? GetAsync(update.Installed.NexusModId!.Value, update.Latest.Id) : Task.CompletedTask;

    internal Task InstallFromNexusAsync(BrowseRow row) => GetAsync(row.Mod.Id, null);
    internal void OpenModPage(long mod) => Open(NexusClient.ModPage(mod));

    /// <summary>Premium laddar ner direkt. Gratiskonton måste klicka på webbplatsen, som sedan skickar hit en nxm-länk.</summary>
    async Task GetAsync(long mod, long? file)
    {
        try
        {
            if (LoggedOut) { NeedLogin(); return; }
            var premium = _services.Nexus!.User!.IsPremium;
            if (premium && file is null)
            {
                var main = (await _services.Nexus.FilesAsync(mod, _cancelAll.Token)).Where(f => f.IsMain).ToArray();
                if (main.Length == 1) file = main[0].Id;
            }
            if (premium && file is { } id) { await Download(new NxmLink(NexusClient.GameDomain, mod, id, null, null, null), ask: !AutoInstall, cancel: _cancelAll.Token); return; }

            var ready = true;
            if (_services.NxmLinks is { IsRegistered: false } links)
                await Run(async () =>
                {
                    ready = await Ask(T["links.title"], T["nexus.linksText"], T["links.ok"]) is not null;
                    if (ready) links.Register();
                });
            if (!ready) return;
            NexusChanged();
            _requested.Add(mod);
            Open(file is { } f ? NexusClient.FilePage(mod, f) : NexusClient.FilesPage(mod));
            Say(T[premium ? "browse.several" : "browse.siteOpened"]);
        }
        catch (Exception e) { ShowError(e); }
    }

    partial void OnBrowseSortChanged(int value) => _ = SearchNexusAsync(false);
    [RelayCommand(CanExecute = nameof(CanRun))] Task Find() => SearchNexusAsync(false);
    [RelayCommand(CanExecute = nameof(CanRun))] Task More() => SearchNexusAsync(true);

    /// <summary>Utanför kön: en sökning ändrar inga filer. En ny sökning avbryter den gamla.</summary>
    internal async Task SearchNexusAsync(bool more)
    {
        if (_services.Nexus is not { } nexus || BrowseSort < 0) return;
        var previous = _search;
        _search = new CancellationTokenSource();
        var current = _search;
        // Ingen Dispose här: den gamla sökningen kan fortfarande registrera på sin token medan den avslutas.
        previous.Cancel();
        Searching = true;
        try
        {
            const int size = 20;
            // Offset förs vidare först vid lyckat svar: ett fel får inte äta upp en sida som aldrig visades.
            var requested = more ? _offset + size : 0;
            var page = await nexus.SearchAsync(BrowseText, (NexusSort)BrowseSort, requested, size, current.Token);
            if (current.IsCancellationRequested) return;
            // Själva laddaren sköts på sin egen sida. Vid ny sökning jämförs inte mot gamla raden (den ska ersättas).
            var known = more ? Results.Select(r => r.Mod.Id).ToHashSet() : new HashSet<long>();
            var rows = page.Mods.Where(m => m.Id != LoaderService.NexusModId && known.Add(m.Id)).Select(m => new BrowseRow(this, m)).ToArray();
            if (!more)
            {
                foreach (var stale in Results) stale.DisposeImage();
                Results.Clear();
            }
            foreach (var row in rows) Results.Add(row);
            _offset = requested;
            HasMore = requested + size < page.Total;
            NoResults = Results.Count == 0;
            BrowseCount = T.Format("browse.count", page.Total);
            _ = LoadImages(nexus, rows, current.Token);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception e)
        {
            ShowError(e);
            // Misslyckad ny fråga: lämna inte gamla resultat som "Visa fler" skulle blanda in i nya frågan.
            if (!more)
            {
                foreach (var stale in Results) stale.DisposeImage();
                Results.Clear();
                HasMore = false;
                NoResults = false;
                BrowseCount = "";
                _offset = 0;
            }
        }
        finally { if (_search == current) Searching = false; }
    }
    int _offset;

    async Task LoadImages(NexusClient nexus, IReadOnlyList<BrowseRow> rows, CancellationToken cancel)
    {
        foreach (var batch in rows.Chunk(4))
            await Task.WhenAll(batch.Select(async row =>
            {
                // En bild som saknas eller är trasig ska inte störa listan.
                try
                {
                    if (await nexus.ThumbnailAsync(row.Mod, cancel) is { } data)
                    {
                        var bitmap = await Task.Run(() => Avalonia.Media.Imaging.Bitmap.DecodeToWidth(new MemoryStream(data), 240));
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (Results.Contains(row)) row.Image = bitmap;
                            else bitmap.Dispose();
                        });
                    }
                }
                catch (Exception) { }
            }));
    }
}
