using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;

namespace ProfLog
{
    public sealed class HeapPartRow
    {
        public string Part;
        public long Roots;
        public long InvalidRoots;
        public long Objects;
        public long Bytes;
        public long Boundary;
        public long Unknown;
        public long Truncated;
        public double Ms;
        public string Detail = "";
        public string Top = "";
    }

    public sealed class HeapPartsRun
    {
        public int Run;
        public int Rc;
        public string Error = "";
        public double GatherMs;
        public double WallMs;
        public long UsedBytes;
        public HeapWalkStats Stats;
        public HeapResolveStats Resolve;
        public readonly List<HeapPartRow> Rows = new List<HeapPartRow>();
    }

    public static class HeapParts
    {
        private const int AnchorUnity = 40;
        private const int AnchorRuntime = 41;
        private const int AnchorWorld = 42;

        private sealed class Def
        {
            public string Name;
            public string[] Anchors;
            public string[] AllowAlso;
            public Func<List<object>, string> Collect;
        }

        public static volatile int EverySec = 300;
        public static volatile int BudgetMs = 5000;
        public static volatile int MaxObjectsM = 40;
        public static volatile int TopN = 6;
        public static volatile int RefreshSec = 600;
        public static volatile bool Requested;
        public static string State = "not run yet";
        public static HeapPartsRun Last;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly Stopwatch clock = Stopwatch.StartNew();
        private static double lastRunSec = double.NegativeInfinity;
        private static int runs;
        private static bool anchorsSet;
        private static ulong anchorBits;
        private static readonly List<string> missingTypes = new List<string>();
        private static Def[] defs;

        public static string MissingTypes()
        {
            lock (missingTypes)
            {
                return missingTypes.Count == 0 ? "none" : string.Join(", ", missingTypes.ToArray());
            }
        }

        private static Def[] Defs()
        {
            if (defs != null)
            {
                return defs;
            }
            defs = new Def[]
            {
                new Def { Name = "chunks", Anchors = new[] { "Chunk" }, Collect = CollectChunks },
                new Def { Name = "meshes", Anchors = new[] { "VoxelMeshLayer", "VoxelMesh" }, Collect = CollectMeshes },
                new Def { Name = "pools", Anchors = new string[0], AllowAlso = new[] { "chunks" }, Collect = CollectPools },
                new Def { Name = "region", Anchors = new[] { "RegionFileManager", "RegionFileAccessAbstract" }, Collect = CollectRegion },
                new Def { Name = "world_gen", Anchors = new[] { "ChunkProviderGenerateWorld", "WorldBiomeProviderFromImage", "WorldDecoratorPOIFromImage", "HeightMap" }, Collect = CollectWorldGen },
                new Def { Name = "prefabs", Anchors = new[] { "DynamicPrefabDecorator", "PrefabInstance", "Prefab", "PrefabCache" }, Collect = CollectPrefabs },
                new Def { Name = "decorations", Anchors = new[] { "DecoManager", "DecoChunk" }, Collect = CollectDecorations },
                new Def { Name = "dynamic_mesh", Anchors = new[] { "DynamicMeshManager", "DynamicMeshContainer" }, Collect = CollectDynamicMesh },
                new Def { Name = "entities", Anchors = new[] { "Entity" }, Collect = CollectEntities },
                new Def { Name = "maps", Anchors = new[] { "MapChunkDatabase", "MapChunkDatabaseByRegion" }, Collect = CollectMaps },
                new Def { Name = "net", Anchors = new[] { "NetConnectionAbs" }, Collect = CollectNet },
                new Def { Name = "vortexmap", Anchors = new[] { "VortexMap.Render.MapRaster", "VortexMap.Render.TileStore", "VortexMap.Render.TileEncoder", "VortexMap.Render.TileGrid" }, Collect = CollectVortexMap },
                new Def { Name = "web", Anchors = new[] { "Webserver.Web", "Webserver.UrlHandlers.AbsHandler" }, Collect = CollectWeb },
                new Def { Name = "persistent_players", Anchors = new[] { "PersistentPlayerList", "PersistentPlayerData" }, Collect = CollectPersistent },
                new Def { Name = "pathfinding", Anchors = new[] { "AstarManager", "Pathfinding.AstarData", "Pathfinding.NavGraph" }, Collect = CollectPathfinding },
                new Def { Name = "definitions", Anchors = new[] { "Block", "ItemClass", "EntityClass", "BuffClass", "Recipe", "ProgressionClass", "QuestClass", "BiomeDefinition", "WorldBiomes", "LootContainer" }, Collect = CollectDefinitions }
            };
            return defs;
        }

