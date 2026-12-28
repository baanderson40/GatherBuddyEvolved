using GatherBuddy.Plugin.Navigation;
using GatherBuddy.Utility;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value
namespace GatherBuddy.Plugin
{
    internal static class IPCSubscriber
    {
        public static bool IsReady(string pluginName)
            => ReflectionHelpers.IsPluginLoaded(pluginName);
    }

    internal static class NavReborn
    {
        internal static bool Enabled
            => IPCSubscriber.IsReady("NavReborn");

        internal static class Mesh
        {
            static Mesh()
            {
                EzIPC.Init(typeof(Mesh), "NavReborn");
                Debug.Assert(IsReady != null);
                Debug.Assert(BuildProgress != null);
                Debug.Assert(Reload != null);
                Debug.Assert(Rebuild != null);
            }

            [EzIPC("NavReborn.Mesh.IsReady", applyPrefix: false)]
            internal static readonly Func<bool> IsReady;

            [EzIPC("NavReborn.Mesh.BuildProgress", applyPrefix: false)]
            internal static readonly Func<float> BuildProgress;

            [EzIPC("NavReborn.Mesh.Reload", applyPrefix: false)]
            internal static readonly Func<bool> Reload;

            [EzIPC("NavReborn.Mesh.Rebuild", applyPrefix: false)]
            internal static readonly Func<bool> Rebuild;
        }

        internal static class Pathfind
        {
            static Pathfind()
            {
                EzIPC.Init(typeof(Pathfind), "NavReborn");
                Debug.Assert(Compute != null);
                Debug.Assert(ComputeInRange != null);
                Debug.Assert(ComputeCancelable != null);
                Debug.Assert(CancelAll != null);
                Debug.Assert(IsInProgress != null);
                Debug.Assert(QueuedCount != null);
            }

            [EzIPC("NavReborn.Pathfind.Compute", applyPrefix: false)]
            internal static readonly Func<Vector3, Vector3, bool, Task<List<Vector3>>> Compute;

            [EzIPC("NavReborn.Pathfind.ComputeInRange", applyPrefix: false)]
            internal static readonly Func<Vector3, Vector3, bool, float, Task<List<Vector3>>> ComputeInRange;

            [EzIPC("NavReborn.Pathfind.ComputeCancelable", applyPrefix: false)]
            internal static readonly Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> ComputeCancelable;

            [EzIPC("NavReborn.Pathfind.CancelAll", applyPrefix: false)]
            internal static readonly Action CancelAll;

            [EzIPC("NavReborn.Pathfind.IsInProgress", applyPrefix: false)]
            internal static readonly Func<bool> IsInProgress;

            [EzIPC("NavReborn.Pathfind.QueuedCount", applyPrefix: false)]
            internal static readonly Func<int> QueuedCount;
        }

        internal static class Query
        {
            internal static class Mesh
            {
                static Mesh()
                {
                    EzIPC.Init(typeof(Mesh), "NavReborn");
                    Debug.Assert(FindNearestPoint != null);
                    Debug.Assert(FindPointOnFloor != null);
                }

                [EzIPC("NavReborn.Query.Mesh.FindNearestPoint", applyPrefix: false)]
                internal static readonly Func<Vector3, float, float, bool, Vector3?> FindNearestPoint;

                [EzIPC("NavReborn.Query.Mesh.FindPointOnFloor", applyPrefix: false)]
                internal static readonly Func<Vector3, float, bool, Vector3?> FindPointOnFloor;
            }
        }

        internal static class Move
        {
            static Move()
            {
                EzIPC.Init(typeof(Move), "NavReborn");
                Debug.Assert(To != null);
                Debug.Assert(ToInRange != null);
                Debug.Assert(FollowWaypoints != null);
                Debug.Assert(Stop != null);
                Debug.Assert(IsFollowing != null);
                Debug.Assert(IsPathfinding != null);
                Debug.Assert(WaypointCount != null);
                Debug.Assert(GetWaypoints != null);
                Debug.Assert(GetMovementAllowed != null);
                Debug.Assert(SetMovementAllowed != null);
                Debug.Assert(GetWaypointTolerance != null);
                Debug.Assert(SetWaypointTolerance != null);
            }

            [EzIPC("NavReborn.Move.To", applyPrefix: false)]
            internal static readonly Func<Vector3, bool, bool> To;

            [EzIPC("NavReborn.Move.ToInRange", applyPrefix: false)]
            internal static readonly Func<Vector3, bool, float, bool> ToInRange;

            [EzIPC("NavReborn.Move.FollowWaypoints", applyPrefix: false)]
            internal static readonly Action<List<Vector3>, bool> FollowWaypoints;

            [EzIPC("NavReborn.Move.Stop", applyPrefix: false)]
            internal static readonly Action Stop;

            [EzIPC("NavReborn.Move.IsFollowing", applyPrefix: false)]
            internal static readonly Func<bool> IsFollowing;

            [EzIPC("NavReborn.Move.IsPathfinding", applyPrefix: false)]
            internal static readonly Func<bool> IsPathfinding;

            [EzIPC("NavReborn.Move.WaypointCount", applyPrefix: false)]
            internal static readonly Func<int> WaypointCount;

            [EzIPC("NavReborn.Move.GetWaypoints", applyPrefix: false)]
            internal static readonly Func<List<Vector3>> GetWaypoints;

            [EzIPC("NavReborn.Move.GetMovementAllowed", applyPrefix: false)]
            internal static readonly Func<bool> GetMovementAllowed;

            [EzIPC("NavReborn.Move.SetMovementAllowed", applyPrefix: false)]
            internal static readonly Action<bool> SetMovementAllowed;

            [EzIPC("NavReborn.Move.GetWaypointTolerance", applyPrefix: false)]
            internal static readonly Func<float> GetWaypointTolerance;

