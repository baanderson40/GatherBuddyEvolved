using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Utility;
using GatherBuddy.Utility;
using GatherBuddy.Automation;
using GatherBuddy.SeFunctions;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.Classes;
using GatherBuddy.Config;
using GatherBuddy.Enums;
using GatherBuddy.Helpers;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using EnhancedCurrentWeather = GatherBuddy.SeFunctions.EnhancedCurrentWeather;
namespace GatherBuddy.AutoGather.Lists
{
    internal sealed class ActiveItemList : IEnumerable<GatherTarget>, IDisposable
    {
        private readonly List<GatherTarget>                      _gatherableItems    = [];
        private readonly AutoGatherListsManager                  _listsManager;
        private readonly AutoGather                              _autoGather;
        private IReadOnlyDictionary<uint, int>                   _teleportationCosts = new Dictionary<uint, int>();
        private readonly TimedNodeDeferralSnapshot               _timedPriority = new();
        private readonly Dictionary<GatheringNode, TimeInterval> _visitedTimedNodes  = [];
        private readonly HashSet<GatheringNode> _exhaustedCloudedNodes = [];
        private          TimeStamp                               _lastUpdateTime     = TimeStamp.MinValue;
        private          uint                                    _lastTerritoryId;
        private          int                                     _lastWeatherId;
        private          bool                                    _activeItemsChanged;
        private          bool                                    _consumedCloudedNode;
        private          bool                                    _forceUpdateUnconditionally;
        private          GatheringType                           _lastJob            = GatheringType.Unknown;
        private          GatherTarget                            _currentItem;

        internal ReadOnlyDictionary<GatheringNode, TimeInterval> DebugVisitedTimedLocations
            => _visitedTimedNodes.AsReadOnly();

        /// <summary>
        /// First item on the list as of the last enumeration or default.
        /// </summary>
        public GatherTarget CurrentOrDefault
            => IsInitialized ? _currentItem : GetNextOrDefault();

        /// <summary>
        /// Determines whether there are any items that need to be gathered,
        /// including items that are not up yet.
        /// </summary>
        /// <value>
        /// True if there are items that need to be gathered; otherwise, false.
        /// </value>
        public bool HasItemsToGather
            => _gatherableItems.Exists(NeedsGathering);

        public bool IsCloudedNodeConsumed
            => _consumedCloudedNode;

        public bool IsInitialized
            => _lastUpdateTime != TimeStamp.MinValue;

        public ActiveItemList(AutoGatherListsManager listsManager, AutoGather autoGather)
        {
            _listsManager = listsManager;
            _autoGather = autoGather;
            _listsManager.ActiveItemsChanged += OnActiveItemsChanged;
        }

        /// <summary>
        /// Returns an enumerator that iterates through the available gather targets.
        /// </summary>
        /// <returns>
        /// An enumerator for the available gather targets.
        /// </returns>
        public IEnumerator<GatherTarget> GetEnumerator()
        {
            foreach (var target in _gatherableItems)
            {
                if (NeedsGathering(target))
                {
                    yield return target;
                }
            }
        }

        /// <summary>
        /// Refreshes the list of items to gather (if needed) and returns the first item.
        /// </summary>
        /// <returns>The next item to gather. </returns>
        public GatherTarget GetNextOrDefault()
        {
            if (!TeleportData.IsReady)
            {
                _forceUpdateUnconditionally = true;
                _timedPriority.Invalidate();
                return _currentItem = default;
            }
            if (IsUpdateNeeded() && !DoUpdate()) return _currentItem = default;
            LogOpenedWindows();

            _currentItem = _gatherableItems
                .FirstOrDefault(x => x.Time.InRange(_lastUpdateTime) && NeedsGathering(x));
            if (TeleportData.ReadyContext is { } context)
                _timedPriority.Publish(context, _lastUpdateTime.TotalEorzeaHours(),
                    _currentItem.Node is { NodeType: NodeType.Legendary or NodeType.Unspoiled } timed
                    && !_visitedTimedNodes.ContainsKey(timed));
            return _currentItem;
        }

        // Never calls GetNextOrDefault/CurrentOrDefault/NeedsGathering: AR polling
        // reads only the result of an already-completed normal scheduler update.
        internal bool TryReadTimedNodeDeferral(out bool defer)
            => _timedPriority.TryRead(TeleportData.ReadyContext, AutoGather.AdjustedServerTime.TotalEorzeaHours(),
                _activeItemsChanged || _forceUpdateUnconditionally, out defer);

        /// <summary>
        /// Returns next timed item that is not up yet
        /// </summary>
        /// <returns></returns>
        public GatherTarget PeekNextTimed()
        {
            return _gatherableItems.Find(x => !x.Time.InRange(_lastUpdateTime) && x.Time != TimeInterval.Invalid);
        }