        public static bool Due()
        {
            if (!HeapNative.Available)
            {
                return false;
            }
            if (Requested)
            {
                return true;
            }
            int every = EverySec;
            if (every <= 0)
            {
                return false;
            }
            return clock.Elapsed.TotalSeconds - lastRunSec >= every;
        }

        private static readonly Dictionary<string, Type> typeCache = new Dictionary<string, Type>();

        private static Type FindType(string name)
        {
            Type t;
            lock (typeCache)
            {
                if (typeCache.TryGetValue(name, out t))
                {
                    return t;
                }
            }
            t = null;
            try
            {
                t = AccessTools.TypeByName(name);
            }
            catch
            {
            }
            lock (typeCache)
            {
                typeCache[name] = t;
            }
            if (t == null)
            {
                lock (missingTypes)
                {
                    if (!missingTypes.Contains(name))
                    {
                        missingTypes.Add(name);
                    }
                }
            }
            return t;
        }

        private static bool SetAnchors()
        {
            Def[] d = Defs();
            ulong bits = 0UL;
            for (int i = 0; i < d.Length; i++)
            {
                List<Type> ts = new List<Type>();
                for (int k = 0; k < d[i].Anchors.Length; k++)
                {
                    Type t = FindType(d[i].Anchors[k]);
                    if (t != null)
                    {
                        ts.Add(t);
                    }
                }
                int rc = HeapNative.SetAnchor(i, ts);
                if (rc < 0)
                {
                    State = "anchor " + d[i].Name + " failed rc=" + rc;
                    return false;
                }
                bits |= 1UL << i;
            }
            List<Type> unity = new List<Type> { typeof(UnityEngine.Object) };
            List<Type> runtime = new List<Type>
            {
                typeof(Type), typeof(MemberInfo), typeof(Assembly), typeof(Module), typeof(Delegate), typeof(Thread), typeof(AppDomain)
            };
            List<Type> world = new List<Type>();
            string[] worldNames = { "World", "WorldBase", "WorldChunkCache", "ChunkManager", "GameManager", "ConnectionManager", "ClientInfo" };
            for (int k = 0; k < worldNames.Length; k++)
            {
                Type t = FindType(worldNames[k]);
                if (t != null)
                {
                    world.Add(t);
                }
            }
            if (HeapNative.SetAnchor(AnchorUnity, unity) < 0 || HeapNative.SetAnchor(AnchorRuntime, runtime) < 0 || HeapNative.SetAnchor(AnchorWorld, world) < 0)
            {
                State = "general anchors failed";
                return false;
            }
            bits |= (1UL << AnchorUnity) | (1UL << AnchorRuntime) | (1UL << AnchorWorld);
            anchorBits = bits;
            anchorsSet = true;
            return true;
        }

        private static int IndexOf(string name)
        {
            Def[] d = Defs();
            for (int i = 0; i < d.Length; i++)
            {
                if (d[i].Name == name)
                {
                    return i;
                }
            }
            return -1;
        }

