using Avalonia.Controls;

namespace RTAgents.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly DateTime _opened = DateTime.Now;

    public MainWindow()
    {
        InitializeComponent();
        Opened += (_, _) => Console.WriteLine("RTAgents desktop window opened.");
        // Say why the window closed (user, app shutdown, OS), to tell a deliberate close from an unexpected one.
        Closing += (_, e) => Console.WriteLine(
            $"RTAgents desktop window closing — reason: {e.CloseReason}, programmatic: {e.IsProgrammatic}, open for {(DateTime.Now - _opened).TotalSeconds:F0} s.");
    }
}