        /// <summary>
        /// Marks a node as visited.
        /// </summary>
        /// <param name="target">The game object of the node to mark as visited.</param>
        public void MarkVisited(IGameObject target)
        {
            // In almost all cases, the target is the first item in the list, so it's O(1).
            var (_, loc, time, _) = _gatherableItems.Find(x => x.Node?.WorldPositions.ContainsKey(target.BaseId) ?? false);
            var node = loc as GatheringNode;

            // Could happen with manual navigation if gathered node isn't on the list.
            if (node == null)
            {
                foreach (var gatheringNode in GatherBuddy.GameData.GatheringNodes.Values)
                {
                    if (gatheringNode.WorldPositions.ContainsKey(target.BaseId))
                    {
                        node = gatheringNode;
                        break;
                    }
                }

                time = node?.Times.NextUptime(IsInitialized ? _lastUpdateTime : GatherBuddy.Time.ServerTime) ?? default;
            }

            switch (node?.NodeType)
            {
                case NodeType.Legendary:
                case NodeType.Unspoiled:
                    _visitedTimedNodes[node] = time;
                    _forceUpdateUnconditionally = true;
                    break;
                case NodeType.Clouded:
                    _consumedCloudedNode = true;
                    _forceUpdateUnconditionally = true;
                    break;
            }
        }

        internal void DebugMarkVisited(GatherTarget x)
        {
            _forceUpdateUnconditionally = true;
            if (x.Time != TimeInterval.Always && x.Node?.NodeType is NodeType.Legendary or NodeType.Unspoiled)
            {
                _visitedTimedNodes[x.Node] = x.Time;
            }

            if (x.Node?.NodeType == NodeType.Clouded)
            {
                _consumedCloudedNode = EnhancedCurrentWeather.GetCurrentWeatherId() == x.Node.UmbralWeather.Id;
            }
        }

        internal bool SkipExhaustedTimedWindow(GatherTarget target)
        {
            if (target.Node is { NodeType: NodeType.Clouded } clouded
                && _lastWeatherId == clouded.UmbralWeather.Id)
            {
                _exhaustedCloudedNodes.Add(clouded);
            }
            else if (target.Node is { NodeType: NodeType.Legendary or NodeType.Unspoiled } timed
                && target.Time != TimeInterval.Always && target.Time.InRange(AutoGather.AdjustedServerTime))
            {
                _visitedTimedNodes[timed] = target.Time;
            }
            else
            {
                return false;
            }

            ForceRefresh();
            return true;
        }

        private bool NeedsGathering((IGatherable item, uint quantity) value)
        {
            var (item, _) = value;
            return _listsManager.NeedsGathering(item) && CheckOvercap(item);
        }

        private bool NeedsGathering(GatherTarget target)
            => NeedsGathering((target.Item, target.Quantity));

        private static bool CheckOvercap(IGatherable item)
        {
            if (item.IsTreasureMap)
            {
                return item.GetInventoryCount() < 1;
            }

            if (item.IsCrystal)
            {
                return item.GetInventoryCount() < 9999;
            }

            return true;
        }

        private readonly record struct FishWindowPriority(bool Applicable, long EffectiveDuration, TimeStamp WindowEnd, TimeStamp WindowStart);

        private sealed class FishWindowPriorityComparer : IComparer<FishWindowPriority>
        {
            public static readonly FishWindowPriorityComparer Instance = new();

            public int Compare(FishWindowPriority lhs, FishWindowPriority rhs)
            {
                if (!lhs.Applicable || !rhs.Applicable)
                {
                    return 0;
                }

                var durationComparison = lhs.EffectiveDuration.CompareTo(rhs.EffectiveDuration);
                if (durationComparison != 0)
                {
                    return durationComparison;
                }

                var endComparison = lhs.WindowEnd.CompareTo(rhs.WindowEnd);
                if (endComparison != 0)
                {
                    return endComparison;
                }

                return lhs.WindowStart.CompareTo(rhs.WindowStart);
            }
        }

        private static int GetAvailabilityPriority(GatherTarget target, TimeStamp now)
        {
            if (target.Time == TimeInterval.Invalid || target.Time == TimeInterval.Never)
            {
                return 3;
            }

            if (target.Time == TimeInterval.Always)
            {
                return 1;
            }

            return target.Time.InRange(now) ? 0 : 2;
        }

        private static TimeStamp GetAvailabilityStart(GatherTarget target, TimeStamp now)
        {
            if (target.Time == TimeInterval.Invalid || target.Time == TimeInterval.Never)
            {
                return TimeStamp.MaxValue;
            }

            return target.Time.InRange(now) ? TimeStamp.MinValue : target.Time.Start;
        }

        private static TimeStamp GetLegacyAvailabilityStart(GatherTarget target, TimeStamp now)
            => target.Time.InRange(now) ? TimeStamp.MinValue : target.Time.Start;

        private static FishWindowPriority GetFishWindowPriority(GatherTarget target, TimeStamp now)
        {
            if (target.Fish == null || target.Time == TimeInterval.Always || target.Time == TimeInterval.Invalid || target.Time == TimeInterval.Never)
            {
                return default;
            }

            var effectiveStart = target.Time.Start.Max(now);
            return new FishWindowPriority(true, target.Time.End - effectiveStart, target.Time.End, target.Time.Start);
        }

        private static string FormatFishTimingForDebug(in GatherTarget target, TimeStamp now)
        {
            if (target.Time == TimeInterval.Always)
            {
                return "always";
            }

            if (target.Time == TimeInterval.Invalid || target.Time == TimeInterval.Never)
            {
                return "invalid";
            }

            var effectiveStart = target.Time.Start.Max(now);
            var window = TimeInterval.DurationString(effectiveStart, target.Time.End, true);
            return target.Time.InRange(now)
                ? $"active, remaining={window}"
                : $"future, startsIn={TimeInterval.DurationString(target.Time.Start, now, true)}, window={window}";
        }

