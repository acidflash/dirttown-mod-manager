using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace ModManager.Core;

/// <summary>De nycklar i mod.toml som hanteraren behöver. Reglerna följer laddarens docs/MOD_FORMAT.md.</summary>
public sealed partial record ModManifest
{
    public string? Name { get; init; }
    public string? Version { get; init; }
    public bool Enabled { get; init; } = true;
    public string? MinLoader { get; init; }
    public IReadOnlyList<string> Games { get; init; } = [];
    public IReadOnlyList<string> Needs { get; init; } = [];
    public IReadOnlyList<string> Requires { get; init; } = [];
    /// <summary>Satt när filen är i spelets eget maskinformat och inte i laddarens.</summary>
    public string? NativeFormat { get; init; }
    public string? Error { get; init; }

    public static ModManifest Parse(string text)
    {
        text = text.TrimStart('\uFEFF');
        try
        {
            var root = TomlSerializer.Deserialize<TomlTable>(text) ?? new TomlTable();
            return new ModManifest
            {
                Name = Text(root, "name"),
                Version = Text(root, "version"),
                Enabled = !root.TryGetValue("enabled", out var e) || e is true,
                MinLoader = Text(root, "loader"),
                Games = root.TryGetValue("game", out var g) && g is string one ? [one.ToLowerInvariant()] : List(root, "game", true),
                Needs = List(root, "needs", false),
                Requires = List(root, "requires", true),
                NativeFormat = Text(root, "format"),
            };
        }
        catch (Exception ex) when (ex is TomlException or FormatException or InvalidOperationException)
        {
            // Visa så mycket som går även när filen är trasig.
            return new ModManifest
            {
                Name = TopKey(text, "name"), Version = TopKey(text, "version"), NativeFormat = TopKey(text, "format"),
                Enabled = !string.Equals(TopKey(text, "enabled"), "false", StringComparison.OrdinalIgnoreCase),
                Error = ex.Message,
            };
        }
    }

    /// <summary>Skriver enabled = true i stället för false, utan att röra resten av filen.</summary>
    public static string SetEnabled(string text)
    {
        var table = TableStart().Match(text);
        var end = table.Success ? table.Index : text.Length;
        return EnabledFalse().Replace(text[..end], "${1}true") + text[end..];
    }

    public static string Quote(string s) => "\"" + string.Concat(s.Where(c => !char.IsControl(c))).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    static string? Text(TomlTable t, string key) => t.TryGetValue(key, out var v) && v is string or long or double
        ? Convert.ToString(t[key], System.Globalization.CultureInfo.InvariantCulture) : null;

    static string[] List(TomlTable t, string key, bool lower) => t.TryGetValue(key, out var v) && v is TomlArray a
        ? a.OfType<string>().Select(s => lower ? s.ToLowerInvariant() : s).ToArray() : [];

    static string? TopKey(string text, string key)
    {
        var table = TableStart().Match(text);
        var m = Regex.Match(table.Success ? text[..table.Index] : text, $@"(?m)^[ \t]*{key}[ \t]*=[ \t]*(?:""([^""\r\n]*)""|'([^'\r\n]*)'|([^\s#]+))");
        return m.Success ? m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value : null;
    }

    [GeneratedRegex(@"(?m)^[ \t]*\[")] private static partial Regex TableStart();
    [GeneratedRegex(@"(?m)^([ \t]*enabled[ \t]*=[ \t]*)false\b")] private static partial Regex EnabledFalse();
}
