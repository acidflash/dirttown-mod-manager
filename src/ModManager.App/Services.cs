using System.Diagnostics;
using System.Reflection;
using ModManager.Core;
using Velopack;
using Velopack.Sources;

namespace ModManager.App;

public static class BuildInfo
{
    static string? Meta(string key) => typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;
    public static string Version { get; } = Format(typeof(BuildInfo).Assembly.GetName().Version!);

    /// <summary>Visar tre delar för vanliga versionsnummer ("0.4.1" från 0.4.1.0) men tappar aldrig en satt fjärde.</summary>
    static string Format(Version version)
    {
        var text = version.ToString();
        return text.EndsWith(".0", StringComparison.Ordinal) ? text[..^2] : text;
    }
    public static bool Nexus { get; } = Meta("NexusPersonalKey") == "true";
    public static string? UpdateUrl { get; } = Meta("UpdateUrl") is { Length: > 0 } url ? url : null;
}

/// <summary>Allt som rör omvärlden, samlat så att testerna kan byta ut det.</summary>
public sealed class Services
{
    public required StateStore State { get; init; }
    public required IGameProcess Process { get; init; }
    public required IRecycler Recycler { get; init; }
    public required HttpClient Http { get; init; }
    /// <summary>Klient för strömmade filnedladdningar: ingen totaltimeout (30 s på Http gäller bara headers med ResponseHeadersRead), inga automatiska redirects (Downloads följer dem manuellt med kontroll).</summary>
    public HttpClient? DownloadHttp { get; init; }
    public HttpClient StreamingHttp => DownloadHttp ?? Http;
    public required Func<GamePaths?> FindGame { get; init; }
    public required Action<string> Open { get; init; }
    public NexusClient? Nexus { get; init; }
    public NxmRegistrar? NxmLinks { get; init; }
    public IAppUpdater? Updater { get; init; }
    public string? Profiles { get; init; }

    /// <summary>Skild från Velopacks installationsmapp, som raderas vid avinstallation.</summary>
    public static StateStore DefaultState() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DirtTownModManager"));

    public static Services Create()
    {
        var state = DefaultState();
        return new Services
        {
            State = state,
            Process = new GameProcess(),
            Recycler = new WindowsRecycler(),
            Http = Client(new HttpClientHandler()),
            DownloadHttp = StreamingClient(),
            FindGame = () => GameLocator.Find(GameLocator.SteamRoots()),
            Open = target => System.Diagnostics.Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(),
            Nexus = BuildInfo.Nexus
                ? new NexusClient(Client(new HttpClientHandler { AllowAutoRedirect = false }), StreamingClient(),
                    new DpapiSecretStore(Path.Combine(state.Folder, "nexus.key")), BuildInfo.Version)
                : null,
            NxmLinks = BuildInfo.Nexus ? new NxmRegistrar(state, Environment.ProcessPath!) : null,
            Updater = BuildInfo.UpdateUrl is { } url ? new AppUpdater(url, new DpapiSecretStore(Path.Combine(state.Folder, "github.key"))) : null,
        };
    }

    static HttpClient Client(HttpClientHandler handler)
    {
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DirtTownModManager/" + BuildInfo.Version);
        return client;
    }

    static HttpClient StreamingClient()
    {
        var client = Client(new HttpClientHandler { AllowAutoRedirect = false });
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }
}

public interface IAppUpdater
{
    bool HasKey { get; }
    /// <summary>Ny version, eller null. Kastar om servern inte svarar eller nekar åtkomst.</summary>
    Task<string?> CheckAsync();
    /// <summary>Laddar ner, avslutar programmet och startar den nya versionen.</summary>
    Task ApplyAsync();
    void SetKey(string? key);
}

/// <summary>
/// Hämtar nya versioner från GitHub Releases. Ett privat repo kräver en egen läsnyckel, som ligger krypterad på datorn
/// och aldrig följer med i programmet. För ett publikt repo behövs ingen nyckel.
/// </summary>
public sealed class AppUpdater(string url, ISecretStore secrets) : IAppUpdater
{
    string? _key = secrets.Load();
    UpdateManager? _manager;
    UpdateInfo? _found;
    int _generation;

    public bool HasKey => _key is not null;
    UpdateManager Manager => _manager ??= new UpdateManager(new Uri(url).Host == "github.com" ? new GithubSource(url, _key, false) : new SimpleWebSource(url));

    public void SetKey(string? key)
    {
        _generation++;
        secrets.Save(key);
        (_key, _manager, _found) = (key, null, null);
    }

    public async Task<string?> CheckAsync()
    {
        if (!Manager.IsInstalled) return null;
        var generation = _generation;
        UpdateInfo? found;
        try { found = await Manager.CheckForUpdatesAsync(); }
        // Forbidden utan nyckel är GitHubs anropsgräns, inte ett privat repo.
        catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.NotFound
                                             || (e.StatusCode == System.Net.HttpStatusCode.Forbidden && HasKey))
        {
            // GitHub svarar "finns inte" för privata repon utan giltig nyckel.
            throw new UserException("err.updateAccess");
        }
        // Nyckelbytet hann ikapp: det gamla svaret får inte återvända som aktuellt fynd.
        if (generation != _generation) return null;
        _found = found;
        return _found?.TargetFullRelease.Version.ToString();
    }

    public async Task ApplyAsync()
    {
        // Lokal referens: SetKey/RemoveUpdateKey kan nolla fälten under nedladdningen.
        if (_found is not { } found || _manager is not { } manager) return;
        var generation = _generation;
        await manager.DownloadUpdatesAsync(found);
        // Nyckeln byttes under nedladdningen: applicera inte ett fynd som inte längre gäller.
        if (generation != _generation) return;
        manager.ApplyUpdatesAndRestart(found);
    }
}
