using System.IO.Pipes;
using Avalonia;
using Avalonia.Threading;
using ModManager.Core;
using Velopack;

namespace ModManager.App;

static class Program
{
    // Local\ = en instans per inloggad Windows-session.
    const string InstanceName = "DirtTownModManager.Instance";

    [STAThread]
    static int Main(string[] args)
    {
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => new NxmRegistrar(Services.DefaultState(), Environment.ProcessPath!).Unregister())
            .Run();

        var link = args.FirstOrDefault(a => a.StartsWith("nxm:", StringComparison.OrdinalIgnoreCase));
        using var mutex = new Mutex(true, @"Local\" + InstanceName, out var first);
        if (!first)
        {
            // Tappa inte länken tyst om första instansen håller på att stänga: försök några gånger innan vi ger upp.
            if (!Send(link ?? "show")) System.Diagnostics.Trace.WriteLine("Kunde inte nå den körande instansen; länken tappades.");
            return 0;
        }

        App.StartLink = link;
        using var stop = new CancellationTokenSource();
        _ = Task.Run(() => ListenAsync(stop.Token))
            .ContinueWith(t => System.Diagnostics.Trace.WriteLine(t.Exception), TaskContinuationOptions.OnlyOnFaulted);
        var code = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        stop.Cancel();
        return code;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();

    static bool Send(string message)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", InstanceName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(2000);
                using var writer = new StreamWriter(pipe);
                writer.WriteLine(message);
                return true;
            }
            catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
            {
                if (attempt < 2) Thread.Sleep(300);
            }
        }
        return false;
    }

    static async Task ListenAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(InstanceName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(stop);
                var buffer = new char[2048];
                using var reader = new StreamReader(pipe);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(3000);
                var n = await reader.ReadBlockAsync(buffer, limit.Token);
                var message = new string(buffer, 0, n).Trim();
                Dispatcher.UIThread.Post(() => App.Receive(message));
            }
            catch (OperationCanceledException) { /* avslut eller en klient som inte skrev något */ }
            catch (IOException e) { System.Diagnostics.Trace.WriteLine(e); await Task.Delay(200, CancellationToken.None); }
        }
    }
}
