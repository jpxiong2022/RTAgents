using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RTAgents.Desktop.ViewModels;

namespace RTAgents.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly DateTime _opened = DateTime.Now;
    private MainViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        Opened += (_, _) => Console.WriteLine("RTAgents desktop window opened.");
        // Say why the window closed (user, app shutdown, OS), to tell a deliberate close from an unexpected one.
        Closing += (_, e) => Console.WriteLine(
            $"RTAgents desktop window closing — reason: {e.CloseReason}, programmatic: {e.IsProgrammatic}, open for {(DateTime.Now - _opened).TotalSeconds:F0} s.");

        // Ctrl+Enter (Cmd+Enter on macOS) in the chat box sends the question; Enter alone makes a new line.
        ChatInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
                && _vm?.AskCommand.CanExecute(null) == true && _vm.Chat.CanSend)
            {
                _vm.AskCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Conversation.Items.CollectionChanged -= ScrollChatToEnd;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.Conversation.Items.CollectionChanged += ScrollChatToEnd;
    }

    /// <summary>Keep the newest chat line in view, unless the reader has scrolled up to read older lines.</summary>
    private void ScrollChatToEnd(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        var atEnd = ChatScroll.Offset.Y >= ChatScroll.Extent.Height - ChatScroll.Viewport.Height - 40;
        if (atEnd || e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            Dispatcher.UIThread.Post(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);
    }
}
