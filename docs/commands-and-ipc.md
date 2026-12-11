# Gather Buddy Evolved slash commands and IPC

This reference covers commands registered by Gather Buddy Evolved and IPC endpoints it provides to other plugins. Evolved uses the existing `GatherBuddyReborn.*` namespace for compatibility. IPCs from dependencies such as Lifestream, vnavmesh, and AutoRetainer are separate APIs.

**Optional rod-fishing backend:** Enable **Use WahTools for rod fishing** in Auto-Gather settings and enable WahTools' Feesh module. Be sure Feesh is configured to travel and fish. Evolved sends one fish shortage at a time; Feesh chooses the spot and handles travel, bait (including purchases if enabled in Feesh), and fishing. Ordinary spearfishing still uses AutoHook.

Use Feesh exclusively during an Evolved trip. Evolved calls `WahTools.Feesh.Stop()` for its accepted request when stopped, paused, or asked to yield to AutoRetainer, and calls `WahTools.Feesh.ReleaseHeldFish()` after settlement. These stock calls affect all Feesh activity or all IPC-owner holds, respectively. Evolved waits for the completion event, a stowed rod, and stable travel and inventory before starting other work. If a request cannot be confirmed, Evolved parks the run; stop Feesh and confirm the character is idle before reloading to recover any unresolved handoff.

**Optional mob hunting:** In **Vulcan → Settings → Material acquisition**, enable **Enable mob hunting** and order the mob-drop sources (default: Bicolor Gemstones → WahTools Hunter → Market Board). Existing vendor and Market Board policies still apply, including Market Board fallback restrictions for items sold by non-gil vendors. Craft Only, explicit source choices, and gatherable NQ materials keep their existing rules. To select a specific mob instead, open the material's drop details and use **Hunt with WahTools**.

In the materials window, **Acquire** shows **Hunt** when Hunter is the only eligible automatic source. If several sources apply, **Auto** lists their order on hover.
For eligible mob drops, the **Acquire** picker offers **Auto**, **Prefer Bicolor Gemstones** when the list allows the exchange, and **Hunt** when Hunter is available and enabled for the list. **Auto** uses the configured source order. Explicit currency and Hunt choices skip other mob-drop sources and report any remaining shortage. A saved choice blocked by policy can be reset to **Auto**.

In a crafting list's **Material acquisition** settings, **Use global settings** inherits the global policy. **Custom settings** can override the Hunter toggle and priority for that list. **Disabled** turns off automatic purchases and hunts while keeping normal gathering. Saved changes apply to the next run.

Enable Hunter in WahTools and configure its navigation and combat dependencies. Evolved sends one `WahTools.Hunter.Hunt` request per material, capped at 999 kills. It checks inventory, waits for combat to clear, and calls `Stop` once for loot completion, pause, cancel, or AutoRetainer handoff. Treat Hunter as exclusive while Evolved owns a hunt. Evolved verifies the matching `HuntDone`, idle Hunter, and settled movement and inventory before continuing; an uncertain hunt blocks fallback.

## Slash commands

`<…>` marks a required argument; `[…]` marks an optional argument.

### GatherBuddy and gathering

| Command | Behavior |
| --- | --- |
| `/gbr`, `/gatherbuddy` | Toggle the GatherBuddy window. Both names accept the same subcommands. |
| `/gbr vulcan` | Toggle the Vulcan window. |
| `/gbr auto` | Toggle AutoGather. |
| `/gbr auto on`, `/gbr auto off` | Enable or disable AutoGather. |
| `/gbr identify` | Resolve the current gathering request and find its best location. |
| `/gbr gearchange` | Equip the job's configured gearset for the current gathering target. |
| `/gbr teleport` | Teleport to the aetheryte for the current gathering target. |
| `/gbr mapmarker` | Flag the current gathering target on the map. |
| `/gbr information` | Print information about the current gathering target. |
| `/gbr waymarks` | Place the current location's configured waymarks if enabled. |
| `/gather <item name>` | Run the configured gathering steps for an item, including location selection, teleport, gear change, and marking as configured. |
| `/gatherbtn <item name>` | Do the same, restricted to Botanist. |
| `/gathermin <item name>` | Do the same, restricted to Miner. |
| `/gatherfish <fish name>` | Run the configured gathering steps for a fish. |
| `/gathergroup` | Show available timed gathering groups and usage. |
| `/gathergroup <group> [Eorzea-minute offset]` | Gather the group's active item or preferred location at the current Eorzea time plus the offset. |

