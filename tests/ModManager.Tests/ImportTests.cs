using System.IO.Compression;
using ModManager.Core;
using Xunit;

namespace ModManager.Tests;

public class ImportTests
{
    static string Err(Action a) => Assert.Throws<UserException>(a).Key;

    [Fact] public void ModsFolderLayout()
    {
        using var s = new Sandbox();
        s.Install(s.Zip("x.zip", ("mods/truck/mod.toml", "name='T'"), ("mods/truck/ui/a.jpg", "a"), ("README.txt", "r"), ("version.dll", "x")));
        Assert.True(s.HasMod("truck/ui/a.jpg"));
        Assert.False(File.Exists(s.Game.LoaderDll)); // en medföljande laddare installeras aldrig i smyg
    }

    [Theory]
    [InlineData("My Truck.zip", "My Truck")]
    [InlineData("Dirt Town Mod Loader-87-4-1-2-1797984112.zip", "Dirt Town Mod Loader")]
    [InlineData("truck (1).zip", "truck")]
    [InlineData("truck-2.zip", "truck-2")]
    [InlineData("_truck.zip", "truck")]
    public void RootManifestUsesArchiveName(string file, string id)
    {
        using var s = new Sandbox();
        s.Install(s.Zip(file, ("mod.toml", ""), ("ui/a.jpg", "a")));
        Assert.True(s.HasMod(id + "/ui/a.jpg"));
    }

    [Fact] public void ExtraOuterFolderAndSeveralMods()
    {
        using var s = new Sandbox();
        s.Install(s.Zip("pack.zip", ("Outer/a/mod.toml", ""), ("Outer/b/override/x.toml", "1"), ("Outer/readme.md", "")));
        Assert.True(s.HasMod("a/mod.toml"));
        Assert.True(s.HasMod("b/override/x.toml"));
        Assert.False(s.HasMod("Outer"));
    }

    [Fact] public void FolderSource()
    {
        using var s = new Sandbox();
        var dir = Path.Combine(s.Dir, "src", "m");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mod.toml"), "");
        s.Install(dir);
        Assert.True(s.HasMod("m/mod.toml"));
    }

    [Fact] public void FolderWithLinkIsRejected()
    {
        using var s = new Sandbox();
        var dir = Path.Combine(s.Dir, "src");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mod.toml"), "");
        var link = File.CreateSymbolicLink(Path.Combine(dir, "l"), s.Game.Exe);
        link.Refresh();
        Assert.SkipUnless(link.Exists && link.Attributes.HasFlag(FileAttributes.ReparsePoint), "Miljön kan inte skapa symlänkar (Wine)");
        Assert.Equal("err.archiveUnsafe", Err(() => s.Install(dir)));
    }

    [Fact] public void NativeMachineIsWrapped()
    {
        using var s = new Sandbox();
        s.Install(s.Zip("d.zip", ("dozer/mod.toml", "format = 2\nname = \"Big \\\"D\\\"\"\n[[body]]\nx=1"), ("dozer/m.mesh", "m"), ("dozer/workshop.toml", "id=1")));
        Assert.True(s.HasMod("dozer/official/dozer/m.mesh"));
        Assert.False(s.HasMod("dozer/official/dozer/workshop.toml"));
        var mod = Assert.Single(s.Mods.Scan());
        Assert.Equal("Big \"D\"", mod.Name);
        Assert.Equal(ModKind.Machine, mod.Contents[0].Kind);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("m/../../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("/abs.txt")]
    [InlineData("C:/abs.txt")]
    [InlineData("m/file.txt:stream")]
    [InlineData("m/NUL.txt")]
    [InlineData("m/dot.")]
    [InlineData("M/MOD.toml")] // samma fil två gånger på Windows
    public void UnsafePathsAreRejectedAndCleanedUp(string evil)
    {
        using var s = new Sandbox();
        var zip = s.Zip("e.zip", ("m/mod.toml", ""), (evil, "x"));
        Assert.Equal("err.archiveUnsafe", Err(() => s.Install(zip)));
        Assert.Empty(s.Mods.Scan());
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.Game.Staging));
    }

    [Fact] public void SymlinkInZipIsRejected()
    {
        using var s = new Sandbox();
        var path = Path.Combine(s.Dir, "l.zip");
        using (var z = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            z.CreateEntry("m/mod.toml");
            var e = z.CreateEntry("m/link");
            e.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var w = new StreamWriter(e.Open());
            w.Write("/etc/passwd");
        }
        Assert.Equal("err.archiveUnsafe", Err(() => s.Install(path)));
    }