            [EzIPC("NavReborn.Move.SetWaypointTolerance", applyPrefix: false)]
            internal static readonly Action<float> SetWaypointTolerance;
        }

        internal static class Config
        {
            static Config()
            {
                EzIPC.Init(typeof(Config), "NavReborn");
                Debug.Assert(GetAutoLoad != null);
                Debug.Assert(SetAutoLoad != null);
                Debug.Assert(GetAlignCamera != null);
                Debug.Assert(SetAlignCamera != null);
                Debug.Assert(GetShowDTR != null);
                Debug.Assert(SetShowDTR != null);
            }

            [EzIPC("NavReborn.Config.GetAutoLoad", applyPrefix: false)]
            internal static readonly Func<bool> GetAutoLoad;

            [EzIPC("NavReborn.Config.SetAutoLoad", applyPrefix: false)]
            internal static readonly Action<bool> SetAutoLoad;

            [EzIPC("NavReborn.Config.GetAlignCamera", applyPrefix: false)]
            internal static readonly Func<bool> GetAlignCamera;

            [EzIPC("NavReborn.Config.SetAlignCamera", applyPrefix: false)]
            internal static readonly Action<bool> SetAlignCamera;

            [EzIPC("NavReborn.Config.GetShowDTR", applyPrefix: false)]
            internal static readonly Func<bool> GetShowDTR;

            [EzIPC("NavReborn.Config.SetShowDTR", applyPrefix: false)]
            internal static readonly Action<bool> SetShowDTR;
        }

        internal static class Window
        {
            static Window()
            {
                EzIPC.Init(typeof(Window), "NavReborn");
                Debug.Assert(IsOpen != null);
                Debug.Assert(SetOpen != null);
            }

            [EzIPC("NavReborn.Window.IsOpen", applyPrefix: false)]
            internal static readonly Func<bool> IsOpen;

            [EzIPC("NavReborn.Window.SetOpen", applyPrefix: false)]
            internal static readonly Action<bool> SetOpen;
        }
    }

    /// <summary>
    /// GBE-wide navigation facade. Every call site uses this class; the provider is picked from the saved
    /// <see cref="NavigationBackendPreference"/>: Auto uses MappingTheRealm then NavReborn (vnavmesh only explicitly), explicit choices are strict.
    /// MappingTheRealm is reached through its native IPC only (<see cref="MappingTheRealmNative"/>).
    /// </summary>
    internal static class VNavmesh
    {
        private const long BackendCacheTtlMs = 1000;
        private static int _cachedBackend;
        private static long _backendCacheTicks;
        private static NavigationBackendDecision _decision;
        private static NavBackend _lastLoggedBackend = (NavBackend)(-1);

        internal static NavigationBackendPreference Preference
            => NavigationBackendSelector.Normalize(global::GatherBuddy.GatherBuddy.Config?.NavigationBackend ?? NavigationBackendPreference.Auto);

        /// <summary>MappingTheRealm is the active backend (native IPC).</summary>
        internal static bool IsMappingTheRealm
            => ActiveBackend == NavBackend.MappingTheRealm;

        internal static NavBackend ActiveBackend
        {
            get
            {
                var now = Environment.TickCount64;
                var lastCheck = Volatile.Read(ref _backendCacheTicks);
                if (lastCheck != 0 && now - lastCheck < BackendCacheTtlMs)
                {
                    return (NavBackend)Volatile.Read(ref _cachedBackend);
                }

                var current = (NavBackend)Volatile.Read(ref _cachedBackend);
                var availability = new NavigationProviderAvailability(NavReborn.Enabled, Raw.Enabled,
                    MappingTheRealmNative.Available, MappingTheRealmNative.Problem);
                var decision = NavigationBackendSelector.Decide(Preference, availability, current, IsBackendBusy(current));
                _decision = decision;
                Volatile.Write(ref _cachedBackend, (int)decision.Backend);
                Volatile.Write(ref _backendCacheTicks, now);
                if (decision.Backend != _lastLoggedBackend)
                {
                    _lastLoggedBackend = decision.Backend;
                    global::GatherBuddy.GatherBuddy.Log.Debug($"[Navigation] Active backend: {NavigationBackendSelector.DisplayName(decision.Backend)} "
                      + $"(preference {NavigationBackendSelector.DisplayName(Preference)}){(decision.UnavailableReason is { } r ? $"; {r}" : string.Empty)}");
                }

                return decision.Backend;
            }
        }

        /// <summary>Owned work on <paramref name="backend"/> that must settle before switching providers.</summary>
        private static bool IsBackendBusy(NavBackend backend)
        {
            try
            {
                return backend switch
                {
                    NavBackend.NavReborn => NavReborn.Move.IsFollowing() || NavReborn.Move.IsPathfinding() || NavReborn.Pathfind.IsInProgress(),
                    NavBackend.VNavmesh => Raw.Path.IsRunning() || Raw.SimpleMove.PathfindInProgress() || Raw.Nav.PathfindInProgress(),
                    NavBackend.MappingTheRealm => MappingTheRealmNative.Movement.IsBusy || MappingTheRealmNative.HasOutstandingQueries,
                    _ => false,
                };
            }
            catch
            {
                return false;
            }
        }

        internal static bool Enabled
            => ActiveBackend != NavBackend.None;

        internal static string ActivePluginName
            => NavigationBackendSelector.DisplayName(ActiveBackend);

        /// <summary>Why no provider is active, or null.</summary>
        internal static string? UnavailableReason
        {
            get
            {
                _ = ActiveBackend;
                return _decision.UnavailableReason;
            }
        }

        /// <summary>A preference change waits for owned movement on the current provider to settle.</summary>
        internal static bool SwitchPending
        {
            get
            {
                _ = ActiveBackend;
                return _decision.SwitchPending;
            }
        }

        internal static string DesiredPluginName
        {
            get
            {
                _ = ActiveBackend;
                return NavigationBackendSelector.DisplayName(_decision.Desired);
            }
        }

