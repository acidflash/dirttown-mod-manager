using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ModManager.Core;

public enum LoaderKind { Missing, Known, Other }
public sealed record LoaderStatus(LoaderKind Kind, string? Version, string? Product);
public sealed record LoaderRelease(string Version, string Url, string Sha256, string PageUrl);
/// <summary>Varför laddaren inte bör tas bort ännu.</summary>
public sealed record LoaderRemoval(int EnabledMods, int ManagedCopies, bool NeedsGameRun)
{
    public bool IsClean => EnabledMods == 0 && ManagedCopies == 0 && !NeedsGameRun;
}

public sealed partial class LoaderService(GamePaths game, HttpClient http, IGameProcess process, StateStore state, string? profiles = null)
{
    public const long NexusModId = 87;
    public const string Product = "Dirt Town Mod Loader";
    const string LatestUrl = "https://api.github.com/repos/veilednet/DirtTownModLoader/releases/latest";
    const long MaxDownload = 64L << 20;
    /// <summary>Tak på den uppackade DLL:en. Komprimerad storlek säger inget om vad ZIP-bomben expanderar till.</summary>
    internal const long MaxDll = 128L << 20;

    /// <summary>Klienten saknar egen tidsgräns, eftersom den även strömmar stora filer.</summary>
    internal TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(30);

    readonly string _profiles = profiles ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dirt Town");
    string Backups => Path.Combine(state.Folder, "loader-backup");

    public LoaderStatus Status()
    {
        if (!File.Exists(game.LoaderDll)) return new(LoaderKind.Missing, null, null);
        try
        {
            var dll = File.ReadAllBytes(game.LoaderDll);
            var product = VersionString(dll, "ProductName");
            return new(product == Product ? LoaderKind.Known : LoaderKind.Other, VersionString(dll, "FileVersion"), product);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(LoaderKind.Other, null, null); }
    }

    public async Task<LoaderRelease> LatestAsync(CancellationToken cancel = default)
    {
        var release = await Downloads.WithinAsync(ReplyTimeout, t => http.GetFromJsonAsync<Release>(LatestUrl, t), cancel) ?? throw new UserException("err.loaderRelease");
        var asset = release.Assets?.FirstOrDefault(a => PlayerZip().IsMatch(a.Name)) ?? throw new UserException("err.loaderRelease");
        if (asset.Digest?.StartsWith("sha256:", StringComparison.Ordinal) != true) throw new UserException("err.loaderChecksum");
        return new LoaderRelease(release.Tag.TrimStart('v'), asset.Url, asset.Digest["sha256:".Length..], release.Page);
    }

