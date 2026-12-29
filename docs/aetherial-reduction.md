# Aetherial reduction (Vulcan Reduce)

Vulcan's **Reduce** acquisition gathers the collectable mining or botany items that reduce into a material (for
example Levinchrome Aethersand from Levin Quartz and Calamus Root) and reduces only those. It is chosen per item in
the Materials window's **Acquire** column; **Auto** keeps the existing vendor/scrip behaviour.

## Requirements

- Aetherial reduction must be unlocked (quest 67633). Until then **Reduce** is disabled with a tooltip, a saved choice
  shows **Reduce !**, and the material is not planned as gatherable.
- Only Miner and Botanist sources are used; fish sources are never gathered.
- Sources must be gathered as collectables (AutoGather's collectable settings apply).

## Gather & craft

- The gather list holds every source at the missing amount (one result per reduced item is assumed). Completion is
  measured on the result item, like the Diadem approved/raw mapping; ordinary copies of a source don't count.
- AutoGather reduces exact main-bag slots through `AgentPurify.ReduceItem`, never the item list or **Automatic**, and
  never other reducible items. A pass starts when enough sources are held, bags are nearly full, or nothing can be
  gathered right now. It stops as soon as the result target is met; the remaining sources stay in the bags.
- Each reduction must raise the result count within 8 s, and a free slot or a stack with room is required first;
  otherwise AutoGather stops with the reason.
- The general **Aetherial reduction** setting is skipped while the run has Reduce targets (shutdown, idle and low bag
  space), so it can't consume the kept sources. Completely full bags still use it.
- Timed-node Market Board fallback: when no source window opens within the wait time, the result is bought like other
  timed items. Otherwise Reduce never buys.

## Gather-only lists

No targeted reduction or retry; the general **Aetherial reduction** setting applies as configured.

- **Start Gather**: every source gets the shared remainder; once the collectable sources held (plus results gained
  since the list was made) cover the shortfall, all of that material's source rows are removed. With **Count
  retainers** on, retainer copies of the result reduce the shortfall.
- **Gather list** (saved): the whole amount goes to the source whose window opens first when the list is made.

## Data

`GatherBuddy/Crafting/AetherialReductionTable.cs` is generated from Teamcraft's `reduction.json`. After a patch adds
new reduction results, run:

```powershell
pwsh tools/Update-ReductionData.ps1
```

Crystal results (item ID ≤ 19) and self-references are dropped. Rebuild and run the Acquisition tests afterwards.