The four item/fish gathering commands also accept `alarm` to use the last triggered gathering alarm, or `next` to try the next location for the previous target.

### Quick settings

| Command | Behavior |
| --- | --- |
| `/gbc` | Show quick-settings help. |
| `/gbc window` | Toggle the Gather Window. |
| `/gbc alarm` | Toggle gathering alarms. |
| `/gbc spear` | Toggle the Spearfishing Helper. |
| `/gbc fish` | Toggle the Fish Timer window. |
| `/gbc edit` | Toggle Fish Timer edit mode; entering edit mode also shows the timer. |
| `/gbc unlock` | Unlock the main window's position and size. |
| `/gbc collect` | Start Collectables automation. |
| `/gbc collectstop` | Stop Collectables automation. |

### Vulcan, vendors, and Market Board

| Command | Behavior |
| --- | --- |
| `/vulcan` | Toggle the Vulcan crafting window. |
| `/vulcan <list ID or list name>` | Open a saved crafting list. |
| `/vulcan craft <recipe ID or item name> [quantity]` | Start a temporary list for one recipe. Quantity defaults to `1`. Use the recipe ID if the item name matches multiple recipes. |
| `/vulcan craft-list <list ID or exact list name>` | Start Gather + Craft for a saved list using its settings. |
| `/vulcan status` | Show the latest command-started crafting run and confirmed progress across its batches. |
| `/vulcan cancel` | Cancel the active command-started crafting run after settling in-flight work. |
| `/vvendor` | Open the Vulcan Vendors tab. |
| `/vvendor buylist`, `/vbuylist` | Open the Vendor Buy List window. |
| `/vvendor buy <item ID or "exact item name"> <quantity> <max gil>` | Buy from NPC vendors for gil. Requires a complete plan under the cumulative cap before buying. |
| `/vvendor status` | Show the latest command-started NPC vendor purchase. |
| `/vvendor cancel` | Stop further batches for the active command-started NPC vendor purchase. |
| `/vcollect` | Open the Collectables turn-in and purchase window. |
| `/vulcanmb`, `/vmb` | Open the Vulcan Marketboard tab. Both names accept `buy`, `status`, and `cancel`. |
| `/vmb buy <item ID or "exact item name"> <quantity> <max gil> [--hq] [--scope <scope>]` | Search before traveling. Buy whole stacks to reach at least the requested quantity, within the total gil cap including tax. |
| `/vmb status` | Show progress or the result of the most recent command-started Market Board purchase. |
| `/vmb cancel` | Stop new submissions for the active command-started purchase. Any already-submitted stack still needs to settle. |

Market Board scope values:

| Value | Searches |
| --- | --- |
| `dc` | Supported data centers in the character's home region. |
| `world` | Worlds on the character's home data center. |
| `home` | The character's home world. |
| An exact world name, such as `Lamia` | That world only. |
| `--scope` omitted | The configured Vulcan Market Board purchase scope. |

Market Board purchases require the global Market Board purchase setting to be enabled. Quality defaults to NQ. The requested quantity is independent of current inventory: split stacks and extra units are allowed. The lower of the supplied cap and any configured Vulcan gil cap applies to the whole purchase; teleport fees are separate. Example: `/vmb buy "Aqueous Whetstone" 99 26000 --scope Lamia`.

