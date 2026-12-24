using System.Text.RegularExpressions;

namespace ModManager.Core;

public sealed record ImportItem(string Id, string StagedPath, ModContent Content, bool Replaces);

/// <summary>Uppackade moddar som väntar på användarens godkännande. Dispose städar bort dem.</summary>
public sealed class ImportPlan(string staging, IReadOnlyList<ImportItem> items) : IDisposable
{
    public string Staging { get; } = staging;
    public IReadOnlyList<ImportItem> Items { get; } = items;
    public bool HasPlugins => Items.Any(i => i.Content.Plugins.Count > 0);

    public void Dispose()
    {
        // Undanflyttade moddar som ännu inte är omhändertagna får aldrig raderas här.
        try { if (Directory.Exists(Staging) && !ReplacedMods.Any(Staging)) Directory.Delete(Staging, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* städas vid nästa start */ }
    }
}

public sealed partial class ArchiveImporter(GamePaths game, ModRepository repository, ExtractLimits? limits = null)
{
    public ImportPlan Prepare(string source, CancellationToken cancel = default)
    {
        var staging = Path.Combine(game.Staging, Guid.NewGuid().ToString("N"));
        var unpacked = Path.Combine(staging, "in");
        Directory.CreateDirectory(unpacked);
        try
        {
            SafeExtractor.Extract(source, unpacked, limits ?? new ExtractLimits(), cancel);
            var files = ModContent.FromFolder("", unpacked).Files;
            var roots = ModRoots.Find(files);
            if (roots.Count == 0)
                throw new UserException(files.Any(f => Path.GetFileName(f).Equals("version.dll", StringComparison.OrdinalIgnoreCase)) ? "err.isLoader" : "err.noMod", Path.GetFileName(source));

            var existing = repository.Scan().SelectMany(m => m.Contents).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<ImportItem>();
            foreach (var root in roots)
            {
                var id = root == "" ? IdFromFile(source) : Path.GetFileName(root.TrimEnd('/')).TrimStart('_', '.');
                if (SafeExtractor.SafePath(id) is null || !seen.Add(id)) throw new UserException("err.badId", root == "" ? Path.GetFileName(source) : root);
                var path = Path.Combine(unpacked, root.Replace('/', Path.DirectorySeparatorChar)).TrimEnd(Path.DirectorySeparatorChar);
                var content = ModContent.FromFolder(id, path);
                if (content.Kind == ModKind.Foreign) throw new UserException("err.foreign", id);
                if (content.Kind == ModKind.Native) (path, content) = Wrap(staging, id, path, content);
                items.Add(new ImportItem(id, path, content, existing.Contains(id)));
            }
            return new ImportPlan(staging, items);
        }
        catch
        {
            new ImportPlan(staging, []).Dispose();
            throw;
        }
    }

    /// <summary>
    /// En maskin i spelets eget format läses inte direkt från mods/. Laddarens docs/OFFICIAL_MODS.md beskriver
    /// ett tunt omslag med official/ inuti, så att laddaren lägger den rätt i varje spelarprofil.
    /// </summary>
    static (string, ModContent) Wrap(string staging, string id, string path, ModContent native)
    {
        var wrapper = Path.Combine(staging, "wrapped", id);
        Directory.CreateDirectory(Path.Combine(wrapper, "official"));
        // Workshop-märkta mappar får inte ligga i ett laddarpaket.
        foreach (var name in new[] { "workshop.toml", ".workshop.toml" }) File.Delete(Path.Combine(path, name));
        var toml = $"name = {ModManifest.Quote(native.Manifest.Name ?? id)}\n";
        if (native.Manifest.Version is { } v) toml += $"version = {ModManifest.Quote(v)}\n";
        File.WriteAllText(Path.Combine(wrapper, "mod.toml"), toml);
        Directory.Move(path, Path.Combine(wrapper, "official", id));
        return (wrapper, ModContent.FromFolder(id, wrapper));
    }

    /// <summary>Arkivets namn utan det Nexus lägger till, så att en ny version får samma ID som den gamla.</summary>
    internal static string IdFromFile(string source)
    {
        var name = Directory.Exists(source) ? Path.GetFileName(source.TrimEnd('/', '\\')) : Path.GetFileNameWithoutExtension(source);
        name = BrowserCopy().Replace(name, "");
        name = NexusSuffix().Replace(name, "");
        return name.Trim().TrimStart('_', '.').TrimEnd('.', ' ');
    }

    /// <summary>
    /// En fil som laddats ner från Nexus i webbläsaren heter "Namn-modd-version-tidsstämpel". Då vet vi vilken modd det är
    /// och kan hålla koll på uppdateringar även för den.
    /// </summary>
    public static ModOrigin OriginFromFile(string source)
    {
        var name = BrowserCopy().Replace(Path.GetFileNameWithoutExtension(source), "");
        var m = NexusSuffix().Match(name);
        return m.Success && long.TryParse(m.Value.Split('-')[1], out var mod)
            ? new ModOrigin("file", DateTimeOffset.UtcNow, mod, FileName: name)
            : new ModOrigin("file", DateTimeOffset.UtcNow);
    }

    [GeneratedRegex(@"\s*\(\d+\)$")] private static partial Regex BrowserCopy();
    [GeneratedRegex(@"-\d+(-[0-9A-Za-z]+)*-\d{9,}$")] private static partial Regex NexusSuffix();
}
