using System.Collections.ObjectModel;
using TagEverything.Core.Services;

namespace TagEverything.UI.ViewModels;

public partial class MainViewModel
{
    private string? _tagRoot;
    private IReadOnlyList<TagCount>? _loadedTagCounts;

    private void UpdateAvailableTags(string root, IReadOnlyList<TagCount> summaries)
    {
        if (string.Equals(root, _tagRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (_loadedTagCounts != null && _loadedTagCounts.SequenceEqual(summaries)) return;
        }
        else
        {
            // IDs can be reused by another library; never retain its objects.
            AvailableTags.Clear();
            FilteredAvailableTags.Clear();
            _tagRoot = root;
        }
        var existing = AvailableTags.ToDictionary(t => t.Id);
        var desired = summaries.Select(s =>
        {
            if (!existing.TryGetValue(s.Id, out var tag)) tag = new TagSummary { Id = s.Id };
            tag.Name = s.Name;
            tag.Count = s.Count;
            return tag;
        }).ToList();
        SynchronizeTags(AvailableTags, desired);
        _loadedTagCounts = summaries;
    }

    private static void SynchronizeTags(ObservableCollection<TagSummary> target, IReadOnlyList<TagSummary> desired)
    {
        if (target.SequenceEqual(desired)) return;
        var keep = desired.ToHashSet();
        for (var i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i])) continue;
            var previous = target.IndexOf(desired[i]);
            if (previous >= 0) target.Move(previous, i);
            else target.Insert(i, desired[i]);
        }
    }
}
