using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.AspNetCore.Components;

namespace RTAgents.Web;

/// <summary>Re-renders when any observed view-model property or collection changes.</summary>
public abstract class VmComponent : ComponentBase, IDisposable
{
    private readonly List<object> _observed = [];

    protected void Observe(params object?[] sources)
    {
        foreach (var s in sources)
        {
            if (s is null || _observed.Contains(s)) continue;
            if (s is INotifyPropertyChanged p) p.PropertyChanged += OnChanged;
            if (s is INotifyCollectionChanged c) c.CollectionChanged += OnChanged;
            _observed.Add(s);
        }
    }

    private void OnChanged(object? sender, EventArgs e) => InvokeAsync(StateHasChanged);

    public virtual void Dispose()
    {
        foreach (var s in _observed)
        {
            if (s is INotifyPropertyChanged p) p.PropertyChanged -= OnChanged;
            if (s is INotifyCollectionChanged c) c.CollectionChanged -= OnChanged;
        }
        GC.SuppressFinalize(this);
    }
}