### Diagnostics

| Command | Behavior |
| --- | --- |
| `/gatherdebug` | Toggle GatherBuddy's debug mode. |
| `/gatherdebug findrecipe <item name>` | Print up to ten matching recipe IDs. |
| `/gatherdebug recipenote <ingredient index> <click count> [hq] [open or recipe ID]` | Test Recipe Note ingredient clicks. A trailing recipe ID greater than `1000` also opens the recipe. |
| `/gatherdebug wary`, `/gatherdebug amiss` | Emit an English fishing diagnostic toast. |
| `/gatherdebug wary-de`, `/gatherdebug amiss-de` | Emit the German variants. |
| `/gatherdebug wary-fr`, `/gatherdebug amiss-fr` | Emit the French variants. |
| `/gatherdebug wary-jp`, `/gatherdebug amiss-jp` | Emit the Japanese variants. |
| `/gatherdebug repair` | Start the repair-system test. |
| `/gatherdebug repairstop` | Stop the test queue and its navigation. |
| `/gatherdebug repairpopulate` | Populate repair NPC data. |
| `/gatherdebug repairnpcs` | List loaded repair NPCs; run `repairpopulate` first if none are loaded. |
| `/ktkdebug_GatherBuddyEvolved`, `/ktkdebug_GatherBuddyReborn` | Toggle the bundled KamiToolKit debug window when its debug helpers are enabled. The Reborn name is a compatibility alias in Debug builds. |

## IPC endpoints

See [Automation IPC](AutomationIPC.md) for the upstream `Automation.*`, `Vulcan.*`, `AutoGather.*`, and `Vendor.*` list-run endpoints.

The names below are exact. **Function** endpoints return a value via `InvokeFunc`; **Action** endpoints are called via `InvokeAction` and return nothing. **Events** are subscribed to and return nothing. `string` labeled **JSON** means serialized JSON, not a typed object. Pass the returned `operationId` GUID as a `string` to subsequent calls.

### General and AutoGather

| Endpoint | Kind | Parameters | Return value or event payload |
| --- | --- | --- | --- |
| `GatherBuddyReborn.Version` | Function | None | `int`: general IPC version, currently `2`. |
| `GatherBuddyReborn.Identify` | Function | `string text` | `uint`: identified gatherable or fish item ID; `0` if no match. |
| `GatherBuddyReborn.Gather.Start` | Function | `uint itemId`, `string mode` | `string` (JSON): `{ accepted, itemId, mode, reason }`. A successful call launches a trip; it does not track item acquisition. |
| `GatherBuddyReborn.IsAutoGatherEnabled` | Function | None | `bool`: whether AutoGather is enabled. |
| `GatherBuddyReborn.GetAutoGatherStatusText` | Function | None | `string`: current AutoGather status text. |
| `GatherBuddyReborn.SetAutoGatherEnabled` | Action | `bool enabled` | `void`; requests the enabled state. Read `IsAutoGatherEnabled` to verify the state after admission checks. |
| `GatherBuddyReborn.TrySetAutoGatherEnabled` | Function | `bool enabled` | `bool`: `true` if AutoGather is in the requested state after the call, including if it was already there; `false` if the state differs. |
| `GatherBuddyReborn.IsAutoGatherWaiting` | Function | None | `bool`: whether AutoGather is waiting. |
| `GatherBuddyReborn.AutoGatherWaiting` | Event | None | No payload; raised when AutoGather enters waiting. |
| `GatherBuddyReborn.AutoGatherEnabledChanged` | Event | `bool enabled` | No return; payload is the new enabled state. |

Call `Gather.Start` from the Dalamud framework thread. `auto` matches `/gather`; `btn`, `min`, and `fish` match `/gatherbtn`, `/gathermin`, and `/gatherfish`. The call rejects incompatible items, unavailable locations, and active or unsafe game interactions. It does not enable continuous AutoGather.