        public static HeapPartsRun Run()
        {
            Requested = false;
            lastRunSec = clock.Elapsed.TotalSeconds;
            HeapPartsRun run = new HeapPartsRun();
            run.Run = ++runs;
            if (!anchorsSet && !SetAnchors())
            {
                run.Rc = -7;
                run.Error = State;
                Last = run;
                return run;
            }
            Def[] d = Defs();
            List<object[]> roots = new List<object[]>(d.Length);
            string[] details = new string[d.Length];
            ulong[] stop = new ulong[d.Length];
            ulong[] allow = new ulong[d.Length];
            Stopwatch g = Stopwatch.StartNew();
            for (int i = 0; i < d.Length; i++)
            {
                List<object> list = new List<object>();
                string detail;
                try
                {
                    detail = d[i].Collect(list);
                }
                catch (Exception ex)
                {
                    detail = "collect failed: " + ex.GetType().Name + ": " + ex.Message;
                }
                details[i] = detail ?? "";
                roots.Add(list.ToArray());
                ulong a = 1UL << i;
                if (d[i].AllowAlso != null)
                {
                    for (int k = 0; k < d[i].AllowAlso.Length; k++)
                    {
                        int j = IndexOf(d[i].AllowAlso[k]);
                        if (j >= 0)
                        {
                            a |= 1UL << j;
                        }
                    }
                }
                allow[i] = a;
                stop[i] = anchorBits & ~a;
            }
            run.GatherMs = g.Elapsed.TotalMilliseconds;
            long maxObjects = (long)Math.Max(1, MaxObjectsM) * 1000000L;
            HeapWalkResult w = HeapNative.Walk(roots, stop, allow, Math.Max(100, BudgetMs), maxObjects, Math.Max(0, TopN), RefreshSec);
            run.Rc = w.Rc;
            run.Error = w.Error;
            run.Stats = w.Stats;
            run.Resolve = w.Resolve;
            run.WallMs = w.WallMs;
            run.UsedBytes = GC.GetTotalMemory(false);
            if (w.Rc == 0)
            {
                StringBuilder[] tops = new StringBuilder[d.Length];
                for (int i = 0; i < w.Top.Count; i++)
                {
                    HeapTopRow t = w.Top[i];
                    if (t.Part < 0 || t.Part >= d.Length)
                    {
                        continue;
                    }
                    if (tops[t.Part] == null)
                    {
                        tops[t.Part] = new StringBuilder(256);
                    }
                    else
                    {
                        tops[t.Part].Append("; ");
                    }
                    tops[t.Part].Append(t.Type).Append('=').Append((t.Bytes / 1048576.0).ToString("F1", Inv)).Append("MB/").Append(t.Count);
                }
                for (int i = 0; i < d.Length; i++)
                {
                    HeapPartStats ps = w.Parts[i];
                    run.Rows.Add(new HeapPartRow
                    {
                        Part = d[i].Name,
                        Roots = ps.Roots,
                        InvalidRoots = ps.InvalidRoots,
                        Objects = ps.Objects,
                        Bytes = ps.Bytes,
                        Boundary = ps.Boundary,
                        Unknown = ps.Unknown,
                        Truncated = ps.Truncated,
                        Ms = ps.Us / 1000.0,
                        Detail = details[i],
                        Top = (tops[i] != null) ? tops[i].ToString() : ""
                    });
                }
            }
            State = (w.Rc == 0)
                ? string.Format(Inv, "run {0}: {1:F0}ms walk, {2:F1}ms stopped, {3} objects", run.Run, run.WallMs, w.Stats.RefreshStopUs / 1000.0, w.Stats.Visited)
                : "run " + run.Run + " failed rc=" + w.Rc + " " + w.Error;
            Last = run;
            EventLog.Add("heap_parts", State, run.WallMs);
            return run;
        }

        public static long SumBytes(HeapPartsRun r)
        {
            long s = 0L;
            for (int i = 0; i < r.Rows.Count; i++)
            {
                s += r.Rows[i].Bytes;
            }
            return s;
        }

        public static string SummaryLine()
        {
            HeapPartsRun r = Last;
            if (r == null)
            {
                return "heapparts: " + (HeapNative.Available ? State : HeapNative.State);
            }
            if (r.Rc != 0)
            {
                return "heapparts: run " + r.Run + " failed rc=" + r.Rc + " " + r.Error;
            }
            StringBuilder b = new StringBuilder(512);
            b.Append(string.Format(Inv, "heapparts: run={0} walk={1:F0}ms stop={2:F1}ms visited={3} |", r.Run, r.WallMs, r.Stats.RefreshStopUs / 1000.0, r.Stats.Visited));
            for (int i = 0; i < r.Rows.Count; i++)
            {
                HeapPartRow p = r.Rows[i];
                b.Append(' ').Append(p.Part).Append('=').Append((p.Bytes / 1048576.0).ToString("F0", Inv)).Append("MB");
                if (p.Truncated != 0)
                {
                    b.Append('!');
                }
            }
            long sum = SumBytes(r);
            b.Append(string.Format(Inv, " | sum={0:F0}MB used={1:F0}MB other={2:F0}MB", sum / 1048576.0, r.UsedBytes / 1048576.0, (r.UsedBytes - sum) / 1048576.0));
            return b.ToString();
        }

        private static World WorldNow()
        {
            GameManager gm = GameManager.Instance;
            return (gm != null) ? gm.World : null;
        }

