using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using RTAgents.Client;
using RTAgents.Core.Api;

namespace RTAgents.Desktop.ViewModels;

public enum ConversationKind { Activity, Question, Answer }

/// <summary>One line of the chat pane: what an agent did (job event), a reviewer's question, or the assistant's answer.</summary>
public sealed record ConversationItem(DateTimeOffset Utc, ConversationKind Kind, string Author, string Text, ChatMessage? Message = null)
{
    public bool IsActivity => Kind == ConversationKind.Activity;
    public bool IsQuestion => Kind == ConversationKind.Question;
    public bool IsAnswer => Kind == ConversationKind.Answer;
    public bool IsMessage => Kind != ConversationKind.Activity;
    public string? Suggestion => Message?.SuggestedChangeRequest;
    public string Time => Utc.ToLocalTime().ToString("HH:mm:ss");
}

/// <summary>
/// The chat pane's timeline for the selected job: agent activity (job events) and the plan-assistant conversation,
/// merged in time order. Activity can be hidden to see only the questions and answers.
/// </summary>
public sealed partial class ConversationViewModel : ObservableObject
{
    private readonly JobDetailViewModel _detail;
    private readonly PlanChatViewModel _chat;

    public ConversationViewModel(JobDetailViewModel detail, PlanChatViewModel chat)
    {
        _detail = detail;
        _chat = chat;
        detail.Events.CollectionChanged += (_, e) => OnSourceChanged(e, o => FromEvent((JobEvent)o));
        chat.Messages.CollectionChanged += (_, e) => OnSourceChanged(e, o => FromMessage((ChatMessage)o));
        Rebuild();
    }

    public ObservableCollection<ConversationItem> Items { get; } = [];

    [ObservableProperty] private bool _showActivity = true;

    /// <summary>The newest agent activity line, for a one-line "now doing" status above the conversation.</summary>
    [ObservableProperty] private string? _latestActivity;

    partial void OnShowActivityChanged(bool value) => Rebuild();

    private void OnSourceChanged(NotifyCollectionChangedEventArgs e, Func<object, ConversationItem> map)
    {
        // Common case: new lines at the end, newer than everything shown → append (keeps the scroll position stable).
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { } added)
        {
            var items = added.Cast<object>().Select(map).ToList();
            var last = Items.Count > 0 ? Items[^1].Utc : DateTimeOffset.MinValue;
            if (items.All(i => i.Utc >= last))
            {
                foreach (var i in items.OrderBy(i => i.Utc)) Add(i);
                return;
            }
        }
        Rebuild();
    }

    private void Rebuild()
    {
        Items.Clear();
        LatestActivity = null;
        var all = _detail.Events.Select(FromEvent).Concat(_chat.Messages.Select(FromMessage)).OrderBy(i => i.Utc);
        foreach (var i in all) Add(i);
    }

    private void Add(ConversationItem i)
    {
        if (i.IsActivity) LatestActivity = $"{i.Author}: {i.Text}";
        if (i.IsActivity && !ShowActivity) return;
        Items.Add(i);
    }

    private static ConversationItem FromEvent(JobEvent e) => new(e.Utc, ConversationKind.Activity, e.Actor, e.Message);

    private static ConversationItem FromMessage(ChatMessage m) =>
        new(m.Utc, m.Role == "assistant" ? ConversationKind.Answer : ConversationKind.Question, m.Author, m.Text, m);
}
