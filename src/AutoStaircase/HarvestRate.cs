using System.Collections.Generic;

namespace AutoStaircase;

internal sealed class HarvestRate
{
    private const int WindowSize = 32;
    private const double PriorSeconds = 30;

    private readonly Queue<(double Value, double Seconds)> samples = new(WindowSize);
    private double value;
    private double seconds;

    internal double ScorePerSecond(double initialCost) =>
        (value + initialCost * PriorSeconds) / (seconds + PriorSeconds);

    internal void Observe(double collectedValue, double paidSeconds)
    {
        if (samples.Count == WindowSize)
        {
            var expired = samples.Dequeue();
            value -= expired.Value;
            seconds -= expired.Seconds;
        }

        samples.Enqueue((collectedValue, paidSeconds));
        value += collectedValue;
        seconds += paidSeconds;
    }

    internal void Reset()
    {
        samples.Clear();
        value = 0;
        seconds = 0;
    }

    internal static double CollectedValue(IReadOnlyDictionary<string, int> previous,
        IReadOnlyDictionary<string, int> current, IReadOnlyDictionary<string, double> prices)
    {
        double collected = 0;
        foreach (var (id, count) in current)
            collected += System.Math.Max(0, count - previous.GetValueOrDefault(id)) * prices[id];
        return collected;
    }
}
