namespace AutoStaircase;

internal sealed class MiningItemPolicy(Dictionary<string, ItemHandling> items)
{
    internal string[] Targets { get; } = Select(items, ItemHandling.Target);
    internal string[] DiscardOrder { get; } = Select(items, ItemHandling.Discard);

    internal bool HasTargets => Targets.Length > 0;

    internal ItemHandling? HandlingFor(string id) => items.TryGetValue(id, out ItemHandling handling) ? handling : null;

    internal bool IsHarvestTarget(string id) => Includes(HandlingFor(id), ItemHandling.Target);

    internal bool ShouldMakeRoom(string id) => HandlingFor(id) is not (null or ItemHandling.Discard);

    internal static bool Includes(ItemHandling? handling, ItemHandling role) => handling == role
        || handling == ItemHandling.TargetAndPriority && role is ItemHandling.Target or ItemHandling.Priority;

    private static string[] Select(Dictionary<string, ItemHandling> items, ItemHandling handling) =>
        items.Where(entry => Includes(entry.Value, handling)).Select(entry => entry.Key).ToArray();
}
