using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace ModManager.App;

public sealed partial class App : Application
{
    internal static string? StartLink { get; set; }
    static MainWindow? _window;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var model = new MainViewModel(Services.Create()) { HoldRestart = StartLink is not null };
            if (StartLink is { } link) model.StartupLink = () => model.OpenLinkAsync(link);
            desktop.MainWindow = _window = new MainWindow { DataContext = model };
            _window.Closed += (_, _) => model.Dispose();
            _ = StartAsync(model);
        }
        base.OnFrameworkInitializationCompleted();
    }

    static async Task StartAsync(MainViewModel model)
    {
        // nxm-länken hanteras inuti StartAsync direkt efter Nexus-resume (se StartupLink) —
        // här kör vi bara uppstartssekvensen; länken tappas inte i väntan på bakgrundskontroller.
        await model.StartAsync();
    }

    /// <summary>Meddelande från en andra start av programmet, till exempel ett klick på en nxm-länk.</summary>
    internal static void Receive(string message)
    {
        if (_window is null) return;
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        if (message.StartsWith("nxm:", StringComparison.OrdinalIgnoreCase) && _window.DataContext is MainViewModel model) _ = model.OpenLinkAsync(message);
    }
}
