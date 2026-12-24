using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ModManager.Core;

public sealed record GameBuild(string? Id, string? Version, string? SteamBranch, string? SteamBuild);

public static partial class GameLocator
{
    public const string AppId = "5275590";

    public static IEnumerable<string> SteamRoots()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string user) yield return user;
        if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) is string machine) yield return machine;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
    }

    public static GamePaths? Find(IEnumerable<string> steamRoots)
    {
        foreach (var library in steamRoots.Where(Directory.Exists).SelectMany(Libraries).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var steamApps = Path.Combine(library, "steamapps");
            var manifest = Path.Combine(steamApps, $"appmanifest_{AppId}.acf");
            if (TryRead(manifest) is not { } text || Value(text, "installdir") is not { } dir) continue;
            if (dir != Path.GetFileName(dir) || dir is "" or "." or "..") continue;
            var game = new GamePaths(Path.Combine(steamApps, "common", dir));
            if (game.IsValid) return game;
        }
        return null;
    }

    static IEnumerable<string> Libraries(string steam)
    {
        yield return steam;
        if (TryRead(Path.Combine(steam, "steamapps", "libraryfolders.vdf")) is not { } text) yield break;
        foreach (Match m in LibraryPath().Matches(text)) yield return m.Groups[1].Value.Replace(@"\\", @"\");
    }

    /// <summary>
    /// Läser spelets bygg-ID ur dirttown.exe på samma sätt som laddaren: det 12-siffriga hextal som
    /// förekommer oftast i skrivskyddade data, med versionsnumret intill.
    /// </summary>
    public static GameBuild ReadBuild(GamePaths game)
    {
        string? id = null, version = null;
        try { (id, version) = ScanExe(File.ReadAllBytes(game.Exe)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException) { }

        string? branch = null, build = null;
        var steamApps = Path.GetDirectoryName(Path.GetDirectoryName(game.Root));
        if (steamApps is not null && TryRead(Path.Combine(steamApps, $"appmanifest_{AppId}.acf")) is { } acf)
        {
            build = Value(acf, "buildid");
            branch = Value(acf, "BetaKey") is { Length: > 0 } b ? b : "public";
        }
        return new GameBuild(id, version, branch, build);
    }

    internal static (string? Id, string? Version) ScanExe(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image));
        var seen = new Dictionary<string, int>();
        var beside = new Dictionary<string, string>();
        foreach (var section in pe.PEHeaders.SectionHeaders)
        {
            var c = section.SectionCharacteristics;
            if ((c & (SectionCharacteristics.MemExecute | SectionCharacteristics.MemWrite)) != 0 ||
                (c & SectionCharacteristics.ContainsInitializedData) == 0) continue;
            var start = section.PointerToRawData;
            var length = Math.Min(Math.Min(section.VirtualSize, section.SizeOfRawData), image.Length - start);
            if (start < 0 || length < 15) continue;
            var s = image.AsSpan(start, length);
            for (var j = 1; j + 13 < s.Length; j++)
            {
                if (s[j - 1] != 0 || s[j + 12] != 0 || !IsHex(s.Slice(j, 12))) continue;
                var id = Encoding.ASCII.GetString(s.Slice(j, 12));
                seen[id] = seen.GetValueOrDefault(id) + 1;
                var after = s[(j + 13)..];
                var end = after[..Math.Min(16, after.Length)].IndexOf((byte)0);
                if (end > 0 && Dotted().IsMatch(Encoding.ASCII.GetString(after[..end]))) beside[id] = Encoding.ASCII.GetString(after[..end]);
                var before = s[..(j - 1)];
                var from = before.LastIndexOf((byte)0) + 1;
                if (before.Length - from is > 0 and < 16 && Dotted().IsMatch(Encoding.ASCII.GetString(before[from..])))
                    beside.TryAdd(id, Encoding.ASCII.GetString(before[from..]));
            }
        }
        // Ett ID som bara syns en gång är för osäkert, precis som i laddaren.
        var best = seen.Where(p => p.Value > 1).OrderByDescending(p => p.Value).ThenByDescending(p => beside.ContainsKey(p.Key))
            .Select(p => p.Key).FirstOrDefault();
        return (best, best is null ? null : beside.GetValueOrDefault(best));
    }

    static bool IsHex(ReadOnlySpan<byte> s)
    {
        foreach (var b in s) if (b is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')) return false;
        return true;
    }

    static string? TryRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static string? Value(string text, string key) =>
        Regex.Match(text, $"\"{key}\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value : null;

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)] private static partial Regex LibraryPath();
    [GeneratedRegex(@"^\d+(\.\d+)+$")] private static partial Regex Dotted();
}
