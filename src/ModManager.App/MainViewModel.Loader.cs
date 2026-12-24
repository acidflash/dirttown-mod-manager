using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModManager.Core;

namespace ModManager.App;

public sealed partial class MainViewModel
{
    LoaderRelease? _latest;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoaderText), nameof(LoaderInstalled), nameof(LoaderHint), nameof(CanInstallLoader))]
    public partial LoaderStatus LoaderStatus { get; set; }
    [ObservableProperty] public partial bool HasBackup { get; set; }

    public bool LoaderInstalled => LoaderStatus.Kind != LoaderKind.Missing;
    public string LoaderText => LoaderStatus.Kind switch
    {
        LoaderKind.Missing => T["loader.missing"],
        LoaderKind.Known => T.Format("loader.known", LoaderStatus.Version ?? T["loader.unknown"]),
        _ => T.Format("loader.other", LoaderStatus.Product is { Length: > 0 } p ? p : T["loader.unknown"]),
    };
    public bool CanInstallLoader => _latest is not null && !(LoaderStatus.Kind == LoaderKind.Known && Versions.Parse(LoaderStatus.Version) >= Versions.Parse(_latest.Version));
    public string LoaderHint => _latest is null ? "" : CanInstallLoader ? T.Format("loader.latest", _latest.Version) : T["loader.upToDate"];
    public string InstallLabel => T.Format("loader.install", _latest?.Version ?? "");

    partial void OnLoaderStatusChanged(LoaderStatus value) => SetCount(Page.Loader, LoaderInstalled && CanInstallLoader ? 1 : 0);

    [RelayCommand(CanExecute = nameof(CanRun))] Task CheckLoader() => Run(async () => Found(await _game!.Loader.LatestAsync(_cancelAll.Token)));

    void Found(LoaderRelease release)
    {
        _latest = release;
        SetCount(Page.Loader, LoaderInstalled && CanInstallLoader ? 1 : 0);
        OnPropertyChanged(nameof(LoaderHint));
        OnPropertyChanged(nameof(CanInstallLoader));
        OnPropertyChanged(nameof(InstallLabel));
    }

    [RelayCommand(CanExecute = nameof(CanRun))] Task InstallLoader() => Run(async () =>
    {
        var loader = _game!.Loader;
        if (LoaderStatus.Kind == LoaderKind.Other && await Ask(T["loader.replaceTitle"], T["loader.replaceText"], T["loader.replace"]) is null) return;
        // Lokal kopia: startupens Found() kan byta _latest medan vi väntar på nätet.
        var latest = _latest ?? await loader.LatestAsync(_cancelAll.Token);
        Found(latest);
        await Task.Run(() => loader.InstallAsync(latest, _cancelAll.Token));
        await Reload();
        Say(T.Format("loader.done", latest.Version));
    });

    [RelayCommand(CanExecute = nameof(CanRun))] Task RestoreLoader() => Run(async () =>
    {
        await Task.Run(_game!.Loader.Restore);
        await Reload();
        Say(T["loader.restored"]);
    });

    [RelayCommand(CanExecute = nameof(CanRun))] Task DisableAll() => Run(async () =>
    {
        try { await Task.Run(() => { foreach (var mod in _game!.Mods.Scan().Where(m => m.Enabled)) _game.Mods.SetEnabled(mod, false); }); Say(T["loader.disabledAll"]); }
        finally { await SafeReload(); }
    });

    [RelayCommand(CanExecute = nameof(CanRun))] Task RemoveLoader() => Run(async () =>
    {
        var game = _game!;
        var clean = LoaderStatus.Kind != LoaderKind.Known || (await Task.Run(() => game.Loader.CheckRemoval(game.Mods.Scan()))).IsClean;
        if (await Ask(T["loader.removeTitle"], T[clean ? "loader.removeClean" : "loader.removeDirty"], T[clean ? "mods.remove" : "loader.removeAnyway"], danger: true) is null) return;
        await Task.Run(game.Loader.Uninstall);
        SetupSkipped = true;
        await Reload();
        Say(T["loader.removed"]);
    });
}
