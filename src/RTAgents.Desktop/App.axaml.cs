using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using RTAgents.Desktop.ViewModels;
using RTAgents.Desktop.Views;

namespace RTAgents.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var server = Environment.GetEnvironmentVariable("RTAGENTS_SERVER") ?? "http://localhost:5238";
            desktop.MainWindow = new MainWindow { DataContext = new MainViewModel(server) };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