        private void LogFishPriorityOrder(TimeStamp now)
        {
            List<string>? prioritizedFish = null;
            foreach (var target in _gatherableItems)
            {
                if (target.Fish == null || target.Time == TimeInterval.Invalid || target.Time == TimeInterval.Never)
                {
                    continue;
                }

                prioritizedFish ??= [with(5)];
                prioritizedFish.Add($"{target.Item.Name[GatherBuddy.Language]} ({FormatFishTimingForDebug(target, now)})");
                if (prioritizedFish.Count == 5)
                {
                    break;
                }
            }

            if (prioritizedFish == null)
            {
                return;
            }

            GatherBuddy.Log.Debug($"[ActiveItemList] Fish priority order: {string.Join(" | ", prioritizedFish)}");
        }

        private static int CompareLegacyTargetOrder(GatherTarget lhs, GatherTarget rhs, TimeStamp now)
        {
            var timeComparison = GetLegacyAvailabilityStart(lhs, now).CompareTo(GetLegacyAvailabilityStart(rhs, now));
            if (timeComparison != 0)
            {
                return timeComparison;
            }

            return (lhs.Time == TimeInterval.Always).CompareTo(rhs.Time == TimeInterval.Always);
        }

        private static int CompareFishTargetOrder(GatherTarget lhs, GatherTarget rhs, TimeStamp now)
        {
            var availabilityComparison = GetAvailabilityPriority(lhs, now).CompareTo(GetAvailabilityPriority(rhs, now));
            if (availabilityComparison != 0)
            {
                return availabilityComparison;
            }

            var windowComparison = FishWindowPriorityComparer.Instance.Compare(GetFishWindowPriority(lhs, now), GetFishWindowPriority(rhs, now));
            if (windowComparison != 0)
            {
                return windowComparison;
            }

            return CompareLegacyTargetOrder(lhs, rhs, now);
        }

        private static List<GatherTarget> ApplyFishPriorityOrdering(List<GatherTarget> orderedTargets, TimeStamp now)
        {
            var fishSlots = new List<int>(orderedTargets.Count);
            var fishTargets = new List<GatherTarget>(orderedTargets.Count);
            foreach (var (target, index) in orderedTargets.WithIndex())
            {
                if (target.Fish == null)
                {
                    continue;
                }

                fishSlots.Add(index);
                fishTargets.Add(target);
            }

            if (fishTargets.Count < 2)
            {
                return orderedTargets;
            }

            fishTargets.Sort((lhs, rhs) => CompareFishTargetOrder(lhs, rhs, now));
            for (var i = 0; i < fishSlots.Count; ++i)
            {
                orderedTargets[fishSlots[i]] = fishTargets[i];
            }

            return orderedTargets;
        }

        private void OnActiveItemsChanged()
        {
            _activeItemsChanged = true;
        }

        private void RemoveExpiredVisited(TimeStamp adjustedServerTime)
        {
            foreach (var (loc, time) in _visitedTimedNodes)
            {
                if (time.End <= adjustedServerTime)
                {
                    _visitedTimedNodes.Remove(loc);
                }
            }
        }

        internal void DebugClearVisited()
        {
            _visitedTimedNodes.Clear();
            _exhaustedCloudedNodes.Clear();
            _forceUpdateUnconditionally = true;
        }

        public void ForceRefresh()
        {
            _forceUpdateUnconditionally = true;
        }