        private static string CollectChunks(List<object> roots)
        {
            World w = WorldNow();
            if (w == null || w.ChunkCache == null)
            {
                return "no world";
            }
            ChunkCluster cc = w.ChunkCache;
            List<Chunk> chunks = new List<Chunk>(8192);
            lastChunks = chunks;
            ReaderWriterLockSlim sync = cc.sync;
            if (!sync.TryEnterReadLock(200))
            {
                return "chunk cache lock busy";
            }
            try
            {
                foreach (Chunk c in cc.chunks.dict.Values)
                {
                    chunks.Add(c);
                }
            }
            finally
            {
                sync.ExitReadLock();
            }
            long tiles = 0L;
            long usedMem = 0L;
            int failed = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                Chunk c = chunks[i];
                if (c == null)
                {
                    continue;
                }
                roots.Add(c);
                try
                {
                    tiles += c.tileEntities.Count;
                    usedMem += c.GetUsedMem();
                }
                catch
                {
                    failed++;
                }
            }
            return string.Format(Inv, "chunks={0} tile_entities={1} game_used_mem={2:F1}MB{3}", roots.Count, tiles, usedMem / 1048576.0,
                failed > 0 ? " unreadable=" + failed : "");
        }

        private static List<Chunk> lastChunks = new List<Chunk>();

