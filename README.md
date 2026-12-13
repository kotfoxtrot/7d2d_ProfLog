# ProfLog

A read-only measurement mod for the 7 Days to Die dedicated server. It wraps the engine's hot call
sites with Harmony, marks every subsystem of Unity's PlayerLoop, and every N seconds samples the
counters, the frame time distribution, the world state, per-thread process CPU, the Boehm collector,
process memory, the memory pools, Unity's native objects and the managed heap into TSV files.

> Server-side Harmony mod · 7 Days to Die dedicated server 3.x · no client download · read-only

## What it does

* times every call site in its patch table — 55 methods in this build — plus an outermost wrapper
  on `GameManager.Update` and a lock-wait prefix on `RegionFileManager.CullExpiredChunks`;
* splits the whole frame into PlayerLoop subsystems with wall time, main-thread CPU and allocated
  bytes for each, so the part of the frame outside `GameManager.Update` (physics, Mecanim, every
  other MonoBehaviour, the frame limiter) stops being one opaque number;
* times the Unity callbacks of entities — `Update`, `FixedUpdate`, `LateUpdate` of every `Entity`,
  `AvatarController` and `EModelBase` subclass — and `World.TickEntity`, per entity class; on demand
  also the `Update` of every other MonoBehaviour, per type;
* keeps the distribution of frame times, not just the mean, and records every frame slower than a
  threshold with its own breakdown: phases, probes, entity callbacks, GC, allocation;
* reads the Boehm collector directly: collections, their time, bytes allocated by all threads, heap,
  free and reclaimed bytes, and which frames a collection landed in;
* attributes allocated bytes to the main-thread probes and to the PlayerLoop subsystems;
* records per-thread CPU from `/proc/self/task`, so "the main thread is busy" and "the main thread
  is asleep" stop being the same number;
* records network packages per type: parsing on the reader threads, processing on main,
  serialization on the writer threads, with counts, bytes and time;
* records the cost of buffs per buff and event type, and of `EntityAlive.FireEvent` per event type;
* records world state: players, zombies, chunks, save directory size, pending resets, GC counters,
  heap and RSS;
* breaks RSS down from `/proc/self/status`, glibc `mallinfo2` and `/proc/self/smaps`;
* records what the `MemoryPools` free lists retain, per element type and per size class;
* censuses live `UnityEngine.Object` counts and their native memory per type, the loaded
  `AssetBundle`s, the components that cost the engine time (Animator, Rigidbody, colliders and
  others), and the names and types behind the counts, which is how a leak gets a source;
* splits the managed heap by owner: every 300 s it walks the object graph from known game roots —
  chunks, pools, region files, world generation, prefabs, decorations, dynamic mesh, entities, player
  maps, persistent players, pathfinding, definitions — and writes the bytes each of them holds;
* on demand censuses the whole managed heap by type, with the referrer chain of the largest objects,
  which is how a gigabyte of `UInt16[]` gets an owner;
* keeps a journal of what happened when: joins and disconnects, blood moon, hordes, console
  commands, pool cleanups, censuses;
* writes summaries into the server log and into its own file.

It changes no game behaviour. There are no switches that alter the game, no cleanup, no eviction —
the only thing it can do to the server is cost frame time. Three things touch more than a method
boundary, and none of them changes what the game computes:

* markers are inserted into the PlayerLoop with `PlayerLoop.SetPlayerLoop`; they only read clocks;
* `ConnectionManager.ProcessPackages` gets a transpiler that routes the `NetPackage.ProcessPackage`
  call through a timing wrapper which calls the same method with the same arguments;
* the lock-wait measurement (`lockprobe`) can perturb lock ordering and can be turned off while
  running;
* the heap part walk disables the collector while it runs and stops every thread for a few
  milliseconds to read the type table and the heap sections; to report the game's own estimate it
  calls `Chunk.GetUsedMem`, which rewrites a cached statistics field nothing else reads;
* `proflog heap census now` forces a full collection and stops every thread for the length of the
  census, seconds on a large heap. It never runs by itself.

## Requirements

| | |
|---|---|
| game | 7 Days to Die dedicated server **3.x** |
| dependency | `0_TFP_Harmony` (ships with the server) |
| clients | nothing to download, server-side only |
| config file | none — everything is set from the console |
| platform | Linux x86_64; the managed heap tools need `libproflogheap.so` next to `ProfLog.dll`, the rest works without it |

Branches of this repository:

