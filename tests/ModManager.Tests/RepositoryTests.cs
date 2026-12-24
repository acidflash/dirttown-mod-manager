using ModManager.Core;
using Xunit;

namespace ModManager.Tests;

public class RepositoryTests
{
    [Fact] public void LockedSettingsAreNeverOverwritten()
    {
        using var s = new Sandbox();
        s.State.Update(x => x.Language = "sv");
        var file = Path.Combine(s.State.Folder, "state.json");
        StateStore store;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store = new StateStore(s.State.Folder);
            Assert.ThrowsAny<IOException>(() => store.Update(x => x.GamePath = "x"));
        }
        store.Update(x => x.GamePath = "y");
        var saved = new StateStore(s.State.Folder).Current;
        Assert.Equal(("sv", "y"), (saved.Language, saved.GamePath));
    }

    [Fact] public void ToggleFolderAndZip()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", ""));
        Sandbox.WriteZip(Path.Combine(s.Game.Mods, "b.zip"), ("mod.toml", "name='Bee'"));
        foreach (var m in s.Mods.Scan()) s.Mods.SetEnabled(m, false);
        Assert.True(s.HasMod("_a"));
        Assert.True(s.HasMod("_b.zip"));
        Assert.All(s.Mods.Scan(), m => Assert.False(m.Enabled));
        Assert.Equal(["a", "b"], s.Mods.Scan().Select(m => m.Id));
        foreach (var m in s.Mods.Scan()) s.Mods.SetEnabled(m, true);
        Assert.All(s.Mods.Scan(), m => Assert.True(m.Enabled));
        Assert.NotNull(s.State.Current.LastModChange);
    }

    [Fact] public void EnableRewritesManifestFlagOnly()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", "# hej\nenabled = false # av\nname = \"A\"\n[[setting]]\nenabled = false\n"));
        var m = Assert.Single(s.Mods.Scan());
        Assert.False(m.Enabled);
        s.Mods.SetEnabled(m, true);
        Assert.Equal("# hej\nenabled = true # av\nname = \"A\"\n[[setting]]\nenabled = false\n", File.ReadAllText(Path.Combine(s.Game.Mods, "a", "mod.toml")));
    }

    [Fact] public void NothingChangesWhileGameRuns()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", ""));
        var zip = s.Zip("b.zip", ("mod.toml", ""));
        s.Process.IsRunning = true;
        var m = s.Mods.Scan()[0];
        Assert.Throws<UserException>(() => s.Mods.SetEnabled(m, false));
        Assert.Throws<UserException>(() => s.Mods.Remove(m, true));
        Assert.Throws<UserException>(() => s.Install(zip));
        Assert.True(s.HasMod("a"));
        Assert.False(s.HasMod("b"));
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public void RemoveKeepsSettingsUnlessAsked(bool remove)
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", ""));
        Directory.CreateDirectory(s.Game.Configs);
        var ini = Path.Combine(s.Game.Configs, "a.ini");
        File.WriteAllText(ini, "x = 1");
        s.Mods.Remove(s.Mods.Scan()[0], remove);
        Assert.Empty(s.Mods.Scan());
        Assert.Equal(!remove, File.Exists(ini));
        Assert.Contains("a", s.Bin.Names);
    }

    [Fact] public void NameClashOnEnable()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", ""));
        s.Mod("_a", ("mod.toml", ""));
        var parked = s.Mods.Scan().Single(m => m.Parked);
        Assert.Equal("err.nameTaken", Assert.Throws<UserException>(() => s.Mods.SetEnabled(parked, true)).Key);
    }

    [Fact] public void NestedModsAreFoundAndDotFoldersIgnored()
    {
        using var s = new Sandbox();
        s.Mod("outer/inner", ("mod.toml", ""));
        s.Mod(".unpacked/x", ("mod.toml", ""));
        s.Mod("_off/deep", ("mod.toml", ""));
        var mods = s.Mods.Scan();
        Assert.Equal(["deep", "inner"], mods.Select(m => m.Id));
        Assert.False(mods[0].Enabled);
        Assert.Equal("err.parentDisabled", Assert.Throws<UserException>(() => s.Mods.SetEnabled(mods[0], true)).Key);
    }

    [Theory]
    [InlineData("truck-1-2-1700000000.zip", "truck")]
    [InlineData("truck (1).zip", "truck")]
    public void ManuallyPlacedZipGetsSameIdAsImported(string file, string id)
    {
        using var s = new Sandbox();
        Sandbox.WriteZip(Path.Combine(s.Game.Mods, file), ("mod.toml", "version='1'"));
        Assert.Equal(id, Assert.Single(s.Mods.Scan()).Id);
    }

    [Theory]
    [InlineData("_truck", "truck")]
    [InlineData(".truck", "truck")]
    public void ManuallyPlacedZipWithFolderRootGetsSameIdAsImported(string folder, string id)
    {
        using var s = new Sandbox();
        Sandbox.WriteZip(Path.Combine(s.Game.Mods, "x.zip"), ($"{folder}/mod.toml", "version='1'"));
        Assert.Equal(id, Assert.Single(s.Mods.Scan()).Id);
        using var plan = s.Importer.Prepare(s.Zip("y.zip", ($"{folder}/mod.toml", "version='1'")));
        Assert.Equal(id, Assert.Single(plan.Items).Id);
    }

    [Fact] public void BrokenZipIsListed()
    {
        using var s = new Sandbox();
        File.WriteAllText(Path.Combine(s.Game.Mods, "x.zip"), "nej");
        Assert.NotNull(Assert.Single(s.Mods.Scan()).ReadError);
    }

    [Fact] public void OutsidePathIsRefused()
    {
        using var s = new Sandbox();
        var mod = new InstalledMod(s.Game.Root, false, false, []);
        Assert.Throws<UserException>(() => s.Mods.Remove(mod, false));
        Assert.True(Directory.Exists(s.Game.Root));
    }

    [Fact] public void StateSurvivesRestartAndCorruption()
    {
        using var s = new Sandbox();
        s.Install(s.Zip("a.zip", ("mod.toml", "")));
        Assert.Equal("file", new StateStore(s.State.Folder).Current.Origins["a"].Source);
        File.WriteAllText(Path.Combine(s.State.Folder, "state.json"), "{trasig");
        Assert.Empty(new StateStore(s.State.Folder).Current.Origins);
    }
}

