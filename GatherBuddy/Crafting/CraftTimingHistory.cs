using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

/// <summary>Run-local timings, published only after output reconciliation.</summary>
internal sealed class CraftTimingHistory
{
    private const int WindowSize = 5;
    private readonly Dictionary<string, Queue<long>> _samples = [];
    public long Revision { get; private set; }
    public bool HasSamples => _samples.Count != 0;

    public long? EstimateMs(string key)
        => _samples.TryGetValue(key, out var samples) ? (long)samples.Average() : null;

    public void Record(Attempt? attempt, bool confirmed)
    {
        if (attempt == null || attempt.Consume(confirmed) is not long elapsedMs || elapsedMs <= 0) return;
        if (!_samples.TryGetValue(attempt.Key, out var samples))
            _samples[attempt.Key] = samples = new();
        if (samples.Count == WindowSize) samples.Dequeue();
        samples.Enqueue(elapsedMs);
        Revision++;
    }

    public void Clear()
    {
        _samples.Clear();
        Revision++;
    }

    internal sealed class Attempt(string key)
    {
        private TimeSpan? _segmentStart;
        private TimeSpan _active;
        private bool _finished, _consumed;
        public string Key { get; } = key;

        public void SetRunning(TimeSpan now, bool running)
        {
            if (_finished || _consumed) return;
            if (running) _segmentStart ??= now;
            else if (_segmentStart is { } start)
            {
                _active += now - start;
                _segmentStart = null;
            }
        }

        public void Finish(TimeSpan now)
        {
            SetRunning(now, false);
            _finished = true;
        }

        public long? Consume(bool confirmed)
        {
            if (_consumed) return null;
            _consumed = true;
            return confirmed && _finished ? (long)_active.TotalMilliseconds : null;
        }
    }
}