    [Fact] public void LimitsApplyToRealSize()
    {
        using var s = new Sandbox(new ExtractLimits(3, 1000));
        Assert.Equal("err.archiveTooBig", Err(() => s.Install(s.Zip("big.zip", ("m/mod.toml", ""), ("m/a", new string('a', 5000))))));
        Assert.Equal("err.archiveTooBig", Err(() => s.Install(s.Zip("many.zip", ("m/mod.toml", ""), ("m/a", ""), ("m/b", ""), ("m/c", "")))));
    }

    [Fact] public void UnusableArchivesExplainWhy()
    {
        using var s = new Sandbox();
        Assert.Equal("err.isLoader", Err(() => s.Install(s.Zip("l.zip", ("version.dll", "x")))));
        Assert.Equal("err.noMod", Err(() => s.Install(s.Zip("n.zip", ("a.txt", "x")))));
        Assert.Equal("err.foreign", Err(() => s.Install(s.Zip("f.zip", ("m/mod.json", "{}"), ("m/p.dll", "x")))));
        var broken = Path.Combine(s.Dir, "b.zip");
        File.WriteAllText(broken, "inte en zip");
        Assert.Equal("err.archiveBroken", Err(() => s.Install(broken)));
        var text = Path.Combine(s.Dir, "b.txt");
        File.WriteAllText(text, "");
        Assert.Equal("err.archiveType", Err(() => s.Install(text)));
    }

    [Theory]
    [InlineData("sample.7z")]
    [InlineData("solid.7z")]
    public void SevenZip(string file)
    {
        using var s = new Sandbox();
        s.Install(Path.Combine(AppContext.BaseDirectory, "data", file));
        Assert.Equal("innehåll", File.ReadAllText(Path.Combine(s.Game.Mods, "truck", "ui", "a.txt")).Trim());
        Assert.Equal("Sju zip", Assert.Single(s.Mods.Scan()).Name);
    }

    [Fact] public void UpdateReplacesKeepsDisabledAndRecyclesOld()
    {
        using var s = new Sandbox();
        s.Mod("_truck", ("mod.toml", "version='1'"), ("gammal.txt", ""));
        using (var plan = s.Importer.Prepare(s.Zip("t.zip", ("truck/mod.toml", "version='2'"))))
        {
            Assert.True(plan.Items[0].Replaces);
            s.Mods.Commit(plan, new ModOrigin("file", DateTimeOffset.UtcNow));
        }
        var mod = Assert.Single(s.Mods.Scan());
        Assert.Equal("2", mod.Version);
        Assert.False(mod.Enabled);
        Assert.False(s.HasMod("_truck/gammal.txt"));
        Assert.Single(s.Bin.Names);
    }

    [Fact] public void FailedCommitRestoresEverything()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", "version='1'"));
        File.WriteAllText(Path.Combine(s.Game.Mods, "b"), "en fil i vägen");
        var zip = s.Zip("p.zip", ("a/mod.toml", "version='2'"), ("b/mod.toml", ""));
        Assert.Equal("err.nameTaken", Err(() => s.Install(zip)));
        Assert.Equal("1", Assert.Single(s.Mods.Scan()).Version);
        Assert.Empty(s.Bin.Names);
        Assert.Empty(s.State.Current.Origins);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void CrashDuringInstallIsRepairedAtNextStart(bool committed)
    {
        using var s = new Sandbox();
        s.Mod("truck", ("mod.toml", "version='1'"));
        var staging = Path.Combine(s.Game.Staging, "x");
        var backup = new ReplacedMods(staging);
        backup.Take(Path.Combine(s.Game.Mods, "truck"));
        if (committed) backup.MarkCommitted();
        new ImportPlan(staging, []).Dispose(); // får inte radera det undanflyttade
        Assert.False(s.HasMod("truck"));
        s.Mods.CleanStaging();
        Assert.Equal(!committed, s.HasMod("truck/mod.toml"));
        Assert.Equal(committed ? ["truck"] : [], s.Bin.Names);
        Assert.Empty(Directory.EnumerateDirectories(s.Game.Staging));
    }