        /// <summary>
        /// Updates the list of items to gather based on the current territory and player levels.
        /// </summary>
        private void UpdateItemsToGather()
        {
            _wakeup.Reset();
            // Items are unlocked in tiers of 5 levels, so we round up to the nearest 5.
            var minerLevel = (DiscipleOfLand.MinerLevel + 5) / 5 * 5;
            var botanistLevel = (DiscipleOfLand.BotanistLevel + 5) / 5 * 5;
            var adjustedServerTime = _lastUpdateTime;
            var territoryId = _lastTerritoryId;
            var weatherId = _lastWeatherId;
            DateTime? nextAllowance = null;
            var preferredJob = GatherBuddy.Config.EffectivePreferredGatheringType().ToGroup();
            var currentJobType = Player.Job switch
            {
                16 /* MIN */ => GatheringType.Miner,
                17 /* BTN */ => GatheringType.Botanist,
                18 /* FSH */ => GatheringType.Fisher,
                _ => GatheringType.Unknown
            };

            // Group by item and select the best node.
            var bestByItem = new Dictionary<IGatherable, TargetCandidate>();
            foreach (var (item, quantity) in _listsManager.ActiveItems)
            {
                // Filter out items that are already gathered.
                if (!NeedsGathering((item, quantity)))
                {
                    continue;
                }

                // Fetch preferred location.
                var preferredLocation = _listsManager.GetPreferredLocation(item);
                var alternateFish = GatherableSources.FishingAlternative(item);
                var canUseFishing = alternateFish != null && _listsManager.CanUseAlternativeFishingSource(alternateFish);
                // Flatten node list and calculate the next uptime.
                foreach (var itemLocation in canUseFishing ? GatherableSources.Locations(item) : item.Locations)
                {
                    var location = itemLocation;
                    var source = location is FishingSpot && alternateFish != null ? alternateFish : item;
                    var time = location switch
                    {
                        GatheringNode node => node.Times.NextUptime(adjustedServerTime),
                        FishingSpot spot when source is Fish fish => UptimeManager.NextUptime(fish, spot.Territory, adjustedServerTime),
                        _ => throw new InvalidOperationException()
                    };

                    // If treasure map, only gather if the allowance is up.
                    if (item.IsTreasureMap && (nextAllowance ??= DiscipleOfLand.NextTreasureMapAllowance) > adjustedServerTime.DateTime)
                    {
                        time = TimeInterval.Invalid;
                    }

                    // Remove nodes that require the player to be on the home world.
                    if (RequiresHomeWorld(location) && !Functions.OnHomeWorld())
                    {
                        continue;
                    }

                    // Remove nodes with a level higher than the player can gather.
                    var levelAllowed = location.GatheringType.ToGroup() switch
                    {
                        GatheringType.Miner => (location as GatheringNode)!.Level <= minerLevel,
                        GatheringType.Botanist => (location as GatheringNode)!.Level <= botanistLevel,
                        _ => true
                    };
                    if (!levelAllowed)
                    {
                        continue;
                    }
                    if (canUseFishing && source is Gatherable gatherable && location.GatheringType.ToGroup() == currentJobType
                        && DiscipleOfLand.Perception < gatherable.GatheringData.PerceptionReq)
                        continue;

                    // Apply predators and mooch dependencies time restrictions.
                    time = IntersectMoochUptime(source, location, time, adjustedServerTime);
                    location = CorrectForPredatorLocation(source, location);
                    time = IntersectPredatorUptime(source, location, time, adjustedServerTime);
                    // Remove uptime for nodes that have already been gathered.
                    if (location is GatheringNode visitedNode
                        && (_visitedTimedNodes.ContainsKey(visitedNode) || _exhaustedCloudedNodes.Contains(visitedNode)))
                    {
                        time = TimeInterval.Invalid;
                    }

                    TrackTimedWindow(source, location, time, adjustedServerTime);
                    time = ApplyDepartureDelay(source, location, time, adjustedServerTime);
                    if (time != TimeInterval.Always && time != TimeInterval.Invalid && time != TimeInterval.Never)
                        _wakeup.Consider(time.Start.Time, adjustedServerTime.Time);

                    var candidate = new TargetCandidate
                    {
                        Item = source,
                        Location = location,
                        Time = time,
                        Quantity = quantity,
                        // Prioritize active nodes
                        Inactive = !time.InRange(adjustedServerTime),
                        // Prioritize preferred location, then preferred job, then current job, then the rest.
                        LocationPriority = GatherableSources.SameLocation(itemLocation, preferredLocation) ? 0
                            : preferredJob != GatheringType.Multiple && location.GatheringType.ToGroup() == preferredJob ? 1
                            : location.GatheringType.ToGroup() == currentJobType ? 2
                            : 3,
                        // Bring Shadow Nodes to the end
                        ShadowNode = location is FishingSpot shadowSpot && shadowSpot.IsShadowNode,
                        // Prioritize closest nodes in the current territory.
                        Distance = GetHorizontalSquaredDistanceToPlayer(location),
                    };

                    ref var best = ref CollectionsMarshal.GetValueRefOrAddDefault(bestByItem, item, out var exists);
                    if (!exists || CompareCandidates(ref candidate, ref best) < 0)
                    {
                        best = candidate;
                    }
                }
            }

            var sortLocation = GatherBuddy.Config.AutoGatherConfig.SortingMethod == AutoGatherConfig.SortingType.Location;
            var sortedTargets = new List<(GatherTarget Target, TimeStamp Start, bool Always, int NodeType, int Cost, bool JobChange, float Distance, int Index)>(bestByItem.Count);
            foreach (var candidate in bestByItem.Values)
            {
                var target = new GatherTarget(candidate.Item, candidate.Location, candidate.Time, candidate.Quantity);
                sortedTargets.Add((target,
                    // Put inactive timed nodes to the end, ordered by start time.
                    target.Time.InRange(adjustedServerTime) ? TimeStamp.MinValue : target.Time.Start,
                    // Bring active timed nodes to the front.
                    target.Time == TimeInterval.Always,
                    // Order by node type.
                    sortLocation ? target.Gatherable != null ? GetNodeTypeAsPriority(target.Gatherable) : 9 : 0,
                    // Then by teleportation cost.
                    sortLocation ? target.Location.Territory.Id == territoryId ? 0 : GetTeleportationCost(target.Location) : 0,
                    // Try not to change job within the same territory.
                    sortLocation && target.Location.GatheringType.ToGroup() != currentJobType,
                    // Then by distance to the player (for current territory).
                    sortLocation ? GetHorizontalSquaredDistanceToPlayer(target.Location) : 0f,
                    sortedTargets.Count));
            }

            sortedTargets.Sort(static (lhs, rhs) =>
            {
                var order = lhs.Start.CompareTo(rhs.Start);
                if (order != 0)
                {
                    return order;
                }

                order = lhs.Always.CompareTo(rhs.Always);
                if (order != 0)
                {
                    return order;
                }

                order = lhs.NodeType.CompareTo(rhs.NodeType);
                if (order != 0)
                {
                    return order;
                }

                order = lhs.Cost.CompareTo(rhs.Cost);
                if (order != 0)
                {
                    return order;
                }

                order = lhs.JobChange.CompareTo(rhs.JobChange);
                if (order != 0)
                {
                    return order;
                }

                order = lhs.Distance.CompareTo(rhs.Distance);
                return order != 0 ? order : lhs.Index.CompareTo(rhs.Index);
            });

            var targets = new List<GatherTarget>(sortedTargets.Count);
            foreach (var sorted in sortedTargets)
            {
                targets.Add(sorted.Target);
            }

            GatherTarget[] replacement;
            if (Diadem.IsInside)
            {
                var frontDiadem = true;
                var frontUmbral = false;
                // Bring the current-weather umbral items to the front.
                // Within the leading Diadem items, move umbral items without matching weather to the back.
                var targetsDiadem = targets
                    .Select(x => (Target: x, Priority: GetDiademPriority(x, ref frontDiadem, ref frontUmbral)))
                    .OrderBy(x => x.Priority)
                    .Select(x => x.Target);
                replacement = ApplyFishPriorityOrdering(targetsDiadem.ToList(), adjustedServerTime).ToArray();
            }
            else
            {
                replacement = ApplyFishPriorityOrdering(targets, adjustedServerTime).ToArray();
            }
            _gatherableItems.Clear();
            _gatherableItems.AddRange(replacement);
            LogFishPriorityOrder(adjustedServerTime);

            GatherBuddy.Log.Verbose($"Gatherable items: ({_gatherableItems.Count}): {string.Join(", ", _gatherableItems.ConvertAll(x => x.Item.Name.ToString()))}.");
        }