        internal static string StatusText()
        {
            var active = ActiveBackend;
            var text = active == NavBackend.None
                ? UnavailableReason ?? "No navigation plugin available."
                : $"Active: {ActivePluginName}. {Nav.ReadinessText()}";
            if (SwitchPending)
                text += $" Switching to {DesiredPluginName} after the current move settles.";
            if (active == NavBackend.MappingTheRealm)
                text += $" Move: {MappingTheRealmNative.Movement.Status}.";
            return text;
        }

        /// <summary>
        /// "Don't start or hand off while anything navigates": the active provider's own busy flags, plus any MappingTheRealm
        /// route (user /mtr routes and teleports included) even when a legacy provider is selected.
        /// </summary>
        internal static bool IsNavigationBusy()
        {
            if (Enabled && (Path.IsRunning() || SimpleMove.PathfindInProgress() || Nav.PathfindInProgress()))
                return true;
            return MappingTheRealmNative.Available && (MappingTheRealmNative.IsPathing() || MappingTheRealmNative.IsMoving());
        }

        /// <summary>
        /// MappingTheRealm moves the character for someone else: a route GBE does not own (user /mtr route, another plugin), or
        /// standalone MTR movement with no route (<c>/mtr moveto</c>) while GBE has no movement of its own. Never stopped by GBE.
        /// </summary>
        internal static bool IsForeignRouteActive()
        {
            if (!MappingTheRealmNative.Available)
                return false;
            if (MappingTheRealmNative.IsForeignRouteActive())
                return true;
            // GBE's own movement on any backend (vnavmesh may be MTR's legacy bridge), including an MTR move still settling.
            var own = MappingTheRealmNative.Movement.IsBusy || Enabled && (Path.IsRunning() || SimpleMove.PathfindInProgress());
            return MappingTheRealmNative.IsForeignMovementActive(own);
        }

        private static uint Territory
            => global::GatherBuddy.Dalamud.ClientState.TerritoryType;
        private static class Raw
        {
        internal static bool Enabled
            => IPCSubscriber.IsReady("vnavmesh");

        internal static class Nav
        {
            static Nav()
            {
                EzIPC.Init(typeof(Nav), "vnavmesh");
                Debug.Assert(IsReady != null);
                Debug.Assert(BuildProgress != null);
                Debug.Assert(Reload != null);
                Debug.Assert(Rebuild != null);
                Debug.Assert(Pathfind != null);
                Debug.Assert(PathfindWithTolerance != null);
                Debug.Assert(PathfindCancelable != null);
                Debug.Assert(PathfindCancelAll != null);
                Debug.Assert(PathfindInProgress != null);
                Debug.Assert(PathfindNumQueued != null);
                Debug.Assert(IsAutoLoad != null);
                Debug.Assert(SetAutoLoad != null);
            }

            [EzIPC("vnavmesh.Nav.IsReady", applyPrefix: false)]
            internal static readonly Func<bool> IsReady;

            [EzIPC("vnavmesh.Nav.BuildProgress", applyPrefix: false)]
            internal static readonly Func<float> BuildProgress;

            [EzIPC("vnavmesh.Nav.Reload", applyPrefix: false)]
            internal static readonly Func<bool> Reload;

            [EzIPC("vnavmesh.Nav.Rebuild", applyPrefix: false)]
            internal static readonly Func<bool> Rebuild;

            [EzIPC("vnavmesh.Nav.Pathfind", applyPrefix: false)]
            internal static readonly Func<Vector3, Vector3, bool, Task<List<Vector3>>> Pathfind;

            [EzIPC("vnavmesh.Nav.PathfindWithTolerance", applyPrefix: false)]
            internal static readonly Func<Vector3, Vector3, bool, float, Task<List<Vector3>>> PathfindWithTolerance;

            [EzIPC("vnavmesh.Nav.PathfindCancelable", applyPrefix: false)]
            internal static readonly Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> PathfindCancelable;

            [EzIPC("vnavmesh.Nav.PathfindCancelAll", applyPrefix: false)]
            internal static readonly Action PathfindCancelAll;

            [EzIPC("vnavmesh.Nav.PathfindInProgress", applyPrefix: false)]
            internal static readonly Func<bool> PathfindInProgress;

            [EzIPC("vnavmesh.Nav.PathfindNumQueued", applyPrefix: false)]
            internal static readonly Func<int> PathfindNumQueued;

            [EzIPC("vnavmesh.Nav.IsAutoLoad", applyPrefix: false)]
            internal static readonly Func<bool> IsAutoLoad;

            [EzIPC("vnavmesh.Nav.SetAutoLoad", applyPrefix: false)]
            internal static readonly Action<bool> SetAutoLoad;
        }

        internal static class Query
        {
            internal static class Mesh
            {
                static Mesh()
                {
                    EzIPC.Init(typeof(Mesh), "vnavmesh");
                    Debug.Assert(NearestPoint != null);
                    Debug.Assert(PointOnFloor != null);
                }

                [EzIPC("vnavmesh.Query.Mesh.NearestPoint", applyPrefix: false)]
                internal static readonly Func<Vector3, float, float, Vector3?> NearestPoint;

                [EzIPC("vnavmesh.Query.Mesh.PointOnFloor", applyPrefix: false)]
                internal static readonly Func<Vector3, bool, float, Vector3?> PointOnFloor;
            }
        }

        internal static class Path
        {
            static Path()
            {
                EzIPC.Init(typeof(Path), "vnavmesh");
                Debug.Assert(MoveTo != null);
                Debug.Assert(Stop != null);
                Debug.Assert(IsRunning != null);
                Debug.Assert(NumWaypoints != null);
                Debug.Assert(ListWaypoints != null);
                Debug.Assert(GetMovementAllowed != null);
                Debug.Assert(SetMovementAllowed != null);
                Debug.Assert(GetAlignCamera != null);
                Debug.Assert(SetAlignCamera != null);
                Debug.Assert(GetTolerance != null);
                Debug.Assert(SetTolerance != null);
            }