        private static string CollectMeshes(List<object> roots)
        {
            List<Chunk> chunks = lastChunks;
            int pending = 0;
            int holding = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                Chunk c = chunks[i];
                VoxelMeshLayer[] layers = (c != null) ? c.m_meshLayers : null;
                if (layers == null)
                {
                    continue;
                }
                int before = pending;
                for (int k = 0; k < layers.Length; k++)
                {
                    VoxelMeshLayer l = layers[k];
                    if (l != null)
                    {
                        roots.Add(l);
                        pending++;
                    }
                }
                if (pending > before)
                {
                    holding++;
                }
            }
            object pool = StateReader.StaticMember(FindType("MemoryPools"), "poolVML");
            if (pool != null)
            {
                roots.Add(pool);
            }
            return string.Format(Inv, "pending_layers={0} in_chunks={1} pooled={2} instances={3}",
                pending, holding, StateReader.Count(StateReader.Member(pool, "pool")), StateReader.StaticMember(FindType("VoxelMeshLayer"), "InstanceCount") ?? "?");
        }

        private static string CollectNet(List<object> roots)
        {
            ConnectionManager cm = SingletonMonoBehaviour<ConnectionManager>.Instance;
            if (cm == null || cm.Clients == null)
            {
                return "no connection manager";
            }
            ClientInfo[] clients = null;
            for (int attempt = 0; attempt < 3 && clients == null; attempt++)
            {
                try
                {
                    IList<ClientInfo> list = cm.Clients.List;
                    clients = new ClientInfo[list.Count];
                    list.CopyTo(clients, 0);
                }
                catch
                {
                    clients = null;
                }
            }
            if (clients == null)
            {
                return "client list unreadable";
            }
            int conns = 0;
            int full = 0;
            int n = 0;
            for (int i = 0; i < clients.Length; i++)
            {
                ClientInfo ci = clients[i];
                INetConnection[] nc = (ci != null) ? ci.netConnection : null;
                if (nc == null)
                {
                    continue;
                }
                n++;
                for (int k = 0; k < nc.Length; k++)
                {
                    INetConnection c = nc[k];
                    if (c == null)
                    {
                        continue;
                    }
                    roots.Add(c);
                    conns++;
                    NetConnectionAbs a = c as NetConnectionAbs;
                    if (a != null && a.fullConnection)
                    {
                        full++;
                    }
                }
            }
            return string.Format(Inv, "clients={0} connections={1} full={2}", n, conns, full);
        }

        private static readonly string[] VortexMapStatics =
        {
            "VortexMap.Render.MapRenderService", "VortexMap.Render.BaseMapService", "VortexMap.MapSnapshot", "VortexMap.Meta", "VortexMap.VendingStore"
        };

        private static string CollectVortexMap(List<object> roots)
        {
            Type svc = FindType(VortexMapStatics[0]);
            if (svc == null)
            {
                return "not loaded";
            }
            int n = 0;
            for (int i = 0; i < VortexMapStatics.Length; i++)
            {
                Type t = (i == 0) ? svc : FindType(VortexMapStatics[i]);
                if (t == null)
                {
                    continue;
                }
                int before = roots.Count;
                CollectStatics(t, roots);
                n += roots.Count - before;
            }
            return "running=" + (StateReader.StaticMember(svc, "Running") ?? "?") + " pending_chunks=" + (StateReader.StaticMember(svc, "PendingChunks") ?? "?") + " statics=" + n;
        }

        private static string CollectWeb(List<object> roots)
        {
            object web = StateReader.StaticMember(FindType("Webserver.WebServer"), "webInstance");
            object icons = StateReader.StaticMember(FindType("Webserver.UrlHandlers.ItemIconHandler"), "Instance");
            if (web != null)
            {
                roots.Add(web);
            }
            if (icons != null)
            {
                roots.Add(icons);
            }
            if (web == null && icons == null)
            {
                return "web server off";
            }
            int count = 0;
            long bytes = 0L;
            IDictionary dict = StateReader.Member(icons, "icons") as IDictionary;
            if (dict != null)
            {
                try
                {
                    foreach (object v in dict.Values)
                    {
                        byte[] b = v as byte[];
                        if (b != null)
                        {
                            count++;
                            bytes += b.Length;
                        }
                    }
                }
                catch
                {
                }
            }
            return string.Format(Inv, "web={0} handlers={1} icons={2} icon_bytes={3:F1}MB", web != null ? "on" : "off",
                StateReader.Count(StateReader.Member(web, "handlers")), count, bytes / 1048576.0);
        }

        private static string CollectStatics(Type t, List<object> roots)
        {
            if (t == null)
            {
                return "type missing";
            }
            int n = 0;
            FieldInfo[] fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fs.Length; i++)
            {
                FieldInfo f = fs[i];
                if (f.FieldType.IsValueType || f.IsLiteral)
                {
                    continue;
                }
                object v = null;
                try
                {
                    v = f.GetValue(null);
                }
                catch
                {
                }
                if (v != null)
                {
                    roots.Add(v);
                    n++;
                }
            }
            return t.Name + " statics=" + n;
        }

        private static string CollectPools(List<object> roots)
        {
            return CollectStatics(FindType("MemoryPools"), roots);
        }

        private static string CollectRegion(List<object> roots)
        {
            object rfm = StateReader.FindRegionFileManager();
            if (rfm == null)
            {
                return "no RegionFileManager";
            }
            roots.Add(rfm);
            return "chunks_in_save_dir=" + StateReader.Count(StateReader.Member(rfm, "chunksInSaveDir"))
                + " in_load_dir=" + StateReader.Count(StateReader.Member(rfm, "chunksInLoadDir"));
        }

        private static string CollectWorldGen(List<object> roots)
        {
            World w = WorldNow();
            if (w == null || w.ChunkCache == null || w.ChunkCache.ChunkProvider == null)
            {
                return "no chunk provider";
            }
            object p = w.ChunkCache.ChunkProvider;
            roots.Add(p);
            object spawns = StateReader.Member(w, "biomeSpawnManager");
            if (spawns != null)
            {
                roots.Add(spawns);
            }
            return "provider=" + p.GetType().Name;
        }

        private static string CollectPrefabs(List<object> roots)
        {
            World w = WorldNow();
            if (w == null || w.ChunkCache == null || w.ChunkCache.ChunkProvider == null)
            {
                return "no chunk provider";
            }
            DynamicPrefabDecorator dp = w.ChunkCache.ChunkProvider.GetDynamicPrefabDecorator();
            if (dp == null)
            {
                return "no prefab decorator";
            }
            roots.Add(dp);
            return "prefab_instances=" + StateReader.Count(dp.allPrefabs) + " cached_prefabs=" + StateReader.Count(StateReader.Member(dp.prefabCache, "prefabCache"));
        }

        private static string CollectDecorations(List<object> roots)
        {
            object dm = StateReader.StaticMember(FindType("DecoManager"), "m_Instance");
            if (dm == null)
            {
                return "no DecoManager";
            }
            roots.Add(dm);
            return "deco_chunks=" + StateReader.Count(StateReader.Member(dm, "decoChunks")) + " loaded_decos=" + StateReader.Count(StateReader.Member(dm, "loadedDecos"));
        }

        private static string CollectDynamicMesh(List<object> roots)
        {
            object dm = StateReader.StaticMember(FindType("DynamicMeshManager"), "Instance");
            string head;
            if (dm != null)
            {
                roots.Add(dm);
                head = "items=" + StateReader.Count(StateReader.Member(dm, "ItemsDictionary"));
            }
            else
            {
                head = "no DynamicMeshManager";
            }
            return head + " " + CollectStatics(FindType("DynamicMeshServer"), roots);
        }

        private static string CollectEntities(List<object> roots)
        {
            World w = WorldNow();
            if (w == null || w.Entities == null)
            {
                return "no world";
            }
            Entity[] es = null;
            for (int attempt = 0; attempt < 3 && es == null; attempt++)
            {
                try
                {
                    es = w.Entities.list.ToArray();
                }
                catch
                {
                    es = null;
                }
            }
            if (es == null)
            {
                return "entity list unreadable";
            }
            int players = 0;
            int zombies = 0;
            int animals = 0;
            int items = 0;
            int vehicles = 0;
            int other = 0;
            for (int i = 0; i < es.Length; i++)
            {
                Entity e = es[i];
                if (e is null)
                {
                    continue;
                }
                roots.Add(e);
                if (e is EntityPlayer)
                {
                    players++;
                }
                else if (e is EntityZombie)
                {
                    zombies++;
                }
                else if (e is EntityAnimal || e is EntityEnemyAnimal)
                {
                    animals++;
                }
                else if (e is EntityItem)
                {
                    items++;
                }
                else if (e is EntityVehicle)
                {
                    vehicles++;
                }
                else
                {
                    other++;
                }
            }
            return string.Format(Inv, "entities={0} players={1} zombies={2} animals={3} items={4} vehicles={5} other={6}",
                roots.Count, players, zombies, animals, items, vehicles, other);
        }

        private static string CollectMaps(List<object> roots)
        {
            World w = WorldNow();
            object cm = (w != null) ? StateReader.Member(w, "m_ChunkManager") : null;
            IList observers = StateReader.Member(cm, "m_ObservedEntities") as IList;
            if (observers == null)
            {
                return "no chunk observers";
            }
            object[] obs = null;
            try
            {
                obs = new object[observers.Count];
                observers.CopyTo(obs, 0);
            }
            catch
            {
                return "observer list unreadable";
            }
            for (int i = 0; i < obs.Length; i++)
            {
                object db = StateReader.Member(obs[i], "mapDatabase");
                if (db != null)
                {
                    roots.Add(db);
                }
            }
            return "observers=" + obs.Length + " map_databases=" + roots.Count;
        }

        private static string CollectPersistent(List<object> roots)
        {
            GameManager gm = GameManager.Instance;
            object pl = (gm != null) ? StateReader.Member(gm, "persistentPlayers") : null;
            if (pl == null)
            {
                return "no persistent player list";
            }
            roots.Add(pl);
            return "players=" + StateReader.Count(StateReader.Member(pl, "Players"));
        }

        private static string CollectPathfinding(List<object> roots)
        {
            object astar = StateReader.StaticMember(FindType("AstarPath"), "active");
            object data = (astar != null) ? StateReader.Member(astar, "data") : null;
            if (data != null)
            {
                roots.Add(data);
            }
            object mgr = StateReader.StaticMember(FindType("AstarManager"), "Instance");
            if (mgr != null)
            {
                roots.Add(mgr);
            }
            object graphs = (data != null) ? StateReader.Member(data, "graphs") : null;
            return "graphs=" + StateReader.Count(graphs) + " manager=" + (mgr != null ? "yes" : "no");
        }

        private static string CollectDefinitions(List<object> roots)
        {
            string[][] statics =
            {
                new[] { "Block", "list" },
                new[] { "Block", "nameToBlock" },
                new[] { "ItemClass", "list" },
                new[] { "ItemClass", "nameToItem" },
                new[] { "EntityClass", "list" },
                new[] { "BuffManager", "Buffs" },
                new[] { "CraftingManager", "recipes" },
                new[] { "LootContainer", "lootGroups" },
                new[] { "Progression", "ProgressionClasses" },
                new[] { "QuestClass", "s_Quests" },
                new[] { "Localization", "mDictionary" },
                new[] { "Localization", "mDictionaryCaseInsensitive" },
                new[] { "Localization", "patchedCells" }
            };
            int found = 0;
            for (int i = 0; i < statics.Length; i++)
            {
                object v = StateReader.StaticMember(FindType(statics[i][0]), statics[i][1]);
                if (v != null)
                {
                    roots.Add(v);
                    found++;
                }
            }
            World w = WorldNow();
            if (w != null && w.Biomes != null)
            {
                roots.Add(w.Biomes);
                found++;
            }
            return "roots=" + found + "/" + (statics.Length + 1);
        }
    }
}
