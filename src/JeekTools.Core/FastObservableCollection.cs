using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace JeekTools;

public class FastObservableCollection<T> : ObservableCollection<T>
{
    private const string IndexerName = "Item[]";
    private bool _suppressChangedEvent;

    public void Replace(IEnumerable<T> other)
    {
        _suppressChangedEvent = true;
        try
        {
            Clear();
            foreach (var item in other)
                Add(item);
        }
        finally
        {
            _suppressChangedEvent = false;
        }

        RaiseReset();
    }

    public void Replace(IEnumerable other)
    {
        _suppressChangedEvent = true;
        try
        {
            Clear();
            foreach (T item in other)
                Add(item);
        }
        finally
        {
            _suppressChangedEvent = false;
        }

        RaiseReset();
    }

    public void AddRange(IEnumerable other)
    {
        _suppressChangedEvent = true;
        try
        {
            foreach (var item in other)
                if (item is T tItem)
                    Add(tItem);
        }
        finally
        {
            _suppressChangedEvent = false;
        }

        RaiseReset();
    }

    public void RemoveRange(IEnumerable other)
    {
        _suppressChangedEvent = true;
        try
        {
            foreach (var item in other)
                if (item is T tItem)
                    Remove(tItem);
        }
        finally
        {
            _suppressChangedEvent = false;
        }

        RaiseReset();
    }

    public void SortAndReplace(IEnumerable<T> other, IComparer<T> comparer)
    {
        List<T> values = [.. other];
        values.Sort(comparer);
        Replace(values);
    }

    public void Sort(IComparer<T> comparer)
    {
        List<T> values = [.. this];
        values.Sort(comparer);
        Replace(values);
    }

    public void Synchronize(NotifyCollectionChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Add when args.NewItems is not null:
                AddRange(args.NewItems);
                break;
            case NotifyCollectionChangedAction.Remove when args.OldItems is not null:
                RemoveRange(args.OldItems);
                break;
            case NotifyCollectionChangedAction.Replace:
                if (args.OldItems is not null)
                    RemoveRange(args.OldItems);
                if (args.NewItems is not null)
                    AddRange(args.NewItems);
                break;
            case NotifyCollectionChangedAction.Move when args.OldStartingIndex >= 0
                && args.NewStartingIndex >= 0
                && args.OldStartingIndex < Count
                && args.NewStartingIndex < Count:
                Move(args.OldStartingIndex, args.NewStartingIndex);
                break;
            case NotifyCollectionChangedAction.Reset:
                Clear();
                break;
        }
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs(IndexerName));
        OnCollectionChanged(
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset)
        );
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (_suppressChangedEvent)
            return;

        base.OnPropertyChanged(e);
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (_suppressChangedEvent)
            return;

        base.OnCollectionChanged(e);
    }
}
