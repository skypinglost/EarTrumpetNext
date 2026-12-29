using System.Collections.ObjectModel;

namespace EarTrumpetNext.App.ViewModels;

internal static class KeyedCollectionReconciler
{
    public static void Reconcile<TItem, TSnapshot, TKey>(
        ObservableCollection<TItem> target,
        IReadOnlyList<TSnapshot> incoming,
        Func<TItem, TKey> itemKeySelector,
        Func<TSnapshot, TKey> snapshotKeySelector,
        IEqualityComparer<TKey> comparer,
        Func<TSnapshot, TItem> createItem,
        Action<TItem, TSnapshot> updateItem)
        where TKey : notnull
    {
        var existingByKey = new Dictionary<TKey, TItem>(comparer);
        foreach (var item in target)
        {
            existingByKey.TryAdd(itemKeySelector(item), item);
        }

        var incomingKeys = new HashSet<TKey>(comparer);
        for (int i = 0; i < incoming.Count; i++)
        {
            incomingKeys.Add(snapshotKeySelector(incoming[i]));
        }

        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!incomingKeys.Contains(itemKeySelector(target[i])))
            {
                target.RemoveAt(i);
            }
        }

        int targetIndex = 0;
        var seenKeys = new HashSet<TKey>(comparer);
        for (int i = 0; i < incoming.Count; i++)
        {
            var snap = incoming[i];
            var key = snapshotKeySelector(snap);
            if (!seenKeys.Add(key))
            {
                if (existingByKey.TryGetValue(key, out var dupExisting))
                {
                    updateItem(dupExisting, snap);
                }
                continue;
            }

            if (existingByKey.TryGetValue(key, out var existing))
            {
                updateItem(existing, snap);
                int currentIndex = target.IndexOf(existing);
                if (currentIndex >= 0 && currentIndex != targetIndex && targetIndex < target.Count)
                {
                    target.Move(currentIndex, targetIndex);
                }
            }
            else
            {
                var created = createItem(snap);
                existingByKey[key] = created;
                if (targetIndex <= target.Count)
                {
                    target.Insert(targetIndex, created);
                }
                else
                {
                    target.Add(created);
                }
            }

            targetIndex++;
        }
    }
}