        private readonly TimedNodeWakeup _wakeup = new();
        private readonly TimedNodeOpenTracker<(uint Node, long Open), string> _openTracker = new();

        // Registers a timed-node window (before the departure delay is applied) so its real opening is logged and
        // the scheduler wakes at every opening and departure threshold, even for candidates that lose the ranking.
        private void TrackTimedWindow(IGatherable item, ILocation location, TimeInterval time, TimeStamp adjustedNow)
        {
            if (location is not GatheringNode { NodeType: NodeType.Unspoiled or NodeType.Ephemeral or NodeType.Legendary } node
                || time == TimeInterval.Always || time == TimeInterval.Invalid || time == TimeInterval.Never)
                return;

            long open = time.Start, close = time.End;
            var precogMs = GatherBuddy.Config.AutoGatherConfig.TimedNodePrecog * 1000L;
            var realNow = GatherBuddy.Time.ServerTime.Time;
            var info = $"{item.Name} at node {node.Id} ({node.NodeType}): window {ServerClock(open)}-{ServerClock(close)} server";
            if (_openTracker.Track((node.Id, open), info, open, realNow))
                GatherBuddy.Log.Debug($"[TimedNode] Already open when first seen: {info}; opened {(realNow - open) / 1000}s ago.");
            // Real opening, expressed in adjusted (precog) time, so the list refreshes exactly when the node opens.
            _wakeup.Consider(open + precogMs, adjustedNow.Time);
        }

        private void LogOpenedWindows()
        {
            var realNow = GatherBuddy.Time.ServerTime.Time;
            foreach (var (key, info, open) in _openTracker.TakeOpened(realNow))
            {
                var retained = _gatherableItems.Exists(x => x.Node?.Id == key.Node);
                var eligible = _gatherableItems.Exists(x => x.Node?.Id == key.Node && x.Time.InRange(_lastUpdateTime));
                GatherBuddy.Log.Debug($"[TimedNode] Opened: {info}; opened {ServerClock(open)} server, logged {(realNow - open) / 1000.0:0.0}s after opening; "
                  + $"in list: {(retained ? "yes" : "no")}, eligible to gather now: {(eligible ? "yes" : "no (delay or lower priority)")}.");
            }
        }

        // Each log line is written once per node window.
        private static readonly HashSet<(uint Node, long Open, byte Kind)> LoggedDepartures = [];

        private static bool LogOnce(uint node, long open, byte kind)
        {
            if (LoggedDepartures.Count > 500)
                LoggedDepartures.Clear();
            return LoggedDepartures.Add((node, open, kind));
        }

        private static string ServerClock(long ms)
            => new TimeStamp(ms).DateTime.ToString("HH:mm:ss");