public class AnalyzerTests
{
    static string[] Keys(Sandbox s, string? game = null, string? loader = null) =>
        ModAnalyzer.Analyze(s.Mods.Scan(), game, loader).Select(i => $"{Path.GetFileName(i.Mod)}:{i.Key}").Order(StringComparer.Ordinal).ToArray();

    [Fact] public void Dependencies()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", "requires=['BASE']"));
        s.Mod("base", ("mod.toml", ""));
        s.Mod("b", ("mod.toml", "requires=['nope']"));
        s.Mod("c", ("mod.toml", "requires=['off']"));
        s.Mod("_off", ("mod.toml", ""));
        s.Mod("x", ("mod.toml", "requires=['y']"));
        s.Mod("y", ("mod.toml", "requires=['x']"));
        Assert.Equal(["b:issue.dependencyMissing", "c:issue.dependencyInactive", "x:issue.dependencyInactive", "y:issue.dependencyInactive"], Keys(s));
    }

    [Fact] public void ConflictLoserFollowsLoadOrder()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", "requires=['z']"), ("ui/X.jpg", ""), ("README.md", ""));
        s.Mod("z", ("override/ui/x.jpg", ""), ("README.md", ""));
        var issue = Assert.Single(ModAnalyzer.Analyze(s.Mods.Scan(), null, null));
        Assert.Equal("z", Path.GetFileName(issue.Mod)); // a väntar på z, laddas sist och vinner
        Assert.Equal([1, "a"], issue.Args);
    }

    [Fact] public void VersionsAndFiles()
    {
        using var s = new Sandbox();
        s.Mod("game", ("mod.toml", "game='3c3449b46d64'"));
        s.Mod("gameok", ("mod.toml", "game=['C0B48CB']"));
        s.Mod("loader", ("mod.toml", "loader='4.2'"));
        s.Mod("needs", ("mod.toml", "needs=['ui/a.jpg','ui/b.jpg']"), ("ui/a.jpg", ""));
        s.Mod("toml", ("mod.toml", "name = "));
        s.Mod("native", ("mod.toml", "format = 2"));
        s.Mod("plug", ("p.dll", ""));
        Assert.Equal(["game:issue.wrongGame", "loader:issue.needsLoader", "native:issue.native", "needs:issue.missingFile", "plug:issue.plugin", "toml:issue.badToml"],
            Keys(s, "c0b48cb517ec", "4.1.2"));
    }

    [Fact] public void FolderBeatsZip()
    {
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", ""));
        Sandbox.WriteZip(Path.Combine(s.Game.Mods, "a.zip"), ("mod.toml", ""));
        Assert.Equal(["a.zip:issue.duplicate"], Keys(s));
    }
}
