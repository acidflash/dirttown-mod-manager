using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModManager.Core;

namespace ModManager.App;

/// <summary>Uppdatering av programmet självt.</summary>
public sealed partial class MainViewModel
{
    [ObservableProperty] public partial string UpdateKey { get; set; } = "";
    public bool CanUpdateApp => _services.Updater is not null;
    public bool HasUpdateKey => _services.Updater?.HasKey == true;
    /// <summary>Nyckeln behövs bara om GitHub nekat åtkomst, alltså när repot är privat.</summary>
    public bool NeedsUpdateKey => CanUpdateApp && !HasUpdateKey && _denied;
    public bool CanCheckApp => CanUpdateApp && !NeedsUpdateKey;
    bool _denied;

    async Task<string?> FindAppUpdate(IAppUpdater updater)
    {
        try
        {
            var version = await updater.CheckAsync();
            _denied = false;
            return version;
        }
        catch (UserException) { _denied = true; throw; }
        finally { KeyChanged(); }
    }

    /// <summary>Satt när programmet startats av en nxm-länk. Då startar vi inte om och tappar den.</summary>
    public bool HoldRestart { get; set; }

    public bool AutoUpdateApp
    {
        get => _services.State.Current.AutoUpdateApp;
        set { if (value != AutoUpdateApp) { _services.State.Update(s => s.AutoUpdateApp = value); OnPropertyChanged(); } }
    }

    void TellIfUpdated()
    {
        var state = _services.State.Current;
        if (state.LastVersion == BuildInfo.Version) return;
        // Före 0.4.1 sparades ingen version. En sparad spelmapp visar att programmet har körts förut.
        var ranBefore = state.LastVersion is not null || state.GamePath is not null;
        _services.State.Update(s => s.LastVersion = BuildInfo.Version);
        if (ranBefore) Say(T.Format("update.done", BuildInfo.Version));
    }

    async Task CheckAppAtStart()
    {
        if (_services.Updater is not { } updater) return;
        NewVersion = await FindAppUpdate(updater);
        if (NewVersion is null || !AutoUpdateApp || HoldRestart || _services.State.Current.AppUpdateTried == NewVersion) return;
        _services.State.Update(s => s.AppUpdateTried = NewVersion);
        // Genom kön: programmet får inte starta om medan moddfiler flyttas.
        await Run(async () =>
        {
            try { await updater.ApplyAsync(); }
            catch (Exception)
            {
                // Misslyckades det på nätet ska nästa start få försöka igen — annars stängs versionen ute för alltid.
                _services.State.Update(s => s.AppUpdateTried = null);
                throw;
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))] Task CheckApp() => Run(async () =>
    {
        NewVersion = await FindAppUpdate(_services.Updater!);
        if (NewVersion is null) Say(T["update.none"]);
    });

    [RelayCommand(CanExecute = nameof(CanRun))] Task ApplyUpdate() => Run(() => _services.Updater?.ApplyAsync() ?? Task.CompletedTask);
    [RelayCommand] void OpenKeyPage() => Open("https://github.com/settings/personal-access-tokens/new");

    [RelayCommand(CanExecute = nameof(CanRun))] Task SaveUpdateKey() => Run(async () =>
    {
        var key = UpdateKey.Trim();
        if (key.Length == 0) return;
        var updater = _services.Updater!;
        updater.SetKey(key);
        // Behåll bara en nyckel som fungerar. Utan nät går den inte att prova, och då får man försöka igen.
        try { NewVersion = await FindAppUpdate(updater); }
        catch
        {
            try { updater.SetKey(null); }
            catch (Exception) { System.Diagnostics.Trace.WriteLine("Kunde inte rensa uppdateringsnyckeln"); }
            throw;
        }
        finally { KeyChanged(); }
        UpdateKey = "";
        if (NewVersion is null) Say(T["update.none"]);
    });

    [RelayCommand] void RemoveUpdateKey()
    {
        try { _services.Updater?.SetKey(null); }
        catch (Exception e) { ShowError(e); }
        NewVersion = null;
        _denied = true;
        KeyChanged();
    }

    void KeyChanged() { OnPropertyChanged(nameof(HasUpdateKey)); OnPropertyChanged(nameof(NeedsUpdateKey)); OnPropertyChanged(nameof(CanCheckApp)); }

    [RelayCommand] void OpenLicenses() => Open(Path.Combine(AppContext.BaseDirectory, "licenses"));
}