Use `TrySetAutoGatherEnabled` to check whether a toggle took effect immediately.
For example, `InvokeFunc(false)` returns `true` when AutoGather is disabled after
the call. Use `IsAutoGatherEnabled` to read the current state separately.

### Crafting lists and runs

| Endpoint | Kind | Parameters | Return value |
| --- | --- | --- | --- |
| `GatherBuddyReborn.CraftingList.Version` | Function | None | `int`: contract version, currently `1`. |
| `GatherBuddyReborn.CraftingList.Start` | Function | `int listId` | `string` (JSON): `{ accepted, operationId, listId, state }` or `{ accepted: false, errorCode, error }`. Acceptance means queued, not started. |
| `GatherBuddyReborn.CraftingList.GetStartStatus` | Function | `string operationId` | `string` (JSON): `{ found, operationId, listId, state, message }` or `{ found: false, errorCode }`. |
| `GatherBuddyReborn.CraftingRun.Version` | Function | None | `int`: contract version, currently `1`. |
| `GatherBuddyReborn.CraftingRun.StartRecipe` | Function | `uint recipeId`, `int quantity` | `string` (JSON): `{ accepted, operationId, recipeId, quantity, state }` or `{ accepted: false, errorCode, error }`. `recipeId` is the recipe row ID, not its output item ID. |
| `GatherBuddyReborn.CraftingRun.GetStatus` | Function | `string operationId` | `string` (JSON): `{ found, cancelRequested, status }` or `{ found: false, errorCode }`. |
| `GatherBuddyReborn.CraftingRun.GetResult` | Function | `string operationId` | `string` (JSON): `{ found, available, operationId, result }` when finished, or `{ found, available: false, operationId, state }` while active. An invalid or unknown ID returns `{ found: false, errorCode }`. |
| `GatherBuddyReborn.CraftingRun.Cancel` | Function | `string operationId` | `string` (JSON): `{ accepted, operationId, cancelRequested }` or `{ accepted: false, errorCode, error }`. Poll for the final result. |

Start states are `Queued`, `Starting`, `Started`, and `Rejected`. `GetStartStatus` tracks admission only; pass the same saved-list operation ID to `CraftingRun` to track completion. One run ID covers all repeats. A paused run is still active.

An accepted command or IPC start remains `Queued` with a wait message while the original character's inventory is unreadable. Vulcan checks once per second and plans from current inventory when ready. Cancel during the wait with `/vulcan cancel` for command starts or `CraftingRun.Cancel` for IPC starts. A folder or repeat also waits at handoff when inventory is unreadable; a confirmed missing reservation requires restoring the deliverable and resuming.

The synchronous `Vulcan.StartList` returns a retryable error when player inventory is unreadable. It does not enqueue a deferred start.

The `status` and `result` objects contain `operationId`, `state`, and `phase` (`string`), `message` (`string` or `null`), `batch`, `batchCount`, `completedBatches`, and `currentBatchRemaining` (`int`), `confirmedCrafts` and `explicitSkips` (`long`), and `accountingCertain` (`bool` or `null`). Craft counts include precrafts and count confirmed synthesis operations, not output units. `accountingCertain` is `null` until terminal; `false` indicates that in-flight work or cleanup could not be fully verified. Terminal states are `Completed`, `Cancelled`, and `Rejected`.

### Crafting material gather lists

These endpoints edit AutoGather lists. They do not start crafting or gathering. Names are matched case-insensitively; ambiguous names fail. Only lists created through these endpoints can be edited or deleted through them.

