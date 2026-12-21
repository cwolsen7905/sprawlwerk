# Bugs and performance review

Branch `review/bugs-perf`, cut from `dev` at `45a5137`. Scope: the whole repo
(`src/SprawlWerk.Sim`, `game/`, `tests/`, `tools/`, CI, assets).

**Method.** This is a static read of the code. Nothing was profiled and the
game was not run. Costs below are estimates from reading the loops. Most per-tile costs are small on today's 32 × 32 map (1,024 tiles). Anything
marked *scales* grows with tile count, and the map size is still open, so those
items matter most if maps get bigger (128 × 128 is 16 times the work).

Severity: **High** is a crash, a freeze or a cost that compounds with map size.
**Medium** is a real bug or a measurable waste that is not urgent. **Low** is
polish or a latent risk.

## Quick wins

Each is a few lines and low risk.

1. Stop the sim catch-up loop from running unbounded (H2): cap ticks per frame.
2. Catch every exception from `SaveGame.Deserialize`, not just `SaveFormatException`, and validate map size before allocating (H3).
3. Set `_sun.DirectionalShadowMaxDistance` only when it changes (`CityWorld.cs:148`).
4. Cache the HUD's style boxes and colour overrides, and set them only when the value changes (M1). This removes several allocations per frame.
5. Make `CornerMark` redraw on toggle instead of every frame (`Hud.cs:754`).
6. Don't bump `MapRevision` when a recompute changes nothing, and defer the sink-cleanup rebuild until all sinks are done (H1, first two bullets).
7. Compute the preview quote once per frame, not twice (M2).
8. Make `CityMap.Neighbours` allocation-free (M4). It is hit in every flood fill.
9. Restrict CI `push` to `dev` and `main`; `pull_request` already covers branches (L5).
10. Re-encode the three music MP3s and the city ambience to Ogg at about 96 to 128 kbps (M6). That is roughly 45 of the 50 MB.

## High

### H1. The 3D view rebuilds the whole city, often twice, with per-instance engine calls (*scales*)

- `game/scripts/CityWorld.cs:141` calls `Rebuild()` whenever `MapVersion` moves. `Rebuild()` (`:239-415`) walks every tile and then rewrites every MultiMesh instance.
- It is triggered more often than it should be:
  - `Simulation.Step` raises `MapRevision` for the command (`Simulation.cs:159`) and again when the networks are recomputed on the same tick (`:173`).
  - Growth raises it (`:189`) and then raises it again on the next tick, when the dirty networks recompute (`:173`). That recompute usually produces identical power and road results, so the second rebuild draws nothing new.
  - Each finished sink animation sets `_fxRebuild` (`CityWorld.cs:500`). Sinks are staggered up to 0.6 s apart, so a burst of bulldozing causes a full rebuild every couple of frames. At the end of a sink the ghost is already scaled to about zero (`WorldFx.cs:115-117`), so these rebuilds change nothing visible.
- Per-tile allocations on every rebuild:
  - a `TileDraw` record per tile;
  - a `new List<TreePlacement>()` per tile even when there are no trees (`CityWorld.cs:293`);
  - a `List<(string, Transform3D)>` per tile with models (`:283`);
  - string lookups for model names (`TileModels.cs:58`);
  - a byte array and a nine-neighbour scan in `WaterLayer.Refresh` (`WaterLayer.cs:83-87`).
- The upload loops (`CityWorld.cs:374-378`, `:383-398`) call `SetInstanceTransform`, `SetInstanceColor` and `SetInstanceCustomData` once per instance. Each call crosses into the engine.
- Each MultiMesh is one object, so nothing is frustum-culled. The whole city is drawn, and shadow-cast in two splits, whatever the camera sees.

**Impact.** On today's 1,024 tiles this is probably tolerable. At 128 × 128 a rebuild is tens of thousands of allocations and engine calls, and it runs two to three times per growth event and repeatedly during bulldoze bursts. That produces visible hitches exactly when the city is busiest.