        // The delay is measured from the node window's opening time, so a restart mid-window only waits for what is left.
        private static TimeInterval ApplyDepartureDelay(IGatherable item, ILocation location, TimeInterval time, TimeStamp now)
        {
            var config = GatherBuddy.Config.AutoGatherConfig;
            if (config.TimedNodeDepartureDelay <= 0
                || location is not GatheringNode { NodeType: NodeType.Unspoiled or NodeType.Ephemeral or NodeType.Legendary } node
                || time == TimeInterval.Always || time == TimeInterval.Invalid || time == TimeInterval.Never)
                return time;

            long open = time.Start, close = time.End;
            if (!TimedNodeDeparture.TryShiftStart(open, close, config.TimedNodeDepartureDelay, config.TimedNodePrecog, out var start))
            {
                if (LogOnce(node.Id, open, 0))
                    GatherBuddy.Log.Debug($"[TimedNodeDelay] Skipped {item.Name} at node {node.Id} ({node.NodeType}): window {ServerClock(open)}-{ServerClock(close)} server, "
                      + $"delay {config.TimedNodeDepartureDelay}s + precog {config.TimedNodePrecog}s would depart at {ServerClock(open + config.TimedNodeDepartureDelay * 1000L)}, at or after the window closes.");
                return TimeInterval.Invalid;
            }

            if (LogOnce(node.Id, open, 1))
                GatherBuddy.Log.Debug($"[TimedNodeDelay] Scheduled {item.Name} at node {node.Id} ({node.NodeType}): window {ServerClock(open)}-{ServerClock(close)} server, "
                  + $"delay {config.TimedNodeDepartureDelay}s, precog {config.TimedNodePrecog}s, departure {ServerClock(start - config.TimedNodePrecog * 1000L)} server (open + delay).");
            if (now.Time >= start && now.Time < close && LogOnce(node.Id, open, 2))
                GatherBuddy.Log.Debug($"[TimedNodeDelay] Delay elapsed for {item.Name} at node {node.Id}: travel is now allowed {System.Math.Max(0, (now.Time - open) / 1000 - config.TimedNodePrecog)}s after the window opened.");
            return new TimeInterval(new TimeStamp(start), time.End);
        }

        /// <summary>Real opening of a target's window: undoes the departure-delay shift applied to timed nodes.</summary>
        internal static TimeStamp ActualOpen(GatherTarget target)
        {
            var config = GatherBuddy.Config.AutoGatherConfig;
            if (config.TimedNodeDepartureDelay <= 0
                || target.Node is not { NodeType: NodeType.Unspoiled or NodeType.Ephemeral or NodeType.Legendary }
                || target.Time == TimeInterval.Always || target.Time == TimeInterval.Invalid || target.Time == TimeInterval.Never)
                return target.Time.Start;
            return new TimeStamp(target.Time.Start.Time - (config.TimedNodeDepartureDelay + (long)config.TimedNodePrecog) * 1000);
        }

        /// <summary>Logs once per window when Auto Gather actually picks a delayed timed node as its target.</summary>
        internal static void LogTimedTargetStarted(GatherTarget target, TimeStamp now)
        {
            var config = GatherBuddy.Config.AutoGatherConfig;
            if (config.TimedNodeDepartureDelay <= 0
                || target.Node is not { NodeType: NodeType.Unspoiled or NodeType.Ephemeral or NodeType.Legendary } node
                || target.Time == TimeInterval.Always || target.Time == TimeInterval.Invalid || !target.Time.InRange(now))
                return;

            var open = (long)target.Time.Start - (config.TimedNodeDepartureDelay + (long)config.TimedNodePrecog) * 1000;
            if (LogOnce(node.Id, open, 3))
                GatherBuddy.Log.Debug($"[TimedNodeDelay] Targeting {target.Item.Name} at node {node.Id} ({node.NodeType}): window opened {ServerClock(open)} server, "
                  + $"{System.Math.Max(0, (now.Time - open) / 1000 - config.TimedNodePrecog)}s ago (configured delay {config.TimedNodeDepartureDelay}s).");
        }

        private struct TargetCandidate
        {
            public IGatherable Item;
            public ILocation Location;
            public TimeInterval Time;
            public uint Quantity;
            public bool Inactive;
            public int LocationPriority;
            public bool ShadowNode;
            public float Distance;
            public int? AetheryteOrder;
        }

        private int CompareCandidates(ref TargetCandidate lhs, ref TargetCandidate rhs)
        {
            var order = lhs.Inactive.CompareTo(rhs.Inactive);
            if (order != 0)
            {
                return order;
            }

            order = lhs.LocationPriority.CompareTo(rhs.LocationPriority);
            if (order != 0)
            {
                return order;
            }

            order = lhs.ShadowNode.CompareTo(rhs.ShadowNode);
            if (order != 0)
            {
                return order;
            }

            order = lhs.Distance.CompareTo(rhs.Distance);
            if (order != 0)
            {
                return order;
            }

            order = rhs.Time.End.CompareTo(lhs.Time.End);
            if (order != 0)
            {
                return order;
            }

            lhs.AetheryteOrder ??= GetAetheryteOrder(lhs.Location);
            rhs.AetheryteOrder ??= GetAetheryteOrder(rhs.Location);
            return lhs.AetheryteOrder.Value.CompareTo(rhs.AetheryteOrder.Value);
        }

        private int GetAetheryteOrder(ILocation location)
            => GatherBuddy.Config.AetherytePreference switch
            {
                AetherytePreference.Distance => AutoGather.FindClosestAetheryte(location)
                        ?.WorldDistance(location.Territory.Id, location.IntegralXCoord, location.IntegralYCoord)
                 ?? int.MaxValue,
                AetherytePreference.Cost => GetTeleportationCost(location),
                _ => 0
            };

