using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ModManager.App;

public sealed partial class MainWindow : Window
{
    /// <summary>Behåller platsen när förloppet är dolt, så att sidan inte hoppar.</summary>
    public static readonly IValueConverter Visible = new FuncValueConverter<bool, double>(v => v ? 1 : 0);

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var ok = Model is { HasGame: true, Dialog: null } && e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            if (Model is { } m) m.Dragging = ok;
        });
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => { if (Model is { } m) m.Dragging = false; });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (Model is not { } m) return;
            m.Dragging = false;
            if (m is not { HasGame: true, Dialog: null }) return;
            _ = m.ImportAsync(Paths(e.DataTransfer.TryGetFiles()));
        });
        DataContextChanged += (_, _) =>
        {
            if (Model is not { } m) return;
            m.PickFolder = async () => Paths(await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions())).FirstOrDefault();
            m.PickArchives = async () => Paths(await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("ZIP, 7z, RAR") { Patterns = ["*.zip", "*.7z", "*.rar"] }],
            }));
            m.PropertyChanged += (_, e) =>
            {
                // Fokus på Avbryt: Enter av misstag ska inte installera eller ta bort något.
                if (e.PropertyName == nameof(MainViewModel.Dialog) && m.Dialog is not null)
                    Dispatcher.UIThread.Post(() => DialogHost.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "DialogCancel")?.Focus(), DispatcherPriority.Loaded);
            };
        };
    }

    MainViewModel? Model => DataContext as MainViewModel;

    static string[] Paths(IEnumerable<IStorageItem>? items) => items?.Select(i => i.TryGetLocalPath()).OfType<string>().ToArray() ?? [];
}