**Fix.**
1. Only bump `MapRevision` when a recompute changed something. Compare the new power and road arrays to the old ones, or have the recompute return a changed flag.
2. Defer the post-sink rebuild until `_sinking` is empty. Leave finished ghosts at their scaled-to-zero state.
3. Split the map into chunks (for example 16 × 16 tiles), one set of MultiMeshes per chunk, and rebuild only chunks whose tiles changed. This also restores frustum culling.
4. Upload each MultiMesh with one `Multimesh.Buffer` write instead of per-instance calls.
5. Reuse a scratch `List<TreePlacement>` and share the empty-list instances you already have.

### H2. The tick catch-up loop has no cap

`game/scripts/CityController.cs:111-123`:

```csharp
while (_tickAccumulator >= SecondsPerTick) { _sim.Step(); ... AutosaveNow() ... }
```

After any long frame (window drag on some platforms, a debugger pause, a big autosave, a slow `Rebuild`) the accumulator holds seconds of debt. At 4× speed a one-second stall owes 16 ticks. If a `Step` plus the frame's own work costs more than a tick, each frame owes more than the last one: a death spiral where the game freezes and never catches up.

**Impact.** Latent today (a `Step` is well under a millisecond on 32 × 32). It becomes a freeze on larger maps or slower machines, and autosave inside the loop adds a synchronous disk write to the worst frame.

**Fix.** Cap the work per frame, for example at 5 ticks, and drop or clamp the rest (`_tickAccumulator = Mathf.Min(_tickAccumulator, SecondsPerTick * cap)`). Move the autosave out of the loop, to once after the loop.

### H3. A damaged save can crash the game instead of being refused

`src/SprawlWerk.Sim/SaveGame.cs:182` builds the `Simulation` from `data.Width` and `data.Height` before the row lengths are checked. Only the height is tied to an array length (`:179-180`); the width is not. A save with, say, `Width = 2000000000, Height = 1` makes `new Simulation` allocate multi-gigabyte arrays (`CityMap`, three in `PowerGrid`, `RoadAccess`). A product like 70000 × 70000 overflows `int` in `width * height` and throws `OverflowException`. Neither is a `SaveFormatException`, and every caller catches only that type:
`CityController.cs:310`, `SaveBrowser.cs:182`, `SaveWindow.cs:148`, `ShellMenu.cs:182`.

**Impact.** A hand-edited, truncated-then-patched or shared-by-a-stranger save file takes the game down instead of showing "could not load". Saves are user files that people will share.

**Fix.**
1. In `Deserialize` (and `ReadInfo`), reject dimensions above a sane cap (for example 1,024 per side, or 4 million tiles) and validate every row length before constructing `Simulation`.
2. Wrap the call in the game in a broad catch that turns any exception into the same "could not load" message and keeps the current city.
3. Add tests for a huge width and for an overflowing product.

## Medium

### M1. The HUD creates style boxes and theme overrides every frame

`Hud._Process` (`Hud.cs:174-189`) calls update methods that rebuild objects each frame:
- `UpdateTopBar` makes a new `StyleBoxFlat` and calls `AddThemeStyleboxOverride` and `AddThemeColorOverride` every frame (`:321-332`). `ShowTreasury` does the same (`:338-357`), as does `BudgetWindow.Update` (`BudgetWindow.cs:156-159`).
- `UpdateCostTag` builds a `WellBox` and applies two overrides every frame while a preview is showing (`:562-564`).
- `UpdateTools` allocates two closures per tool button per frame (`:512-513`) and formats the tool's name, cost and hint strings every frame (`:529-532`) just to compare them.
- `PlaceFloating` calls `ResetSize()` on the toast box and open flyouts every frame (`:196-203`) and allocates a lambda in `Find` (`:201`).
- `CornerMark._Process` calls `QueueRedraw()` every frame (`:754`).
- `BudgetWindow.Update` scans the whole map twice per frame while open (`ProjectBudget`, then its own count loop, `:115` and `:136-146`). The city is paused while it is open, so the numbers cannot change.

Each theme-override call raises a theme-changed notification and re-lays-out the control. That is constant GC pressure and layout churn for a screen that rarely changes.