        private ILocation CorrectForPredatorLocation(IGatherable item, ILocation location)
        {
            if (item is not Fish fish || fish.Predators.Length == 0)
            {
                return location;
            }

            var shadowSpot = fish.FishingSpots.Find(spot => spot.IsShadowNode);
            if (shadowSpot == null)
            {
                return location;
            }

            if (_autoGather.IsSwimmingShadowsAvailable(shadowSpot))
            {
                GatherBuddy.Log.Debug($"[ActiveItemList] Swimming Shadows available for {fish.Name[GatherBuddy.Language]}, using shadow node");
                return shadowSpot;
            }

            if (shadowSpot.ParentNode != null)
            {
                GatherBuddy.Log.Debug($"[ActiveItemList] Swimming Shadows unavailable for {fish.Name[GatherBuddy.Language]}, using parent node");
                return shadowSpot.ParentNode;
            }

            return location;
        }

        private static bool RequiresHomeWorld(ILocation loc)
        {
            if (loc is GatheringNode node)
            {
                return node.NodeType == NodeType.Legendary
                 || node.NodeType == NodeType.Unspoiled
                 || node.Territory == Diadem.Territory;
            }
            else
            {
                return false;
            }
        }

        private static TimeInterval IntersectPredatorUptime(IGatherable item, ILocation location, TimeInterval time, TimeStamp now)
        {
            if (item is not Fish fish || fish.Predators.Length == 0)
            {
                return time;
            }

            var territory = location switch
            {
                FishingSpot spot => spot.Territory,
                _ => Territory.Invalid
            };

            if (territory == Territory.Invalid)
            {
                GatherBuddy.Log.Debug($"[ActiveItemList] Could not determine territory for {fish.Name[GatherBuddy.Language]}");
                return time;
            }

            foreach (var (predatorFish, _) in fish.Predators)
            {
                var predatorUptime = UptimeManager.NextUptime(predatorFish, territory, now);

                if (predatorUptime != TimeInterval.Always)
                {
                    time = time.Overlap(predatorUptime);
                }
            }

            return time == TimeInterval.Never ? TimeInterval.Invalid : time;
        }

        private static TimeInterval IntersectMoochUptime(IGatherable item, ILocation location, TimeInterval time, TimeStamp now)
        {
            if (item is not Fish fish || fish.Mooches.Length == 0)
            {
                return time;
            }

            var territory = location switch
            {
                FishingSpot spot => spot.Territory,
                _ => Territory.Invalid
            };

            if (territory == Territory.Invalid)
            {
                GatherBuddy.Log.Debug($"[ActiveItemList] Could not determine territory for {fish.Name[GatherBuddy.Language]}");
                return time;
            }

            foreach (var moochFish in fish.Mooches)
            {
                var moochUptime = UptimeManager.NextUptime(moochFish, territory, now);

                if (moochUptime != TimeInterval.Always)
                {
                    time = time.Overlap(moochUptime);
                }
            }

            return time == TimeInterval.Never ? TimeInterval.Invalid : time;
        }

        private static float GetHorizontalSquaredDistanceToPlayer(ILocation node)
        {
            if (node.Territory.Id != Dalamud.ClientState.TerritoryType)
            {
                return float.MaxValue;
            }

            var player = Player.Object;
            if (player == null)
            {
                return float.MaxValue;
            }
            // Node coordinates are map coordinates multiplied by 100.
            var playerPos3D = player.GetMapCoordinates();
            var playerPos = new Vector2(playerPos3D.X * 100f, playerPos3D.Y * 100f);
            return Vector2.DistanceSquared(new Vector2(node.IntegralXCoord, node.IntegralYCoord), playerPos);
        }

        /// <summary>
        /// For sorting items in the following order: Legendary, Unspoiled, Ephemeral, Regular.
        /// </summary>
        private static int GetNodeTypeAsPriority(Gatherable item)
        {
            return item.NodeType switch
            {
                NodeType.Legendary => 0,
                NodeType.Unspoiled => 1,
                NodeType.Ephemeral => 2,
                NodeType.Clouded => 3,
                NodeType.Regular => 9,
                _ => 99,
            };
        }

        private int GetTeleportationCost(ILocation location)
        {
            var aetheryte = AutoGather.FindClosestAetheryte(location);
            if (aetheryte == null)
            {
                return int.MaxValue; // If there's no aetheryte, put it at the end
            }

            return _teleportationCosts.GetValueOrDefault(aetheryte.Id, int.MaxValue);
        }

        /// <summary>
        /// Stores teleportation costs in the dictionary.
        /// </summary>
        private bool TryUpdateTeleportationCosts()
        {
            if (!TeleportData.TryGetCosts(out var replacement) || replacement == null) return false;
            _teleportationCosts = replacement;
            return true;
        }

