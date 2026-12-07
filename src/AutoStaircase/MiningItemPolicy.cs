namespace AutoStaircase;

internal sealed class MiningItemPolicy(Dictionary<string, ItemHandling> items)
{
    internal string[] Targets { get; } = Select(items, ItemHandling.Target);
    internal string[] DiscardOrder { get; } = Select(items, ItemHandling.Discard);

    internal bool HasTargets => Targets.Length > 0;

    internal ItemHandling? HandlingFor(string id) => items.TryGetValue(id, out ItemHandling handling) ? handling : null;

    internal bool ShouldMakeRoom(string id) => HandlingFor(id) is ItemHandling.Target or ItemHandling.Priority;

    private static string[] Select(Dictionary<string, ItemHandling> items, ItemHandling handling) =>
        items.Where(entry => entry.Value == handling).Select(entry => entry.Key).ToArray();
}