**Fix.** Cache the three or four style boxes once. Track the last shown values (funds, net, tool, demand) and update only on change. Use `Toggled` for `CornerMark`. In `BudgetWindow`, refresh when the sim tick, tax rates or map revision change.

### M2. The drag preview plans the command twice per frame

`CityWorld.UpdatePreview` (`CityWorld.cs:603-609`) calls `PreviewCommand()` and `Sim.Quote` each frame, and `Hud.UpdateCostTag` (`Hud.cs:555-557`) does the same again. A quote walks the whole drag rectangle (`Commands.cs:36-50`), so a 100 × 100 zone drag costs 20,000 tile visits per frame plus two allocated commands. The early return in `UpdatePreview` (`:609`) happens after the quote, so it does not help.

**Fix.** Compute `(command, quote)` once per frame in `CityController` (or when hover, drag, tool, funds or `MapRevision` change) and have both views read it.

### M3. Listing saves parses every file completely, up to three times per click

`SaveStore.List` (`SaveStore.cs:23-48`) reads and deserialises each save in full (`SaveGame.ReadInfo`, `SaveGame.cs:152`, which parses the heights, rows, buildings and stress lists) just to show a date, tick and funds. It runs from:
- `ShellMenu.RefreshContinue` (`ShellMenu.cs:158`) every time the title menu is shown;
- `ShellMenu.ContinueTarget` (`:168`), which `ContinueNow` calls again (`:173`) before reading the chosen file a third time;
- `SaveWindow.Refresh` (`SaveWindow.cs:74`) on open and after every save;
- `SaveBrowser.Refresh` (`SaveBrowser.cs:140`).

**Impact.** Small at 32 × 32, growing with map size and with the number of saves, all on the main thread.

**Fix.** Cache `SaveEntry` by file name and modified time. Better, write a small header the list can read without the body (version, size, tick, funds in the first few keys, or a sidecar), and read it with `Utf8JsonReader`, stopping after the header. Have `ContinueNow` reuse the listing it already has.

### M4. The simulation's flood fills and passes allocate heavily (*scales*)

- `CityMap.Neighbours` (`CityMap.cs:34-40`) is an iterator, so every call allocates. It is called once per visited tile in the power passes (`PowerGrid.cs:123`, `:146`), the road pass (`RoadAccess.cs:59`) and the growth pass (`Growth.cs:154`).
- `PowerGrid.Recompute` also allocates a `Queue`, a `List` and a sorted tuple list per recompute (`PowerGrid.cs:109-110`, `:157`, `:165`) and does `i % Width, i / Width` per visit. `RoadAccess.Recompute` allocates a queue (`:48`).
- `GrowthPass` (`Growth.cs:134-176`) allocates a candidate list per zone, calls `BuildingTypesFor` (which builds a new list) per zone, uses `RemoveAt` in a loop (O(n²) when many are picked, `:168`), and a linear scan to pick each (`:166`). `DeclinePass` allocates a `bool[n]` and a pool list per zone and uses `RemoveAt` too (`Decline.cs:74`, `:95`, `:103`).
- `Recount` and `ProjectBudget` each scan the whole map.

**Impact.** Recompute runs on every map change. At 128 × 128 each is tens of thousands of short-lived allocations, which shows up as GC hitches during building.

**Fix.** Replace `Neighbours` with an inline four-direction loop or a struct enumerator. Keep reusable `int[]` queues and scratch lists as fields. Cache `BuildingTypesFor` per zone, and pick with swap-remove (order only has to be deterministic, which index order plus `CityRandom` already guarantees; swap-remove keeps that if the swap rule is fixed).

### M5. Growth ignores power capacity, so new buildings can darken old ones

`GrowthPass` only requires the lot to be powered now (`Growth.cs:152`). Power then recomputes on the next tick, and `PowerGrid.Recompute` serves zones nearest the plant first (`PowerGrid.cs:165-183`). A grown building draws its type's `powerUse` (for example a depot uses 3 where its bare industrial lot used 1), which is more than the lot counted for. When a plant is near full, new buildings close to it push the farthest existing ones into darkness. Dark buildings take bad months and decline (`Decline.cs:86`), so the city abandons its own outskirts after growing.

