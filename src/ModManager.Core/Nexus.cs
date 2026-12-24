using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.Win32;

namespace ModManager.Core;

/// <summary>nxm://dirttown/mods/{mod}/files/{fil}?key=…&amp;expires=…&amp;user_id=…</summary>
public sealed partial record NxmLink(string Game, long ModId, long FileId, string? Key, long? Expires, long? UserId)
{
    public static NxmLink? TryParse(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != "nxm") return null;
        var m = ModFile().Match(uri.AbsolutePath);
        if (!m.Success || !long.TryParse(m.Groups[1].Value, out var mod) || !long.TryParse(m.Groups[2].Value, out var file)) return null;
        var q = HttpUtility.ParseQueryString(uri.Query);
        // Tom "key=" är ingen nyckel: utan normalisering passerar den premiumgaten som "finns".
        var key = string.IsNullOrWhiteSpace(q["key"]) ? null : q["key"];
        return new NxmLink(uri.Host, mod, file, key, long.TryParse(q["expires"], out var e) ? e : null, long.TryParse(q["user_id"], out var u) ? u : null);
    }

    // Nyckeln får inte hamna i loggar.
    public override string ToString() => $"nxm://{Game}/mods/{ModId}/files/{FileId}";

    [GeneratedRegex(@"^/mods/(\d+)/files/(\d+)/?$", RegexOptions.IgnoreCase)] private static partial Regex ModFile();
}

public sealed record NexusUser(
    [property: JsonPropertyName("user_id")] long Id, [property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("is_premium")] bool IsPremium);