| branch | game version |
|---|---|
| [`3.x`](https://github.com/kotfoxtrot/7d2d_ProfLog/tree/3.x) | 3.0, 3.1, 3.2 |
| [`2.6`](https://github.com/kotfoxtrot/7d2d_ProfLog/tree/2.6) | 2.6 |

Version 1.7 is built against V 3.5 (b16), Unity 2022.3 and the Mono 6.13 runtime that ships with it.
The Boehm collector inside that runtime reports itself as bdwgc 7.7.0.

This mod is standalone: it does not need, and is not needed by, anything else. See
[Related mods](#related-mods) for what it is usually run next to.

## Install

### From a release

1. Download the archive for your game version from
   [Releases](https://github.com/kotfoxtrot/7d2d_ProfLog/releases).
2. Unpack it into `<server>/Mods/` so that you end up with `<server>/Mods/1_ProfLog/` containing
   `ProfLog.dll`, `libproflogheap.so` and `ModInfo.xml`.
3. Restart the server.

### From source

```bash
git clone -b 3.x https://github.com/kotfoxtrot/7d2d_ProfLog.git
cd 7d2d_ProfLog
dotnet build -c Release -p:GameRoot=/path/to/server
```

`GameRoot` is the dedicated server root — the folder holding `7DaysToDieServer_Data/Managed` and
`Mods/0_TFP_Harmony`. Omit `-p:GameRoot` and the path baked into the `.csproj` is used. The build
references the game assemblies in place and never copies them.

The same build compiles `native/proflogheap.c` with `gcc` into `bin/libproflogheap.so`. The library
links nothing but libc: every runtime function it calls is resolved by the mod at startup and handed
over as a pointer, so it does not depend on where the game keeps its Mono runtime.

Copy `bin/ProfLog.dll`, `bin/libproflogheap.so` and `ModInfo.xml` into `<server>/Mods/1_ProfLog/`.

### Folder name

The folder must start with `1_`. Mods are loaded in alphabetical order: `0_TFP_Harmony` provides
Harmony and has to come first. For a profiler the position also decides what it can see — the
`UpdateOuter` probe is only outermost with respect to mods whose patches are applied after it, so
`1_` directly after Harmony is what makes "everything else is inside this number" true.

## Commands

```
proflog                      status
proflog on | off             enable or disable counter recording
proflog interval <sec>       sampling interval, minimum 1 (default 10)
proflog summary <n>          write a log summary every n samples, 0 disables (default 6)
proflog flush                flush output files to disk
proflog where                print output file paths
proflog patches              list patched and failed call sites
proflog env                  print environment and settings line
proflog missing              list reflection members that failed to resolve
proflog reset                zero all counters

proflog cull                 RegionFileManager state snapshot
proflog cullbench [n]        benchmark the CullExpiredChunks loop on live data, n iterations (default 3)
proflog lockprobe on | off   the lock-wait measurement prefix

proflog pools                MemoryPools free-list snapshot with per size class breakdown
proflog pooldetail on | off  write the per size class pools TSV (default on)

proflog native               last native object census, counts and native bytes per Unity type
proflog native now           force a census right now, blocks the calling frame
proflog native on | off      the periodic census (default on)
proflog native every <sec>   seconds between censuses (default 300)
proflog native cap <n>       skip byte sizing for a type with more than n objects (default 300000)
proflog native names on|off  collect the top objects by native size and the name groups (default on)
proflog native components on|off  census Animator, Rigidbody, colliders and other components (default on)

proflog bundles              list the AssetBundles currently held by AssetBundleManager

proflog phases               PlayerLoop subsystems of the last interval, ms per frame wall(cpu)
proflog phases on | off      pause or resume the PlayerLoop markers
proflog phases cpu on|off    main-thread CPU per subsystem (default on)
proflog phases alloc on|off  allocated bytes per subsystem (default on)

proflog frames               frame time distribution of the last interval
proflog spike <ms>           record frames at least this slow into the spikes TSV (default 100, minimum 51)
proflog spikes [n]           the last n recorded spike frames (default 5)

proflog gc                   Boehm collector state right now and over the last interval
proflog alloc on | off       allocated bytes per main-thread probe (default on)

proflog entities             entity Unity callbacks and World.TickEntity by class, last interval
proflog entities on | off    the entity callback timing (default on)
proflog scripts on | off     time Update/FixedUpdate/LateUpdate of every other MonoBehaviour (default off)
proflog scripts budget <ms>  how many ms per frame patching for scripts on|off may take (default 4)

proflog net                  network packages by type, last interval
proflog net on | off         the package timing (default on)
proflog buffs                buff and MinEvent cost, last interval
proflog buffs on | off       the buff timing (default on)

proflog rss                  /proc status, mallinfo2 and the last smaps breakdown
proflog rss now              run an smaps breakdown at the next sample
proflog rss every <sec>      seconds between smaps breakdowns, 0 disables, minimum 30 (default 300)
proflog rss mallinfo <sec>   seconds between mallinfo2 reads, 0 disables (default 60)

proflog events [n]           the last n journal events (default 15)

proflog heap                 heap tools state, the last part walk and the last census top
proflog heap parts           the last walk of the managed heap by part
proflog heap parts now       walk the parts at the next sample
proflog heap parts every <sec>  seconds between part walks, 0 disables, minimum 60 (default 300)
proflog heap parts budget <ms>  time budget of one part walk (default 5000)
proflog heap census          what a full census does and what the last one cost; runs nothing
proflog heap census now [owners <k>] [depth <n>]  full census by type (default k=32, depth=4)
proflog heap census top [n]  the n largest types of the last census (default 25)
```

**The first thing to do after startup is `proflog patches`.** If anything in that list has failed,
the corresponding columns stay at zero, and you need to know that before you analyse anything. The
list covers the patch table, the entity callbacks, the network, buff and journal hooks, and ends
with the state of the PlayerLoop markers, the Boehm binding and the thread CPU clock.
`proflog missing` does the same for the reflection members the probes read state through.

## Where it writes

`<SaveGameDir>/ProfLog/`:

| file | contents |
|---|---|
| `proflog_probes_<stamp>.tsv` | one row per interval: every probe's call count and total ms, plus the world state and memory columns |
| `proflog_threads_<stamp>.tsv` | one row per thread per interval, CPU from `/proc/self/task` |
| `proflog_pools_<stamp>.tsv` | one row per array pool per interval, with the per size class breakdown (`pooldetail off` stops it) |
| `proflog_native_<stamp>.tsv` | one row per Unity type per census, with deltas from the previous census and, for components, active and busy counts |
| `proflog_names_<stamp>.tsv` | after each census: the most numerous and the fastest growing names (mesh, material) and types (scriptableobj, monobehaviour) |
| `proflog_phases_<stamp>.tsv` | one row per PlayerLoop subsystem per interval: calls, wall ms, main-thread CPU ms, allocated KB |
| `proflog_behaviours_<stamp>.tsv` | one row per entity class and callback per interval; with `scripts on` also one row per MonoBehaviour type |
| `proflog_spikes_<stamp>.tsv` | one row per frame slower than the spike threshold, with that frame's breakdown |
| `proflog_net_<stamp>.tsv` | one row per package type and direction per interval: count, bytes, ms |
| `proflog_buffs_<stamp>.tsv` | one row per buff and event type, and per event type, per interval |
| `proflog_events_<stamp>.tsv` | the journal, one row per event |
| `proflog_rss_<stamp>.tsv` | one block per smaps breakdown: category totals, anonymous memory by mapping size, the largest files |
| `proflog_heapparts_<stamp>.tsv` | one block per part walk: one row per part, then the sum, the collector's bytes in use and the remainder |
| `proflog_heap_<stamp>.tsv` | one block per census: one row per managed type with count, bytes and the change since the previous census |
| `proflog_heapobj_<stamp>.tsv` | one block per census: timings, the largest objects with their referrer chains, Boehm object kinds, non-object blocks |
| `proflog_summary_<stamp>.log` | the same summaries that go to the main log, with timestamps |

Summaries are mirrored into the main server log with the `[ProfLog]` prefix. A separate file is
needed because on a production server `log/console/*.log` is often empty and the output otherwise
only lives in a tmux pane with limited scrollback.

Every file starts with `#` comment lines that document its own columns, so a TSV stays readable
without this README.

Volume over 12 h at a 10 s interval, measured with version 1.5: probes ≈ 4–6 MB, threads ≈ 10–15 MB,
summary ≈ 1 MB. The pools file adds one row per array pool per sample; the native file adds one row
per censused type per census, and censuses default to one every 300 s. Version 1.6 makes the probes
row wider and adds the files above; of those, phases, net and buffs grow with every sample (one row
per active subsystem, package type or buff), the others only with spikes, events, censuses and smaps
breakdowns. Their volume has not been measured on a live server yet.

## What each probe answers

### Frame boundaries

`GmUpdate` — work inside `GameManager.gmUpdate`, the server ceiling being 50 ms. This is **not** the
whole frame: by measurement the main thread spends roughly twice as much CPU outside it as inside.
Three probes break that gap down.

| probe | what it measures |
|---|---|
| `FrameWall` | the real frame time — the delta between entries into `GameManager.Update`. Gaps longer than 2 s are discarded so that world loading does not spoil the average |
| `UpdateOuter` | everything inside `GameManager.Update`: the body (`gmUpdate`) plus other mods' postfixes. Prefix is `Priority.First`, postfix is `Priority.Last`, so foreign patches are guaranteed to be inside |
| `MultiBlockMain` | `MultiBlockManager.MainThreadUpdate` from `World.OnUpdateTick`, also outermost — it covers `Deferred.DrainMainThread` from MaxChunkAgeDeadlockFix with its `TryEnter(chunksInSaveDir, 20)` |

The decomposition printed by the `frame:` line in the summary:

```
UpdateOuter − GmUpdate               = the cost of all foreign postfixes on GameManager.Update
FrameWall − UpdateOuter − LateUpdate = the Unity engine plus the frame limiter's sleep
FrameWall − mainCpu                  = how much the thread actually sleeps
```

`mainCpu` is taken from `/proc/self/task/<pid>/stat` over the same interval and divided by the frame
count. It is what separates "sleeping" from "computing something uncovered": if `offUpdate` is large
while `idle` is small, then real work is happening outside `GameManager.Update` — Physics, Mecanim,
foreign MonoBehaviours. [PlayerLoop phases](#playerloop-phases) and
[entity callbacks](#entity-callbacks-and-scripts) take that remainder apart; `main_cpu_ms` is the
same main-thread CPU as a probes column.

### Composition of the main thread

| probe | question it settles |
|---|---|
| `CopyChunks` | the hypothesis that uploading collision meshes is the biggest item on main. Budget in code is 25 ms |
| `NetChunkSetup` | chunk serialization for the network on main, and how many times per chunk with N observers |
| `SendChunks` | the outer boundary of the above |
| `SaveSnapMain` | the remainder of save serialization on main after the main path moved to a thread |
| `TickEntity` | the full cost of an entity per tick, including overrides — a reliable per-entity total |
| `HumanUpdateLive` / `PlayerUpdateLive` | separating zombies from players; `OnUpdateLive` is only the base part inside them |
| `UpdateTasks`, `MoveHelper`, `VoxelRaycast`, `CanBeSeen` | the real cost of PhysX rays on zombies, and whether it grows with the horde |
| `PathCalc` | the limit of 8 paths per frame in the ASP coroutine |
| `ChunkTeTick` | tile entity ticks across all active chunks |
| `MapRender` | `EncodeToPNG`/`LoadImage` on main |
| `StabilityStep` | a budget of 3 ms per 0.1 s — is it being exhausted |
| `BuffsTick`, `EntityActivity`, `NetDistrib`, `PowerUpdate`, `ProcessPkgs` | entity buffs, activity update, entity distribution, power grid, packet reception on main |
| `BlockTicker`, `LetBlocksFall`, `SleeperTick`, `AiDirector`, `DetermineChunks`, `GroundAlign`, `MainThreadTasks`, `WaterSimUpdate`, `LateUpdate` | the rest of the frame |
| `ConnUpdate`, `ConnLateUpdate`, `ConnFlush` | `ConnectionManager.Update`, `LateUpdate` and `FlushClientSendQueues`. `ConnectionManager` is its own MonoBehaviour, so this runs **outside** `GameManager.Update`; `ConnUpdate` contains `ProcessPkgs` and `ConnFlush` |
| `ProgressionUpdate` | `Progression.Update`, called from `EntityAlive.Update` every frame for every living entity, also outside `GameManager.Update` |

The difference between `GmUpdate_ms` and the sum of the nested probes is what the probes do not
cover: mods, the Unity part of the frame, Mecanim, physics.

### PlayerLoop phases

At game start a marker is inserted before every leaf subsystem of the current PlayerLoop and one
after the last subsystem of the last phase. A marker reads the clock, the main thread's CPU clock
(`clock_gettime(CLOCK_THREAD_CPUTIME_ID)`) and the collector's allocated-bytes counter, and charges
the span since the previous marker to the subsystem that ran in it. The result is a complete
partition of the frame:

* `phases` TSV — one row per subsystem, e.g. `FixedUpdate.PhysicsFixedUpdate`,
  `Update.ScriptRunBehaviourUpdate`, `PreLateUpdate.DirectorUpdateAnimationBegin`, with `calls`,
  `wall_ms`, `cpu_ms` and `alloc_kb`;
* probes columns `ph_<phase>_ms` and `ph_<phase>_cpu_ms` — the same summed per top-level phase;
* `OutsideLoop` — from the end of `PostLateUpdate` to the start of the next frame's
  `Initialization`;
* `fixed_steps` — how many times the `FixedUpdate` phase ran; physics cost scales with it.

`wall_ms` much larger than `cpu_ms` means the main thread was waiting in that subsystem: the frame
limiter, job completion on the worker threads, or a world stopped by the collector. Wherever the
frame limiter sleeps, it shows up as one such subsystem or as `OutsideLoop`.

`Update.ScriptRunBehaviourUpdate` contains every `MonoBehaviour.Update`, including
`GameManager.Update` (`UpdateOuter`) and `ConnectionManager.Update` (`ConnUpdate`), so the rest of
it is everybody else's `Update`. The game itself never calls `SetPlayerLoop`. If another mod replaces
the loop later and the markers stop firing, ProfLog notices within two seconds, moves the frame
clock back to `GameManager.Update` and writes a `phases_lost` event.

### Frame time distribution and spikes

The frame clock ticks at the first PlayerLoop marker, or at `GameManager.Update` if the markers are
not installed. Unlike `FrameWall` it keeps gaps over 2 s, because a multi-second stall is exactly
what it is for. Per interval:

* `fw_frames fw_max_ms fw_p50_ms fw_p95_ms fw_p99_ms` — from a 1 ms histogram up to 300 ms and
  coarse buckets above;
* `fw_ge60 fw_ge75 fw_ge100 fw_ge250 fw_ge500 fw_ge1000` — frames that took at least that many ms;
* `spikes spikes_dropped` — frames written to the spikes TSV, and those over the per-interval cap
  of 32;
* `gc_frames gc_frame_max_ms gc_frame_sum_ms` — frames in which the collector's `gc_no` advanced,
  and their full wall time.

Every frame at least `proflog spike <ms>` long gets a row in the spikes TSV: its wall and CPU time,
the collections, collector time and bytes allocated in it, players, zombies and entities, the
`FixedUpdate` steps, the wall time of each PlayerLoop phase, of each entity callback family and of
every main-thread probe in that frame, and the five subsystems that took the longest. The per-frame
values are kept by counters that only the main thread writes and that reset at every frame
boundary, so one row describes exactly one frame.

### Entity callbacks and scripts

Every `Update`, `FixedUpdate` and `LateUpdate` declared by a subclass of `Entity`,
`AvatarController` or `EModelBase` is patched, and so is `World.TickEntity`. Only the outermost
override is timed — base calls are folded into it — so the rows of one callback add up without
double counting. The time is charged to the entity's class: `player zombie bandit enemyanimal animal
drone npc vehicle turret item fallingblock container other`; for avatars and models that is the
class of the entity they belong to.

| family | where it runs |
|---|---|
| `Entity.Update`, `Entity.FixedUpdate`, `Entity.LateUpdate` | Unity callbacks of the entity itself, outside `GameManager.Update` |
| `Avatar.*` | the animation controller, outside `GameManager.Update` |
| `EModel.*` | the entity model, outside `GameManager.Update` |
| `World.TickEntity` | the game's entity tick, inside `TickEntities` |

The behaviours TSV has one row per class and family; the probes row has the family totals as
`ent_<family>_ms`.

`proflog scripts on` does the same for the `Update`, `FixedUpdate` and `LateUpdate` of every other
MonoBehaviour in the game and mod assemblies, one row per declaring type. It is off by default
because it patches several hundred methods; the patching runs on the main thread a few ms per frame
(`proflog scripts budget`) instead of freezing it once, and `scripts off` removes the patches the
same way.

### Allocations

`GC_get_total_bytes` is read before and after each of 26 main-thread probes that run a few times per
frame (`GmUpdate`, `UpdateTick`, `WorldTick`, `TickEntities`, `NetDistrib`, `ConnUpdate` and the
like) and at every PlayerLoop marker. The difference lands in `<probe>_alloc_kb` and in the
`alloc_kb` column of the phases TSV. Per-entity and per-raycast probes are not tracked, the read
would cost more than the call. Other threads allocate at the same time and Boehm counts bytes when a
thread refills its free list rather than per object, so a single interval is approximate and the
average over many is what to read.

### Boehm collector

The collector's own counters are bound at startup through `dlsym` from the Mono runtime library, and
`GC_start_performance_measurement` is switched on.

| column | source |
|---|---|
| `bdw_gc_n` | collections in the interval, `GC_get_gc_no` |
| `bdw_gc_ms` | `GC_get_full_gc_total_time` delta |
| `bdw_alloc_mb` | bytes allocated by all threads, `GC_get_total_bytes` delta |
| `bdw_heap_mb`, `bdw_free_mb`, `bdw_unmapped_mb`, `bdw_since_gc_mb` | heap without unmapped pages, free in it, unmapped, allocated since the last collection |
| `bdw_reclaimed_mb` | bytes freed by collections in the interval, from `GC_get_prof_stats` |
| `bdw_os_mb` | bytes obtained from the OS; −1, because bdwgc 7.7 does not report it |
| `bdw_markers` | marker threads |

`proflog gc` prints the same right now, together with the incremental mode and time slice as Mono
and Unity see them. If the symbols cannot be resolved, the columns read −1 and `proflog patches`
says why.

### Network packages

| direction | where | bytes |
|---|---|---|
| `recv_parse` | `NetPackageManager.ParsePackage` on the per-connection reader threads | payload read from the stream |
| `process` | `NetPackage.ProcessPackage` on the main thread, from `ConnectionManager.ProcessPackages` | — |
| `send_serialize` | `NetConnectionSimple.WriteToPackageStagingStream` on the per-connection writer threads | payload written |

One row per package type and direction per interval. A package broadcast to N players is serialized
N times and counted N times — that is the work the writer threads actually do.

### Buffs and events

`BuffClass.FireEvent` is timed per buff and event type: which buff, on which event, how many times
and how long. The top rows by time are written, the rest are folded into one `(other N)` row.
`EntityAlive.FireEvent` is timed per event type; it contains progression, buffs and items. Both are
inclusive: an event fired from inside another is counted in both.

### Journal

`player_spawn` and `player_disconnect` with the entity and the player count after it,
`bloodmoon_start` and `bloodmoon_end`, `horde_start` with the spawn type, `console` with only the
command name, where it came from (`player`, `remote`, `server`) and how long it took, `pools_cleanup`
with its duration (vanilla and PoolGuard both go through `MemoryPools.Cleanup`), `census` with its
total and worst-step time, `scripts_probe` and `phases_lost`. Use it to line spikes up with what
was happening.

### Process memory

| column | source |
|---|---|
| `rss_anon_mb rss_file_mb rss_shmem_mb swap_mb rss_hwm_mb threads` | `/proc/self/status` every sample |
| `malloc_arena_mb malloc_mmap_mb malloc_inuse_mb malloc_free_mb malloc_age_s` | glibc `mallinfo2`, every 60 s by default because it walks every arena |

Every 300 s by default, and on `proflog rss now`, `/proc/self/smaps` is broken down into the rss TSV:
totals per category (`anon brk stack anon_named special lib dll asset file deleted`), anonymous
memory by mapping size (`size>=1G` … `size<1M`), and the largest files by RSS.

### Managed heap

Mono's heap is the larger half of RSS on a busy server, and the collector's own numbers only say how
big it is. Two tools say what is in it. Both go through `libproflogheap.so`, which talks to the Boehm
collector and the Mono runtime directly.

**Parts, every 300 s.** The sampler thread walks the object graph from roots it takes out of the
game, part by part, in this order:

| part | roots | owns (stops other parts) |
|---|---|---|
| `chunks` | every loaded chunk, under the chunk cache read lock | `Chunk` |
| `pools` | the static fields of `MemoryPools`, so pooled chunks count here | — |
| `region` | `RegionFileManager` | `RegionFileManager`, `RegionFileAccessAbstract` |
| `world_gen` | the chunk provider and the biome spawn manager | the provider, `WorldBiomeProviderFromImage`, `WorldDecoratorPOIFromImage`, `HeightMap` |
| `prefabs` | `DynamicPrefabDecorator` | it, `PrefabInstance`, `Prefab`, `PrefabCache` |
| `decorations` | `DecoManager` | it, `DecoChunk` |
| `dynamic_mesh` | `DynamicMeshManager` and the statics of `DynamicMeshServer` | `DynamicMeshManager`, `DynamicMeshContainer` |
| `entities` | every entity in `World.Entities` | `Entity` |
| `maps` | the map database of every chunk observer | `MapChunkDatabase` |
| `persistent_players` | `PersistentPlayerList` | it, `PersistentPlayerData` |
| `pathfinding` | `AstarPath.active.data`, `AstarManager` | `AstarManager`, `AstarData`, `NavGraph` |
| `definitions` | the static lists of blocks, items, entity classes, buffs, recipes, loot, progression, quests, localization, and `WorldBiomes` | those classes |

Every part also stops at `UnityEngine.Object` (whose memory is native and counted by the native
census), at reflection objects, delegates, threads and the app domain, and at `World`, `ChunkManager`
and `GameManager`, through which everything reaches everything. A part walks into its own anchor
types and stops at the anchors of every other part, so an item in a player's inventory lands in
`entities` and a player's map lands in `maps`. An object reachable from two parts is counted once,
in the first part that reaches it, so the rows partition the bytes they cover. The `*other` row is
what the collector holds that no part reaches: other statics, mods, garbage not yet collected.

The walk runs with the collector disabled so that nothing it is reading can be freed under it, and
it stops every thread only for a few milliseconds at the start, to read the type table and the heap
section list — Unity's `mono_unity_class_for_each` and `GC_foreach_heap_section` are only safe with
the loader lock held and the world stopped. Pointers are found conservatively: every aligned word of
an object that is not pointer-free is checked with `GC_base`, and only words that point exactly at
the start of a live object with a known vtable are followed. Visited objects are kept in a bitmap
over the heap sections, one bit per 16-byte granule. Measured on the game's own Mono runtime outside
the game: 10 million objects in 0.3 s, 3.5 ms of stopped world on a 2.7 GB heap. `detail` adds what
the game itself reports — loaded chunks, tile entities, `Chunk.GetUsedMem`, entities by class, map
databases, prefab instances — and `top` the largest types inside each part.

**Census, on demand.** `proflog heap census now` forces a full collection, stops every thread and
enumerates every object the collector marked live, grouped by vtable, so every managed type in the
heap gets a count and a byte total, and every type a delta against the previous census. Then, for
the `owners` largest objects, it scans the heap again for who references each of them, `depth`
times up the chain: `UInt16[] <- List<UInt16[]> <- BigOwner <- static StaticHolder`. A `static T`
link is the static field storage of class `T`. Blocks whose first word is not a vtable — static
field storage, Mono's own allocations — are counted apart as non-object. The time the world stays
stopped is the walk plus one heap scan per depth level; on the 2.7 GB test heap that was 0.12 s for
the walk and 0.09 s per level, and the full collection before it 0.12 s. The census runs on the
thread that issued the command, which for the console is the main thread.

### Worker threads

| probe | question it settles |
|---|---|
| `DoSaveChunks` | how many times per interval the save loop runs |
| `CullExpired` | how much of that is a pass over every saved chunk |
| `UpdateProtection` | rebuilding the protection map; it holds a read lock on `ChunkCluster`, i.e. it competes with main |
| `RemoveChunks` + `ChunksRemoved` | the actual volume of MaxChunkAge evictions |
| `TakeSnapshot` | chunk serialization on a thread, for comparison with `SaveSnapMain` |
| `RegenChunk` | how many chunks `ChunkRegeneration` puts through per interval and at what cost each |
| `LightChunk` | lighting in `ChunkCalc` |
| `GenChunk` | is `GenerateChunks` really idle |

The ratio `CullExpired_n / DoSaveChunks_n` should be ≈ 1 — that is exactly the test of the
hypothesis "a full pass for every saved chunk". `UpdateProtection_ms / CullExpired_ms` shows how
much of it is taken by rebuilding the protections.

### Decomposition of `CullExpiredChunks`

The measured cost of `CullExpiredChunks` on a production server is 17.5 ms per call, while a
standalone benchmark of the same logic over 90k keys gives ~1 ms of scan + ~1.2 ms of
`UpdateGroupTimestamps` + 1.58 ms of `UpdateChunkProtectionLevels` ≈ 3.8 ms. These probes account
for the difference, and the answer decides the fix: if it is the scan, a different loop or an index
is needed; if it is lock waiting or group recomputation, throttling is enough.

| probe | what it settles |
|---|---|
| `GroupTimestamps` | `UpdateGroupTimestamps` — a full recomputation of the maxima across all groups |
| `AddGrouped` | `AddGroupedChunks` — raises `groupTimestampsDirty`. Called when multiblocks are registered, i.e. on chunk load |
| `RemoveGrouped` | `RemoveGroupedChunks` |
| `RebuildGroups` | `RebuildChunkGroupsFromPOIs` — by the logs it fires 7 times a day, not only at startup |
| `OptimizeLayouts` | `RegionFileAccessMultipleChunks.OptimizeLayouts`, called from `DoSaveChunks` after `CullExpiredChunks` |
| `IsChunkInSave` | `isChunkInSaveDir` — a victim of the `chunksInSaveDir` lock |
| `GetChunkSyncRfm` | `RegionFileManager.GetChunkSync` — the second victim of the same lock |
| `CullLockWait` | the time to acquire `lock(chunksInSaveDir)` immediately before the method itself takes it |

In the summary, `IsChunkInSave` and `GetChunkSyncRfm` land in the worker section, but they can be
called from any thread, including the main one. That is an output grouping, not a claim about the
thread.

**How lock waiting is measured.** A separate prefix on `CullExpiredChunks` with `priority = Last`
(verified with Harmony 2.13 from `0_TFP_Harmony`: the `MaxChunkAgeDeadlockFix` marker prefix runs
first, ours returns control, their finalizer runs — there is no conflict). The prefix:

1. makes sure `saveLock` is already held (`Monitor.IsEntered`). That guarantees the documented
   acquisition order `saveLock` → `chunksInSaveDir`, the very one the game checks itself in
   `RemoveChunks`. If `saveLock` is not held, the measurement is skipped;
2. times a blocking `Monitor.Enter(chunksInSaveDir)`, takes the counters, releases.

This is the one probe that perturbs the system: between our `Exit` and the acquisition inside the
original, another thread may wedge in. Turn it off on the fly with `proflog lockprobe off`.

### State

`players zombies entities chunks cgo observers path_q path_done save_dir_chunks save_backlog
gen_queue target_fps heap_mb rss_mb gc0 gc1 gc2 day hour groups grouped_chunks reset_req
prot_levels`

`save_dir_chunks` — the size of `chunksInSaveDir`; the cost of `CullExpired` depends on it linearly.
`gen_queue` — the length of `m_ChunkQueue`, the answer to whether parallelizing generation makes
sense. `gc0/1/2` — absolute counters; deltas are computed between rows. `groups`,
`grouped_chunks`, `reset_req`, `prot_levels` are `chunkGroups.Count`, `GroupedLongsCount`,
`resetRequestedChunks.Count` and `chunkProtectionLevels.Count`.

`CullKeys`, `CullResetReq`, `CullProtLevels` are sums over all `CullExpired` calls in the interval;
for the average, divide by `CullLockWait_n`. `CullGroupDirty` and `CullProtDirty` count how many
calls found the corresponding dirty flag raised.

### Memory pools

`pooled_arrays_mb` is what the `MemoryPools` free lists currently retain. These arrays are reachable
from statics, so no GC can reclaim them, and vanilla only empties the lists in `MemoryPools.Cleanup`
— on player disconnect and 8 s after the server empties. `pooled_arrays_hw_mb` is the figure the
vanilla `mem pools` command prints; it counts emptied list slots too, so it is a high-water mark,
not a current size.

`arr_*_mb` split the retained bytes per element type, `pool_*` are the `MemoryPooledObject` free-list
sizes, `inst_*` the static `InstanceCount` counters. `mono_heap_mb` is the Boehm heap committed by
Mono and `mono_used_mb` the part in use; the difference is committed but free, which RSS still
counts.

`proflog pools` prints the same as a snapshot with the per size class breakdown, and
`proflog_pools_<stamp>.tsv` carries one row per array pool per sample, where `c<N>` is the number of
arrays of size class N parked in the free list right now.

### Native objects and bundles

A census walks `Resources.FindObjectsOfTypeAll` for 14 Unity types — `Mesh`, `Texture2D`,
`Texture2DArray`, `Cubemap`, `RenderTexture`, `Material`, `Shader`, `GameObject`, `Sprite`,
`AudioClip`, `AnimationClip`, `ScriptableObject`, `TextAsset`, `Font` — and sizes each object with
`Profiler.GetRuntimeMemorySizeLong`. It runs on the main thread, and only every
`proflog native every <sec>` seconds (300 by default) because the walk is expensive; `nat_age_s`
says how stale the `nat_*` columns in the probes row are.

The census is spread over frames, one type per frame, so the cost of a census is the cost of its
most expensive type rather than of all of them at once. `nat_census_ms` is the sum, `nat_step_max_ms`
the single worst frame. `Transform` is not censused: every `GameObject` has exactly one, and the
counts were always equal.

Components are censused the same way with `Object.FindObjectsByType`, inactive objects excluded and
no sizing: `animator rigidbody charctrl meshcollider boxcollider capsulecollider spherecollider
meshrenderer skinnedmesh particlesys audiosource light monobehaviour`. For them the native TSV adds
`active` — enabled and active in the hierarchy — and `busy`, which is type specific: Animators with
`cullingMode = AlwaysAnimate`, Rigidbodies that are awake and not kinematic, SkinnedMeshRenderers
with `updateWhenOffscreen`, ParticleSystems and AudioSources that are playing.

The names TSV is what turns "this type grows" into "this is what grows". `mesh` and `material` are
grouped by object name — an instantiated material is called `<name> (Instance)` — `scriptableobj`
and `monobehaviour` by concrete type. After every census it gets the 25 most numerous keys of each
type and the 15 other keys that grew the most, with `d_count` from the previous census; the
`native growth:` summary line shows the leaders.

These objects are released only by `Object.Destroy`, `AssetBundle.Unload` or
`Resources.UnloadUnusedAssets`, and a dedicated server never calls the last one. `d_count` and
`d_bytes` in the native TSV are the deltas from the previous census — that is what identifies a
leaking type. A type with more objects than `proflog native cap` is counted but not sized, and its
row says `sized=0`.

`nat_bundles` is `AssetBundleManager.dictAssetBundleRefs` count. The manager has no per-asset cache:
every `Get` calls `AssetBundle.LoadAsset` and the asset stays resident until the bundle is unloaded.
`proflog bundles` lists them.

`native_res_mb`, `native_alloc_mb` and `native_unused_mb` come from `UnityEngine.Profiling.Profiler`
and read 0 if the player build has the profiler compiled out.

## Summary output

Every `proflog summary <n>` samples (6 by default) a block goes to the log and to the summary file:
a headline `work=… fps=… ply=… chk=…` line, `main ms/frame:` and `worker ms/s:` top lists (with KB
allocated where tracked), the `frame:` decomposition, `frames:` with the percentiles and spikes,
`phases ms/frame wall(cpu):` with the eight heaviest subsystems, `gc:`, `entities ms/frame:` by
family, class and — with `scripts on` — type, `net ms/s:` per direction, `buffs ms/frame:`, two
`cull:` lines, the `pools:` lines, the `native:` lines including `native growth:`, and a `mem:` line
with RSS parts and malloc.

On the first sample after startup an `env@running:` line repeats the environment as it is once the
world runs. The line written at startup reads `targetFrameRate=-1`, because the game sets 20 only
after the start event ProfLog listens to.

```
cull: 17.53ms/call x9.42/s = 165ms/s | wait=.. prot=.. gts=.. rem=.. scan=.. (..ns/key over .. keys)
cull ctx: protDirty=n/N gtsDirty=n/N resetReq=.. protLevels=.. groups=.. groupedChunks=.. lockHeld=..% victims: isInSave=../s getSync=../s
```

`scan` is the remainder: `CullExpired − CullLockWait − UpdateProtection − GroupTimestamps −
RemoveChunks`. If it is close to zero while `gts` is large, group recomputation is to blame and
throttling will do. If `scan` is large, a different loop is needed. If `wait` is large, the problem
is lock contention.

## `proflog cullbench [n]`

Runs five loop variants **on live data, inside the game's Mono, on the production CPU**:

```
raw iterate            a bare iteration over chunksInSaveDir, the baseline
V0 vanilla replica     an exact copy of what the game does (List.Contains + GetChunkTimestamp)
V1 +HashSet resetReq   resetRequestedChunks as a HashSet
V2 +KVP no relookup    iteration over KeyValuePair, without a repeated lookup into the same dictionary
V3 +min-deadline       V2 plus tracking of the nearest deadline
UpdateGroupTimestamps  a read-only copy of the per-group maxima recomputation
Dict<Group,uint> hash  the cost of a lookup by reference key (33 ns on this machine versus 6.6 for long)
```

Everything is read-only: results are collected into a local list, `RemoveChunks` is not called, and
no fields are modified. Each variant takes `saveLock` → `chunksInSaveDir` separately, so the hold
time is on the order of a single variant's duration rather than the whole run. The minimum of `n`
runs is taken (3 by default, 10 maximum). The output is mirrored into the main log with the
`cullbench|` prefix.

Run it under load, while there are people in the game — otherwise the numbers will be those of an
empty world.

`proflog cull` is the instant snapshot next to it: the sizes of all the collections involved, both
dirty flags, `maxChunkAge`, `maxBytes`, and the state of `lockprobe`.

## Caveats

- `clk_tck` in the threads file is assumed to be 100. On x86_64 Linux that is the case, but if
  absolute milliseconds matter, check `getconf CLK_TCK`.
- `UpdateTasks` is patched only on `EntityAlive`. `EntityDrone`, `EntityVehicle`, `EntityVulture`,
  `EntityBandit` and `EntityEnemyAnimal` override it and do not land in that column.
  For ordinary zombies (`EntityZombie`) there is no override, so the column is correct.
- The probes are nested inside one another; the columns must not be summed. The TSV header contains
  the nesting tree.
- The overhead of the wrappers themselves is included in the measured time. For rare calls that is
  noise; for `VoxelRaycast` at tens of thousands of calls per second it is on the order of tenths of
  a percent of the frame.
- A failed patch is not an error: the mod logs it, keeps running and leaves that column at zero.
  `proflog patches` and `proflog missing` are the authoritative list of what is actually being
  measured in this session.
- The native census blocks each frame it runs in, one type per frame. The worst single type is
  `GameObject` on a populated world; `nat_step_max_ms` shows what it costs, and
  `proflog native off` removes the census entirely.
- The measurement itself costs frame time, and version 1.6 adds a lot of it: about 130 PlayerLoop
  markers per frame, each with a CPU clock syscall and an allocated-bytes read, and a prefix and a
  postfix on every entity callback — thousands of calls per frame with a full server. The total has
  not been measured on a live server yet. `proflog phases cpu off`, `proflog phases alloc off`,
  `proflog entities off`, `proflog buffs off` and `proflog net off` take the largest parts away
  without a restart.
- `bdw_gc_ms` comes from `GC_get_full_gc_total_time`. Whether the bdwgc 7.7 inside Unity adds the
  incremental steps to it has not been verified; `gc_frame_*` measures the frames that contained a
  collection either way.
- Allocation columns are approximations, see [Allocations](#allocations).
- `NetConnectionSteam` serializes packages inline and is not covered by `send_serialize`.
- Reading `/proc/self/smaps` holds the process memory map lock for as long as the read takes, and
  the rss TSV records how long that was (`scan_ms`). Other threads that map or unmap memory in that
  time wait. That is why the breakdown runs every 300 s and not every sample.
- The heap part walk disables the collector for as long as it runs, so the heap can grow by what the
  game allocates meanwhile: at 6–7 MB/s and a 5 s budget, up to about 35 MB, released by the next
  collection. It also allocates its own bitmap, about 1/128 of the heap, for the length of the walk.
  `proflog heap parts every 0` turns it off.
- A census stops every thread for the whole census and forces a full collection before it. On a
  7 GB heap expect seconds, more with a deep owner scan; run it when the pause is acceptable, and
  use `depth 0` to skip the owner scan.
- Part bytes are a partition by first reach in a fixed order, not retained sizes: an object shared
  between a chunk and an entity counts in `chunks` because `chunks` walks first.
- Exceptions inside the frame clock or the PlayerLoop markers would land in the game's own frame.
  Both catch them, switch themselves off and log the reason; `proflog` shows `FAULTED` or
  `disabled after error`.

## Related mods

Three server-side mods for the same dedicated server, same build layout, same `[Name]` log prefix:

| mod | what it is for |
|---|---|
| [MaxChunkAgeDeadlockFix](https://github.com/kotfoxtrot/7d2d_MaxChunkAgeDeadlockFix) | makes `MaxChunkAge` chunk reset safe by breaking the lock-order deadlock that freezes the server |
| [CullExpiredFix](https://github.com/kotfoxtrot/7d2d_CullExpiredFix) | makes that same reset cheap: `CullExpiredChunks` drops from 47% of one core to 0.05% |
| [ProfLog](https://github.com/kotfoxtrot/7d2d_ProfLog) | this mod — the profiler both of those were measured with |

This mod is what produced the numbers in the other two READMEs, and it is how you check them on your
own server: `CullExpired`, `CullLockWait`, `UpdateProtection`, `GroupTimestamps` and `RemoveChunks`
measure exactly what CullExpiredFix changes, and `MultiBlockMain` covers MaxChunkAgeDeadlockFix's
main-thread drain. It is useful next to them and not required by either.