            [EzIPC("vnavmesh.Path.MoveTo", applyPrefix: false)]
            internal static readonly Action<List<Vector3>, bool> MoveTo;

            [EzIPC("vnavmesh.Path.Stop", applyPrefix: false)]
            internal static readonly Action Stop;

            [EzIPC("vnavmesh.Path.IsRunning", applyPrefix: false)]
            internal static readonly Func<bool> IsRunning;

            [EzIPC("vnavmesh.Path.NumWaypoints", applyPrefix: false)]
            internal static readonly Func<int> NumWaypoints;

            [EzIPC("vnavmesh.Path.ListWaypoints", applyPrefix: false)]
            internal static readonly Func<List<Vector3>> ListWaypoints;

            [EzIPC("vnavmesh.Path.GetMovementAllowed", applyPrefix: false)]
            internal static readonly Func<bool> GetMovementAllowed;

            [EzIPC("vnavmesh.Path.SetMovementAllowed", applyPrefix: false)]
            internal static readonly Action<bool> SetMovementAllowed;

            [EzIPC("vnavmesh.Path.GetAlignCamera", applyPrefix: false)]
            internal static readonly Func<bool> GetAlignCamera;

            [EzIPC("vnavmesh.Path.SetAlignCamera", applyPrefix: false)]
            internal static readonly Action<bool> SetAlignCamera;

            [EzIPC("vnavmesh.Path.GetTolerance", applyPrefix: false)]
            internal static readonly Func<float> GetTolerance;

            [EzIPC("vnavmesh.Path.SetTolerance", applyPrefix: false)]
            internal static readonly Action<float> SetTolerance;
        }

        internal static class SimpleMove
        {
            static SimpleMove()
            {
                EzIPC.Init(typeof(SimpleMove), "vnavmesh");
                Debug.Assert(PathfindAndMoveTo != null);
                Debug.Assert(PathfindAndMoveCloseTo != null);
                Debug.Assert(PathfindInProgress != null);
            }

            [EzIPC("vnavmesh.SimpleMove.PathfindAndMoveTo", applyPrefix: false)]
            internal static readonly Func<Vector3, bool, bool> PathfindAndMoveTo;

            [EzIPC("vnavmesh.SimpleMove.PathfindAndMoveCloseTo", applyPrefix: false)]
            internal static readonly Func<Vector3, bool, float, bool> PathfindAndMoveCloseTo;

            [EzIPC("vnavmesh.SimpleMove.PathfindInProgress", applyPrefix: false)]
            internal static readonly Func<bool> PathfindInProgress;
        }

        internal static class Window
        {
            static Window()
            {
                EzIPC.Init(typeof(Window), "vnavmesh");
                Debug.Assert(IsOpen != null);
                Debug.Assert(SetOpen != null);
            }

            [EzIPC("vnavmesh.Window.IsOpen", applyPrefix: false)]
            internal static readonly Func<bool> IsOpen;

            [EzIPC("vnavmesh.Window.SetOpen", applyPrefix: false)]
            internal static readonly Action<bool> SetOpen;
        }

        internal static class DTR
        {
            static DTR()
            {
                EzIPC.Init(typeof(DTR), "vnavmesh");
                Debug.Assert(IsShown != null);
                Debug.Assert(SetShown != null);
            }

            [EzIPC("vnavmesh.DTR.IsShown", applyPrefix: false)]
            internal static readonly Func<bool> IsShown;

            [EzIPC("vnavmesh.DTR.SetShown", applyPrefix: false)]
            internal static readonly Action<bool> SetShown;
        }
    }

        internal static class Nav
        {
            internal static readonly Func<bool> IsReady = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Mesh.IsReady(),
                NavBackend.VNavmesh => Raw.Nav.IsReady(),
                NavBackend.MappingTheRealm => MappingTheRealmNative.IsGroundReady(),
                _ => false,
            };

            internal static readonly Func<float> BuildProgress = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Mesh.BuildProgress(),
                NavBackend.VNavmesh => Raw.Nav.BuildProgress(),
                NavBackend.MappingTheRealm => MappingTheRealmNative.BuildProgress(),
                _ => -1f,
            };

            /// <summary>Whether a flight path can be requested now. Legacy providers have always been asked directly.</summary>
            internal static bool CanPathInFlight()
                => ActiveBackend != NavBackend.MappingTheRealm || MappingTheRealmNative.IsFlightReady();

            /// <summary>User-facing readiness, including mesh build progress where the provider reports it.</summary>
            internal static string ReadinessText()
            {
                switch (ActiveBackend)
                {
                    case NavBackend.None:
                        return UnavailableReason ?? "No navigation plugin available.";
                    case NavBackend.MappingTheRealm:
                        return MappingTheRealmNative.ReadinessText();
                    default:
                        if (IsReady())
                            return $"{ActivePluginName} mesh ready.";
                        var progress = BuildProgress();
                        return progress >= 0 ? $"Waiting for {ActivePluginName} mesh ({progress:P0})..." : $"Waiting for {ActivePluginName} mesh...";
                }
            }

