# MappingTheRealm navigation backend

Branch `mtr-migration`. GBE can move the character through MappingTheRealm (MTR) using MTR's **native** `MappingTheRealm.*` IPC (API version 1). The legacy `vnavmesh.*` bridge MTR can publish is not used and not required.

## Choosing the backend

Settings > Auto-Gather > **Navigation plugin**. It applies to everything GBE moves: Auto-Gather, vendors, repair and retainer bells.

| Choice | Behavior |
|---|---|
| Auto (default) | MappingTheRealm, then NavReborn. Never picks vnavmesh. MTR still building a mesh is not a reason to switch; GBE waits for it. |
| MappingTheRealm / NavReborn / vnavmesh | Uses only that plugin. If it is missing, still loading, too old or lacks a channel, GBE says why (settings row, Auto-Gather status, vendor errors) and does not move. No silent fallback. |

While the selection cannot be used (an explicit plugin is missing or too old, or Auto finds neither MTR nor NavReborn), the settings row shows an **Unavailable** error pill with the reason as its tooltip; the dropdown stays usable. Old configs and unknown saved values resolve to Auto. A change while GBE is moving (or a path search is running) is deferred until that work settles; the settings row shows "Switching to … after the current move settles".

The Debug tab (AutoGather section) shows the requested, desired and active backend, readiness, the native move state, the last native failure, and whether a foreign MTR route is active.

## What GBE keeps and what MTR does

GBE still chooses targets, departure timing, teleports, aethernet/housing/Diadem/Lifestream travel, mount/fly/land decisions and landing points. MTR computes same-zone paths (`CalculatePath`), follows waypoint lists (`MoveAlongPath`), and performs the final approach to vendors, repair NPCs and summoning bells (`PathToInteractable`, see below). Mesh queries use `GetNearestPointOnMesh` and `GetFloor`; readiness uses `IsReady` and `GetMeshStatus`.

All GBE moves go through one owner, `NativeMoveController` (`GatherBuddy/Plugin/Navigation/`):

- **Serialized starts.** A new move waits until the previous route task has completed *and* MTR no longer attributes a route to GBE (`IsPathingForCaller` false, follower idle). This avoids MTR's `Busy` rejection that a back-to-back `Stop(); MoveTo()` would hit.
- **Operation identity.** Each move has an id. Only the current operation is stopped; a stale id cannot stop a newer move. The retainer bell uses this instead of comparing waypoint suffixes.
- **Startup gap.** "My move is running" is true from the request until the route task ends, so the ~0.5 s before MTR's follower starts is not mistaken for a stopped path.
- **Remaining waypoints.** MTR does not expose its live waypoints. GBE tracks progress against the submitted list from the player's real position (`RouteProgressTracker`): waypoints are consumed when reached or passed, the list only shrinks, and the final point must be reached. Auto-Gather's flight-to-ground handoff and vendor staging read this list.
- **Failures.** Synchronous IPC errors and faulted route tasks are recorded with MTR's code (e.g. `Busy`) and logged (throttled). A completed task is never treated as arrival; callers still check interaction range.
- **Foreign routes.** A route GBE does not own (a user `/mtr` route, another plugin) is never stopped or taken over. Auto-Gather shows "Waiting for another MappingTheRealm route to finish…", vendors and repair wait, and GBE's busy checks (crafting preparation, AutoRetainer, Market Board, mob hunts, gather IPC, fishing) treat it as navigation in progress — also while a legacy backend is selected.
- **Settlement.** If MTR keeps reporting a GBE route after the task ended, GBE retries `Stop` every second and keeps handoffs blocked, logging the reason.
- **Lifecycle.** Territory change stops the move; a queued move for another territory is dropped; logout stops; MTR unloading drops state; GBE unloading stops GBE's own routes.

## Final approach to NPCs and summoning bells

An exact NPC position is often behind a counter and has no route (Unsynrael in Limsa: zero waypoints from both GBE and `/mtr movetarget`). On MappingTheRealm, GBE therefore lets MTR pick the stopping point with `PathToInteractable(territory, position, baseId, range 0, options)`:

