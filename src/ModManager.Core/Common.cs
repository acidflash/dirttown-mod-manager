namespace ModManager.Core;

/// <summary>Ett fel som ska visas för användaren. Key är en textnyckel i gränssnittets språkfil.</summary>
public sealed class UserException(string key, params object[] args) : Exception($"{key}: {string.Join(", ", args)}")
{
    public string Key { get; } = key;
    public object[] Args { get; } = args;
}

/// <summary>Sökvägarna i en spelinstallation, så som modladdaren använder dem.</summary>
public sealed record GamePaths(string Root)
{
    public const string ExeName = "dirttown.exe";
    public string Exe => Path.Combine(Root, ExeName);
    public string Mods => Path.Combine(Root, "mods");
    public string Configs => Path.Combine(Root, "mod_configs");
    public string LoaderDll => Path.Combine(Root, "version.dll");
    public string Log => Path.Combine(Mods, "modloader.log");
    /// <summary>Laddaren hoppar över mappar som börjar med punkt, så halvfärdiga filer laddas aldrig.</summary>
    public string Staging => Path.Combine(Mods, ".dtmm-staging");
    public bool IsValid => File.Exists(Exe);
}

public interface IGameProcess { bool IsRunning { get; } }

public sealed class GameProcess : IGameProcess
{
    public bool IsRunning
    {
        get
        {
            var found = System.Diagnostics.Process.GetProcessesByName("dirttown");
            foreach (var p in found) p.Dispose();
            return found.Length > 0;
        }
    }
}

public static class GameGuard
{
    public static void EnsureStopped(this IGameProcess game)
    {
        if (game.IsRunning) throw new UserException("err.gameRunning");
    }
}

/// <summary>
/// Hindrar att två program ändrar samma spelmapp samtidigt, även från olika Windows-inloggningar.
/// Filen försvinner av sig själv när programmet avslutas eller kraschar.
/// </summary>
public sealed class GameLock : IDisposable
{
    readonly FileStream _file;

    public GameLock(GamePaths game)
    {
        Directory.CreateDirectory(game.Mods);
        try { _file = new FileStream(Path.Combine(game.Mods, ".dtmm-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { throw new UserException("err.locked"); }
    }

    public void Dispose() => _file.Dispose();
}

/// <summary>Skriver och tvingar ut till disk före rename, så en strömavbrottskrasch inte lämnar halv fil under ett färdigt namn.</summary>
internal static class Durable
{
    public static void WriteAllText(string path, string text) => Write(path, System.Text.Encoding.UTF8.GetBytes(text));

    public static void WriteAllBytes(string path, byte[] bytes) => Write(path, bytes);

    public static void Copy(string source, string target)
    {
        using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var to = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        from.CopyTo(to);
        to.Flush(true);
    }

    static void Write(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(true);
    }

    public static string TempNextTo(string path) => path + ".tmp-" + Guid.NewGuid().ToString("N");
}

public static class Versions
{
    /// <summary>Samma tolkning som laddaren: upp till tre tal, resten ignoreras.</summary>
    public static Version Parse(string? text)
    {
        var parts = (text ?? "").TrimStart('v', 'V').Split('.', 4)
            .Select(p => int.TryParse(new string(p.TakeWhile(char.IsAsciiDigit).ToArray()), out var n) ? n : 0).ToArray();
        return new Version(parts.ElementAtOrDefault(0), parts.ElementAtOrDefault(1), parts.ElementAtOrDefault(2));
    }
}
