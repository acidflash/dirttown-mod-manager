namespace ModManager.Core;

public enum Severity { Info, Warning, Error }

/// <summary>Key och Args översätts i gränssnittet. Mod är postens sökväg.</summary>
public sealed record Issue(string Mod, Severity Severity, string Key, params object[] Args);

public static class ModAnalyzer
{
    public static IReadOnlyList<Issue> Analyze(IReadOnlyList<InstalledMod> mods, string? gameId, string? loaderVersion)
    {
        var issues = new List<Issue>();
        var active = new Dictionary<string, (InstalledMod Mod, ModContent Content)>();

        // Mappar går före ZIP-filer med samma ID, som i laddaren.
        foreach (var mod in mods.OrderBy(m => m.IsZip).ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (mod.ReadError is { } error) { issues.Add(new Issue(mod.Path, Severity.Error, "issue.unreadable", error)); continue; }
            if (mod.Contents.Count == 0) { issues.Add(new Issue(mod.Path, Severity.Error, "issue.empty")); continue; }
            foreach (var content in mod.Contents)
            {
                if (content.Plugins.Count > 0) issues.Add(new Issue(mod.Path, Severity.Info, "issue.plugin"));
                if (mod.Parked || !content.Manifest.Enabled) continue;
                if (active.ContainsKey(content.Id.ToLowerInvariant())) { issues.Add(new Issue(mod.Path, Severity.Warning, "issue.duplicate", content.Id)); continue; }
                var own = Check(content, gameId, loaderVersion).ToArray();
                issues.AddRange(own.Select(i => new Issue(mod.Path, i.Severity, i.Key, i.Args)));
                if (own.All(i => i.Severity != Severity.Error)) active[content.Id.ToLowerInvariant()] = (mod, content);
            }
        }

        var order = LoadOrder(active, mods, issues);
        var owners = new Dictionary<string, (InstalledMod Mod, ModContent Content)>();
        var clashes = new Dictionary<(string Loser, string Winner), int>();
        foreach (var entry in order)
            foreach (var file in entry.Content.Overrides())
            {
                if (owners.TryGetValue(file, out var other))
                    clashes[(other.Content.Id, entry.Content.Id)] = clashes.GetValueOrDefault((other.Content.Id, entry.Content.Id)) + 1;
                owners[file] = entry;
            }
        foreach (var ((loser, winner), count) in clashes)
            issues.Add(new Issue(active[loser.ToLowerInvariant()].Mod.Path, Severity.Warning, "issue.conflict", count, winner));
        return issues;
    }

    static IEnumerable<Issue> Check(ModContent c, string? gameId, string? loaderVersion)
    {
        if (c.Kind == ModKind.Foreign) { yield return new Issue("", Severity.Error, "issue.foreign"); yield break; }
        if (c.Kind == ModKind.Native) { yield return new Issue("", Severity.Error, "issue.native"); yield break; }
        // Laddaren läser bara enabled i ett maskinpaket. Övriga nycklar gäller inte där.
        if (c.Kind == ModKind.Machine) yield break;
        var m = c.Manifest;
        if (m.Error is { } error) yield return new Issue("", Severity.Error, "issue.badToml", error);
        if (m.MinLoader is { } min && loaderVersion is not null && Versions.Parse(min) > Versions.Parse(loaderVersion))
            yield return new Issue("", Severity.Error, "issue.needsLoader", min);
        if (gameId is not null && m.Games.Count > 0 && !m.Games.Any(g => g == "any" || (g.Length >= 7 && gameId.StartsWith(g, StringComparison.Ordinal))))
            yield return new Issue("", Severity.Error, "issue.wrongGame", string.Join(", ", m.Games), gameId);
        foreach (var file in c.MissingNeeds()) yield return new Issue("", Severity.Error, "issue.missingFile", file);
    }

    /// <summary>Samma stabila ordning som laddaren: ID-ordning, men den som kräver något väntar på det.</summary>
    static List<(InstalledMod Mod, ModContent Content)> LoadOrder(
        Dictionary<string, (InstalledMod Mod, ModContent Content)> active, IReadOnlyList<InstalledMod> mods, List<Issue> issues)
    {
        var order = new List<(InstalledMod, ModContent)>();
        // Maskinpaket hanteras av spelet och räknas inte som beroende i laddaren.
        var pending = active.Where(p => p.Value.Content.Kind == ModKind.Files).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        var ready = new HashSet<string>();
        for (var before = -1; before != pending.Count;)
        {
            before = pending.Count;
            for (var i = 0; i < pending.Count;)
            {
                if (!pending[i].Value.Content.Manifest.Requires.All(ready.Contains)) { i++; continue; }
                ready.Add(pending[i].Key);
                order.Add(pending[i].Value);
                pending.RemoveAt(i);
            }
        }
        foreach (var (_, (mod, content)) in pending)
            foreach (var need in content.Manifest.Requires.Where(r => !ready.Contains(r)))
            {
                var there = mods.Any(m => m.Contents.Any(c => c.Id.Equals(need, StringComparison.OrdinalIgnoreCase)));
                issues.Add(new Issue(mod.Path, Severity.Error, there ? "issue.dependencyInactive" : "issue.dependencyMissing", need));
            }
        return order;
    }
}