| Endpoint | Kind | Parameters | Return value |
| --- | --- | --- | --- |
| `GatherBuddyReborn.Crafting.AddMaterialsToList` | Function | `string listName`, `Dictionary<uint, int> materials`, `bool replace` | `int`: resulting entry count, or `0` on failure. Keys are item IDs. Unsupported items and nonpositive quantities are skipped; approved Diadem materials map to the required raw targets. Pass `false` to add quantities or `true` to replace the list contents. |
| `GatherBuddyReborn.Crafting.AddItemToList` | Function | `string listName`, `uint itemId`, `uint quantity` | `int`: resulting entry count, or `0` on failure. Adds a raw gatherable or fish target. |
| `GatherBuddyReborn.Crafting.DeleteList` | Function | `string listName` | `bool`: whether an IPC-created list was deleted. |
| `GatherBuddyReborn.Crafting.GetListCount` | Function | `string listName` | `int`: entry count including disabled entries, or `-1` for missing or ambiguous names. |

### NPC vendor purchases

| Endpoint | Kind | Parameters | Return value or event payload |
| --- | --- | --- | --- |
| `GatherBuddyReborn.VendorPurchase.Version` | Function | None | `int`: contract version, currently `1`. |
| `GatherBuddyReborn.VendorPurchase.Start` | Function | `string requestJson` | `string` (JSON): `{ accepted, duplicate, operationId, state }` on acceptance or `{ accepted: false, errorCode, error }` on rejection. |
| `GatherBuddyReborn.VendorPurchase.StartWithBudget` | Function | `string requestJson` | `string` (JSON): same response as `Start`. Requires `maximumGil` in addition to the usual v1 fields. |
| `GatherBuddyReborn.VendorPurchase.GetStatus` | Function | `string operationId` | `string` (JSON): `{ found, operationId, caller, requestId, state, createdAt, startedAt, cancelRequested, message }` or `{ found: false, errorCode }`. |
| `GatherBuddyReborn.VendorPurchase.GetResult` | Function | `string operationId` | `string` (JSON): `found` and `available` indicate whether a terminal result exists. See result fields below. |
| `GatherBuddyReborn.VendorPurchase.Cancel` | Function | `string operationId` | `string` (JSON): `{ accepted, duplicate, operationId, state }` on acceptance. Rejections include `accepted: false` and `errorCode`; an already-terminal operation also returns `state`. |
| `GatherBuddyReborn.VendorPurchase.Completed` | Event | `string payloadJson` | No return. Payload is JSON `{ operationId }`; call `GetResult` for the outcome, including failures or cancellations. |

Example `requestJson`:

```json
{
  "version": 1,
  "caller": "ExamplePlugin",
  "requestId": "vendor-order-001",
  "currency": "gil",
  "items": [{ "itemId": 5106, "quantity": 20 }]
}
```

`currency` is optional; gil is the only supported currency. Send 1–50 distinct item rows. `itemId` is a positive `uint`; `quantity` is a positive integer up to `int.MaxValue`. `Start` does not accept a budget. For `StartWithBudget`, add `"maximumGil": 2000` (a positive `ulong`); no purchase begins unless the entire order fits the cap and live balance. The cap then applies across confirmed and pending purchases. A retained request with the same `caller` and `requestId` returns its existing operation ID; changing a budgeted request under that key returns `RequestConflict`.

A ready result has `found: true` and `available: true`. It returns `operationId`, `caller`, `requestId`, `completion`, `accountingCertain`, `cleanupSucceeded`, `totalConfirmedGil` (`ulong` or `null`), `message`, and `items`. Each result row has `itemId`, `requestedQuantity`, `acquiredQuantity`, `remainingQuantity`, `confirmedGil` (`ulong` or `null`), and `message`. Pending results return `found: true`, `available: false`, `operationId`, and `state`; invalid or unknown IDs return `found: false` and `errorCode`.

### Market Board purchases