public sealed record NexusFile(
    [property: JsonPropertyName("file_id")] long Id, [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string? Version, [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("category_id")] int Category = 0)
{
    public bool IsMain => Category == 1;
    /// <summary>Gammal version, borttagen eller arkiverad.</summary>
    public bool IsRetired => Category is 4 or 6 or 7;
}
public enum NexusSort { Downloads, UpdatedAt, CreatedAt }
public sealed record NexusMod(
    [property: JsonPropertyName("modId")] long Id, [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("summary")] string? Summary, [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("author")] string? Author, [property: JsonPropertyName("downloads")] long Downloads,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset UpdatedAt, [property: JsonPropertyName("thumbnailUrl")] string? Thumbnail);
public sealed record NexusPage([property: JsonPropertyName("totalCount")] int Total, [property: JsonPropertyName("nodes")] NexusMod[] Mods);
public sealed record NexusUpdate(ModOrigin Installed, NexusFile Latest);

/// <param name="api">Ska inte följa omdirigeringar: apikey-huvudet skulle annars följa med till en annan värd.</param>
public sealed class NexusClient(HttpClient api, HttpClient http, ISecretStore secrets, string appVersion)
{
    public const string GameDomain = "dirttown";
    public const string ApiKeyPage = "https://www.nexusmods.com/users/myaccount?tab=api";
    const string Api = "https://api.nexusmods.com/v1";
    const long MaxDownload = 4L << 30;

    string? _key = secrets.Load();
    int _generation;
    public NexusUser? User { get; private set; }
    public bool HasKey => _key is not null;

    public static string FilePage(long mod, long file) => $"https://www.nexusmods.com/{GameDomain}/mods/{mod}?tab=files&file_id={file}&nmm=1";
    public static string FilesPage(long mod) => $"https://www.nexusmods.com/{GameDomain}/mods/{mod}?tab=files";
    public static string ModPage(long mod) => $"https://www.nexusmods.com/{GameDomain}/mods/{mod}";

    public async Task<NexusUser> LoginAsync(string key, CancellationToken cancel = default)
    {
        key = key.Trim();
        var generation = _generation;
        var user = await GetAsync<NexusUser>("/users/validate.json", key, cancel);
        // Utloggning (eller ett senare login) under flykten får inte återupplivas av det sena svaret.
        if (generation != _generation) return user;
        secrets.Save(key);
        _generation++;
        (_key, User) = (key, user);
        return user;
    }

    public async Task<NexusUser?> ResumeAsync(CancellationToken cancel = default)
    {
        if (_key is not { } key) return null;
        var generation = _generation;
        var user = await GetAsync<NexusUser>("/users/validate.json", key, cancel);
        // Ett sent svar får inte gälla om användaren hunnit byta konto eller logga ut.
        if (_key == key && generation == _generation) User = user;
        return User;
    }

    public void Logout()
    {
        // Minnet ska alltid bli utloggat även om nyckelfilen inte går att radera.
        _generation++;
        _key = null;
        User = null;
        secrets.Save(null);
    }

    public Task<NexusFile> FileAsync(long mod, long file, CancellationToken cancel = default) =>
        GetAsync<NexusFile>($"/games/{GameDomain}/mods/{mod}/files/{file}.json", _key, cancel);

    /// <summary>Hämtar filen till en mapp. Gratiskonton behöver nyckeln som bara finns i en länk från webbplatsen.</summary>
    public async Task<(string Path, ModOrigin Origin)> DownloadAsync(NxmLink link, string folder, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        if (!link.Game.Equals(GameDomain, StringComparison.OrdinalIgnoreCase)) throw new UserException("err.nxmGame", link.Game);
        var user = User ?? await ResumeAsync(cancel) ?? throw new UserException("err.nexusLogin");
        if (link.Expires is { } e)
        {
            DateTimeOffset expires;
            try { expires = DateTimeOffset.FromUnixTimeSeconds(e); }
            catch (ArgumentOutOfRangeException) { throw new UserException("err.nxmExpired"); }
            if (expires < DateTimeOffset.UtcNow) throw new UserException("err.nxmExpired");
        }
        if (link.UserId is { } id && id != user.Id) throw new UserException("err.nxmUser");
        if (link.Key is null && !user.IsPremium) throw new UserException("err.nexusPremium");

        var file = await FileAsync(link.ModId, link.FileId, cancel);
        // Skicka det som finns: en nyckel utan expires (eller tvärtom) ska inte tyst tappas bort.
        var parts = new List<string>();
        if (link.Key is not null) parts.Add($"key={Uri.EscapeDataString(link.Key)}");
        if (link.Expires is { } exp) parts.Add($"expires={exp}");
        if (link.UserId is { } uid) parts.Add($"user_id={uid}");
        var query = parts.Count == 0 ? "" : "?" + string.Join("&", parts);
        var mirrors = await GetAsync<Mirror[]>($"/games/{GameDomain}/mods/{link.ModId}/files/{link.FileId}/download_link.json{query}", _key, cancel);
        if (mirrors.Length == 0) throw new UserException("err.download", file.Name);

        var name = SafeExtractor.SafePath(file.FileName) is { } safe && !safe.Contains('/') ? safe : throw new UserException("err.archiveUnsafe", file.FileName);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        // Prova speglarna i turordning: första spegelns 404 ska inte fälla hela nedladdningen.
        Exception? lastError = null;
        foreach (var mirror in mirrors)
        {
            try
            {
                await using var target = File.Create(path);
                await Downloads.CopyAsync(http, mirror.Uri, target, MaxDownload, progress, cancel);
                return (path, new ModOrigin("nexus", DateTimeOffset.UtcNow, link.ModId, link.FileId, file.Version));
            }
            catch (OperationCanceledException) { try { File.Delete(path); } catch (IOException) { } throw; }
            catch (Exception ex) when (ex is HttpRequestException or UserException or IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                try { File.Delete(path); } catch (Exception del) when (del is IOException or UnauthorizedAccessException) { }
            }
        }
        throw lastError ?? new UserException("err.download", file.Name);
    }

    public async Task<IReadOnlyList<NexusFile>> FilesAsync(long mod, CancellationToken cancel = default) =>
        (await GetAsync<FileList>($"/games/{GameDomain}/mods/{mod}/files.json", _key, cancel)).Files;

    /// <summary>
    /// Bygger på det moddskaparen själv angett: "den här filen ersätter den gamla", eller att den installerade filen är
    /// markerad som gammal och det finns exakt en huvudfil. Gissar aldrig utifrån versionsnummer.
    /// </summary>
    public async Task<NexusUpdate?> FindUpdateAsync(ModOrigin origin, CancellationToken cancel = default)
    {
        if (origin.NexusModId is not { } mod) return null;
        var list = await GetAsync<FileList>($"/games/{GameDomain}/mods/{mod}/files.json", _key, cancel);
        var installed = origin.NexusFileId is { } id ? list.Files.FirstOrDefault(f => f.Id == id)
            : list.Files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f.FileName).Equals(origin.FileName, StringComparison.OrdinalIgnoreCase));
        if ((origin.NexusFileId ?? installed?.Id) is not { } file) return null;
        var latest = file;
        var seen = new HashSet<long> { file };
        while (list.Updates?.Where(u => u.Old == latest).OrderByDescending(u => u.New).FirstOrDefault() is { } next && seen.Add(next.New)) latest = next.New;
        if (latest == file && installed?.IsRetired == true && list.Files.Where(f => f.IsMain).ToArray() is [var main] && main.Id > file) latest = main.Id;
        return latest != file && list.Files.FirstOrDefault(f => f.Id == latest) is { IsRetired: false } found
            ? new NexusUpdate(origin with { Version = origin.Version ?? installed?.Version }, found) : null;
    }

    /// <summary>Sökning i Nexus öppna katalog. Kräver ingen inloggning, så nyckeln skickas inte med.</summary>
    public async Task<NexusPage> SearchAsync(string text, NexusSort sort, int offset, int count = 20, CancellationToken cancel = default)
    {
        const string query = "query($filter:ModsFilter,$sort:[ModsSort!],$offset:Int,$count:Int){mods(filter:$filter,sort:$sort,offset:$offset,count:$count)" +
                             "{totalCount nodes{modId name summary version author downloads updatedAt thumbnailUrl}}}";
        static object[] Is(object value, string op = "EQUALS") => [new { value, op }];
        var filter = new Dictionary<string, object> { ["gameDomainName"] = Is(GameDomain), ["adultContent"] = Is(false), ["status"] = Is("published") };
        if (!string.IsNullOrWhiteSpace(text)) filter["name"] = Is(text.Trim(), "WILDCARD");
        var field = sort switch { NexusSort.UpdatedAt => "updatedAt", NexusSort.CreatedAt => "createdAt", _ => "downloads" };
        var sorting = new Dictionary<string, object> { [field] = new { direction = "DESC" } };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.nexusmods.com/v2/graphql")
        {
            Content = JsonContent.Create(new { query, variables = new { filter, sort = new[] { sorting }, offset, count } }),
        };
        request.Headers.Add("Application-Name", "DirtTownModManager");
        request.Headers.Add("Application-Version", appVersion);
        using var response = await api.SendAsync(request, cancel);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new UserException("err.nexusLimit");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SearchReply>(cancel))?.Data?.Mods ?? throw new UserException("err.nexusSearch");
    }

    /// <summary>Miniatyrbild, bara från Nexus egen bildserver.</summary>
    public async Task<byte[]?> ThumbnailAsync(NexusMod mod, CancellationToken cancel = default)
    {
        if (!Uri.TryCreate(mod.Thumbnail, UriKind.Absolute, out var uri) || !uri.Host.EndsWith(".nexusmods.com", StringComparison.OrdinalIgnoreCase)) return null;
        using var data = new MemoryStream();
        // Hostkravet gäller även redirectmålen — annars är allowlisten bara en fasad på första hoppet.
        await Downloads.CopyAsync(http, mod.Thumbnail!, data, 4 << 20, null, cancel,
            u => u.Host.EndsWith(".nexusmods.com", StringComparison.OrdinalIgnoreCase));
        return data.ToArray();
    }

    async Task<T> GetAsync<T>(string path, string? key, CancellationToken cancel)
    {
        if (key is null) throw new UserException("err.nexusLogin");
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + path);
        request.Headers.TryAddWithoutValidation("apikey", key);
        request.Headers.Add("Application-Name", "DirtTownModManager");
        request.Headers.Add("Application-Version", appVersion);
        using var response = await api.SendAsync(request, cancel);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized: throw new UserException("err.nexusKey");
            case HttpStatusCode.Forbidden: throw new UserException("err.nexusPremium");
            case HttpStatusCode.TooManyRequests: throw new UserException("err.nexusLimit");
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancel) ?? throw new UserException("err.download", path);
    }

    sealed record SearchReply([property: JsonPropertyName("data")] SearchData? Data);
    sealed record SearchData([property: JsonPropertyName("mods")] NexusPage? Mods);
    sealed record Mirror([property: JsonPropertyName("URI")] string Uri);
    sealed record FileList([property: JsonPropertyName("files")] NexusFile[] Files, [property: JsonPropertyName("file_updates")] FileUpdate[]? Updates);
    sealed record FileUpdate([property: JsonPropertyName("old_file_id")] long Old, [property: JsonPropertyName("new_file_id")] long New);
}