**Fix, if this is not the intended difficulty.** Have growth subtract the building's extra draw from the remaining supply of its network (the recompute already computes `remaining`), or refuse growth when the network's supply is within one growth pass of its demand. Add a test that grows a city to its supply limit and checks no already-built tile loses power.

### M6. The audio is about 50 MB of the repo and the bundle

`game/assets/audio` totals roughly 50 MB; everything else under `game/assets` is about 4 MB. The largest files:

| File | Size |
|---|---|
| `music/wholesome.mp3` | 14.6 MB |
| `music/airport_lounge.mp3` | 12.3 MB |
| `music/jazz_brunch.mp3` | 10.3 MB |
| `ambience/city.ogg` | 8.2 MB |
| `music/calm_track.ogg` | 3.4 MB |
| `ambience/birds.ogg` | 3.1 MB |

The git pack is already about 48 MB, and every re-encode adds another full copy to history. At runtime `AudioStreamMP3` holds the whole encoded file in memory while a track plays.

**Fix.** Re-encode the music and ambience to Ogg Vorbis at about 96 to 128 kbps (about 3 to 5 MB per track), and do it once, before more versions land in history. If the repo is going to keep growing, move binary assets to Git LFS (`.gitattributes` already anticipates it).

### M7. Saves are written as indented JSON with one number per line, on the main thread

`SaveGame.cs:35` sets `WriteIndented = true`, and heights go out as `int[][]` (`:136`), so every tile's height is its own line. At 32 × 32 that is 1,000+ lines; at 256 × 256, about 65,000. `CityController.AutosaveNow` (`CityController.cs:290-294`) serialises and writes this synchronously once a month, from inside the tick loop (see H2), and `SaveStore.List` then reads it all again (M3).

**Fix.** Write heights as one string per row (like `Kinds`) or as a compact array, and indent only the header. Move the file write to a background task, keeping the serialisation on the main thread so the snapshot is consistent.

### M8. CI never builds the game project

`.github/workflows/ci.yml` restores and tests only `tests/SprawlWerk.Sim.Tests`. A compile error in `game/` (all the rendering, input and UI code, about 5,000 lines) passes CI and is found only when someone opens the editor. The Godot.NET.Sdk package restores from NuGet, so `dotnet build game/SprawlWerk.csproj` should work on the runner without the editor.

**Fix.** Add a build step for `game/SprawlWerk.csproj`. It also catches drift between `Godot.NET.Sdk` and the editor version that `CLAUDE.md` asks you to keep in step.

### M9. Rendering defaults are on the expensive side for this look

`game/project.godot:16` selects the Forward Plus renderer. `CityWorld.BuildEnvironment` turns on SSAO (`CityWorld.cs:678`) and a two-split shadow map with blur (`:694`, `:693`). An orthographic low-poly city with soft light does not need SSAO, which is a full-screen pass and one of the heavier effects on integrated GPUs and laptops. There is no MSAA setting, so geometry edges are aliased on a view made of hard edges.

**Fix.** Make SSAO and shadow quality options (off by default on low-end hardware), consider the Mobile or Compatibility renderer if integrated-GPU performance matters, and turn on MSAA or FXAA in the project settings. Profile before choosing.

### M10. Smoke is one GPU particle system per source, each pre-simulated for 3.6 s

`WorldParticles.SetSmoke` (`WorldParticles.cs:88-105`) creates a `GpuParticles3D` with `Preprocess = SmokeLifetime` for every smoking tile. Loading or rebuilding a city with many working industrial buildings creates all of them at once, and each pre-simulates 3.6 s of particles. Rebuilds also reallocate the dictionary passed in (`CityWorld.cs:514`).

**Fix.** Cap the number of simultaneous emitters (nearest to the camera first), drop `Preprocess` or lower it, or drive smoke from one shared emitter or a MultiMesh of billboards.

## Low

### L1. The query card can show stale plant numbers

`QueryCard.Display` redraws only when the `TileReport` changes (`QueryCard.cs:46`). For a power plant the card text uses `sim.Power.Demand` and `Supply` (`:64`), which are not in the report. Open on a plant, and the numbers stay frozen while demand changes. **Fix:** add demand and supply to `TileReport`, or refresh when `MapRevision` changes.

