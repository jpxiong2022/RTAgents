using Avalonia;

namespace RTAgents.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Report start-up and crashes on the console: a desktop app that fails silently is hard to support.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.Error.WriteLine($"RTAgents desktop crashed: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Console.Error.WriteLine($"RTAgents desktop background error: {e.Exception.GetBaseException().Message}");
            e.SetObserved();
        };
        var server = Environment.GetEnvironmentVariable("RTAGENTS_SERVER") ?? "http://localhost:5238";
        Console.WriteLine($"RTAgents desktop starting — server {server}. Close the window or press Ctrl+C to quit.");
        try
        {
            var code = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            Console.WriteLine($"RTAgents desktop closed (exit code {code}).");
            return code;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"RTAgents desktop failed to start: {ex}");
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