/// <summary>Kopplar nxm-länkar till programmet för den aktuella Windows-användaren, och kan lämna tillbaka dem.</summary>
public sealed class NxmRegistrar(StateStore state, string exe)
{
    const string Root = @"Software\Classes\nxm";
    string Command => $"\"{exe}\" \"%1\"";

    public bool IsRegistered => OperatingSystem.IsWindows() && Read() == Command;

    public void Register()
    {
        if (IsRegistered) return;
        var previous = Read();
        // Står vår egen gamla sökväg där (exe:n flyttad sedan sist) är "tidigare ägare" vi själva — spara inget att återställa till.
        if (previous is not null && IsOwn(previous)) previous = null;
        state.Update(s => s.PreviousNxmCommand = previous);
        using var key = Registry.CurrentUser.CreateSubKey(Root);
        key.SetValue("", "URL:NXM Protocol");
        key.SetValue("URL Protocol", "");
        Write(Command);
    }

    public void Unregister()
    {
        // Rör inget om ett annat program har tagit över sedan dess.
        if (!IsRegistered) return;
        if (state.Current.PreviousNxmCommand is { } previous) Write(previous);
        else Registry.CurrentUser.DeleteSubKeyTree(Root, false);
        state.Update(s => s.PreviousNxmCommand = null);
    }

    static string? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Root + @"\shell\open\command");
        return key?.GetValue("") as string;
    }

    bool IsOwn(string command)
    {
        var token = command.Trim();
        var path = token.StartsWith('"') && token.IndexOf('"', 1) > 0 ? token[1..token.IndexOf('"', 1)] : token.Split(' ', 2)[0];
        return string.Equals(Path.GetFileName(path.Trim('"')), Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase);
    }

    static void Write(string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Root + @"\shell\open\command");
        key.SetValue("", command);
    }
}
