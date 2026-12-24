using Microsoft.Win32;
using ModManager.Core;
using Xunit;

namespace ModManager.Tests;

/// <summary>Delar som bara finns i Windows. Körs i Wine med: docker compose run --rm wine-test</summary>
public class WindowsTests
{
    static void OnlyWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Kräver Windows");

    [Fact] public void RecycleBin()
    {
        OnlyWindows();
        using var s = new Sandbox();
        s.Mod("a", ("mod.toml", ""), ("ui/å ä.txt", "x"));
        new WindowsRecycler().Recycle(Path.Combine(s.Game.Mods, "a"));
        Assert.False(s.HasMod("a"));
        Assert.True(Directory.Exists(s.Game.Mods));
    }

    [Fact] public void KeyIsEncryptedOnDisk()
    {
        OnlyWindows();
        using var s = new Sandbox();
        var file = Path.Combine(s.Dir, "k");
        new DpapiSecretStore(file).Save("hemlig-nyckel");
        Assert.DoesNotContain("hemlig", File.ReadAllText(file));
        Assert.Equal("hemlig-nyckel", new DpapiSecretStore(file).Load());
        new DpapiSecretStore(file).Save(null);
        Assert.Null(new DpapiSecretStore(file).Load());
    }

    [Fact] public void NxmLinksAreTakenAndGivenBack()
    {
        OnlyWindows();
        const string path = @"Software\Classes\nxm\shell\open\command";
        // Rör aldrig en riktig användares inställning om testerna körs på en vanlig dator.
        Assert.SkipWhen(Registry.CurrentUser.OpenSubKey(@"Software\Classes\nxm") is not null, "nxm är redan registrerat");
        string? Now() { using var k = Registry.CurrentUser.OpenSubKey(path); return k?.GetValue("") as string; }
        using var s = new Sandbox();
        var ours = new NxmRegistrar(s.State, @"C:\x y\app.exe");
        try
        {
            ours.Register();
            Assert.Equal("\"C:\\x y\\app.exe\" \"%1\"", Now());
            ours.Unregister();
            Assert.Null(Now());
            using (var k = Registry.CurrentUser.CreateSubKey(path)) k.SetValue("", "vortex");
            ours.Register();
            ours.Register(); // får inte skriva över den sparade med oss själva
            ours.Unregister();
            Assert.Equal("vortex", Now());
            ours.Unregister(); // någon annans registrering rörs inte
            Assert.Equal("vortex", Now());
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\nxm", false); }
    }

    [Fact] public void SteamLookupDoesNotThrow()
    {
        OnlyWindows();
        _ = GameLocator.Find(GameLocator.SteamRoots());
    }
}