        /// <summary>
        /// Returns true in the following cases:
        /// 1) The active item list has changed.
        /// 2) The Eorzea hour has changed.
        /// 3) The territory has changed.
        /// 4) The player has gathered enough of an item or it can no longer be gathered in the current territory.
        /// </summary>
        /// <returns>
        /// True if an update is needed; otherwise, false.
        /// </returns>
        private bool IsUpdateNeeded()
        {
            var adjustedServerTime = AutoGather.AdjustedServerTime;
            var currentJob = Player.Job switch
            {
                16 /* MIN */ => GatheringType.Miner,
                17 /* BTN */ => GatheringType.Botanist,
                18 /* FSH */ => GatheringType.Fisher,
                _ => GatheringType.Unknown
            };

            if (_activeItemsChanged
                || _forceUpdateUnconditionally
                || _lastUpdateTime.TotalEorzeaHours() != adjustedServerTime.TotalEorzeaHours()
                || HasAvailabilityChanged(adjustedServerTime)
                || _wakeup.IsDue(adjustedServerTime.Time)
                || _lastTerritoryId != Dalamud.ClientState.TerritoryType
                || Diadem.IsInside && _lastWeatherId != EnhancedCurrentWeather.GetCurrentWeatherId()
                || _lastJob != currentJob)
            {
                return true;
            }

            return false;
        }

        private bool HasAvailabilityChanged(TimeStamp adjustedServerTime)
        {
            foreach (var target in _gatherableItems)
            {
                if (target.Time.InRange(_lastUpdateTime) != target.Time.InRange(adjustedServerTime))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Updates the active item list, teleportation costs, and clears expired visited nodes.
        /// </summary>
        private bool DoUpdate()
        {
            _timedPriority.Invalidate();
            // Do not consume dirty/time/territory markers when native data must be
            // deferred. The exact same territory remains eligible for retry.
            if (!TryUpdateTeleportationCosts()) return false;
            var territoryId        = Dalamud.ClientState.TerritoryType;
            var weatherId          = Diadem.IsInside ? EnhancedCurrentWeather.GetCurrentWeatherId() : 0;
            var adjustedServerTime = AutoGather.AdjustedServerTime;
            var eorzeaHour         = adjustedServerTime.TotalEorzeaHours();
            var lastTerritoryId    = _lastTerritoryId;
            var lastWeatherId      = _lastWeatherId;
            var lastUpdateTime     = _lastUpdateTime;
            var lastJob            = _lastJob;
            var lastEorzeaHour     = _lastUpdateTime.TotalEorzeaHours();
            var currentJob = Player.Job switch
            {
                16 /* MIN */ => GatheringType.Miner,
                17 /* BTN */ => GatheringType.Botanist,
                18 /* FSH */ => GatheringType.Fisher,
                _ => GatheringType.Unknown
            };

            _activeItemsChanged = false;
            _forceUpdateUnconditionally = false;
            _lastUpdateTime = adjustedServerTime;
            _lastTerritoryId = territoryId;
            _lastWeatherId = weatherId;
            _lastJob = currentJob;

            if (lastWeatherId != weatherId)
            {
                _consumedCloudedNode = false;
                _exhaustedCloudedNodes.Clear();
            }

            if (eorzeaHour != lastEorzeaHour)
            {
                RemoveExpiredVisited(adjustedServerTime);
            }

            try { UpdateItemsToGather(); }
            catch
            {
                _forceUpdateUnconditionally = true;
                _lastTerritoryId = lastTerritoryId;
                _lastWeatherId = lastWeatherId;
                _lastUpdateTime = lastUpdateTime;
                _lastJob = lastJob;
                throw; // Keep managed failures retryable; do not swallow native access violations.
            }
            return true;
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        internal void Reset()
        {
            _exhaustedCloudedNodes.Clear();
            _lastTerritoryId = 0;
            _lastWeatherId = 0;
            _lastUpdateTime = TimeStamp.MinValue;
            _gatherableItems.Clear();
            _gatherableItems.TrimExcess();
            _teleportationCosts = new Dictionary<uint, int>();
            _timedPriority.Invalidate();
        }

        private int GetDiademPriority(in GatherTarget target, ref bool frontDiadem, ref bool frontUmbral)
        {
            // Priority (lower values come first):
            // 0 = Umbral items that match the current weather (rush to the node).
            // 1 = Diadem regular item within the leading Diadem block (gather while waiting for weather).
            // 2 = Trailing Diadem regular items, if there were umbral items in front (gather while waiting for weather).
            // 3 = Umbral items that do NOT match the current weather, within the leading Diadem block (wait for weather).
            // 4 = All other trailing non-Diadem items and everything after that (leave The Diadem).

            if (target.Location.Territory != Diadem.Territory)
            {
                // Non-Diadem item.
                frontDiadem = false;
                return 4;
            }

            var requiredWeather = target.Item.UmbralWeather.Id; // 0 if not umbral (Weather.Invalid)

            if (requiredWeather != 0)
            {
                frontUmbral |= frontDiadem;
                return _lastWeatherId == requiredWeather && !(_consumedCloudedNode && target.Node != null) ? 0 : (frontDiadem ? 3 : 4);
            }

            return frontDiadem ? 1 : (frontUmbral ? 2 : 4);
        }

        public void Dispose()
        {
            _listsManager?.ActiveItemsChanged -= OnActiveItemsChanged;
        }
    }



    public readonly record struct GatherTarget(IGatherable Item, ILocation Location, TimeInterval Time, uint Quantity)
    {
        public GatheringNode? Node
            => Location as GatheringNode;

        public Gatherable? Gatherable
            => Item as Gatherable;

        public FishingSpot? FishingSpot
            => Location as FishingSpot;

        public Fish? Fish
            => Item as Fish;
    }
}