### L2. Particle cleanup timer can call `QueueFree` on a freed node

`WorldParticles.Retire` (`:118`) hooks `emitter.QueueFree` to a timer. If the tree is torn down or the emitter freed first, the handler runs on a disposed object and throws `ObjectDisposedException`. **Fix:** check `IsInstanceValid(emitter)` in the handler.

### L3. Loading a save keeps the old tool, pause and drag state

`CityController.LoadFromJson` (`:276-287`) resets taxes, the drag and `Inspected`, but not `_paused`, the tool or the speed. `Replace` (`:258-269`) does reset `_paused`. A load while paused stays paused; inconsistent between new-city and load. Decide which is intended and make both paths match.

### L4. The settings file is rewritten on every slider tick

`AudioDirector.SetVolume` calls `SaveVolumes` (`AudioDirector.cs:154`) on every `ValueChanged` (`:240`), which loads and saves the config file each time while a slider is dragged. **Fix:** save on `DragEnded` or debounce.

### L5. CI runs twice for pull requests from branches in this repo

`ci.yml` triggers on `push` to every branch and on `pull_request`, so a PR branch runs the suite twice. **Fix:** limit `push` to `dev` and `main`. There is also no NuGet cache.

### L6. The 2D debug view redraws the whole map every frame

`CityView._Process` calls `QueueRedraw()` every frame (`CityView.cs:48`), and `_Draw` allocates two diamond arrays per tile plus an `IsBeach` scan (`:93-111`). It is a debug view, so low priority; redraw on hover, camera or map-revision change if it stays.

### L7. Content overrides are not checked for role or zone changes

`ContentLoader.Load` replaces a type with an override (`ContentLoader.cs:88-97`) without checking that the replacement keeps the same role, zone and network as the original. An override of `base:road` that declares itself a zone loads successfully but breaks `KindIds` and price lookups. Reject an override whose role, zone or network differs.

### L8. Smaller notes

- `PowerGrid.cs:77` and `:79` run the same `PlantCapacity` non-negative check twice. Harmless, but one is redundant (or was meant to check something else).
- `PlaceCommand.Plan` loops over the rectangle without clamping to the map first (`Commands.cs:38-39`). A rectangle with a huge `Width` and `Height` iterates all of it, mostly skipping off-map tiles. Clamp the loop bounds.
- `SaveGame.Deserialize` accepts a building whose type belongs to a different zone than its tile (`SaveGame.cs:201-210`). Check the type's zone matches `ZoneOf(tile.Kind)`.
- The model shader derives "up" from `MODEL_MATRIX * NORMAL` (`WorldLook.cs:171`), which is wrong for non-uniform scale (the rise animation and `Stretch`); use the normal matrix.
- `GameContent` loads only the `base` pack and keys art to `base:` ids (`GameContent.cs:45`, `:82`), so art from other packs is ignored.
- `UiIcons.Get` converts each icon with per-pixel `GetPixel` and `SetPixel` calls (`UiTheme.cs:462-464`), about 3,600 calls per icon at first use. Fine now; a `Modulate` or shader tint would avoid it.
- SVG icons are 8 KB each with embedded provenance metadata (`ASSETS.md` says they are kept as delivered); about 250 KB in total, so negligible.
- Event handlers in `Hud`, `CityWorld` and `CityView` (`CityReplaced`, `Message`) are never unsubscribed. Harmless while the main scene is never reloaded.

## Checked and found fine

- The simulation keeps its engine-agnostic rule; `tools/check-sim-no-godot.sh` and the asset licence check read correctly.
- Fixed ticks are independent of frame rate, and all randomness goes through `CityRandom`; growth and decline pick in index order, so results are deterministic.
- Derived networks are marked dirty and recomputed only after a map change, as the repo rules require.
- Atomic save writes (temp file then rename) are done correctly in `SaveStore.WriteAtomic`.
- 3D models total only about 2.7 MB. Fonts are about 0.8 MB.
- Map drawing uses MultiMeshes, so draw calls are few even though uploads are heavy (H1).
