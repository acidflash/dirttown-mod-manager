namespace ModManager.Core;

public enum ModKind { Files, Machine, Native, Foreign }

/// <summary>Innehållet i en modd, oavsett om det ligger i en mapp eller i en ZIP. Sökvägar är relativa med '/'.</summary>
public sealed class ModContent(string id, IReadOnlyList<string> files, Func<string, string> readText)
{
    static readonly string[] Reserved = ["docs/", "sites/", "loader/", "official/"];
    ModManifest? _manifest;

    public string Id { get; } = id;
    public IReadOnlyList<string> Files { get; } = files;
    public bool HasManifest => Has("mod.toml");
    public ModManifest Manifest => _manifest ??= HasManifest ? ModManifest.Parse(readText("mod.toml")) : new ModManifest();

    bool Has(string file) => Files.Contains(file, StringComparer.OrdinalIgnoreCase);
    bool HasFolder(string folder) => Files.Any(f => f.StartsWith(folder, StringComparison.OrdinalIgnoreCase));

    public ModKind Kind =>
        HasFolder("official/") ? ModKind.Machine
        : HasManifest && Manifest.NativeFormat is not null ? ModKind.Native
        : Has("mod.dtenc") || (Has("mod.json") && !HasManifest && !HasFolder("override/")) ? ModKind.Foreign
        : ModKind.Files;

    /// <summary>DLL-filer som laddaren kör. I ett maskinpaket ignoreras de.</summary>
    public IReadOnlyList<string> Plugins => Kind == ModKind.Machine ? [] : Files.Where(f => !f.Contains('/') && ModRoots.IsPlugin(f)).ToArray();

    /// <summary>De spelfiler modden ersätter, med laddarens undantag.</summary>
    public IEnumerable<string> Overrides()
    {
        if (Kind != ModKind.Files) return [];
        if (HasFolder("override/"))
            return Files.Where(f => f.StartsWith("override/", StringComparison.OrdinalIgnoreCase)).Select(f => f["override/".Length..].ToLowerInvariant());
        if (!HasManifest) return [];
        return Files.Select(f => f.ToLowerInvariant()).Where(f =>
            !Reserved.Any(f.StartsWith) &&
            (f.Contains('/') || !(f is "mod.toml" or "readme.txt" or "readme.md" || f.EndsWith(".dll") || f.EndsWith(".zip"))));
    }

    public IEnumerable<string> MissingNeeds()
    {
        var prefix = HasFolder("override/") ? "override/" : "";
        return Manifest.Needs.Where(n => !Has(prefix + n.Replace('\\', '/')));
    }

    public static ModContent FromFolder(string id, string path)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var files = Directory.EnumerateFiles(path, "*", options).Select(f => Path.GetRelativePath(path, f).Replace('\\', '/')).ToArray();
        return new ModContent(id, files, rel => File.ReadAllText(Path.Combine(path, files.First(f => f.Equals(rel, StringComparison.OrdinalIgnoreCase)))));
    }
}

public static class ModRoots
{
    static readonly string[] Markers = ["override/", "sites/", "official/"];

    public static bool IsPlugin(string file) =>
        file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(file).Equals("version.dll", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Vilka mappar som är moddar: de yttersta som har mod.toml, override/, sites/, official/ eller en DLL.
    /// Samma regel som laddarens Roots() i mod_dirs.cpp. "" är själva arkivet, övriga slutar med '/'.
    /// </summary>
    public static IReadOnlyList<string> Find(IEnumerable<string> files)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            var slash = path.LastIndexOf('/');
            var file = path[(slash + 1)..];
            if (file.Equals("mod.toml", StringComparison.OrdinalIgnoreCase) || IsPlugin(file)) found.Add(path[..(slash + 1)]);
            foreach (var marker in Markers)
                for (var at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase); at >= 0; at = path.IndexOf(marker, at + 1, StringComparison.OrdinalIgnoreCase))
                    if (at == 0 || path[at - 1] == '/') { found.Add(path[..at]); break; }
        }
        return found.Where(r => !found.Any(o => o.Length < r.Length && r.StartsWith(o, StringComparison.OrdinalIgnoreCase)))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