            /// <summary>MTR caches builds per zone and exposes no rebuild.</summary>
            internal static readonly Func<bool> Reload = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Mesh.Reload(),
                NavBackend.VNavmesh => Raw.Nav.Reload(),
                _ => false,
            };

            internal static readonly Func<bool> Rebuild = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Mesh.Rebuild(),
                NavBackend.VNavmesh => Raw.Nav.Rebuild(),
                _ => false,
            };

            internal static readonly Func<Vector3, Vector3, bool, Task<List<Vector3>>> Pathfind = (from, to, fly) => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Pathfind.Compute(from, to, fly),
                NavBackend.VNavmesh => Raw.Nav.Pathfind(from, to, fly),
                NavBackend.MappingTheRealm => MappingTheRealmNative.CalculatePath(from, to, fly, CancellationToken.None),
                _ => Task.FromResult(new List<Vector3>()),
            };

            /// <summary>MTR has no tolerance query; the full path is returned and callers check range themselves.</summary>
            internal static readonly Func<Vector3, Vector3, bool, float, Task<List<Vector3>>> PathfindWithTolerance = (from, to, fly, range) => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Pathfind.ComputeInRange(from, to, fly, range),
                NavBackend.VNavmesh => Raw.Nav.PathfindWithTolerance(from, to, fly, range),
                NavBackend.MappingTheRealm => MappingTheRealmNative.CalculatePath(from, to, fly, CancellationToken.None),
                _ => Task.FromResult(new List<Vector3>()),
            };

            internal static readonly Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> PathfindCancelable = (from, to, fly, cancel) => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Pathfind.ComputeCancelable(from, to, fly, cancel),
                NavBackend.VNavmesh => Raw.Nav.PathfindCancelable(from, to, fly, cancel),
                NavBackend.MappingTheRealm => MappingTheRealmNative.CalculatePath(from, to, fly, cancel),
                _ => Task.FromResult(new List<Vector3>()),
            };

            /// <summary>MTR queries are cancelled through their own tokens; there is no global query cancel.</summary>
            internal static readonly Action PathfindCancelAll = () =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Pathfind.CancelAll();
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Nav.PathfindCancelAll();
                    break;
                }
            };

            internal static readonly Func<bool> PathfindInProgress = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Pathfind.IsInProgress(),
                NavBackend.VNavmesh => Raw.Nav.PathfindInProgress(),
                NavBackend.MappingTheRealm => MappingTheRealmNative.HasOutstandingQueries || MappingTheRealmNative.IsPathfinding(),
                _ => false,
            };

            internal static readonly Func<int> PathfindNumQueued = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Pathfind.QueuedCount(),
                NavBackend.VNavmesh => Raw.Nav.PathfindNumQueued(),
                _ => 0,
            };

            internal static readonly Func<bool> IsAutoLoad = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Config.GetAutoLoad(),
                NavBackend.VNavmesh => Raw.Nav.IsAutoLoad(),
                _ => false,
            };

            internal static readonly Action<bool> SetAutoLoad = value =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Config.SetAutoLoad(value);
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Nav.SetAutoLoad(value);
                    break;
                }
            };
        }

        internal static class Query
        {
            internal static class Mesh
            {
                /// <summary>
                /// Returns the nearest point on the ground to the given position,
                /// within the specified horizontal and vertical range (box-shaped).
                /// Not reachability-aware on any provider.
                /// </summary>
                internal static readonly Func<Vector3, float, float, Vector3?> NearestPoint = (point, halfExtentXZ, halfExtentY) => ActiveBackend switch
                {
                    NavBackend.NavReborn => NavReborn.Query.Mesh.FindNearestPoint(point, halfExtentXZ, halfExtentY, true),
                    NavBackend.VNavmesh => Raw.Query.Mesh.NearestPoint(point, halfExtentXZ, halfExtentY),
                    NavBackend.MappingTheRealm => MappingTheRealmNative.NearestPoint(point, halfExtentXZ, halfExtentY),
                    _ => null,
                };

                /// <summary>
                /// Returns the highest point on the mesh within the specified horizontal
                /// range (box-shaped) that is not above the given position.
                /// vnavmesh names the flag allowUnlandable but treats it as allowUnreachable, matching MTR's GetFloor.
                /// MTR can return null for unlandable floor in flyable zones where vnavmesh returned a point.
                /// </summary>
                internal static readonly Func<Vector3, bool, float, Vector3?> PointOnFloor = (point, allowUnreachable, halfExtentXZ) => ActiveBackend switch
                {
                    NavBackend.NavReborn => NavReborn.Query.Mesh.FindPointOnFloor(point, halfExtentXZ, allowUnreachable),
                    NavBackend.VNavmesh => Raw.Query.Mesh.PointOnFloor(point, allowUnreachable, halfExtentXZ),
                    NavBackend.MappingTheRealm => MappingTheRealmNative.PointOnFloor(point, allowUnreachable, halfExtentXZ),
                    _ => null,
                };
            }
        }

        internal static class Path
        {
            /// <summary>
            /// Follow waypoints. On MappingTheRealm this replaces the current GBE move only after it settles;
            /// <see cref="IsRunning"/> is true from this call on.
            /// </summary>
            internal static readonly Action<List<Vector3>, bool> MoveTo = (waypoints, fly) =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Move.FollowWaypoints(waypoints, fly);
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Path.MoveTo(waypoints, fly);
                    break;
                    case NavBackend.MappingTheRealm:
                    MappingTheRealmNative.Movement.Follow(waypoints, fly, Territory);
                    break;
                }
            };

            /// <summary>
            /// Ground leg to the end of a searched path. On MappingTheRealm with jumps ready, MTR's own <c>MoveTo</c> re-plans to the
            /// path's endpoint and keeps planned jumps (<c>MoveAlongPath</c> follows plain points and loses them); otherwise the
            /// waypoints are followed as by <see cref="MoveTo"/>. True when native <c>MoveTo</c> was used. Opt-in: only for callers
            /// that care about the endpoint, not the exact points.
            /// </summary>
            internal static bool MoveToGroundEndpoint(List<Vector3> waypoints)
            {
                var mtr = ActiveBackend == NavBackend.MappingTheRealm;
                if (NativeApproachRules.UseNativeGroundMoveTo(mtr, mtr && MappingTheRealmNative.CanNativeMoveTo,
                        mtr && MappingTheRealmNative.AreJumpsReady(), false, waypoints.Count))
                {
                    MappingTheRealmNative.Movement.NativeMoveTo(waypoints[^1], false, Territory);
                    return true;
                }

                MoveTo(waypoints, false);
                return false;
            }

            /// <summary>Stops GBE's own movement. On MappingTheRealm only GBE's current operation is stopped, never a foreign route.</summary>
            internal static readonly Action Stop = () =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Move.Stop();
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Path.Stop();
                    break;
                    case NavBackend.MappingTheRealm:
                    MappingTheRealmNative.Movement.Stop();
                    break;
                }
            };

            internal static readonly Func<bool> IsRunning = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Move.IsFollowing(),
                NavBackend.VNavmesh => Raw.Path.IsRunning(),
                NavBackend.MappingTheRealm => MappingTheRealmNative.Movement.IsRunning,
                _ => false,
            };

            internal static readonly Func<int> NumWaypoints = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Move.WaypointCount(),
                NavBackend.VNavmesh => Raw.Path.NumWaypoints(),
                NavBackend.MappingTheRealm => MappingTheRealmNative.Movement.RemainingWaypoints().Count,
                _ => 0,
            };

            /// <summary>Remaining waypoints. On MappingTheRealm GBE tracks progress from the player's real position.</summary>
            internal static readonly Func<List<Vector3>> ListWaypoints = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Move.GetWaypoints(),
                NavBackend.VNavmesh => Raw.Path.ListWaypoints(),
                NavBackend.MappingTheRealm => MappingTheRealmNative.Movement.RemainingWaypoints(),
                _ => [],
            };

            /// <summary>Identity of GBE's current native move (MappingTheRealm), 0 on legacy providers which expose none.</summary>
            internal static long CurrentOperationId()
                => ActiveBackend == NavBackend.MappingTheRealm ? MappingTheRealmNative.Movement.CurrentOperationId : 0;

            /// <summary>Stops the move only if <paramref name="operationId"/> is still current. False for a stale identity.</summary>
            internal static bool StopOperation(long operationId)
                => operationId != 0 && MappingTheRealmNative.Movement.StopOperation(operationId);

            /// <summary>The native operation is no longer current and no GBE route is waiting for release. Always true for 0.</summary>
            internal static bool IsOperationSettled(long operationId)
                => operationId == 0
                || MappingTheRealmNative.Movement.CurrentOperationId != operationId && !MappingTheRealmNative.Movement.IsSettling;

            /// <summary>The native operation was handed to MappingTheRealm and is executing (not queued or stopping).</summary>
            internal static bool IsOperationExecuting(long operationId)
                => ActiveBackend == NavBackend.MappingTheRealm && MappingTheRealmNative.Movement.IsExecuting(operationId);

            /// <summary>Last native movement failure for diagnostics and status, or null.</summary>
            internal static string? LastFailure()
                => ActiveBackend == NavBackend.MappingTheRealm ? MappingTheRealmNative.Movement.LastFailure : null;

            /// <summary>Failure of this native operation only (never an earlier route's text), or null.</summary>
            internal static string? FailureOf(long operationId)
                => ActiveBackend == NavBackend.MappingTheRealm ? MappingTheRealmNative.Movement.FailureOf(operationId) : null;

            /// <summary>
            /// MappingTheRealm is the active backend and supports native interaction approaches in this territory
            /// (outdoor housing districts excluded: MTR may change ward there).
            /// </summary>
            internal static bool CanApproachInteractable()
                => ActiveBackend == NavBackend.MappingTheRealm
                && MappingTheRealmNative.CanApproachInteractables
                && !NativeInteractionRange.IsHousingDistrict(Territory);

            /// <summary>Native same-zone walk into the game's interaction range of a live object; returns the operation ID, 0 when unsupported.</summary>
            internal static long ApproachInteractable(Vector3 position, uint baseId, NativeApproachMovement movement = NativeApproachMovement.Walk)
                => CanApproachInteractable() ? MappingTheRealmNative.Movement.ApproachInteractable(position, baseId, 0, Territory, movement) : 0;

            /// <summary>Like <see cref="ApproachInteractable"/>, for an object that is not loaded yet: MTR resolves its placement
            /// from its own index. Returns 0 when unsupported.</summary>
            internal static long ApproachInteractableById(uint baseId)
                => CanApproachInteractable() && MappingTheRealmNative.CanApproachInteractablesById
                    ? MappingTheRealmNative.Movement.ApproachInteractableById(baseId, 0, Territory)
                    : 0;

            internal static bool CanApproachInteractableById()
                => CanApproachInteractable() && MappingTheRealmNative.CanApproachInteractablesById;

            internal static NativeMoveOutcome OutcomeOf(long operationId)
                => operationId == 0 ? NativeMoveOutcome.Unknown : MappingTheRealmNative.Movement.OutcomeOf(operationId);

            internal static readonly Func<bool> GetMovementAllowed = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Move.GetMovementAllowed(),
                NavBackend.VNavmesh => Raw.Path.GetMovementAllowed(),
                NavBackend.MappingTheRealm => true,
                _ => false,
            };

            internal static readonly Action<bool> SetMovementAllowed = value =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Move.SetMovementAllowed(value);
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Path.SetMovementAllowed(value);
                    break;
                }
            };

            internal static readonly Func<bool> GetAlignCamera = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Config.GetAlignCamera(),
                NavBackend.VNavmesh => Raw.Path.GetAlignCamera(),
                _ => false,
            };

            internal static readonly Action<bool> SetAlignCamera = value =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Config.SetAlignCamera(value);
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Path.SetAlignCamera(value);
                    break;
                }
            };

            internal static readonly Func<float> GetTolerance = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Move.GetWaypointTolerance(),
                NavBackend.VNavmesh => Raw.Path.GetTolerance(),
                _ => 0f,
            };

            internal static readonly Action<float> SetTolerance = value =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Move.SetWaypointTolerance(value);
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Path.SetTolerance(value);
                    break;
                }
            };
        }

        internal static class SimpleMove
        {
            /// <summary>On MappingTheRealm: native path search from the player, then a GBE-owned follow. Always accepted; failures surface via <see cref="Path.LastFailure"/>.</summary>
            internal static readonly Func<Vector3, bool, bool> PathfindAndMoveTo = (destination, fly) =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    return NavReborn.Move.To(destination, fly);
                    case NavBackend.VNavmesh:
                    return Raw.SimpleMove.PathfindAndMoveTo(destination, fly);
                    case NavBackend.MappingTheRealm:
                    MappingTheRealmNative.Movement.PlanAndMove(destination, fly, Territory);
                    return true;
                    default:
                    return false;
                }
            };

            internal static readonly Func<Vector3, bool, float, bool> PathfindAndMoveCloseTo = (destination, fly, range) =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    return NavReborn.Move.ToInRange(destination, fly, range);
                    case NavBackend.VNavmesh:
                    return Raw.SimpleMove.PathfindAndMoveCloseTo(destination, fly, range);
                    case NavBackend.MappingTheRealm:
                    MappingTheRealmNative.Movement.PlanAndMove(destination, fly, Territory);
                    return true;
                    default:
                    return false;
                }
            };

            /// <summary>On MappingTheRealm also true while a stopped move is settling, so handoffs wait for release.</summary>
            internal static readonly Func<bool> PathfindInProgress = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Move.IsPathfinding(),
                NavBackend.VNavmesh => Raw.SimpleMove.PathfindInProgress(),
                NavBackend.MappingTheRealm => MappingTheRealmNative.Movement.IsPlanning || MappingTheRealmNative.Movement.IsSettling,
                _ => false,
            };
        }

        internal static class Window
        {
            internal static readonly Func<bool> IsOpen = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Window.IsOpen(),
                NavBackend.VNavmesh => Raw.Window.IsOpen(),
                _ => false,
            };

            internal static readonly Action<bool> SetOpen = value =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Window.SetOpen(value);
                    break;
                    case NavBackend.VNavmesh:
                    Raw.Window.SetOpen(value);
                    break;
                }
            };
        }

        internal static class DTR
        {
            internal static readonly Func<bool> IsShown = () => ActiveBackend switch
            {
                NavBackend.NavReborn => NavReborn.Config.GetShowDTR(),
                NavBackend.VNavmesh => Raw.DTR.IsShown(),
                _ => false,
            };

            internal static readonly Action<bool> SetShown = value =>
            {
                switch (ActiveBackend)
                {
                    case NavBackend.NavReborn:
                    NavReborn.Config.SetShowDTR(value);
                    break;
                    case NavBackend.VNavmesh:
                    Raw.DTR.SetShown(value);
                    break;
                }
            };
        }
    }

    internal static class Lifestream
    {
        static Lifestream()
        {
            EzIPC.Init(typeof(Lifestream), "Lifestream");
            Debug.Assert(ExecuteCommand != null);
            Debug.Assert(IsBusy != null);
            Debug.Assert(Abort != null);
            Debug.Assert(AethernetTeleport != null);
            Debug.Assert(ChangeCharacter != null);
        }

        internal static bool Enabled
            => IPCSubscriber.IsReady("Lifestream");

        [EzIPC("Lifestream.ExecuteCommand", applyPrefix: false)]
        internal static readonly Action<string> ExecuteCommand;

        [EzIPC("Lifestream.IsBusy", applyPrefix: false)]
        internal static readonly Func<bool> IsBusy;

        [EzIPC("Lifestream.Abort", applyPrefix: false)]
        internal static readonly Action Abort;

        [EzIPC("Lifestream.AethernetTeleport", applyPrefix: false)]
        internal static readonly Func<string, bool> AethernetTeleport;

        [EzIPC("Lifestream.AethernetTeleportToFirmament", applyPrefix: false)]
        internal static readonly Func<bool>? AethernetTeleportToFirmament;

        [EzIPC("Lifestream.GetActiveAetheryte", applyPrefix: false)]
        internal static readonly Func<uint>? GetActiveAetheryte;

        [EzIPC("Lifestream.GetActiveCustomAetheryte", applyPrefix: false)]
        internal static readonly Func<uint>? GetActiveCustomAetheryte;

        [EzIPC("Lifestream.GetActiveResidentialAetheryte", applyPrefix: false)]
        internal static readonly Func<uint>? GetActiveResidentialAetheryte;

        [EzIPC("Lifestream.ChangeCharacter", applyPrefix: false)]
        internal static readonly Func<string, string, int> ChangeCharacter;

        internal static uint ActiveAetheryteId
            => GetActiveAetheryte?.Invoke() ?? 0;

        internal static uint ActiveCustomAetheryteId
            => GetActiveCustomAetheryte?.Invoke() ?? 0;

        internal static uint ActiveResidentialAetheryteId
            => GetActiveResidentialAetheryte?.Invoke() ?? 0;

        internal static bool SupportsFirmamentTeleport
            => Enabled && AethernetTeleportToFirmament != null;

        internal static bool TryEnterFirmament()
            => AethernetTeleportToFirmament?.Invoke() ?? false;
    }

    internal static class YesAlready
    {
        private static bool _locked = false;
        internal static void Lock()
        {
            if (!_locked && Dalamud.PluginInterface.TryGetData<HashSet<string>>("YesAlready.StopRequests", out var stopRequests))
            {
                stopRequests.Add(Dalamud.PluginInterface.InternalName);
                _locked = true;
            }
        }
        internal static void Unlock()
        {
            if (_locked && Dalamud.PluginInterface.TryGetData<HashSet<string>>("YesAlready.StopRequests", out var stopRequests))
            {
                stopRequests.Remove(Dalamud.PluginInterface.InternalName);
                _locked = false;
            }
        }
    }

    internal static class PandorasBox
    {
        private const string AutoInteractGatheringFeature = "AutoInteractGathering";
        private static bool _autoInteractGatheringDisabled;

        internal static bool Enabled
            => IPCSubscriber.IsReady("PandorasBox");

        internal static void DisableAutoInteractGathering()
        {
            if (_autoInteractGatheringDisabled || !Enabled)
            {
                return;
            }

            try
            {
                var state = Dalamud.PluginInterface.GetIpcSubscriber<string, bool?>("PandorasBox.GetFeatureEnabledInternal")
                    .InvokeFunc(AutoInteractGatheringFeature);
                if (state != true)
                {
                    return;
                }

                Dalamud.PluginInterface.GetIpcSubscriber<string, bool, object>("PandorasBox.SetFeatureEnabledInternal")
                    .InvokeAction(AutoInteractGatheringFeature, false);
                _autoInteractGatheringDisabled = true;
                GatherBuddy.Log.Information("[PandorasBox] Disabled Auto-interact with Gathering Nodes while auto-gather is running");
            }
            catch (Exception e)
            {
                GatherBuddy.Log.Warning($"[PandorasBox] Failed to disable Auto-interact with Gathering Nodes: {e.Message}");
            }
        }

        internal static void RestoreAutoInteractGathering()
        {
            if (!_autoInteractGatheringDisabled)
            {
                return;
            }

            _autoInteractGatheringDisabled = false;
            if (!Enabled)
            {
                return;
            }

            try
            {
                Dalamud.PluginInterface.GetIpcSubscriber<string, bool, object>("PandorasBox.SetFeatureEnabledInternal")
                    .InvokeAction(AutoInteractGatheringFeature, true);
                GatherBuddy.Log.Information("[PandorasBox] Restored Auto-interact with Gathering Nodes");
            }
            catch (Exception e)
            {
                GatherBuddy.Log.Warning($"[PandorasBox] Failed to restore Auto-interact with Gathering Nodes: {e.Message}");
            }
        }
    }

    internal static class AutoHook
    {
        static AutoHook()
        {
            EzIPC.Init(typeof(AutoHook), "AutoHook");
            Debug.Assert(GetPluginState != null);
            Debug.Assert(GetAutoStartFishing != null);
            Debug.Assert(SetPluginState != null);
            Debug.Assert(SetAutoStartFishing != null);
            Debug.Assert(SetAutoGigState != null);
            Debug.Assert(CreateAndSelectAnonymousPreset != null);
            Debug.Assert(ImportAndSelectPreset != null);
            Debug.Assert(SetPreset != null);
            Debug.Assert(DeleteSelectedPreset != null);
            Debug.Assert(StartFishing != null);
        }

        internal static bool Enabled => IPCSubscriber.IsReady("AutoHook");

        [EzIPC("AutoHook.GetPluginState", applyPrefix: false)]
        internal static readonly Func<bool> GetPluginState;

        [EzIPC("AutoHook.GetAutoStartFishing", applyPrefix: false)]
        internal static readonly Func<bool> GetAutoStartFishing;

        [EzIPC("AutoHook.SetPluginState", applyPrefix: false)]
        internal static readonly Action<bool> SetPluginState;

        [EzIPC("AutoHook.SetAutoStartFishing", applyPrefix: false)]
        internal static readonly Action<bool> SetAutoStartFishing;

        [EzIPC("AutoHook.SetAutoGigState", applyPrefix: false)]
        internal static readonly Action<bool> SetAutoGigState;

        [EzIPC("AutoHook.CreateAndSelectAnonymousPreset", applyPrefix: false)]
        internal static readonly Action<string> CreateAndSelectAnonymousPreset;

        [EzIPC("AutoHook.ImportAndSelectPreset", applyPrefix: false)]
        internal static readonly Action<string> ImportAndSelectPreset;

        [EzIPC("AutoHook.SetPreset", applyPrefix: false)]
        internal static readonly Action<string> SetPreset;

        [EzIPC("AutoHook.DeleteSelectedPreset", applyPrefix: false)]
        internal static readonly Action DeleteSelectedPreset;

        [EzIPC("AutoHook.StartFishing", applyPrefix: false)]
        internal static readonly Action StartFishing;
    }

    internal static class AutoRetainer
    {
        public class OfflineRetainerData
        {
            public string Name { get; set; } = string.Empty;
            public uint VentureEndsAt { get; set; }
            public bool HasVenture { get; set; }
        }

        public class OfflineCharacterData
        {
            public ulong CID { get; set; }
            public string Name { get; set; } = string.Empty;
            public string World { get; set; } = string.Empty;
            public bool Enabled { get; set; }
            public List<OfflineRetainerData> RetainerData { get; set; } = [];
        }

        private static readonly EzIPCDisposalToken[] _disposalTokens = EzIPC.Init(typeof(AutoRetainer), "AutoRetainer.PluginState", SafeWrapper.IPCException);

        static AutoRetainer()
        {
            Debug.Assert(IsBusy != null);
            Debug.Assert(GetEnabledRetainers != null);
            Debug.Assert(AbortAllTasks != null);
            Debug.Assert(DisableAllFunctions != null);
            Debug.Assert(EnableMultiMode != null);
            Debug.Assert(GetOfflineCharacterData != null);
        }

        internal static bool IsEnabled => IPCSubscriber.IsReady("AutoRetainer");

        [EzIPC] internal static readonly Func<bool> IsBusy;
        [EzIPC] internal static readonly Func<Dictionary<ulong, HashSet<string>>> GetEnabledRetainers;
        [EzIPC] internal static readonly Action AbortAllTasks;
        [EzIPC] internal static readonly Action DisableAllFunctions;
        [EzIPC] internal static readonly Action EnableMultiMode;
        [EzIPC("AutoRetainer.GetOfflineCharacterData", applyPrefix: false)] internal static readonly Func<ulong, OfflineCharacterData> GetOfflineCharacterData;
    }
}
