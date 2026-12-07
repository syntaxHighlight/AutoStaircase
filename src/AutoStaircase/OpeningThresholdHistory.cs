using System;
using System.Collections.Generic;

namespace AutoStaircase;

internal readonly record struct OpeningThresholdOptions(int WindowSize, int MinimumSamples, int MaxIncreasePercent)
{
    internal const int DefaultWindowSize = 12;
    internal const int DefaultMinimumSamples = 8;
    internal const int DefaultMaxIncreasePercent = 200;
    internal const int MaxWindowSize = 256;
}

internal sealed class OpeningThresholdHistory
{
    private readonly OpeningThresholdOptions options;
    private readonly int minimumSamples;
    private readonly Queue<double> scores;
    private double percentile60;

    internal OpeningThresholdHistory(OpeningThresholdOptions options)
    {
        this.options = options;
        minimumSamples = Math.Min(options.WindowSize, options.MinimumSamples);
        scores = new Queue<double>(options.WindowSize);
    }

    internal double Threshold(int baseThreshold)
    {
        if (scores.Count < minimumSamples)
            return baseThreshold;

        double increase = Math.Max(0, percentile60 - baseThreshold) * 0.5;
        double maxIncrease = baseThreshold * (options.MaxIncreasePercent / 100d);
        return baseThreshold + Math.Min(increase, maxIncrease);
    }

    internal void Observe(double score)
    {
        if (scores.Count == options.WindowSize)
            scores.Dequeue();

        scores.Enqueue(score);
        if (scores.Count < minimumSamples)
            return;

        Span<double> sorted = stackalloc double[scores.Count];
        int index = 0;
        foreach (double previous in scores)
            sorted[index++] = previous;

        sorted.Sort();
        int rank = (3 * sorted.Length + 4) / 5; // ceil(0.6 * sample count)
        percentile60 = sorted[rank - 1];
    }

    internal void Reset()
    {
        scores.Clear();
        percentile60 = 0;
    }
}
