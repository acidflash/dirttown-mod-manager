using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModManager.Core;

namespace ModManager.App;

public sealed record IssueRow(string Text, Severity Severity)
{
    public bool IsError => Severity == Severity.Error;
    public bool IsWarning => Severity == Severity.Warning;
}

public sealed partial class ModRow(MainViewModel owner, InstalledMod mod, IReadOnlyList<Issue> issues) : ObservableObject
{
    IReadOnlyList<Issue> _issues = issues;
    public Texts T => owner.T;
    public InstalledMod Mod { get; private set; } = mod;
    public string Name => Mod.Name;
    public string Detail => string.Join("  ", new[] { Mod.Version, Mod.Name == Mod.Id ? null : Mod.Id, Mod.IsZip ? "ZIP" : null }.Where(s => !string.IsNullOrEmpty(s)));
    public bool Enabled => Mod.Enabled;
    public double Fade => Mod.Enabled ? 1 : 0.6;
    public string ToggleLabel => T.Format("mods.toggle", Name);
    public string RemoveLabel => T.Format("mods.removeName", Name);
    public IReadOnlyList<IssueRow> Issues => _issues.OrderByDescending(i => i.Severity).Select(i => new IssueRow(T.Format(i.Key, i.Args), i.Severity)).ToArray();

    public void Update(InstalledMod mod, IReadOnlyList<Issue> issues) { Mod = mod; _issues = issues; Retranslate(); }
    public void Retranslate() => OnPropertyChanged(string.Empty);
    public NexusUpdate? Available => owner.UpdateFor(Mod);
    public bool HasUpdate => Available is not null;
    public string UpdateText => Available is { } u ? T.Format("mods.updateText", u.Latest.Version ?? u.Latest.Name) : "";
    public string UpdateLabel => T.Format("mods.updateName", Name);
    [RelayCommand] Task GetUpdate() => owner.GetUpdateAsync(this);
    [RelayCommand] Task Toggle() => owner.ToggleAsync(this);
    [RelayCommand] Task Remove() => owner.RemoveAsync(this);
}

public sealed partial class MainViewModel
{
    IReadOnlyList<ModRow> _all = [];
    public ObservableCollection<ModRow> Rows { get; } = [];
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool Dragging { get; set; }
    public bool NoMods => _all.Count == 0;
    public bool NoMatch => _all.Count > 0 && Rows.Count == 0;
    public bool CanCheckUpdates => !NoMods && _services.Nexus is not null;
    public string CountText => T.Format("mods.count", _all.Count(r => r.Enabled), _all.Count);

    partial void OnSearchChanged(string value) => Filter();

    void ShowMods(IReadOnlyList<InstalledMod> mods, IReadOnlyList<Issue> issues)
    {
        var byMod = issues.ToLookup(i => i.Mod);
        // Behåll raderna när bara läget ändrats, så att fokus och rullning ligger kvar.
        if (mods.Select(m => (m.Id, m.IsZip)).SequenceEqual(_all.Select(r => (r.Mod.Id, r.Mod.IsZip))))
            for (var i = 0; i < mods.Count; i++) _all[i].Update(mods[i], byMod[mods[i].Path].ToArray());
        else _all = mods.Select(m => new ModRow(this, m, byMod[m.Path].ToArray())).ToArray();
        Filter();
        CountUpdates();
        foreach (var result in Results) result.Refresh();
    }

    void Filter()
    {
        var wanted = _all.Where(r => r.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase) || r.Mod.Id.Contains(Search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        if (!wanted.SequenceEqual(Rows))
        {
            Rows.Clear();
            foreach (var row in wanted) Rows.Add(row);
        }
        OnPropertyChanged(nameof(NoMods));
        OnPropertyChanged(nameof(CanCheckUpdates));
        OnPropertyChanged(nameof(NoMatch));
        OnPropertyChanged(nameof(CountText));
    }

    internal Task ToggleAsync(ModRow row) => Run(async () =>
    {
        try { await Task.Run(() => _game!.Mods.SetEnabled(row.Mod, !row.Mod.Enabled)); }
        finally { await SafeReload(); }
    });

    internal Task RemoveAsync(ModRow row) => Run(async () =>
    {
        var machine = row.Mod.Contents.Any(c => c.Kind == ModKind.Machine);
        if (await Ask(T.Format("mods.removeTitle", row.Name), T[machine ? "mods.removeMachine" : "mods.removeText"], T["mods.remove"], T["mods.removeSettings"], true) is not { } answer) return;
        try { await Task.Run(() => _game!.Mods.Remove(row.Mod, answer.Checked)); Say(T.Format("mods.removed", row.Name)); }
        finally { await SafeReload(); }
    });

    [RelayCommand(CanExecute = nameof(CanRun))] async Task AddMods()
    {
        IReadOnlyList<string> files;
        try { files = await PickArchives(); }
        catch (Exception e) { ShowError(e); return; }
        await ImportAsync(files);
    }

    public async Task ImportAsync(IReadOnlyList<string> sources)
    {
        foreach (var source in sources) await Run(() => Import(source, ArchiveImporter.OriginFromFile(source)));
    }

    /// <param name="ask">Fråga före installation. En uppdatering som för in ny programkod frågar alltid.</param>
    /// <param name="pinned">Spelkontexten från nedladdningsstarten: har användaren hunnit byta mapp installeras inget i fel spel.</param>
    async Task<bool> Import(string source, ModOrigin origin, bool ask = true, GameContext? pinned = null)
    {
        if (_game is not { } game) throw new UserException("err.notGame");
        if (pinned is not null && !ReferenceEquals(game, pinned)) throw new UserException("err.gameChanged");
        _services.Process.EnsureStopped();
        using var plan = await Task.Run(() => game.Importer.Prepare(source, _cancelAll.Token));
        var names = string.Join(", ", plan.Items.Select(i => i.Content.Manifest.Name ?? i.Id));
        var replaced = plan.Items.Where(i => i.Replaces).Select(i => i.Id).ToArray();
        var plugins = plan.Items.SelectMany(i => i.Content.Plugins).ToArray();
        var body = plugins.Length > 0 ? T.Format("import.plugin", string.Join(", ", plugins)) : T["import.plain"];
        if (replaced.Length > 0) body += "\n\n" + T.Format("import.replaces", string.Join(", ", replaced));
        var hadCode = _all.SelectMany(r => r.Mod.Contents).Where(c => c.Plugins.Count > 0).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newCode = plan.Items.Any(i => i.Replaces && i.Content.Plugins.Count > 0 && !hadCode.Contains(i.Id));
        if (newCode) body = T["import.newCode"] + "\n\n" + body;
        if ((ask || newCode) && await Ask(T.Format("import.title", names), body, T["import.ok"]) is null) return false;
        try { await Task.Run(() => game.Mods.Commit(plan, origin)); Say(T.Format("mods.installed", names)); return true; }
        finally { await SafeReload(); }
    }
}
