using SharpCompress.Archives;
using SharpCompress.Common;

namespace ModManager.Core;

public sealed record ExtractLimits(int MaxFiles = 20_000, long MaxBytes = 4L << 30);

/// <summary>Packar upp arkiv som inte är betrodda. Allt utanför målmappen, länkar och orimliga storlekar stoppas.</summary>
public static class SafeExtractor
{
    public static readonly string[] Extensions = [".zip", ".7z", ".rar"];
    static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static void Extract(string source, string target, ExtractLimits limits, CancellationToken cancel = default)
    {
        var writer = new Writer(target, limits, cancel);
        if (Directory.Exists(source)) { CopyFolder(source, writer); return; }
        if (!Extensions.Contains(Path.GetExtension(source), StringComparer.OrdinalIgnoreCase)) throw new UserException("err.archiveType", Path.GetFileName(source));
        // Räkna även katalogposter: ett arkiv med miljontals mappposter får varken hänga oavbrutet eller passera okontrollerat.
        var entries = 0;
        void Counted()
        {
            cancel.ThrowIfCancellationRequested();
            if (++entries > limits.MaxFiles * 4) throw new UserException("err.archiveTooBig");
        }
        try
        {
            using var archive = ArchiveFactory.Open(source);
            if (archive.IsSolid || archive.Type == ArchiveType.SevenZip)
            {
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    Counted();
                    if (!Accept(reader.Entry)) continue;
                    using var stream = reader.OpenEntryStream();
                    writer.Write(reader.Entry.Key!, stream);
                }
            }
            else
            {
                foreach (var entry in archive.Entries)
                {
                    Counted();
                    if (!Accept(entry)) continue;
                    using var stream = entry.OpenEntryStream();
                    writer.Write(entry.Key!, stream);
                }
            }
        }
        catch (Exception e) when (e is SharpCompressException or InvalidOperationException or NotSupportedException or EndOfStreamException
                                      or InvalidDataException or IndexOutOfRangeException or ArgumentException
                                      or System.Security.Cryptography.CryptographicException)
        {
            // Övriga IOException, som full disk eller låst fil, släpps igenom: då är det inte arkivet som är fel.
            throw new UserException("err.archiveBroken", Path.GetFileName(source), e.Message);
        }
    }

    static bool Accept(IEntry entry)
    {
        if (entry.IsEncrypted) throw new UserException("err.archiveEncrypted");
        if (!string.IsNullOrEmpty(entry.LinkTarget)) throw new UserException("err.archiveUnsafe", entry.Key ?? "?");
        // Symboliska länkar i ZIP syns bara i Unix-rättigheterna.
        if (entry.Attrib is { } a && ((a >> 16) & 0xF000) == 0xA000) throw new UserException("err.archiveUnsafe", entry.Key ?? "?");
        return !entry.IsDirectory && !string.IsNullOrEmpty(entry.Key);
    }

    static void CopyFolder(string source, Writer writer)
    {
        var pending = new Stack<string>([source]);
        while (pending.TryPop(out var folder))
        {
            writer.Cancel.ThrowIfCancellationRequested();
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(source, item.FullName);
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new UserException("err.archiveUnsafe", relative);
                if (item is DirectoryInfo) { pending.Push(item.FullName); continue; }
                using var stream = File.OpenRead(item.FullName);
                writer.Write(relative, stream);
            }
        }
    }

    /// <summary>Gör om ett namn i arkivet till en säker relativ sökväg, eller null om det inte går.</summary>
    internal static string? SafePath(string name)
    {
        name = name.Replace('\\', '/');
        while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
        if (name.Length is 0 or > 400 || name[0] == '/') return null;
        foreach (var part in name.Split('/'))
        {
            if (part is "" or "." or ".." || part[^1] is '.' or ' ') return null;
            if (part.Any(c => c < 0x20 || c is ':' or '*' or '?' or '"' or '<' or '>' or '|')) return null;
            if (Devices.Contains(part.Split('.')[0].TrimEnd())) return null;
        }
        return name;
    }

    sealed class Writer(string target, ExtractLimits limits, CancellationToken cancel)
    {
        readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        readonly byte[] _buffer = new byte[81920];
        public CancellationToken Cancel => cancel;
        long _total;

        public void Write(string name, Stream content)
        {
            cancel.ThrowIfCancellationRequested();
            if (SafePath(name) is not { } safe || !_seen.Add(safe)) throw new UserException("err.archiveUnsafe", name);
            if (_seen.Count > limits.MaxFiles) throw new UserException("err.archiveTooBig");
            var path = Path.Combine(target, safe.Replace('/', Path.DirectorySeparatorChar));
            // Lexikal kontroll räcker inte om någon komponent under målet är en förberedd junction.
            var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new UserException("err.archiveUnsafe", name);
            var probe = Path.GetFullPath(target);
            foreach (var part in safe.Split('/')[..^1])
            {
                probe = Path.Combine(probe, part);
                if ((Directory.Exists(probe) || File.Exists(probe)) && (File.GetAttributes(probe) & FileAttributes.ReparsePoint) != 0)
                    throw new UserException("err.archiveUnsafe", name);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            // Räkna det som faktiskt packas upp. Storleken i arkivets huvud går inte att lita på.
            for (int n; (n = content.Read(_buffer)) > 0;)
            {
                cancel.ThrowIfCancellationRequested();
                if ((_total += n) > limits.MaxBytes) throw new UserException("err.archiveTooBig");
                file.Write(_buffer, 0, n);
            }
        }
    }
}