    [Fact] public void CrashMidMultiModInstallKeepsFinishedItemDecision()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", "version='1'"));
        s.Mod("b", ("mod.toml", "version='1'"));
        var plan = s.Importer.Prepare(s.Zip("p.zip", ("a/mod.toml", "version='2'"), ("b/mod.toml", "version='2'")));
        var backup = new ReplacedMods(plan.Staging);
        backup.Take(Path.Combine(s.Game.Mods, "a"), "a");
        Directory.Move(plan.Items.Single(i => i.Id == "a").StagedPath, Path.Combine(s.Game.Mods, "a"));
        backup.MarkDone("a");
        backup.Take(Path.Combine(s.Game.Mods, "b"), "b");
        // "Krasch": b hann aldrig flyttas in, ingen global committed-markör sattes.
        s.Mods.CleanStaging();
        var mods = s.Mods.Scan();
        Assert.Equal("2", mods.Single(m => m.Id == "a").Version);
        Assert.Equal("1", mods.Single(m => m.Id == "b").Version);
        Assert.Contains("a", s.Bin.Names);
        Assert.Empty(Directory.EnumerateDirectories(s.Game.Staging));
    }

    [Fact] public void BackupKeptWhenOriginTakenByStranger()
    {
        using var s = new Sandbox();
        s.Mod("truck", ("mod.toml", "version='1'"));
        var backup = new ReplacedMods(Path.Combine(s.Game.Staging, "x"));
        var entry = backup.Take(Path.Combine(s.Game.Mods, "truck"), "truck");
        File.WriteAllText(Path.Combine(s.Game.Mods, "truck"), "främmande fil");
        s.Mods.CleanStaging();
        // Ingen done-markör och origin upptagen: gissa inte, behåll backupen.
        Assert.True(File.Exists(Path.Combine(entry, "mod", "truck", "mod.toml")));
        Assert.Equal("främmande fil", File.ReadAllText(Path.Combine(s.Game.Mods, "truck")));
        Assert.Empty(s.Bin.Names);
    }

    /// <summary>Går filen inte att skriva är det disken som är problemet, inte arkivet.</summary>
    [Fact] public void WriteFailureIsNotCalledABrokenArchive()
    {
        using var s = new Sandbox();
        var zip = s.Zip("a.zip", ("a", "x"), ("a/b", "x"));
        Assert.ThrowsAny<IOException>(() => SafeExtractor.Extract(zip, Path.Combine(s.Dir, "ut"), new ExtractLimits()));
    }

    [Fact] public void DirectoryEntryBombIsStopped()
    {
        using var s = new Sandbox(new ExtractLimits(3, 1000));
        var path = Path.Combine(s.Dir, "dirs.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("m/mod.toml").Open())) w.Write("");
            for (var i = 0; i < 20; i++) zip.CreateEntry($"m/d{i}/");
        }
        Assert.Equal("err.archiveTooBig", Err(() => s.Install(path)));
    }

    [Fact] public void RecycleFailureKeepsInstallAndOldVersion()
    {
        using var s = new Sandbox();
        s.Mod("truck", ("mod.toml", "version='1'"));
        var mods = new ModRepository(s.Game, s.Process, new BrokenRecycler(), s.State);
        using (var plan = s.Importer.Prepare(s.Zip("t.zip", ("truck/mod.toml", "version='2'")))) mods.Commit(plan, new ModOrigin("file", DateTimeOffset.UtcNow));
        Assert.Equal("2", Assert.Single(s.Mods.Scan()).Version);
        s.Mods.CleanStaging();
        Assert.Equal(["truck"], s.Bin.Names);
    }

    [Fact] public void BackupWithoutNoteIsKept()
    {
        using var s = new Sandbox();
        s.Mod("truck", ("mod.toml", ""));
        var backup = new ReplacedMods(Path.Combine(s.Game.Staging, "x"));
        var entry = backup.Take(Path.Combine(s.Game.Mods, "truck"));
        File.WriteAllText(Path.Combine(entry, "origin"), "");
        s.Mods.CleanStaging();
        Assert.True(File.Exists(Path.Combine(entry, "mod", "truck", "mod.toml")));
    }

    sealed class BrokenRecycler : IRecycler { public void Recycle(string path) => throw new UserException("err.recycle", path, 1); }

    [Fact] public void UpdateKeepsManifestDisabledModOff()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", "enabled = false"));
        s.Install(s.Zip("a.zip", ("mod.toml", "")));
        Assert.False(Assert.Single(s.Mods.Scan()).Enabled);
    }
}