- **When.** Vendors: the grounded final leg to the vendor, after teleport, aethernet, staging and landing. If the vendor is not loaded yet and the route is on foot, GBE uses `PathToInteractableById` so MTR resolves the placement from its own index (GBE's cached point can be on the wrong floor: Soemrwyb Y 0 vs 42.5); the first loaded instance is pinned. Aethernet: the walk to a city crystal or shard before a Lifestream transfer (housing and Firmament keep the old approach); GBE no longer stops it at the 11-yalm Lifestream threshold, and hands off only after the route settled, the game's range check passes for the same source, and Lifestream recognizes it. Repair: the walk after zone load. Bells: the whole approach. Legacy backends keep the old waypoint approach. Outdoor housing districts (339, 340, 341, 641, 979) keep the old approach because MTR may change ward there.
- **Options.** Stay in zone; no aetherytes, aethernet, warps, porter, house entry, mount or flight; never queue behind or replace another route.
- **Range 0** means the game's own interaction check. A positive range would be a custom 3D distance and reject valid stops (Unsynrael's was 6.31 yalms, outside GBE's legacy 5-yalm window).
- **Arrival.** The route task must complete; then GBE requires the *same* live object (GameObjectId), targetable, a grounded player, and `EventFramework.CheckInteractRange` > 0 — the check MTR itself uses. Geometric distance alone never counts. Purchase, repair or retainer handoff waits until MTR has released the route.
- **No early stop.** GBE does not stop the approach at its old distance thresholds. It stops only its own operation on abort, timeout (60 s), territory change, or a lost/replaced vendor instance.
- **Failures.** A failed or out-of-range vendor approach is retried once, then the vendor navigation fails; a failed repair or bell approach fails that step. GBE never opens another NPC's shop instead.
- **MTR without `PathToInteractable`.** Coordinate navigation still works; the old approach is used.
- **Gathering nodes (loaded).** On MappingTheRealm, the final approach to a loaded mining or botany node (≤ 150 y horizontally, not diving) uses `PathToInteractable` (range 0, same zone). Flight is allowed only where GBE itself would fly (`ShouldFly`: aether currents complete or Diadem, Force Walking off, MTR flight volume ready, mount-up distance; always when already flying or diving), and then MTR mounts, flies and lands itself. Without flight, a ground mount is allowed (`UseMount=true, UseFlight=false`) when the player is already mounted or GBE would mount for that distance (Force Walking off), so MTR does not dismount before a long ground leg; otherwise MTR walks. The debug probe uses the same eligibility without the distance threshold. GBE does not stop the route at its 3.5-yalm threshold, waits for settlement, and opens the node when the game's range check passes for that exact node; two failed attempts on a node fall back to the regular approach, and a `No complete flight path` failure from the same start (< 5 y moved) falls back at once without a second identical attempt. A native approach that stops making progress is stopped and the node falls back to the coordinate approach without a second native attempt: no new area (≥ 1 y in 3D from every position this approach already reached) for 10 s while MTR executes the route counts as a stall, so walking back and forth or repeated standing jumps that land in the same spot (node 31317 under an overhang in Coerthas Western Highlands) do not reset the clock; samples mid-jump or mounting are ignored. The 60 s hard timeout also falls back directly. If GBE stops a stalled approach while airborne, the node is opened only once grounded: hovering in the game's interaction range lands in place; out of range routes to a landable point beside the same node (coordinate approach with landing candidates) and forces a landing if that route ends or runs 15 s still airborne (Advanced Unstuck as the last resort). A jump or mount transition is waited out. The log reports the recovery used and the time from stall to grounded. The same landing recovery runs when MTR itself fails the approach with an explicit landing failure (`The interaction descent stalled and no reachable alternate landing spot was found`, `The character remained airborne just below the verified landing surface`), using only that operation's failure text, never an earlier route's; there is no second native attempt. After such a failure the node is opened only when the player is grounded and in the game's interaction range, rechecked on the frame that sends the command; grounded but out of range continues the coordinate approach, and still airborne after the recovery skips the spawn temporarily instead of opening it in flight. `No complete flight path` keeps its own fallback, which may open from flight. On every node interaction, the command is deferred to the next tick if the player is jumping or the node is no longer targetable. A running native route stays pinned to its node while that node is loaded and targetable and the target item is unchanged, so a newly loaded or closer node does not cancel it. Unloaded spawns use coordinate routing (below). Spearfishing and legacy backends are unchanged. Debug tab: **Probe MTR approach to target node** runs the same approach on the targeted node and only logs `[NodeApproachProbe]`. **Probe ground route** compares GBE's coordinate routing (`CalculatePath` then `MoveAlongPath`, which follows plain points and drops MTR's planned jumps) with MTR's own `MoveTo` (plans and follows inside MTR, keeping jumps) to the same destination: set it once from the targeted gathering node (the ground point GBE's coordinate route to that node would use: auto-offset when enabled, otherwise the landable mesh point beside it) or from the map flag (MTR's floor point), then run either mode from the ground with `fly=false`. It refuses to start while AutoGather runs, another route is active or the player is airborne, stops only its own route, times out after 60 s, and logs `[GroundRouteProbe]` with outcome, distance to the destination and the jumps observed.
- **Diadem entrance NPC.** In the Firmament, on MappingTheRealm, AutoGather walks to the Diadem NPC (1031694) with walking-only `PathToInteractable` instead of a projected coordinate (that coordinate returned no route and looped Advanced Unstuck). It waits for the ground mesh, never starts while the NPC dialog or the duty queue is active, lets the route settle, and opens the dialog once the game allows interaction with that exact NPC (not the 3-yalm distance). Two failed approaches stop AutoGather with an error; there is no Advanced Unstuck loop. For the Diadem NPC and gathering nodes, an approach stopped by something other than GBE's own stall or timeout (an AutoRetainer handoff) is retried without spending an attempt. Legacy backends keep the coordinate approach.
- **Ground coordinate legs keep MTR's jumps.** `CalculatePath` returns plain points and `MoveAlongPath` follows them as plain waypoints, so a jump MTR planned is lost. For AutoGather's ground (non-flying) coordinate legs, GBE still searches the path first (reachability, endpoint checks and keeping a working route until the replacement has a path), then hands the path's endpoint to MTR's own `MoveTo`, which re-plans from the player and keeps planned jumps. This applies only when MTR registers `MoveTo` and reports jumps ready in the zone (MTR's jump setting on); otherwise the waypoints are followed as before. Flight legs, flight-to-landing switches, vendor/bell/repair routes and loaded-node `PathToInteractable` approaches are unchanged. The log shows `MappingTheRealm MoveTo started to … (jumps kept)`.
- **Mount transition guard.** When mounting completes, the switch to a flying route waits for a pending path search and never stops a route to submit an empty waypoint list (`Refused an empty path`).
- **Gathering nodes (unloaded)** do not use `PathToInteractable` (`PathToInteractableById` cannot locate unloaded spawns). Instead, on MTR, GBE routes to the nearest ground mesh point that still allows interaction (within 3 y horizontally and 2.5 y vertically of the node) because MTR rejects flight landings more than 0.5 m from ground mesh. If that point has no route, GBE tries up to two other ground points beside the node (same interaction window, player side first); when all fail the spawn is skipped for 60 s. Without alternates, three consecutive no-route results skip it. On MTR, an empty search for a node is treated as "no route" and never triggers Advanced Unstuck. When AutoGather switches to another node while a route is moving, the current route keeps going until the replacement has a path; if the replacement has none, the current route continues.

## Mesh readiness

A first visit to a zone can take minutes to build in MTR, and progress can reset between stages. GBE waits visibly instead of timing out early:

- Auto-Gather shows "Waiting for MappingTheRealm mesh build (NN%)…".
- Flight is only requested once MTR's flight volume is ready; until then Auto-Gather and vendors walk (unless already flying or diving).
- Vendors log the readiness every 10 s while waiting.
- Repair waits up to 5 minutes after zone load, then fails with the readiness text.

## Known differences and unverified cases

These follow from MTR's API and were not checked in game:

- `GetFloor(…, allowUnreachable: true, …)` can return null for unlandable floor in flyable zones where vnavmesh returned a point. The GBE callers (Advanced Unstuck, vendor approach candidates) treat null as "try another candidate".
- `GetNearestPointOnMesh` is not reachability-aware (same as vnavmesh `NearestPoint`).
- No rebuild/reload, tolerance, camera-align, movement-allowed, window or DTR control on MTR; those facade calls are no-ops. GBE does not call them.
- Diving, spearfishing approach, the Diadem windmire jump, single-point drops to a lower floor, and `MoveWhileMounting` use the same facade path as legacy providers but have not been exercised on MTR.
- Mesh queries made after an `await` in path planning may run off the framework thread, as they already did with vnavmesh.

## In-game acceptance checklist

Run each with the same start point and options, once on vnavmesh and once on MappingTheRealm (bridge off: `/mtr vnavipc off`), and record time to interaction range, retries and whether movement settled:

1. Cold zone (mesh building) and warm zone: status text, no failed paths while building.
2. Auto-Gather ground node; flying node with fixed and random landing; elevated node recovery; timed node with map marker; Diadem; fishing and spearfishing approach.
3. Stop Auto-Gather during path search, mid-flight, and during the landing switch.
4. Vendor: Unsynrael from Hawkers' Alley, Alaric, Nanabe (counter vendors); ground approach, staged flight landing, aethernet and housing entry, moving NPC; the log shows `Native interaction approach #N` and `native range=1`; purchase only starts in range.
5. Repair NPC: normal and counter mender, already in range, stop mid-move; the repair menu opens.
6. Retainer bell: already in range, normal (MTR finishes without a GBE stop), stop mid-move, bell despawn, territory change.
7. Start a `/mtr flag` route, then start Auto-Gather or a vendor run: GBE must wait and not stop it.
8. Switch the backend while moving: the switch waits; afterwards the Debug tab shows the new backend.
9. Reload GBE and MTR while moving.
