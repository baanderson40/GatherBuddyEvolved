using System;

namespace GatherBuddy.Vulcan.Vendors;

/// <summary>Distances from the live object's center, not from a cached map marker.</summary>
public readonly record struct AethernetSourceRange(
    float Radius, float Horizontal, float Vertical, float HorizontalMargin = 3f, float VerticalMargin = 3f,
    bool IsLocalMainAetheryte = false)
{
    public const float InteractionMargin = 3f;
    private const float MainAetheryteInteractionDistance = 11f;
    public float Limit => HorizontalLimit;
    public float HorizontalLimit => IsLocalMainAetheryte ? MainAetheryteInteractionDistance : Radius + HorizontalMargin;
    public float VerticalLimit => Radius + VerticalMargin;
    private float DistanceSquared => Horizontal * Horizontal + Vertical * Vertical;
    public bool IsValid => float.IsFinite(Radius) && Radius >= 0
        && float.IsFinite(HorizontalMargin) && HorizontalMargin >= 0
        && float.IsFinite(VerticalMargin) && VerticalMargin >= 0
        && float.IsFinite(HorizontalLimit) && float.IsFinite(VerticalLimit)
        && float.IsFinite(Horizontal) && Horizontal >= 0 && float.IsFinite(Vertical) && Vertical >= 0;
    // Separate vertical guard prevents horizontal proximity on another floor from passing.
    // Scale it with the hitbox too: large source object origins may sit above the ground.
    public bool InRange => IsValid && Vertical <= VerticalLimit && (IsLocalMainAetheryte
        ? Horizontal < HorizontalLimit && DistanceSquared < MainAetheryteInteractionDistance * MainAetheryteInteractionDistance
        : Horizontal <= HorizontalLimit);
    public float Remaining => IsValid
        ? MathF.Max(0, MathF.Max(Vertical - VerticalLimit, IsLocalMainAetheryte
            ? MathF.Sqrt(DistanceSquared) - MainAetheryteInteractionDistance
            : Horizontal - HorizontalLimit))
        : float.PositiveInfinity;
}

public enum AethernetSourceAction { Approach, Stop, Wait, CorrectiveApproach, Ready, Failed }

/// <summary>Game-thread-only, pure approach decisions. Native calls acknowledge submitted actions explicitly.</summary>
public sealed class AethernetSourceApproach
{
    public const float ShortRepathInset = 1f;
    public static readonly TimeSpan RecognitionGrace = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan RecognitionTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ApproachTimeout = TimeSpan.FromSeconds(60);
    private (uint Territory, ulong Source)? _source;
    private DateTime? _started;
    private DateTime? _arrived;
    private bool _stopped;
    private bool _corrected;
    private bool _shortRepathAttempted;
    private bool _finished;

    public static bool TryGetShortRepathDistance(AethernetSourceRange range, float minimumStandOff, out float distance)
    {
        distance = 0;
        if (!range.IsValid || !float.IsFinite(minimumStandOff) || minimumStandOff < 0) return false;
        var minimumDistance = range.Radius + minimumStandOff;
        var targetDistance = range.Limit - ShortRepathInset;
        if (!float.IsFinite(targetDistance) || targetDistance <= minimumDistance || targetDistance >= range.Limit)
            return false;
        distance = targetDistance;
        return true;
    }

    public void Reset()
    {
        _source = null;
        _started = _arrived = null;
        _stopped = _corrected = _shortRepathAttempted = _finished = false;
    }

    public AethernetSourceAction Evaluate(DateTime now, uint territory, ulong sourceId,
        AethernetSourceRange range, bool recognized)
    {
        if (_finished) return AethernetSourceAction.Failed;
        var identity = (territory, sourceId);
        if (_source != identity)
        {
            // A missing/replaced source must not reset the overall approach deadline.
            if (_source is { } old && old.Territory != territory) Reset();
            _source = identity;
            _arrived = null;
            _stopped = _corrected = _shortRepathAttempted = false;
        }
        _started ??= now;
        if (now - _started.Value >= ApproachTimeout) return Fail();
        if (sourceId == 0) return AethernetSourceAction.Wait;
        if (!range.IsValid) return Fail();
        if (_arrived is { } arrival && now - arrival >= RecognitionTimeout) return Fail();
        if (!range.InRange)
        {
            _stopped = false;
            return AethernetSourceAction.Approach;
        }
        _arrived ??= now;
        if (recognized) return AethernetSourceAction.Ready;
        if (!_stopped) return AethernetSourceAction.Stop;
        if (!_corrected && now - _arrived.Value >= RecognitionGrace) return AethernetSourceAction.CorrectiveApproach;
        return AethernetSourceAction.Wait;
    }

    public void MarkStopped() => _stopped = true;
    public void MarkCorrectiveApproachStarted() => _corrected = true;
    public bool TryBeginShortRepath()
    {
        if (_shortRepathAttempted) return false;
        _shortRepathAttempted = true;
        return true;
    }
    // Accepted teleport or cancellation is terminal until a new navigation explicitly resets this tracker.
    public void Finish() => _finished = true;
    private AethernetSourceAction Fail() { _finished = true; return AethernetSourceAction.Failed; }
}
