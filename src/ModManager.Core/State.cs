using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ModManager.Core;

/// <summary>Var en modd kom ifrån. Behövs för att hitta uppdateringar på Nexus.</summary>
public sealed record ModOrigin(string Source, DateTimeOffset InstalledAt, long? NexusModId = null, long? NexusFileId = null, string? Version = null, string? FileName = null);

public sealed class AppState
{
    public string? GamePath { get; set; }
    public string? Language { get; set; }
    /// <summary>Installera nedladdningar från Nexus utan att fråga.</summary>
    public bool AutoInstall { get; set; }
    /// <summary>Uppdatera moddar och laddare vid start.</summary>
    public bool AutoUpdate { get; set; }
    /// <summary>Uppdatera programmet självt vid start.</summary>
    public bool AutoUpdateApp { get; set; }
    /// <summary>Senaste version som försökts automatiskt, så att en misslyckad uppdatering inte startar om i en slinga.</summary>
    public string? AppUpdateTried { get; set; }
    /// <summary>Versionen som kördes senast, för att kunna berätta att programmet uppdaterats.</summary>
    public string? LastVersion { get; set; }
    public DateTimeOffset? LastModChange { get; set; }
    /// <summary>Programmet som hanterade nxm-länkar innan vi tog över.</summary>
    public string? PreviousNxmCommand { get; set; }
    public Dictionary<string, ModOrigin> Origins { get; set; } = [];
}

/// <summary>Inställningar i en JSON-fil. Moddarnas verkliga läge läses alltid från disk, aldrig härifrån.</summary>
public sealed class StateStore
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    readonly string _file;
    readonly Lock _lock = new();
    AppState _current = new();

    public StateStore(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        _file = Path.Combine(folder, "state.json");
        // Antivirus och säkerhetskopiering låser ofta filen bara ett ögonblick.
        for (var attempt = 0; ; attempt++)
        {
            try { Load(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // En låst fil får inte döda programmet, men Update får inte heller skriva över den oläst.
                if (attempt == 4) { _unread = true; return; }
                Thread.Sleep(100);
            }
        }
    }

    bool _unread;

    void Load()
    {
        try { if (File.Exists(_file)) _current = JsonSerializer.Deserialize<AppState>(File.ReadAllText(_file)) ?? new AppState(); }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            try { File.Move(_file, _file + ".broken", true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nästa start provar igen */ }
        }
    }

    public string Folder { get; }

    /// <summary>En kopia, så ingen kan ändra läget förbi <see cref="Update"/> och låset.</summary>
    public AppState Current { get { lock (_lock) return Clone(_current); } }

    static AppState Clone(AppState state) => JsonSerializer.Deserialize<AppState>(JsonSerializer.Serialize(state))!;

    public void Update(Action<AppState> change)
    {
        lock (_lock)
        {
            // Kastar om filen fortfarande är låst: hellre ett synligt fel än att de riktiga inställningarna skrivs över.
            if (_unread) { Load(); _unread = false; }
            // Ändra en kopia, så att minnet inte skiljer sig från filen om disken är full.
            var next = Clone(_current);
            change(next);
            var tmp = Durable.TempNextTo(_file);
            Durable.WriteAllText(tmp, JsonSerializer.Serialize(next, Json));
            File.Move(tmp, _file, true);
            _current = next;
        }
    }
}

public interface ISecretStore
{
    string? Load();
    void Save(string? secret);
}

/// <summary>Krypterat med Windows DPAPI: bara samma Windows-användare kan läsa nyckeln.</summary>
public sealed class DpapiSecretStore(string file) : ISecretStore
{
    static readonly byte[] Entropy = "DirtTownModManager/nexus"u8.ToArray();

    public string? Load()
    {
        try { return File.Exists(file) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser)) : null; }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException) { return null; }
    }

    public void Save(string? secret)
    {
        if (secret is null) File.Delete(file);
        else
        {
            var tmp = Durable.TempNextTo(file);
            Durable.WriteAllBytes(tmp, ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser));
            File.Move(tmp, file, true);
        }
    }
}

public interface IRecycler { void Recycle(string path); }

public sealed partial class WindowsRecycler : IRecycler
{
    public void Recycle(string path)
    {
        // Dubbel nolla avslutar listan. Flaggor: ångra (papperskorg), tyst, ingen fråga, inga felrutor.
        var op = new FileOp { Func = 3, From = Path.GetFullPath(path) + "\0\0", Flags = 0x0040 | 0x0004 | 0x0010 | 0x0400 };
        var result = SHFileOperationW(ref op);
        if (result != 0 || op.Aborted || Path.Exists(path)) throw new UserException("err.recycle", Path.GetFileName(path), result);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOp
    {
        public IntPtr Window; public uint Func;
        [MarshalAs(UnmanagedType.LPWStr)] public string From;
        [MarshalAs(UnmanagedType.LPWStr)] public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public IntPtr NameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOp op);
}
