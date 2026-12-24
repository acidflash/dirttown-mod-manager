using System.IO.Compression;
using System.Net;
using System.Text;
using ModManager.Core;

namespace ModManager.Tests;

sealed class FakeProcess : IGameProcess { public bool IsRunning { get; set; } }
sealed class MemorySecrets : ISecretStore { public string? Value; public string? Load() => Value; public void Save(string? s) => Value = s; }

sealed class FakeRecycler(string bin) : IRecycler
{
    public List<string> Names { get; } = [];
    public void Recycle(string path)
    {
        Directory.CreateDirectory(bin);
        var target = Path.Combine(bin, $"{Names.Count}-{Path.GetFileName(path)}");
        if (Directory.Exists(path)) Directory.Move(path, target); else File.Move(path, target);
        Names.Add(Path.GetFileName(path));
    }
}

sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c) { c.ThrowIfCancellationRequested(); Requests.Add(r); return Task.FromResult(answer(r)); }
    public static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
    public static HttpResponseMessage Bytes(byte[] b) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) };
}

/// <summary>En server som tar emot anropet men aldrig svarar, eller som tystnar mitt i filen.</summary>
sealed class SilentHttp(bool headers) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
        if (!headers) await Task.Delay(Timeout.Infinite, c);
        return new(HttpStatusCode.OK) { Content = new StreamContent(new Silence()) };
    }

    sealed class Silence : MemoryStream
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken c = default) { await Task.Delay(Timeout.Infinite, c); return 0; }
    }
}

/// <summary>En minimal men strukturellt riktig VS_VERSIONINFO-resurs, så testerna kör samma parsning som verkliga DLL:er.</summary>
static class FakeDll
{
    public static byte[] Create(string product, string version)
    {
        var region = new MemoryStream();
        void U16(int v) => region.Write(BitConverter.GetBytes((ushort)v));
        void Text(string s) => region.Write(Encoding.Unicode.GetBytes(s));
        void Align() { while (region.Position % 4 != 0) region.WriteByte(0); }
        void Header(int valueLength, int type) { U16(0); U16(valueLength); U16(type); }
        void PatchLength(long at) { var pos = region.Position; region.Position = at; U16((int)(pos - at)); region.Position = pos; }

        var root = region.Position;
        Header(52, 0);
        Text("VS_VERSION_INFO\0");
        Align();
        var fixedInfo = new byte[52];
        fixedInfo[0] = 0xBD; fixedInfo[1] = 0x04; fixedInfo[2] = 0xEF; fixedInfo[3] = 0xFE;
        region.Write(fixedInfo);
        Align();
        var strings = region.Position;
        Header(0, 1);
        Text("StringFileInfo\0");
        Align();
        var table = region.Position;
        Header(0, 1);
        Text("040904b0\0");
        Align();
        foreach (var (key, value) in new[] { ("FileVersion", version), ("ProductName", product) })
        {
            var entry = region.Position;
            Header(value.Length, 1);
            Text(key + "\0");
            Align();
            Text(value + "\0");
            PatchLength(entry);
        }
        PatchLength(table);
        PatchLength(strings);
        PatchLength(root);

        using var ms = new MemoryStream();
        ms.Write("MZ\0\0"u8.ToArray());
        ms.Write(region.ToArray());
        return ms.ToArray();
    }
}

/// <summary>En låtsad spelmapp i en egen tempmapp per test.</summary>
sealed class Sandbox : IDisposable
{
    public string Dir { get; } = Directory.CreateTempSubdirectory("dtmm-").FullName;
    public GamePaths Game { get; }
    public FakeProcess Process { get; } = new();
    public FakeRecycler Bin { get; }
    public StateStore State { get; }
    public ModRepository Mods { get; }
    public ArchiveImporter Importer { get; }

    public Sandbox(ExtractLimits? limits = null)
    {
        Game = new GamePaths(Path.Combine(Dir, "steamapps", "common", "Dirt Town"));
        Directory.CreateDirectory(Game.Mods);
        File.WriteAllText(Game.Exe, "");
        State = new StateStore(Path.Combine(Dir, "data"));
        Bin = new FakeRecycler(Path.Combine(Dir, "bin"));
        Mods = new ModRepository(Game, Process, Bin, State);
        Importer = new ArchiveImporter(Game, Mods, limits);
    }

    public string Zip(string name, params (string Path, string Text)[] files)
    {
        var path = Path.Combine(Dir, name);
        WriteZip(path, files);
        return path;
    }

    public static void WriteZip(string path, params (string Path, string Text)[] files)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (p, t) in files)
        {
            using var w = new StreamWriter(zip.CreateEntry(p).Open());
            w.Write(t);
        }
    }

    public void Mod(string folder, params (string Path, string Text)[] files)
    {
        foreach (var (p, t) in files)
        {
            var path = Path.Combine(Game.Mods, folder, p);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, t);
        }
    }

    public void Install(string source) { using var plan = Importer.Prepare(source); Mods.Commit(plan, new ModOrigin("file", DateTimeOffset.UtcNow)); }
    public bool HasMod(string relative) => Path.Exists(Path.Combine(Game.Mods, relative));
    public void Dispose() => Directory.Delete(Dir, true);
}