| Endpoint | Kind | Parameters | Return value |
| --- | --- | --- | --- |
| `GatherBuddyReborn.MarketboardPurchase.Version` | Function | None | `int`: contract version, currently `1`. |
| `GatherBuddyReborn.MarketboardPurchase.Start` | Function | `string requestJson` | `string` (JSON): `{ accepted, duplicate, operationId, phase }` or `{ accepted: false, errorCode, error }`. |
| `GatherBuddyReborn.MarketboardPurchase.GetStatus` | Function | `string operationId` | `string` (JSON): `{ found, cancelRequested, status }` or `{ found: false, errorCode }`. |
| `GatherBuddyReborn.MarketboardPurchase.GetResult` | Function | `string operationId` | `string` (JSON): `{ found, available, operationId, result }` when finished, or `{ found, available: false, operationId, phase }` while pending. Invalid or unknown IDs return `{ found: false, errorCode }`. |
| `GatherBuddyReborn.MarketboardPurchase.Cancel` | Function | `string operationId` | `string` (JSON): `{ accepted, operationId, cancelRequested }` or `{ accepted: false, errorCode, error }`. Acceptance records cancellation; poll for the result. |

Example `requestJson`:

```json
{
  "version": 1,
  "caller": "ExamplePlugin",
  "requestId": "market-order-001",
  "itemId": 5261,
  "quantity": 99,
  "maximumGil": 26000,
  "quality": "nq",
  "scope": "Lamia"
}
```

`itemId`, `quantity`, and `maximumGil` are positive `uint` values. `quality` is optional (`nq` or `hq`); `scope` is optional (`dc`, `world`, `home`, or an exact world name). Defaults, whole-stack behavior, and gil caps match `/vmb buy`. A retained request with the same `caller`, `requestId`, and arguments returns its existing operation ID. Changing the arguments under that key returns `RequestConflict`. Commands and IPC share one active Market Board purchase.

When AutoRetainer MultiMode is enabled, standalone orders require AutoRetainer to be suppressed and idle. The caller keeps suppression in place until the order finishes. GatherBuddy does not change AutoRetainer settings.

The `status` and `result` objects have the same shape:

| Fields | JSON value |
| --- | --- |
| `operationId`, `phase`, `message` | Strings. |
| `itemId`, `itemName`, `scope`, `destination` | `itemId` is a `uint`; the rest are strings. May be `null` before resolution or when there is no active destination. |
| `isHq` | Boolean. |
| `requestedQuantity`, `confirmedQuantity`, `remainingQuantity`, `extraQuantity` | `uint` counts. Counts exclude a stack whose purchase could not be reconciled. |
| `effectiveMaximumGil`, `confirmedGil` | `ulong` amounts. Spend includes Market Board tax. |
| `outcome`, `reasonCode`, `cleanupSucceeded`, `stacks` | `null` until finished. Then `outcome` and `reasonCode` are strings, `cleanupSucceeded` is a boolean, and `stacks` contains `{ world: string, listingId: ulong, quantity: uint, gil: ulong }` for each confirmed stack. |

Phases: `Queued`, `Searching`, `Planning`, `Travelling`, `Reviewing`, `Settling`, `Cancelling`, `CleaningUp`, and `Finished`. Terminal outcomes: `Completed`, `PartiallyFulfilled`, `Cancelled`, `Failed`, and `Uncertain`. `Uncertain` means a submitted purchase could not be reconciled; do not treat it as a confirmed zero-spend failure. Cleanup is reported separately from purchase accounting. Market Board IPC has no completion event; poll `GetResult`.

## Implementation references

- [Slash-command registrations and handlers](../GatherBuddy/GatherBuddy.Commands.cs)
- [Gathering subcommand execution](../GatherBuddy/Plugin/Executor.cs)
- [IPC registrations and signatures](../GatherBuddy/Plugin/GatherBuddyIpc.cs)
- [Crafting-list operations](../GatherBuddy/Plugin/CraftingListIpcOperations.cs), [vendor purchase operations](../GatherBuddy/Plugin/VendorPurchaseIpcOperations.cs), and [Market Board operations](../GatherBuddy/Plugin/MarketboardOrderOperations.cs)
