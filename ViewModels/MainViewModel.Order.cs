using PathwayDevTool.Models;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    // ----- Manual order (drag to reorder on the Services and Frontend pages; Remote keeps its own, see Remote.cs) -----

    // The saved order of the lists; read once in LoadSettingsAsync, written by the Reorder* methods below.
    private ItemOrder _itemOrder = new();

    /// <summary>
    /// Sorts <paramref name="items"/> by the position of their name in <paramref name="order"/>. A name that is not listed
    /// comes after the listed ones in the order <paramref name="items"/> already has (the sort is stable), so an empty
    /// order changes nothing.
    /// </summary>
    private static List<T> ApplyOrder<T>(IEnumerable<T> items, List<string> order, Func<T, string?> nameOf)
    {
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);

        return [.. items.OrderBy(item => nameOf(item) is { } name && rank.TryGetValue(name, out var r) ? r : int.MaxValue)];
    }

    private void SaveItemOrder() => _ = _settings.SaveItemOrderAsync(_itemOrder);

    /// <summary>
    /// Moves a service within its own section of the Services page (COLLECTION or OTHER SERVICES): the drop can never put it
    /// in the other section, that is what the collection toggle is for. <paramref name="target"/> is the index among the
    /// section's <b>other</b> cards as shown (search applied); it is mapped into the section's full order so the cards the
    /// search hides keep their places, like <see cref="ReorderRemoteProfile"/> does for the category filter.
    /// The order is display only: Run collection still starts the collection by its keyword groups.
    /// </summary>
    public void ReorderService(Microservice? service, int target)
    {
        if (service is null) return;

        var inCollection = service.IsInCollection;
        var shown = inCollection ? ShownCollectionServices : ShownOtherServices;
        if (!shown.Contains(service)) return;

        var visibleOthers = shown.Where(s => s != service).ToList();
        if (visibleOthers.Count == 0) return;
        target = Math.Clamp(target, 0, visibleOthers.Count);

        var order = inCollection ? _itemOrder.Collection : _itemOrder.Others;
        var full = ApplyOrder(Services.Where(s => s.IsInCollection == inCollection).OrderBy(s => s.Name), order, s => s.Name);
        var before = full.Select(s => s.Name ?? "").ToList();

        if (!full.Remove(service)) return;
        var anchor = full.IndexOf(target < visibleOthers.Count ? visibleOthers[target] : visibleOthers[^1]);
        if (anchor < 0) return;
        full.Insert(target < visibleOthers.Count ? anchor : anchor + 1, service);

        var after = full.Select(s => s.Name ?? "").ToList();
        if (after.SequenceEqual(before)) return;

        if (inCollection) _itemOrder.Collection = after;
        else _itemOrder.Others = after;

        // SyncList moves the one card instead of rebuilding the section, so the page keeps its scroll position.
        RefreshViews();
        SaveItemOrder();
    }

    /// <summary>Moves a frontend card to <paramref name="target"/>, its index among the other cards (every card is always shown).</summary>
    public void ReorderFrontendProject(FrontendProject? project, int target)
    {
        if (project is null) return;

        var from = FrontendProjects.IndexOf(project);
        if (from < 0) return;

        target = Math.Clamp(target, 0, FrontendProjects.Count - 1);
        if (target == from) return;

        FrontendProjects.Move(from, target);
        _itemOrder.Frontend = [.. FrontendProjects.Select(p => p.Name ?? "")];
        SaveItemOrder();
    }
}
