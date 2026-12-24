using System.IO.Compression;

namespace ModManager.Core;

/// <summary>En post i mods-mappen. En ZIP kan innehålla flera moddar men slås av och på som en enhet.</summary>
public sealed record InstalledMod(string Path, bool IsZip, bool Parked, IReadOnlyList<ModContent> Contents, string? ReadError = null)
{
    public string Id => Contents.Count > 0 ? Contents[0].Id : System.IO.Path.GetFileNameWithoutExtension(Path).TrimStart('_');
    public string Name => Contents.Count == 1 ? Contents[0].Manifest.Name ?? Id : Contents.Count == 0 ? Id : string.Join(", ", Contents.Select(c => c.Manifest.Name ?? c.Id));
    public string? Version => Contents.Count > 0 ? Contents[0].Manifest.Version : null;
    public bool Enabled => !Parked && Contents.Any(c => c.Manifest.Enabled);
}

public sealed class ModRepository(GamePaths game, IGameProcess process, IRecycler recycler, StateStore state)
{
    public IReadOnlyList<InstalledMod> Scan()
    {
        var result = new List<InstalledMod>();
        if (!Directory.Exists(game.Mods)) return result;
        foreach (var item in new DirectoryInfo(game.Mods).EnumerateFileSystemInfos())
        {
            if (item.Name.StartsWith('.')) continue;
            if (item is DirectoryInfo) ScanFolder(item.FullName, item.Name.StartsWith('_'), 3, true, result);
            else if (item.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)) result.Add(ReadZip(item.FullName));
        }
        return result.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static void ScanFolder(string path, bool parked, int depth, bool top, List<InstalledMod> result)
    {
        try
        {
            var name = System.IO.Path.GetFileName(path);
            var isMod = File.Exists(System.IO.Path.Combine(path, "mod.toml")) || (top &&
                (new[] { "override", "sites", "official" }.Any(d => Directory.Exists(System.IO.Path.Combine(path, d))) || Directory.EnumerateFiles(path).Any(ModRoots.IsPlugin)));
            if (isMod) { result.Add(new InstalledMod(path, false, parked, [ModContent.FromFolder(name.TrimStart('_'), path)])); return; }
            // Laddaren hittar även moddar som packats upp en eller ett par mappar för djupt.
            if (depth == 0) return;
            foreach (var sub in Directory.EnumerateDirectories(path))
            {
                var subName = System.IO.Path.GetFileName(sub);
                if (!subName.StartsWith('.') && !subName.Equals("official", StringComparison.OrdinalIgnoreCase))
                    ScanFolder(sub, parked || subName.StartsWith('_'), depth - 1, false, result);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            result.Add(new InstalledMod(path, false, parked, [], e.Message));
        }
    }

    static InstalledMod ReadZip(string path)
    {
        var parked = System.IO.Path.GetFileName(path).StartsWith('_');
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).Where(n => !n.EndsWith('/')).ToArray();
            var contents = ModRoots.Find(names).Select(root =>
            {
                // Samma namnregel som importern, så en nedladdad "Namn-1-2-…zip" eller "(1)"-kopia får samma ID som den installerade.
                var id = root == "" ? ArchiveImporter.IdFromFile(path) : root.TrimEnd('/').Split('/')[^1].TrimStart('_', '.');
                var files = names.Where(n => n.StartsWith(root, StringComparison.OrdinalIgnoreCase)).Select(n => n[root.Length..]).ToArray();
                // Läs manifestet nu, medan ZIP-filen är öppen.
                var toml = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(root + "mod.toml", StringComparison.OrdinalIgnoreCase));
                var text = toml is null ? "" : ReadSmall(toml);
                return new ModContent(id, files, _ => text);
            }).ToArray();
            return new InstalledMod(path, true, parked, contents);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new InstalledMod(path, true, parked, [], e.Message);
        }
    }

    static string ReadSmall(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        var buffer = new byte[1 << 20];
        var n = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, n);
    }

    public void SetEnabled(InstalledMod mod, bool enabled)
    {
        process.EnsureStopped();
        EnsureInside(mod.Path);
        var folder = System.IO.Path.GetDirectoryName(mod.Path)!;
        var name = System.IO.Path.GetFileName(mod.Path);
        if (enabled)
        {
            // En avstängd yttermapp stänger av allt under sig.
            if (!Same(folder, game.Mods) && System.IO.Path.GetRelativePath(game.Mods, folder).Split('/', '\\').Any(p => p.StartsWith('_')))
                throw new UserException("err.parentDisabled", mod.Name);
            if (mod.Contents.Count > 0 && !mod.Contents.Any(c => c.Manifest.Enabled))
            {
                if (mod.IsZip) throw new UserException("err.disabledInZip", mod.Name);
                var toml = System.IO.Path.Combine(mod.Path, "mod.toml");
                File.WriteAllText(toml, ModManifest.SetEnabled(File.ReadAllText(toml)));
            }
        }
        var wanted = enabled ? name.TrimStart('_') : name.StartsWith('_') ? name : "_" + name;
        if (wanted != name)
        {
            var target = System.IO.Path.Combine(folder, wanted);
            if (System.IO.Path.Exists(target)) throw new UserException("err.nameTaken", wanted);
            if (mod.IsZip) File.Move(mod.Path, target); else Directory.Move(mod.Path, target);
        }
        state.Update(s => s.LastModChange = DateTimeOffset.UtcNow);
    }

    public void Remove(InstalledMod mod, bool removeSettings)
    {
        process.EnsureStopped();
        EnsureInside(mod.Path);
        // Finns samma modd kvar i en annan kopia ska dess Nexus-spårning leva vidare.
        var others = Scan().Where(m => m.Path != mod.Path).SelectMany(m => m.Contents).Select(c => c.Id.ToLowerInvariant()).ToHashSet();
        recycler.Recycle(mod.Path);
        foreach (var id in mod.Contents.Select(c => c.Id))
        {
            var config = System.IO.Path.Combine(game.Configs, id + ".ini");
            if (removeSettings && File.Exists(config)) recycler.Recycle(config);
        }
        state.Update(s =>
        {
            foreach (var c in mod.Contents)
                if (!others.Contains(c.Id.ToLowerInvariant())) s.Origins.Remove(c.Id.ToLowerInvariant());
            s.LastModChange = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>Lägger in alla moddar i planen, eller ingen. Gamla versioner hamnar i Papperskorgen.</summary>
    public void Commit(ImportPlan plan, ModOrigin origin)
    {
        process.EnsureStopped();
        // Försvar i djupet: planen kan komma från annat håll än Prepare, så validera allt innan något flyttas.
        var stagingRoot = System.IO.Path.GetFullPath(game.Staging) + System.IO.Path.DirectorySeparatorChar;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Items)
        {
            if (SafeExtractor.SafePath(item.Id) is null || item.Id.Contains('/') || item.Id.Contains('\\') || !ids.Add(item.Id))
                throw new UserException("err.badId", item.Id);
            if (!System.IO.Path.GetFullPath(item.StagedPath).StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase))
                throw new UserException("err.badId", item.Id);
        }
        var backup = new ReplacedMods(plan.Staging);
        var undo = new Stack<Action>();
        try
        {
            var installed = Scan();
            foreach (var item in plan.Items)
            {
                process.EnsureStopped();
                // En ZIP med flera moddar lämnas kvar. Laddaren väljer mappen före ZIP-filen.
                var old = installed.Where(m => m.Contents.Count == 1 && m.Contents[0].Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
                var parked = old.Length > 0 && old.All(m => !m.Enabled);
                foreach (var m in old)
                {
                    var entry = backup.Take(m.Path, item.Id);
                    undo.Push(() => backup.PutBack(entry));
                }
                process.EnsureStopped();
                var target = System.IO.Path.Combine(game.Mods, (parked ? "_" : "") + item.Id);
                if (System.IO.Path.Exists(target)) throw new UserException("err.nameTaken", item.Id);
                Directory.Move(item.StagedPath, target);
                // Punkten där itemet räknas som installerat. Ångras flytten ska markören bort igen,
                // annars tror nästa starts städning att gamla versionen ska kastas trots att nya är borta.
                backup.MarkDone(item.Id);
                undo.Push(() => { Directory.Move(target, item.StagedPath); backup.UnmarkDone(item.Id); });
            }
            backup.MarkCommitted();
            state.Update(s =>
            {
                foreach (var item in plan.Items) s.Origins[item.Id.ToLowerInvariant()] = origin;
                s.LastModChange = DateTimeOffset.UtcNow;
            });
        }
        catch
        {
            backup.UnmarkCommitted();
            // Ett steg som misslyckas får inte stoppa de andra. Det som inte gick tillbaka ligger kvar till nästa start.
            while (undo.TryPop(out var step))
                try { step(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        // Installationen är klar. Går det inte att slänga de gamla nu görs det vid nästa start.
        backup.Settle(recycler);
    }

    public ModOrigin? OriginOf(InstalledMod mod) => state.Current.Origins.GetValueOrDefault(mod.Id.ToLowerInvariant());

    /// <summary>Städar efter en avbruten installation: lägger tillbaka det som hann flyttas undan.</summary>
    public void CleanStaging()
    {
        process.EnsureStopped();
        if (!Directory.Exists(game.Staging)) return;
        foreach (var dir in Directory.EnumerateDirectories(game.Staging))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            new ReplacedMods(dir).Settle(recycler);
            new ImportPlan(dir, []).Dispose();
        }
    }

    static bool Same(string a, string b) => System.IO.Path.GetFullPath(a).Equals(System.IO.Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    void EnsureInside(string path)
    {
        var root = System.IO.Path.GetFullPath(game.Mods) + System.IO.Path.DirectorySeparatorChar;
        if (!System.IO.Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !System.IO.Path.Exists(path)) throw new UserException("err.modGone");
    }
}

/// <summary>
/// Moddar som flyttats undan under en installation. Varje modd får en egen mapp med en fil som säger var den låg,
/// skriven före flytten, så att inget går förlorat även om programmet dör mitt i.
/// </summary>
sealed class ReplacedMods(string staging)
{
    readonly string _root = Folder(staging);
    string Committed => Path.Combine(staging, "committed");
    string DoneFolder => Path.Combine(staging, "done");

    static string Folder(string staging) => Path.Combine(staging, "old");
    public static bool Any(string staging) => Directory.Exists(Folder(staging)) && Directory.EnumerateFileSystemEntries(Folder(staging)).Any();

    public string Take(string path, string? itemId = null)
    {
        var entry = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(entry);
        Durable.WriteAllText(Path.Combine(entry, "origin"), path);
        if (itemId is not null) Durable.WriteAllText(Path.Combine(entry, "item"), itemId);
        try { Move(path, Saved(entry, path)); }
        catch { Directory.Delete(entry, true); throw; }
        return entry;
    }

    public void PutBack(string entry)
    {
        var origin = File.ReadAllText(Path.Combine(entry, "origin"));
        Move(Saved(entry, origin), origin);
        Directory.Delete(entry, true);
    }

    public void MarkCommitted() => Durable.WriteAllText(Committed, "");

    // Bara den globala markören: done-markörerna per item plockas bort av undo-stegen allt eftersom de lyckas,
    // så ett misslyckat undo lämnar sanningsenlig markör kvar för nästa starts städning.
    public void UnmarkCommitted() { try { File.Delete(Committed); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    /// <summary>Säger att just det här itemet är inflyttat, även om ett senare item i samma plan aldrig hann.</summary>
    public void MarkDone(string itemId)
    {
        Directory.CreateDirectory(DoneFolder);
        Durable.WriteAllText(Path.Combine(DoneFolder, itemId), "");
    }

    public void UnmarkDone(string itemId)
    {
        try { File.Delete(Path.Combine(DoneFolder, itemId)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    bool IsDone(string entry)
    {
        // Globalt "committed" (äldre/slutgiltig väg) gäller allt; annars per item.
        if (File.Exists(Committed)) return true;
        var note = Path.Combine(entry, "item");
        if (!File.Exists(note)) return false;
        var item = File.ReadAllText(note).Trim();
        return item.Length > 0 && !item.Contains('/') && !item.Contains('\\') && File.Exists(Path.Combine(DoneFolder, item));
    }

    /// <summary>Klar installation: gamla versioner till Papperskorgen. Avbruten: tillbaka dit de låg, om platsen är ledig.</summary>
    public void Settle(IRecycler recycler)
    {
        if (!Directory.Exists(_root)) return;
        foreach (var entry in Directory.EnumerateDirectories(_root).ToArray())
        {
            try
            {
                var note = Path.Combine(entry, "origin");
                var origin = File.Exists(note) ? File.ReadAllText(note) : "";
                var saved = origin == "" ? "" : Saved(entry, origin);
                if (!Path.Exists(saved))
                {
                    // Utan läsbar anteckning vet vi inte var modden hör hemma. Behåll den hellre än att radera.
                    if (!Directory.Exists(Path.Combine(entry, "mod")) || !Directory.EnumerateFileSystemEntries(Path.Combine(entry, "mod")).Any()) Directory.Delete(entry, true);
                    continue;
                }
                if (IsDone(entry))
                {
                    // Itemet hann installeras (eller allt hann): gamla versionen ska bort, oavsett vem som nu bor på origin.
                    recycler.Recycle(saved);
                    Directory.Delete(entry, true);
                }
                else if (!Path.Exists(origin)) PutBack(entry);
                // Annars är origin upptagen av något vi inte vet vad det är (nytt item för samma modd, eller en främmande fil).
                // Behåll backupen till nästa start i stället för att gissa — den enda vägen som aldrig tappar data tyst.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UserException) { /* ligger kvar till nästa start */ }
        }
    }

    static string Saved(string entry, string origin) => Path.Combine(entry, "mod", Path.GetFileName(origin));

    static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
    }
}