    public async Task InstallAsync(LoaderRelease release, CancellationToken cancel = default)
    {
        process.EnsureStopped();
        using var zipData = new MemoryStream();
        await Downloads.CopyAsync(http, release.Url, zipData, MaxDownload, null, cancel);
        if (!Convert.ToHexStringLower(SHA256.HashData(zipData.GetBuffer().AsSpan(0, (int)zipData.Length))).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new UserException("err.loaderChecksum");

        zipData.Position = 0;
        using var zip = new ZipArchive(zipData);
        // Bara version.dll i arkivets rot räknas — en nästlad med samma filnamn är ett annat (fel) paket.
        var entries = zip.Entries.Where(e =>
        {
            var full = e.FullName.Replace('\\', '/');
            if (full.StartsWith("./", StringComparison.Ordinal)) full = full[2..];
            return full.Equals("version.dll", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        if (entries.Length != 1) throw new UserException("err.loaderRelease");
        using var dll = new MemoryStream();
        using (var content = entries[0].Open())
        {
            var buffer = new byte[81920];
            long total = 0;
            for (int n; (n = await content.ReadAsync(buffer, cancel)) > 0;)
            {
                if ((total += n) > MaxDll) throw new UserException("err.archiveTooBig");
                await dll.WriteAsync(buffer.AsMemory(0, n), cancel);
            }
        }
        var bytes = dll.ToArray();
        if (VersionString(bytes, "ProductName") != Product) throw new UserException("err.loaderRelease");

        process.EnsureStopped();
        var temp = game.LoaderDll + ".new";
        try
        {
            Durable.WriteAllBytes(temp, bytes);
            Backup();
            File.Move(temp, game.LoaderDll, true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        Directory.CreateDirectory(game.Mods);
    }

    public string? LatestBackup() => Directory.Exists(Backups) ? Directory.EnumerateFiles(Backups, "*.dll").Order(StringComparer.Ordinal).LastOrDefault() : null;

    public void Restore()
    {
        process.EnsureStopped();
        var source = LatestBackup() ?? throw new UserException("err.noBackup");
        var temp = game.LoaderDll + ".new";
        try
        {
            Durable.Copy(source, temp);
            Backup();
            File.Move(temp, game.LoaderDll, true);
            File.Delete(source);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public LoaderRemoval CheckRemoval(IReadOnlyList<InstalledMod> mods)
    {
        var copies = 0;
        try
        {
            if (Directory.Exists(_profiles))
                copies = Directory.EnumerateDirectories(_profiles).Select(p => Path.Combine(p, "mods")).Where(Directory.Exists)
                    .SelectMany(Directory.EnumerateDirectories).Count(d => File.Exists(Path.Combine(d, ".modloader")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { copies = 1; /* okänt räknas som smutsigt: varna hellre än lova rent */ }
        // Laddaren städar sina kopior vid spelstart. Loggen skrivs om varje gång, så dess tid visar när det senast hände.
        var needsRun = state.Current.LastModChange is { } changed && (!File.Exists(game.Log) || File.GetLastWriteTimeUtc(game.Log) < changed.UtcDateTime);
        return new LoaderRemoval(mods.Count(m => m.Enabled), copies, needsRun);
    }

    public void Uninstall()
    {
        process.EnsureStopped();
        Backup();
        File.Delete(game.LoaderDll);
    }

    void Backup()
    {
        if (!File.Exists(game.LoaderDll)) return;
        Directory.CreateDirectory(Backups);
        // Via tempfil + move: en krasch mitt i kopian ska aldrig lämna en trunkerad fil som "senaste backup".
        var stamp = $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}";
        var target = Path.Combine(Backups, stamp + ".dll");
        for (var i = 1; File.Exists(target); i++) target = Path.Combine(Backups, $"{stamp}-{i}.dll");
        var tmp = Durable.TempNextTo(target);
        Durable.Copy(game.LoaderDll, tmp);
        File.Move(tmp, target);
        // Behåll bara de fem senaste — backupar ska rädda, inte ackumuleras till full disk.
        foreach (var old in Directory.EnumerateFiles(Backups, "*.dll").Order(StringComparer.Ordinal).SkipLast(5))
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Läser ett värde ur DLL-filens versionsresurs (VS_VERSIONINFO): hittar resursen via dess wLength,
    /// kräver StringFileInfo i den och läser sedan String-posten. En sträng som bara råkar ligga någonstans
    /// i filen (overlay, debugdata) räcker inte längre — det är den man stoppar med struktur, inte substring.
    /// </summary>
    internal static string? VersionString(byte[] dll, string key)
    {
        var span = dll.AsSpan();
        var rootAt = span.IndexOf(Encoding.Unicode.GetBytes("VS_VERSION_INFO\0"));
        if (rootAt < 6) return null;
        var start = rootAt - 6;
        var total = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(dll.AsSpan(start));
        if (total < 6 || start + total > dll.Length) return null;
        var region = span.Slice(start, total);
        if (region.IndexOf(Encoding.Unicode.GetBytes("StringFileInfo\0")) < 0) return null;

        var keyBytes = Encoding.Unicode.GetBytes(key + "\0");
        var at = region.IndexOf(keyBytes);
        if (at < 6) return null;
        // String: wLength, wValueLength (antal tecken), wType, szKey, utfyllnad till 4, värde.
        var valueChars = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(dll.AsSpan(start + at - 6 + 2));
        var pos = start + at + keyBytes.Length;
        pos += (4 - (pos - start) % 4) % 4;
        var max = valueChars > 0 ? Math.Min((int)valueChars, 400) : 400;
        var end = pos;
        while (end + 1 < dll.Length && (end - pos) / 2 < max && (dll[end] | dll[end + 1]) != 0) end += 2;
        return end > pos ? Encoding.Unicode.GetString(dll, pos, end - pos) : "";
    }

    sealed record Release([property: JsonPropertyName("tag_name")] string Tag, [property: JsonPropertyName("html_url")] string Page, [property: JsonPropertyName("assets")] Asset[]? Assets);
    sealed record Asset([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("browser_download_url")] string Url, [property: JsonPropertyName("digest")] string? Digest);

    [GeneratedRegex(@"^DirtTownModLoader_\d+(\.\d+)*\.zip$")] private static partial Regex PlayerZip();
}

public static class Downloads
{
    /// <summary>En server som tystnar ger ett nätverksfel, inte ett avbrott, så att nästa spegel kan provas.</summary>
    internal static async Task<T> WithinAsync<T>(TimeSpan limit, Func<CancellationToken, Task<T>> action, CancellationToken cancel)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timer.CancelAfter(limit);
        try { return await action(timer.Token); }
        catch (OperationCanceledException e) when (!cancel.IsCancellationRequested) { throw new HttpRequestException("timeout", new TimeoutException(null, e)); }
    }

    /// <summary>
    /// Strömmar ner filen med manuella omdirigeringar: schemat (https) kontrolleras på BÅDE första URL:en
    /// och varje redirectmål, så en tillåten värd inte kan skicka oss vidare till en godtycklig http-server.
    /// Kräver en klient utan automatisk redirect. <paramref name="allowHost"/> kan dessutom kräva värd på varje hopp.
    /// Hela nedladdningen får ta hur lång tid som helst, men varje svar och läsning måste komma inom <paramref name="idle"/>.
    /// </summary>
    public static async Task CopyAsync(HttpClient http, string url, Stream target, long max, IProgress<double>? progress, CancellationToken cancel, Func<Uri, bool>? allowHost = null, TimeSpan? idle = null)
    {
        var limit = idle ?? TimeSpan.FromSeconds(30);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || allowHost?.Invoke(uri) == false)
            throw new UserException("err.download", "https");
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await WithinAsync(limit, t => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, t), cancel);
            if (response.StatusCode is System.Net.HttpStatusCode.MovedPermanently or System.Net.HttpStatusCode.Found
                or System.Net.HttpStatusCode.SeeOther or System.Net.HttpStatusCode.TemporaryRedirect or System.Net.HttpStatusCode.PermanentRedirect)
            {
                if (hop >= 5 || response.Headers.Location is null) throw new UserException("err.download", "redirect");
                uri = new Uri(uri, response.Headers.Location);
                if (uri.Scheme != Uri.UriSchemeHttps || allowHost?.Invoke(uri) == false) throw new UserException("err.download", "https");
                continue;
            }
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length > max) throw new UserException("err.archiveTooBig");
            await using var source = await response.Content.ReadAsStreamAsync(cancel);
            var buffer = new byte[81920];
            long total = 0;
            for (int n; (n = await WithinAsync(limit, t => source.ReadAsync(buffer, t).AsTask(), cancel)) > 0;)
            {
                if ((total += n) > max) throw new UserException("err.archiveTooBig");
                await target.WriteAsync(buffer.AsMemory(0, n), cancel);
                if (length > 0) progress?.Report((double)total / length.Value);
            }
            if (length is { } expected && expected != total) throw new UserException("err.download", $"{total}/{expected}");
            return;
        }
    }
}
