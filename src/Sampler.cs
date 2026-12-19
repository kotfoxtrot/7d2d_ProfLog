using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace ProfLog
{
    public static class Sampler
    {
        private const long ClkTck = 100L;

        private sealed class Tsv
        {
            public string Key;
            public string Prefix;
            public string Ext;
            public string Path = "";
            public StreamWriter W;
        }

        public static volatile int IntervalSec = 10;
        public static volatile int SummaryEvery = 6;
        public static volatile bool Running;
        public static volatile bool PoolDetail = true;
        public static long Rows;

        public static string ProbesPath
        {
            get { return PathOf("probes"); }
        }

        public static string ThreadsPath
        {
            get { return PathOf("threads"); }
        }

        public static string SummaryPath
        {
            get { return PathOf("summary"); }
        }

        public static string PoolsPath
        {
            get { return PathOf("pools"); }
        }

        public static string NativePath
        {
            get { return PathOf("native"); }
        }

        private static readonly Tsv[] files =
        {
            new Tsv { Key = "probes", Prefix = "proflog_probes_", Ext = ".tsv" },
            new Tsv { Key = "threads", Prefix = "proflog_threads_", Ext = ".tsv" },
            new Tsv { Key = "summary", Prefix = "proflog_summary_", Ext = ".log" },
            new Tsv { Key = "pools", Prefix = "proflog_pools_", Ext = ".tsv" },
            new Tsv { Key = "native", Prefix = "proflog_native_", Ext = ".tsv" },
            new Tsv { Key = "names", Prefix = "proflog_names_", Ext = ".tsv" },
            new Tsv { Key = "phases", Prefix = "proflog_phases_", Ext = ".tsv" },
            new Tsv { Key = "behaviours", Prefix = "proflog_behaviours_", Ext = ".tsv" },
            new Tsv { Key = "net", Prefix = "proflog_net_", Ext = ".tsv" },
            new Tsv { Key = "buffs", Prefix = "proflog_buffs_", Ext = ".tsv" },
            new Tsv { Key = "spikes", Prefix = "proflog_spikes_", Ext = ".tsv" },
            new Tsv { Key = "events", Prefix = "proflog_events_", Ext = ".tsv" },
            new Tsv { Key = "rss", Prefix = "proflog_rss_", Ext = ".tsv" },
            new Tsv { Key = "heapparts", Prefix = "proflog_heapparts_", Ext = ".tsv" },
            new Tsv { Key = "heap", Prefix = "proflog_heap_", Ext = ".tsv" },
            new Tsv { Key = "heapobj", Prefix = "proflog_heapobj_", Ext = ".tsv" },
            new Tsv { Key = "scopes", Prefix = "proflog_scopes_", Ext = ".tsv" },
            new Tsv { Key = "work", Prefix = "proflog_work_", Ext = ".tsv" },
            new Tsv { Key = "paths", Prefix = "proflog_paths_", Ext = ".tsv" },
            new Tsv { Key = "cpu", Prefix = "proflog_cpu_", Ext = ".tsv" }
        };

        private static Thread worker;
        private static volatile bool stop;
        private static long nativeSeen;
        private static int[] poolClassBuf;
        private static int headerPhaseCount;
        private static Pr[] allocCols = new Pr[0];

        private static readonly long[] tickBuf = new long[(int)Pr.MAX];
        private static readonly long[] callBuf = new long[(int)Pr.MAX];
        private static readonly long[] extraBuf = new long[(int)Ex.MAX];
        private static readonly long[] allocBuf = new long[(int)Pr.MAX];
        private static readonly Dictionary<int, long> prevCpu = new Dictionary<int, long>(256);
        private static readonly Dictionary<int, long[]> prevSched = new Dictionary<int, long[]>(256);
        private static readonly Dictionary<int, string> commOf = new Dictionary<int, string>(256);
        private static readonly long[] groupThreads = new long[WorkProbe.Groups.Length];
        private static readonly long[] groupCpuNs = new long[WorkProbe.Groups.Length];
        private static readonly long[] groupSwitches = new long[WorkProbe.Groups.Length];
        private static readonly StringBuilder sb = new StringBuilder(16384);
        private static readonly int MainTid = Process.GetCurrentProcess().Id;
        private static double mainCpuMs;

        public static FrameStats LastFrames;
        public static GcInterval LastGc;
        public static ProcStatus LastStatus;
        public static MallocState LastMalloc;
        public static PhaseInterval LastPhases;
        public static List<BehaviourRow> LastBehaviours = new List<BehaviourRow>();
        public static List<NetRow> LastNet = new List<NetRow>();
        public static List<BuffRow> LastBuffs = new List<BuffRow>();
        public static List<RssRow> LastRss = new List<RssRow>();
        public static List<ScopeRow> LastScopes = new List<ScopeRow>();
        public static List<WorkRow> LastWork = new List<WorkRow>();
        public static List<PathRow> LastPaths = new List<PathRow>();
        public static List<CpuRow> LastCpu = new List<CpuRow>();
        public static long LastFramesCount;
        public static double LastIntervalSec;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static Tsv F(string key)
        {
            for (int i = 0; i < files.Length; i++)
            {
                if (files[i].Key == key)
                {
                    return files[i];
                }
            }
            return null;
        }

        private static StreamWriter W(string key)
        {
            Tsv t = F(key);
            return (t != null) ? t.W : null;
        }

        public static string PathOf(string key)
        {
            Tsv t = F(key);
            return (t != null) ? t.Path : "";
        }

        public static string[] FileKeys()
        {
            string[] r = new string[files.Length];
            for (int i = 0; i < files.Length; i++)
            {
                r[i] = files[i].Key;
            }
            return r;
        }

        public static void Start()
        {
            if (worker != null)
            {
                return;
            }
            stop = false;
            worker = new Thread(Loop);
            worker.IsBackground = true;
            worker.Name = "ProfLogSampler";
            worker.Priority = ThreadPriority.BelowNormal;
            worker.Start();
        }

        public static void Stop()
        {
            stop = true;
        }

        public static void FlushNow()
        {
            for (int i = 0; i < files.Length; i++)
            {
                try
                {
                    StreamWriter w = files[i].W;
                    if (w != null)
                    {
                        lock (w)
                        {
                            w.Flush();
                        }
                    }
                }
                catch
                {
                }
            }
        }

        public static void Say(string line)
        {
            Log.Out("[ProfLog] " + line);
            try
            {
                StreamWriter s = W("summary");
                if (s != null)
                {
                    lock (s)
                    {
                        s.WriteLine(DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", Inv) + " " + line);
                    }
                }
            }
            catch
            {
            }
        }

        private static string ResolveDir()
        {
            string baseDir = null;
            try
            {
                baseDir = GameIO.GetSaveGameDir();
            }
            catch
            {
            }
            if (string.IsNullOrEmpty(baseDir))
            {
                try
                {
                    baseDir = GameIO.GetUserGameDataDir();
                }
                catch
                {
                }
            }
            if (string.IsNullOrEmpty(baseDir))
            {
                baseDir = ".";
            }
            string dir = Path.Combine(baseDir, "ProfLog");
            try
            {
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch
            {
                dir = baseDir;
            }
            return dir;
        }

        private static string Col(string s)
        {
            StringBuilder b = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                b.Append(char.IsLetterOrDigit(c) ? c : '_');
            }
            return b.ToString();
        }

        private static void OpenWriters()
        {
            string dir = ResolveDir();
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv);
            for (int i = 0; i < files.Length; i++)
            {
                Tsv t = files[i];
                t.Path = Path.Combine(dir, t.Prefix + stamp + t.Ext);
                t.W = new StreamWriter(new FileStream(t.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
            }

            List<Pr> ac = new List<Pr>();
            for (int i = 0; i < (int)Pr.MAX; i++)
            {
                if (Probes.AllocTracked.Contains((Pr)i))
                {
                    ac.Add((Pr)i);
                }
            }
            allocCols = ac.ToArray();
            headerPhaseCount = PhaseProbe.PhaseCount;

            W("summary").WriteLine(DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", Inv) + " env: " + StateReader.Environment());

            WriteProbesHeader();
            WriteThreadsHeader();
            WritePoolsHeader();
            WriteNativeHeader();
            WriteOtherHeaders();

            FlushNow();
            for (int i = 0; i < files.Length; i++)
            {
                Log.Out("[ProfLog] " + files[i].Key.PadRight(10) + " -> " + files[i].Path);
            }
            Log.Out("[ProfLog] native census " + NativeProbe.Describe() + ", missing: " + NativeProbe.MissingTypes());
        }

        private static void WriteProbesHeader()
        {
            StreamWriter w = W("probes");
            w.WriteLine("# ProfLog probes");
            w.WriteLine("# " + StateReader.Environment());
            w.WriteLine("# columns <name>_n = calls in interval, <name>_ms = total wall ms inside that call site in interval");
            w.WriteLine("# main-thread probes nest: GmUpdate > UpdateTick > WorldTick|TickEntities|CopyChunks|SendChunks|GroundAlign");
            w.WriteLine("# TickEntities > TickEntity = full per-entity cost incl. subclass overrides, this is the reliable per-entity total");
            w.WriteLine("# zombies are EntityZombie:EntityHuman:EntityEnemy:EntityAlive, so HumanUpdateLive is the outer live tick and OnUpdateLive is only its base part");
            w.WriteLine("# PlayerUpdateLive is the same boundary for players; OnUpdateLive_n counts every EntityAlive incl. those two");
            w.WriteLine("# UpdateTasks > MoveHelper|PathCalc; UpdateTasks and CanBeSeen both reach VoxelRaycast");
            w.WriteLine("# UpdateTasks is patched on EntityAlive only; EntityDrone EntityVehicle EntityVulture EntityBandit EntityEnemyAnimal override it and are not counted there");
            w.WriteLine("# WorldTick > BlockTicker|ChunkTeTick|AiDirector|SleeperTick; SendChunks > NetChunkSetup");
            w.WriteLine("# ConnUpdate is ConnectionManager.Update, a separate MonoBehaviour outside GameManager.Update; ConnUpdate > ProcessPkgs|ConnFlush");
            w.WriteLine("# ProgressionUpdate is Progression.Update, called from EntityAlive.Update every frame, i.e. outside GameManager.Update");
            w.WriteLine("# worker-thread probes (not on main): CullExpired UpdateProtection DoSaveChunks LightChunk RegenChunk GenChunk TakeSnapshot RemoveChunks; PoolsCleanup runs on whichever thread calls MemoryPools.Cleanup");
            w.WriteLine("# DoSaveChunks > CullExpired > UpdateProtection|RemoveChunks; RemoveChunks also counted as ChunksRemoved");
            w.WriteLine("# frame_ms_mean = GmUpdate_ms / GmUpdate_n; server frame cap is 20 fps = 50 ms");
            w.WriteLine("# heap_mb rss_mb gc0 gc1 gc2 are absolute at sample time, not deltas");
            w.WriteLine("# CullExpired decomposition: CullExpired_ms = CullLockWait + UpdateProtection + GroupTimestamps + scan + RemoveChunks");
            w.WriteLine("# CullLockWait_ms is a separate prefix that times acquiring lock(chunksInSaveDir) just before the real method does");
            w.WriteLine("# CullKeys CullResetReq CullProtLevels are SUMS over CullExpired calls in the interval, divide by CullLockWait_n for the mean");
            w.WriteLine("# CullGroupDirty CullProtDirty count how many CullExpired calls found the respective dirty flag set");
            w.WriteLine("# IsChunkInSave and GetChunkSyncRfm are the victims of that lock, they can run on any thread including main");
            w.WriteLine("# FrameWall_ms/_n = true wall time between consecutive GameManager.Update entries, gaps over 2s are dropped");
            w.WriteLine("# UpdateOuter wraps GameManager.Update with prefix Priority.First and postfix Priority.Last, so every other mod patch on Update is inside it");
            w.WriteLine("# UpdateOuter_ms - GmUpdate_ms = cost of all foreign postfixes on GameManager.Update, PluginManager publishes GameUpdateEvent there");
            w.WriteLine("# MultiBlockMain is MultiBlockManager.MainThreadUpdate called from World.OnUpdateTick, also outermost, so MaxChunkAgeDeadlockFix DrainMainThread and its TryEnter(chunksInSaveDir,20) are inside it");
            w.WriteLine("# pooled_arrays_mb = bytes currently parked in the MemoryPools free lists, reachable from statics so no GC can reclaim them");
            w.WriteLine("# pooled_arrays_hw_mb is the same figure the vanilla mem pools command prints, it counts emptied list slots too so it is a high-water mark");
            w.WriteLine("# arr_*_mb split pooled_arrays_mb per element type; pool_* are MemoryPooledObject free-list sizes; inst_* are the static InstanceCount counters");
            w.WriteLine("# mono_heap_mb is the Boehm heap committed by mono, mono_used_mb the part in use; their difference is committed but free, which RSS still counts");
            w.WriteLine("# native_res_mb and native_alloc_mb are Unity native memory from UnityEngine.Profiling.Profiler");
            w.WriteLine("# nat_* come from the native object census, which now runs one Unity type per frame on the main thread every NativeProbe.IntervalSec; nat_census_ms is the sum over its steps, nat_step_max_ms the single worst frame it cost");
            w.WriteLine("# Transform is no longer censused: every GameObject has exactly one Transform, so nat_go_n is that count too");
            w.WriteLine("# main_cpu_ms = CPU of the main thread over the interval from /proc/self/task/<pid>/stat");
            w.WriteLine("# fw_* = frame time distribution over the interval, measured between PlayerLoop starts (or GameManager.Update entries if the PlayerLoop markers are not installed), gaps over 2s included; fw_ge<N> = frames that took at least N ms");
            w.WriteLine("# spikes = frames recorded into the spikes TSV (frame_ms >= spike threshold), spikes_dropped = over the per-interval cap");
            w.WriteLine("# gc_frames = frames in which Boehm gc_no advanced; gc_frame_max_ms and gc_frame_sum_ms are the full wall time of those frames");
            w.WriteLine("# bdw_* come from the Boehm collector via P/Invoke: bdw_gc_n collections, bdw_gc_ms GC_get_full_gc_total_time delta (may not include incremental steps), bdw_alloc_mb bytes allocated by all threads");
            w.WriteLine("# bdw_heap_mb heap minus unmapped, bdw_free_mb free in heap, bdw_since_gc_mb allocated since the last collection, bdw_reclaimed_mb freed by collections in the interval, bdw_os_mb obtained from the OS (-1 if this bdwgc does not report it)");
            w.WriteLine("# rss_anon_mb rss_file_mb rss_shmem_mb swap_mb rss_hwm_mb threads come from /proc/self/status; malloc_* from glibc mallinfo2, refreshed every MemProbe.MallinfoEverySec, malloc_age_s says how stale");
            w.WriteLine("# fixed_steps = FixedUpdate phase runs in the interval, physics cost multiplies by this");
            w.WriteLine("# ph_<phase>_ms / ph_<phase>_cpu_ms = wall and main-thread CPU spent in each PlayerLoop phase, ph_OutsideLoop = between the end of PostLateUpdate and the next Initialization; per-subsystem detail is in the phases TSV");
            w.WriteLine("# ent_<family>_ms = Unity callbacks of entities (Entity/AvatarController/EModelBase Update FixedUpdate LateUpdate, outermost override only) and World.TickEntity; per-class detail is in the behaviours TSV");
            w.WriteLine("# <probe>_alloc_kb = bytes allocated while that main-thread probe ran, read from GC_get_total_bytes; other threads allocate at the same time, so this is an approximation that is good on average");

            sb.Length = 0;
            sb.Append("ts\tuptime_s\tinterval_s\tframes\tframe_ms_mean");
            for (int i = 0; i < (int)Pr.MAX; i++)
            {
                sb.Append('\t').Append(Counters.Names[i]).Append("_n");
                sb.Append('\t').Append(Counters.Names[i]).Append("_ms");
            }
            for (int i = 0; i < (int)Ex.MAX; i++)
            {
                sb.Append('\t').Append(Counters.ExtraNames[i]);
            }
            sb.Append("\tplayers\tzombies\tentities\tchunks\tcgo\tobservers\tpath_q\tpath_done\tsave_dir_chunks\tsave_backlog\tgen_queue\ttarget_fps\theap_mb\trss_mb\tgc0\tgc1\tgc2\tday\thour\tgroups\tgrouped_chunks\treset_req\tprot_levels\tpooled_arrays_mb\tpooled_arrays_hw_mb\tcbl_cache_mb\tarr_v2_mb\tarr_v3_mb\tarr_v4_mb\tarr_col_mb\tarr_int_mb\tarr_u16_mb\tarr_f32_mb\tarr_byte_mb\tpool_objs\tpool_chunks\tpool_cbl\tpool_cbc\tpool_cgl\tpool_vml\tpool_ms\tinst_chunk\tinst_cbl\tinst_cbc\tinst_vml\tmono_heap_mb\tmono_used_mb\tnative_res_mb\tnative_alloc_mb\tnative_unused_mb");
            sb.Append("\tnat_age_s\tnat_census_ms\tnat_step_max_ms\tnat_bundles\tnat_total_n\tnat_total_mb\tnat_mesh_n\tnat_mesh_mb\tnat_tex_n\tnat_tex_mb\tnat_mat_n\tnat_mat_mb\tnat_shader_n\tnat_go_n\tnat_animclip_n\tnat_animclip_mb");
            sb.Append("\tmain_cpu_ms");
            sb.Append("\tfw_frames\tfw_max_ms\tfw_p50_ms\tfw_p95_ms\tfw_p99_ms\tfw_ge60\tfw_ge75\tfw_ge100\tfw_ge250\tfw_ge500\tfw_ge1000\tspikes\tspikes_dropped");
            sb.Append("\tgc_frames\tgc_frame_max_ms\tgc_frame_sum_ms");
            sb.Append("\tbdw_gc_n\tbdw_gc_ms\tbdw_alloc_mb\tbdw_heap_mb\tbdw_free_mb\tbdw_unmapped_mb\tbdw_since_gc_mb\tbdw_reclaimed_mb\tbdw_os_mb\tbdw_markers");
            sb.Append("\trss_anon_mb\trss_file_mb\trss_shmem_mb\tswap_mb\trss_hwm_mb\tthreads\tmalloc_arena_mb\tmalloc_mmap_mb\tmalloc_inuse_mb\tmalloc_free_mb\tmalloc_age_s");
            sb.Append("\tfixed_steps");
            for (int i = 0; i < headerPhaseCount; i++)
            {
                sb.Append("\tph_").Append(Col(PhaseProbe.PhaseNames[i])).Append("_ms");
                sb.Append("\tph_").Append(Col(PhaseProbe.PhaseNames[i])).Append("_cpu_ms");
            }
            sb.Append("\tph_OutsideLoop_ms\tph_OutsideLoop_cpu_ms");
            for (int i = 0; i < BehaviourProbe.FamilyCount; i++)
            {
                sb.Append("\tent_").Append(Col(BehaviourProbe.FamilyNames[i])).Append("_ms");
            }
            for (int i = 0; i < allocCols.Length; i++)
            {
                sb.Append('\t').Append(Counters.Names[(int)allocCols[i]]).Append("_alloc_kb");
            }
            w.WriteLine(sb.ToString());
        }

        private static void WriteThreadsHeader()
        {
            StreamWriter w = W("threads");
            w.WriteLine("# ProfLog threads, cpu_ms from /proc/self/task utime+stime, clk_tck assumed " + ClkTck);
            w.WriteLine("# cpu_pct is percent of ONE core over the interval");
            w.WriteLine("# run_ms delay_ms switches come from schedstat: exact CPU, time spent runnable but waiting for a core, and times the thread was switched in");
            w.WriteLine("ts\tuptime_s\tinterval_s\ttid\tname\tcpu_ms\tcpu_pct\trun_ms\tdelay_ms\tswitches");
        }

        private static void WritePoolsHeader()
        {
            PoolProbe.Init();
            StreamWriter w = W("pools");
            w.WriteLine("# ProfLog MemoryPools free lists, one row per array pool per sample");
            w.WriteLine("# pool = element type of MemoryPooledArray<T>; elem_size = bytes per element");
            w.WriteLine("# c<N> = number of arrays of size class N parked in the free list right now");
            w.WriteLine("# bytes = sum over classes of c<N> * N * elem_size, this is what the pool actually retains");
            w.WriteLine("# hw_bytes = the figure the vanilla mem pools command reports, it counts emptied list slots so it is a high-water mark");
            w.WriteLine("# these arrays are reachable from static MemoryPools fields, no collection can reclaim them until MemoryPools.Cleanup runs");
            sb.Length = 0;
            sb.Append("ts\tuptime_s\tpool\telem_size\tarrays\tbytes\thw_bytes");
            for (int i = 0; i < PoolProbe.ClassCount; i++)
            {
                sb.Append("\tc").Append(PoolProbe.SizeClass(i));
            }
            w.WriteLine(sb.ToString());
        }

        private static void WriteNativeHeader()
        {
            NativeProbe.Init();
            StreamWriter w = W("native");
            w.WriteLine("# ProfLog native object census, one row per Unity type per census");
            w.WriteLine("# asset types walk Resources.FindObjectsOfTypeAll and size each object with Profiler.GetRuntimeMemorySizeLong");
            w.WriteLine("# component types (animator rigidbody charctrl *collider meshrenderer skinnedmesh particlesys audiosource light monobehaviour) walk Object.FindObjectsByType with inactive objects excluded and are not sized");
            w.WriteLine("# the census runs on the main thread one type per frame every NativeProbe.IntervalSec seconds; census_ms is the sum over the types, scan_ms the cost of that single type and so of the frame it ran in");
            w.WriteLine("# count = live objects of that type; bytes = their native memory; sized=0 means the type had more objects than SizeCap so bytes were not summed");
            w.WriteLine("# d_count and d_bytes are deltas from the previous census, this is what identifies a leaking type");
            w.WriteLine("# active = enabled and active in hierarchy (-1 for asset types); busy is type specific: animator cullingMode AlwaysAnimate, rigidbody awake and not kinematic, skinnedmesh updateWhenOffscreen, particlesys playing, audiosource playing, -1 otherwise");
            w.WriteLine("# bundles = loaded AssetBundles; assets pulled from a bundle stay resident until the bundle is unloaded");
            w.WriteLine("ts\tuptime_s\tcensus\tcensus_ms\tbundles\ttype\tcount\tbytes\td_count\td_bytes\tsized\tscan_ms\tactive\tbusy");

            StreamWriter n = W("names");
            n.WriteLine("# ProfLog census grouped by name, written after each census");
            n.WriteLine("# mesh and material are grouped by object name (an instantiated material ends in ' (Instance)'), scriptableobj and monobehaviour by concrete type");
            n.WriteLine("# per type: the top NativeProbe.NameTop keys by count, then the top NativeProbe.NameGrowthTop other keys by growth; d_count is the change from the previous census");
            n.WriteLine("ts\tuptime_s\tcensus\ttype\tkey\tcount\td_count");
        }

        private static void WriteOtherHeaders()
        {
            StreamWriter p = W("phases");
            p.WriteLine("# ProfLog PlayerLoop subsystems, one row per subsystem per interval, " + PhaseProbe.State);
            p.WriteLine("# a marker runs before every subsystem; wall_ms is the time from that marker to the next one, so it is the subsystem plus the marker overhead");
            p.WriteLine("# cpu_ms is main-thread CPU over the same span from clock_gettime(CLOCK_THREAD_CPUTIME_ID); wall much larger than cpu means waiting: the frame limiter, job completion or a stopped world");
            p.WriteLine("# alloc_kb = GC_get_total_bytes delta over the span, approximate because other threads allocate at the same time");
            p.WriteLine("# Update.ScriptRunBehaviourUpdate contains every MonoBehaviour.Update incl. GameManager.Update (UpdateOuter) and ConnectionManager.Update (ConnUpdate)");
            p.WriteLine("# OutsideLoop = from the last marker after PostLateUpdate to the first marker of the next frame");
            p.WriteLine("ts\tuptime_s\tinterval_s\tsegment\tphase\tcalls\twall_ms\tcpu_ms\talloc_kb");

            StreamWriter b = W("behaviours");
            b.WriteLine("# ProfLog Unity callbacks by entity class and, with 'proflog scripts on', by MonoBehaviour type");
            b.WriteLine("# group=entity: message is Entity|Avatar|EModel . Update|FixedUpdate|LateUpdate or World.TickEntity; key is the entity class bucket");
            b.WriteLine("# only the outermost override is timed, base calls are folded into it, so rows of one message add up without double counting");
            b.WriteLine("# Entity.* and Avatar.* and EModel.* run outside GameManager.Update, World.TickEntity runs inside it (TickEntities)");
            b.WriteLine("# group=script: key is the declaring type of the outermost Update/FixedUpdate/LateUpdate, Entity/AvatarController/EModelBase subclasses and GameManager are excluded");
            b.WriteLine("ts\tuptime_s\tinterval_s\tgroup\tkey\tmessage\tn\tms");

            StreamWriter sc = W("scopes");
            sc.WriteLine("# ProfLog main-thread call tree: a timer inside the body of each listed method, so prefixes and postfixes of other mods are outside it");
            sc.WriteLine("# root=tick World.TickEntity, update Entity.Update, gm GameManager.gmUpdate, coroutine one row per coroutine type, other everything outside those; entity = class bucket for tick and update");
            sc.WriteLine("# ms is inclusive, self_ms is without the listed methods called inside; self_ms of all rows of one root and entity adds up to the ms of its root method");
            sc.WriteLine("# cpu_ms is main-thread CPU for coroutine steps and the pathfinding lock, -1 where it is not measured; ms much larger than cpu_ms means waiting");
            sc.WriteLine("ts\tuptime_s\tinterval_s\troot\tentity\tsite\tn\tms\tself_ms\tcpu_ms");

            StreamWriter wk = W("work");
            wk.WriteLine("# ProfLog worker threads by site: net_write NCS_Writer, net_read NCS_Reader, net_recv ReceiveThread, net_logic LogicThread, chunk_calc ChunkCalc, path Pathfinding Thread");
            wk.WriteLine("# site=(thread): n = threads, cpu_ms = CPU of those threads from schedstat, items = times they were switched in, i.e. wakeups");
            wk.WriteLine("# site=(rest): cpu_ms = thread CPU minus self_cpu_ms of the sites, n = wakeups; for the network threads that is the polling loop and locks");
            wk.WriteLine("# cpu_ms includes nested sites, self_cpu_ms does not; items = uncompressed bytes for Compress, chunk positions scanned for task_CalcChunkPositions");
            wk.WriteLine("# a site also counts calls made by other threads, e.g. SendRaw outside LogicThread");
            wk.WriteLine("ts\tuptime_s\tinterval_s\tgroup\tsite\tn\twall_ms\tcpu_ms\tself_cpu_ms\titems");

            StreamWriter pt = W("paths");
            pt.WriteLine("# ProfLog pathfinding by requester: task = EAI task that asked, entity = class bucket");
            pt.WriteLine("# requests = ASPPathFinderThread.FindPath calls, replaced = the entity was already waiting in the game queue, started = handed to A*, done = finished in the interval by result");
            pt.WriteLine("# cpu_ms and wall_ms are spent on the pathfinding threads, max_ms the longest single search, nodes = searched nodes, points and length_m describe the returned path");
            pt.WriteLine("# game_wait_ms = from the request to the hand-over, limited by the game to 8 paths per frame; thread_wait_ms = from the hand-over to a thread picking it up; both are sums");
            pt.WriteLine("ts\tuptime_s\tinterval_s\ttask\tentity\trequests\treplaced\tstarted\tdone\tcomplete\tpartial\terror\tcpu_ms\twall_ms\tmax_ms\tnodes\tpoints\tlength_m\tgame_wait_ms\tthread_wait_ms");

            StreamWriter cp = W("cpu");
            cp.WriteLine("# ProfLog native CPU sampler: " + CpuSampler.State + ", build id " + CpuSampler.BuildId);
            cp.WriteLine("# every CpuSampler.PeriodUs of its own CPU time the main thread or a Job.Worker is interrupted and its native stack is kept; cpu_ms is the CPU those samples stand for, so short rows are estimates");
            cp.WriteLine("# segment = PlayerLoop subsystem on the main thread, job = job function on a worker or a job the main thread ran while waiting");
            cp.WriteLine("# stage = step of the physics simulation, or for other rows the engine function entered from script or from the subsystem; [jit] is C# code, [x.so] another library");
            cp.WriteLine("# detail = what runs inside the stage: the contact function by shape pair when there is one, Baselib_SystemFutex_Notify when the time went into waking worker threads");
            cp.WriteLine("# area groups the rows; the CpuSampler.TopRows largest rows are written, the remainder is folded into stage=(rest) per thread and area");
            cp.WriteLine("ts\tuptime_s\tinterval_s\tthread\tarea\tsegment\tjob\tstage\tdetail\tsamples\tcpu_ms");

            StreamWriter nt = W("net");
            nt.WriteLine("# ProfLog network packages by type");
            nt.WriteLine("# recv_parse = NetPackageManager.ParsePackage on the per-connection reader threads, bytes = payload read");
            nt.WriteLine("# process = NetPackage.ProcessPackage on the main thread, called from ConnectionManager.ProcessPackages");
            nt.WriteLine("# send_serialize = NetConnectionSimple.WriteToPackageStagingStream on the per-connection writer threads, bytes = payload written; a package broadcast to N players is serialized N times");
            nt.WriteLine("# NetConnectionSteam serializes inline and is not covered");
            nt.WriteLine("ts\tuptime_s\tinterval_s\tdir\ttype\tn\tbytes\tms");

            StreamWriter bf = W("buffs");
            bf.WriteLine("# ProfLog buff and MinEvent cost on the main thread");
            bf.WriteLine("# kind=buff: BuffClass.FireEvent per buff and event type, top BuffProbe.TopRows by ms, the rest folded into '(other N)'");
            bf.WriteLine("# kind=event: EntityAlive.FireEvent per event type, it includes progression, buffs and items");
            bf.WriteLine("# both are inclusive: an event fired from inside another is counted in both");
            bf.WriteLine("ts\tuptime_s\tinterval_s\tkind\tname\tevent\tn\tms");

            StreamWriter sp = W("spikes");
            sp.WriteLine("# ProfLog frames slower than the spike threshold (proflog spike <ms>), one row per frame, at most SpikeRecorder.MaxPerInterval per sampler interval");
            sp.WriteLine("# frame boundaries as in fw_*; cpu_ms = main-thread CPU in that frame; gc_n gc_ms alloc_kb = Boehm deltas over that frame");
            sp.WriteLine("# ph_* = wall ms per PlayerLoop phase in that frame, ent_* = entity callback families, <probe>_ms = main-thread probes in that frame (nested, do not sum)");
            sp.WriteLine("# top_segments = the five PlayerLoop subsystems with the most wall time in that frame");
            sb.Length = 0;
            sb.Append("ts\tuptime_s\tframe_ms\tcpu_ms\tgc_n\tgc_ms\talloc_kb\tplayers\tzombies\tentities\tfixed_steps");
            for (int i = 0; i < headerPhaseCount; i++)
            {
                sb.Append("\tph_").Append(Col(PhaseProbe.PhaseNames[i])).Append("_ms");
            }
            sb.Append("\tph_OutsideLoop_ms");
            for (int i = 0; i < BehaviourProbe.FamilyCount; i++)
            {
                sb.Append("\tent_").Append(Col(BehaviourProbe.FamilyNames[i])).Append("_ms");
            }
            for (int i = 0; i < Counters.MainProbeCount; i++)
            {
                sb.Append('\t').Append(Counters.Names[i]).Append("_ms");
            }
            sb.Append("\ttop_segments");
            sp.WriteLine(sb.ToString());

            StreamWriter ev = W("events");
            ev.WriteLine("# ProfLog event journal: player_spawn player_disconnect bloodmoon_start bloodmoon_end horde_start console pools_cleanup census scripts_probe phases_lost heap_parts heap_census");
            ev.WriteLine("# console: only the command name is kept, src = player|remote|server; ms = duration where it applies, -1 otherwise");
            ev.WriteLine("ts\tuptime_s\tevent\tms\tdetail");

            StreamWriter r = W("rss");
            r.WriteLine("# ProfLog RSS breakdown from /proc/self/smaps every MemProbe.SmapsEverySec seconds (proflog rss now forces one)");
            r.WriteLine("# name='*' rows are category totals; anon rows are grouped by mapping size, files by name (top MemProbe.TopFiles)");
            r.WriteLine("# categories: anon brk stack anon_named special lib dll asset file deleted");
            r.WriteLine("# reading smaps takes the process mmap lock for the duration of the read, scan_ms says how long that was");
            r.WriteLine("ts\tuptime_s\tscan_ms\tcategory\tname\trss_kb\tanon_kb\tswap_kb\tmappings");

            StreamWriter hp = W("heapparts");
            hp.WriteLine("# ProfLog managed heap by part: a walk of the object graph from known game roots every HeapParts.EverySec seconds (proflog heap parts now forces one)");
            hp.WriteLine("# the walk runs on the sampler thread with the collector disabled; it stops every thread only briefly to read the type table and the heap sections, stop_ms");
            hp.WriteLine("# parts own their anchor types (chunks: Chunk, entities: Entity, ...) and stop at the anchors of the others and at UnityEngine.Object, reflection, delegates, threads and World");
            hp.WriteLine("# an object reachable from two parts is counted once, in the first; parts walk in the order below, so the rows partition the bytes they cover");
            hp.WriteLine("# bytes are Boehm slot sizes; boundary = references that hit another part's anchor or a stop type; truncated = time or object budget hit");
            hp.WriteLine("# rows part='*sum' is the total of the parts, '*used' the collector's bytes in use (GC.GetTotalMemory), '*other' what no part reaches");
            hp.WriteLine("ts\tuptime_s\trun\tpart\troots\tinvalid_roots\tobjects\tbytes\tboundary\tunknown\ttruncated\tms\tstop_ms\tdetail\ttop");

            StreamWriter hc = W("heap");
            hc.WriteLine("# ProfLog full managed heap census by type, one block per 'proflog heap census now'");
            hc.WriteLine("# a census forces a full collection, stops every thread and enumerates every live (marked) Boehm object; bytes are slot sizes");
            hc.WriteLine("# d_count and d_bytes are deltas from the previous census in this session, empty for the first one; new = the type was absent before");
            hc.WriteLine("ts\tuptime_s\tcensus\tassembly\ttype\tcount\tbytes\td_count\td_bytes");

            StreamWriter ho = W("heapobj");
            ho.WriteLine("# ProfLog census detail: section=stats one line of timings and totals, big = the largest objects with their referrer chain,");
            ho.WriteLine("# kind = Boehm object kinds (0 pointer-free, 1 normal, 2 uncollectable, others typed/mono kinds), nonobject = blocks whose first word is not a known vtable");
            ho.WriteLine("# chain: 'A <- B' means B holds a reference to A; 'static T' is the static field storage of T; '...' means the depth limit was reached");
            ho.WriteLine("# holders sections come from 'proflog heap holders', census = holders run number: holders_total one row per target type (count, bytes, referrers = samples, chain = bytes per sample unit),");
            ho.WriteLine("# holders one row per referrer path, rank = level, count and bytes estimated from a byte-weighted sample of the target objects, referrers = samples on that path");
            ho.WriteLine("ts\tuptime_s\tcensus\tsection\trank\tname\tcount\tbytes\treferrers\tchain");
        }

        private static void Loop()
        {
            try
            {
                OpenWriters();
            }
            catch (Exception ex)
            {
                Log.Error("[ProfLog] cannot open output: " + ex);
                return;
            }

            Running = true;
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch iv = Stopwatch.StartNew();
            long sinceSummary = 0L;

            while (!stop)
            {
                int sleepMs = IntervalSec * 1000;
                if (sleepMs < 1000)
                {
                    sleepMs = 1000;
                }
                Thread.Sleep(sleepMs);

                double intervalSec = iv.Elapsed.TotalSeconds;
                iv.Restart();
                if (intervalSec <= 0.0)
                {
                    continue;
                }

                try
                {
                    Counters.Snapshot(tickBuf, callBuf, extraBuf, allocBuf);
                    WorldState st = StateReader.Read();
                    double up = total.Elapsed.TotalSeconds;
                    LastIntervalSec = intervalSec;
                    LastFramesCount = callBuf[(int)Pr.GmUpdate];
                    LastFrames = FrameClock.Snapshot();
                    LastGc = GcProbe.ReadInterval();
                    LastStatus = MemProbe.ReadStatus();
                    LastMalloc = MemProbe.ReadMalloc();
                    LastPhases = PhaseProbe.Installed ? PhaseProbe.Snapshot() : null;
                    LastBehaviours = BehaviourProbe.Snapshot();
                    LastNet = NetProbe.Snapshot();
                    LastBuffs = BuffProbe.Snapshot();
                    LastScopes = Scope.Snapshot();
                    LastPaths = PathProbe.Snapshot();
                    CpuSampler.Control();
                    LastCpu = CpuSampler.Snapshot();

                    string ts = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", Inv);
                    WriteThreadRows(ts, up, intervalSec);
                    LastWork = WorkProbe.Snapshot(groupThreads, groupCpuNs, groupSwitches);
                    WriteProbeRow(ts, up, intervalSec, st);
                    WritePoolRows(ts, up);
                    WriteNativeRows(ts, up);
                    WritePhaseRows(ts, up, intervalSec);
                    WriteBehaviourRows(ts, up, intervalSec);
                    WriteNetRows(ts, up, intervalSec);
                    WriteBuffRows(ts, up, intervalSec);
                    WriteScopeRows(ts, up, intervalSec);
                    WriteWorkRows(ts, up, intervalSec);
                    WritePathRows(ts, up, intervalSec);
                    WriteCpuRows(ts, up, intervalSec);
                    SpikeRecorder.Drain(s => WriteSpike(s, total.Elapsed.TotalSeconds));
                    EventLog.Drain(e => WriteEvent(e, total.Elapsed.TotalSeconds));
                    if (MemProbe.SmapsDue())
                    {
                        LastRss = MemProbe.ScanSmaps();
                        WriteRssRows(ts, up);
                    }
                    HeapCensus.Drain(c => WriteHeapCensus(c, total.Elapsed.TotalSeconds));
                    HeapHolders.Drain(h => WriteHeapHolders(h, total.Elapsed.TotalSeconds));
                    if (HeapParts.Due())
                    {
                        HeapPartsRun hr = HeapParts.Run();
                        WriteHeapPartRows(DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", Inv), total.Elapsed.TotalSeconds, hr);
                    }
                    FlushNow();
                    Rows++;

                    if (Rows == 1L)
                    {
                        Say("unresolved members: " + StateReader.MissingMembers());
                    }

                    sinceSummary++;
                    if (SummaryEvery > 0 && sinceSummary >= SummaryEvery)
                    {
                        sinceSummary = 0L;
                        WriteSummary(intervalSec, st);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning("[ProfLog] sample failed: " + ex.Message);
                }
            }

            Running = false;
            FlushNow();
            for (int i = 0; i < files.Length; i++)
            {
                try
                {
                    if (files[i].W != null)
                    {
                        files[i].W.Dispose();
                    }
                }
                catch
                {
                }
                files[i].W = null;
            }
            worker = null;
        }

        private static double Ms(int i)
        {
            return tickBuf[i] * Counters.TicksToMs;
        }

        private static string TicksTime(long ticks)
        {
            double ago = (Stopwatch.GetTimestamp() - ticks) / (double)Stopwatch.Frequency;
            return DateTime.Now.AddSeconds(-ago).ToString("yyyy-MM-ddTHH:mm:ss.fff", Inv);
        }

        private static double UptimeAt(long ticks, double upNow)
        {
            return upNow - (Stopwatch.GetTimestamp() - ticks) / (double)Stopwatch.Frequency;
        }

        private static void AppendMb(long bytes)
        {
            sb.Append('\t').Append((bytes / 1048576.0).ToString("F1", Inv));
        }

        private static void AppendMbOrNeg(long bytes)
        {
            if (bytes < 0L)
            {
                sb.Append("\t-1");
                return;
            }
            AppendMb(bytes);
        }

        private static void AppendF(double v, string fmt)
        {
            sb.Append('\t').Append(v.ToString(fmt, Inv));
        }

        private static void WriteProbeRow(string ts, double uptime, double intervalSec, WorldState st)
        {
            sb.Length = 0;
            sb.Append(ts);
            sb.Append('\t').Append(uptime.ToString("F1", Inv));
            sb.Append('\t').Append(intervalSec.ToString("F2", Inv));

            long frames = callBuf[(int)Pr.GmUpdate];
            double frameMs = (frames > 0L) ? (Ms((int)Pr.GmUpdate) / frames) : 0.0;
            sb.Append('\t').Append(frames);
            sb.Append('\t').Append(frameMs.ToString("F3", Inv));

            for (int i = 0; i < (int)Pr.MAX; i++)
            {
                sb.Append('\t').Append(callBuf[i]);
                sb.Append('\t').Append(Ms(i).ToString("F3", Inv));
            }
            for (int i = 0; i < (int)Ex.MAX; i++)
            {
                sb.Append('\t').Append(extraBuf[i]);
            }

            sb.Append('\t').Append(st.Players);
            sb.Append('\t').Append(st.Zombies);
            sb.Append('\t').Append(st.Entities);
            sb.Append('\t').Append(st.Chunks);
            sb.Append('\t').Append(st.ChunkGameObjects);
            sb.Append('\t').Append(st.Observers);
            sb.Append('\t').Append(st.PathQueue);
            sb.Append('\t').Append(st.PathFinished);
            sb.Append('\t').Append(st.SaveDirChunks);
            sb.Append('\t').Append(st.SaveBacklog);
            sb.Append('\t').Append(st.GenQueue);
            sb.Append('\t').Append(st.TargetFps);
            sb.Append('\t').Append((st.HeapBytes / 1048576L));
            sb.Append('\t').Append((st.RssBytes / 1048576L));
            sb.Append('\t').Append(st.Gc0);
            sb.Append('\t').Append(st.Gc1);
            sb.Append('\t').Append(st.Gc2);
            sb.Append('\t').Append(st.Day);
            sb.Append('\t').Append(st.Hour);
            sb.Append('\t').Append(st.Groups);
            sb.Append('\t').Append(st.GroupedChunks);
            sb.Append('\t').Append(st.ResetRequests);
            sb.Append('\t').Append(st.ProtLevels);
            AppendMb(st.Pools.ArraysBytes);
            AppendMb(st.Pools.ArraysHwBytes);
            AppendMb(st.Pools.CblCacheBytes);
            AppendMb(st.Pools.V2Bytes);
            AppendMb(st.Pools.V3Bytes);
            AppendMb(st.Pools.V4Bytes);
            AppendMb(st.Pools.ColBytes);
            AppendMb(st.Pools.IntBytes);
            AppendMb(st.Pools.U16Bytes);
            AppendMb(st.Pools.F32Bytes);
            AppendMb(st.Pools.ByteBytes);
            sb.Append('\t').Append(st.Pools.PoolObjects);
            sb.Append('\t').Append(st.Pools.PoolChunks);
            sb.Append('\t').Append(st.Pools.PoolCbl);
            sb.Append('\t').Append(st.Pools.PoolCbc);
            sb.Append('\t').Append(st.Pools.PoolCgl);
            sb.Append('\t').Append(st.Pools.PoolVml);
            sb.Append('\t').Append(st.Pools.PoolMs);
            sb.Append('\t').Append(st.Pools.InstChunk);
            sb.Append('\t').Append(st.Pools.InstCbl);
            sb.Append('\t').Append(st.Pools.InstCbc);
            sb.Append('\t').Append(st.Pools.InstVml);
            AppendMb(st.MonoHeapBytes);
            AppendMb(st.MonoUsedBytes);
            AppendMb(st.NativeReservedBytes);
            AppendMb(st.NativeAllocBytes);
            AppendMb(st.NativeUnusedBytes);

            long natCount;
            long natBytes;
            int natBundles;
            double natCensusMs;
            double natAge;
            double natStepMax;
            NativeProbe.Snapshot(out natCount, out natBytes, out natBundles, out natCensusMs, out natAge, out natStepMax);
            sb.Append('\t').Append((natAge < 0.0 ? -1.0 : natAge).ToString("F0", Inv));
            sb.Append('\t').Append(natCensusMs.ToString("F0", Inv));
            sb.Append('\t').Append(natStepMax.ToString("F0", Inv));
            sb.Append('\t').Append(natBundles);
            sb.Append('\t').Append(natCount);
            AppendMb(natBytes);
            sb.Append('\t').Append(NativeProbe.CountOf(NativeProbe.IdxMesh));
            AppendMb(NativeProbe.BytesOf(NativeProbe.IdxMesh));
            sb.Append('\t').Append(NativeProbe.CountOf(NativeProbe.IdxTex2d));
            AppendMb(NativeProbe.BytesOf(NativeProbe.IdxTex2d));
            sb.Append('\t').Append(NativeProbe.CountOf(NativeProbe.IdxMaterial));
            AppendMb(NativeProbe.BytesOf(NativeProbe.IdxMaterial));
            sb.Append('\t').Append(NativeProbe.CountOf(NativeProbe.IdxShader));
            sb.Append('\t').Append(NativeProbe.CountOf(NativeProbe.IdxGameObject));
            sb.Append('\t').Append(NativeProbe.CountOf(NativeProbe.IdxAnimClip));
            AppendMb(NativeProbe.BytesOf(NativeProbe.IdxAnimClip));

            AppendF(mainCpuMs, "F1");

            FrameStats fs = LastFrames;
            sb.Append('\t').Append(fs.Frames);
            AppendF(fs.MaxMs, "F1");
            AppendF(fs.P50, "F0");
            AppendF(fs.P95, "F0");
            AppendF(fs.P99, "F0");
            sb.Append('\t').Append(fs.Gt60);
            sb.Append('\t').Append(fs.Gt75);
            sb.Append('\t').Append(fs.Gt100);
            sb.Append('\t').Append(fs.Gt250);
            sb.Append('\t').Append(fs.Gt500);
            sb.Append('\t').Append(fs.Gt1000);
            sb.Append('\t').Append(fs.Spikes);
            sb.Append('\t').Append(fs.SpikesDropped);
            sb.Append('\t').Append(fs.GcFrames);
            AppendF(fs.GcMaxMs, "F1");
            AppendF(fs.GcSumMs, "F1");

            GcInterval g = LastGc;
            if (g.Ok)
            {
                sb.Append('\t').Append(g.Collections);
                sb.Append('\t').Append(g.GcMs);
                AppendMb(g.AllocBytes);
                AppendMb(g.HeapBytes);
                AppendMb(g.FreeBytes);
                AppendMb(g.UnmappedBytes);
                AppendMb(g.SinceGcBytes);
                AppendMbOrNeg(g.ReclaimedBytes);
                AppendMbOrNeg(g.OsBytes);
                sb.Append('\t').Append(g.Markers);
            }
            else
            {
                sb.Append("\t-1\t-1\t-1\t-1\t-1\t-1\t-1\t-1\t-1\t-1");
            }

            ProcStatus ps = LastStatus;
            AppendF(ps.AnonKb / 1024.0, "F1");
            AppendF(ps.FileKb / 1024.0, "F1");
            AppendF(ps.ShmemKb / 1024.0, "F1");
            AppendF(ps.SwapKb / 1024.0, "F1");
            AppendF(ps.HwmKb / 1024.0, "F1");
            sb.Append('\t').Append(ps.Threads);
            MallocState m = LastMalloc;
            if (m.Ok)
            {
                AppendMb(m.ArenaBytes);
                AppendMb(m.MmapBytes);
                AppendMb(m.InUseBytes);
                AppendMb(m.FreeBytes);
                AppendF(m.AgeSec, "F0");
            }
            else
            {
                sb.Append("\t-1\t-1\t-1\t-1\t-1");
            }

            PhaseInterval ph = LastPhases;
            sb.Append('\t').Append((ph != null) ? ph.FixedSteps : -1L);
            long[] pw = PhaseProbe.PhaseTotals((ph != null) ? ph.Wall : null);
            long[] pc = PhaseProbe.PhaseTotals((ph != null) ? ph.Cpu : null);
            for (int i = 0; i <= headerPhaseCount; i++)
            {
                double w = (i < pw.Length) ? pw[i] * Counters.TicksToMs : 0.0;
                double c = (i < pc.Length) ? pc[i] / 1000000.0 : 0.0;
                AppendF(w, "F1");
                AppendF(c, "F1");
            }

            long[] fam = BehaviourProbe.FamilyTotals(LastBehaviours);
            for (int i = 0; i < BehaviourProbe.FamilyCount; i++)
            {
                AppendF(fam[i] * Counters.TicksToMs, "F1");
            }

            for (int i = 0; i < allocCols.Length; i++)
            {
                AppendF(allocBuf[(int)allocCols[i]] / 1024.0, "F0");
            }

            W("probes").WriteLine(sb.ToString());
        }

        private static void WriteNativeRows(string ts, double uptime)
        {
            StreamWriter w = W("native");
            if (w == null || !NativeProbe.Available)
            {
                return;
            }
            long seq = NativeProbe.Censuses;
            if (seq == nativeSeen)
            {
                return;
            }
            nativeSeen = seq;

            string up = uptime.ToString("F1", Inv);
            string cms = NativeProbe.LastCensusMs.ToString("F1", Inv);
            int bundles = NativeProbe.Bundles;

            for (int i = 0; i < NativeProbe.TypeCount; i++)
            {
                long count;
                long bytes;
                long dCount;
                long dBytes;
                bool sized;
                double scanMs;
                long active;
                long busy;
                if (!NativeProbe.CopyRow(i, out count, out bytes, out dCount, out dBytes, out sized, out scanMs, out active, out busy))
                {
                    continue;
                }
                sb.Length = 0;
                sb.Append(ts);
                sb.Append('\t').Append(up);
                sb.Append('\t').Append(seq);
                sb.Append('\t').Append(cms);
                sb.Append('\t').Append(bundles);
                sb.Append('\t').Append(NativeProbe.TypeName(i));
                sb.Append('\t').Append(count);
                sb.Append('\t').Append(bytes);
                sb.Append('\t').Append(dCount);
                sb.Append('\t').Append(dBytes);
                sb.Append('\t').Append(sized ? 1 : 0);
                sb.Append('\t').Append(scanMs.ToString("F1", Inv));
                sb.Append('\t').Append(active);
                sb.Append('\t').Append(busy);
                w.WriteLine(sb.ToString());
            }

            StreamWriter n = W("names");
            List<NameRow> rows = NativeProbe.NameRows();
            for (int i = 0; i < rows.Count; i++)
            {
                NameRow r = rows[i];
                sb.Length = 0;
                sb.Append(ts).Append('\t').Append(up).Append('\t').Append(seq);
                sb.Append('\t').Append(r.Type);
                sb.Append('\t').Append(Clean(r.Key));
                sb.Append('\t').Append(r.Count);
                sb.Append('\t').Append(r.Delta);
                n.WriteLine(sb.ToString());
            }
        }

        private static string Clean(string s)
        {
            if (s == null)
            {
                return "";
            }
            return s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
        }

        private static void WritePoolRows(string ts, double uptime)
        {
            StreamWriter w = W("pools");
            if (!PoolDetail || w == null)
            {
                return;
            }
            int classes = PoolProbe.ClassCount;
            if (classes <= 0)
            {
                return;
            }
            if (poolClassBuf == null || poolClassBuf.Length != classes)
            {
                poolClassBuf = new int[classes];
            }

            string up = uptime.ToString("F1", Inv);

            for (int i = 0; i < PoolProbe.PoolCount; i++)
            {
                long bytes;
                long hw;
                int arrays;
                if (!PoolProbe.CopyCounts(i, poolClassBuf, out bytes, out hw, out arrays))
                {
                    continue;
                }

                sb.Length = 0;
                sb.Append(ts);
                sb.Append('\t').Append(up);
                sb.Append('\t').Append(PoolProbe.PoolName(i));
                sb.Append('\t').Append(PoolProbe.ElemSize(i));
                sb.Append('\t').Append(arrays);
                sb.Append('\t').Append(bytes);
                sb.Append('\t').Append(hw);
                for (int k = 0; k < classes; k++)
                {
                    sb.Append('\t').Append(poolClassBuf[k]);
                }
                w.WriteLine(sb.ToString());
            }
        }

        private static void WritePhaseRows(string ts, double uptime, double intervalSec)
        {
            PhaseInterval ph = LastPhases;
            StreamWriter w = W("phases");
            if (ph == null || w == null)
            {
                return;
            }
            string up = uptime.ToString("F1", Inv);
            string ivs = intervalSec.ToString("F2", Inv);
            for (int i = 0; i < ph.Wall.Length && i < PhaseProbe.SegNames.Length; i++)
            {
                if (ph.Calls[i] == 0L && ph.Wall[i] == 0L)
                {
                    continue;
                }
                int p = PhaseProbe.SegPhase[i];
                sb.Length = 0;
                sb.Append(ts).Append('\t').Append(up).Append('\t').Append(ivs);
                sb.Append('\t').Append(PhaseProbe.SegNames[i]);
                sb.Append('\t').Append((p < PhaseProbe.PhaseNames.Length) ? PhaseProbe.PhaseNames[p] : "OutsideLoop");
                sb.Append('\t').Append(ph.Calls[i]);
                AppendF(ph.Wall[i] * Counters.TicksToMs, "F3");
                AppendF(ph.Cpu[i] / 1000000.0, "F3");
                AppendF(ph.Alloc[i] / 1024.0, "F1");
                w.WriteLine(sb.ToString());
            }
        }

        private static void WriteBehaviourRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("behaviours");
            List<BehaviourRow> rows = LastBehaviours;
            if (w == null || rows == null)
            {
                return;
            }
            string up = uptime.ToString("F1", Inv);
            string ivs = intervalSec.ToString("F2", Inv);
            for (int i = 0; i < rows.Count; i++)
            {
                BehaviourRow r = rows[i];
                sb.Length = 0;
                sb.Append(ts).Append('\t').Append(up).Append('\t').Append(ivs);
                sb.Append('\t').Append(r.Group).Append('\t').Append(r.Key).Append('\t').Append(r.Message);
                sb.Append('\t').Append(r.N);
                AppendF(r.Ticks * Counters.TicksToMs, "F3");
                w.WriteLine(sb.ToString());
            }
        }

        private static void WriteNetRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("net");
            List<NetRow> rows = LastNet;
            if (w == null || rows == null)
            {
                return;
            }
            string up = uptime.ToString("F1", Inv);
            string ivs = intervalSec.ToString("F2", Inv);
            for (int i = 0; i < rows.Count; i++)
            {
                NetRow r = rows[i];
                sb.Length = 0;
                sb.Append(ts).Append('\t').Append(up).Append('\t').Append(ivs);
                sb.Append('\t').Append(r.Dir).Append('\t').Append(r.Type);
                sb.Append('\t').Append(r.N).Append('\t').Append(r.Bytes);
                AppendF(r.Ticks * Counters.TicksToMs, "F3");
                w.WriteLine(sb.ToString());
            }
        }

        private static void WriteBuffRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("buffs");
            List<BuffRow> rows = LastBuffs;
            if (w == null || rows == null)
            {
                return;
            }
            string up = uptime.ToString("F1", Inv);
            string ivs = intervalSec.ToString("F2", Inv);
            for (int i = 0; i < rows.Count; i++)
            {
                BuffRow r = rows[i];
                sb.Length = 0;
                sb.Append(ts).Append('\t').Append(up).Append('\t').Append(ivs);
                sb.Append('\t').Append(r.Kind).Append('\t').Append(Clean(r.Name)).Append('\t').Append(r.Event);
                sb.Append('\t').Append(r.N);
                AppendF(r.Ticks * Counters.TicksToMs, "F3");
                w.WriteLine(sb.ToString());
            }
        }

        private static void RowStart(string ts, double uptime, double intervalSec)
        {
            sb.Length = 0;
            sb.Append(ts).Append('\t').Append(uptime.ToString("F1", Inv)).Append('\t').Append(intervalSec.ToString("F2", Inv));
        }

        private static void WriteScopeRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("scopes");
            for (int i = 0; w != null && i < LastScopes.Count; i++)
            {
                ScopeRow r = LastScopes[i];
                RowStart(ts, uptime, intervalSec);
                sb.Append('\t').Append(r.Root).Append('\t').Append(r.Entity).Append('\t').Append(r.Site).Append('\t').Append(r.N);
                AppendF(r.Ticks * Counters.TicksToMs, "F3");
                AppendF(r.SelfTicks * Counters.TicksToMs, "F3");
                AppendF((r.CpuNs >= 0L) ? r.CpuNs / 1000000.0 : -1.0, "F3");
                w.WriteLine(sb.ToString());
            }
        }

        private static void WriteWorkRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("work");
            for (int i = 0; w != null && i < LastWork.Count; i++)
            {
                WorkRow r = LastWork[i];
                RowStart(ts, uptime, intervalSec);
                sb.Append('\t').Append(r.Group).Append('\t').Append(r.Site).Append('\t').Append(r.N);
                AppendF((r.WallTicks >= 0L) ? r.WallTicks * Counters.TicksToMs : -1.0, "F3");
                AppendF(r.CpuNs / 1000000.0, "F3");
                AppendF((r.SelfCpuNs == -1L) ? -1.0 : r.SelfCpuNs / 1000000.0, "F3");
                sb.Append('\t').Append(r.Items);
                w.WriteLine(sb.ToString());
            }
        }

        private static void WritePathRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("paths");
            for (int i = 0; w != null && i < LastPaths.Count; i++)
            {
                PathRow r = LastPaths[i];
                RowStart(ts, uptime, intervalSec);
                sb.Append('\t').Append(r.Task).Append('\t').Append(r.Entity);
                sb.Append('\t').Append(r.Requests).Append('\t').Append(r.Replaced).Append('\t').Append(r.Started).Append('\t').Append(r.Done);
                sb.Append('\t').Append(r.Complete).Append('\t').Append(r.Partial).Append('\t').Append(r.Error);
                AppendF(r.CpuNs / 1000000.0, "F3");
                AppendF(r.WallTicks * Counters.TicksToMs, "F3");
                AppendF(r.MaxWallTicks * Counters.TicksToMs, "F3");
                sb.Append('\t').Append(r.Nodes).Append('\t').Append(r.Points);
                AppendF(r.LengthDm / 10.0, "F1");
                AppendF(r.GameWaitTicks * Counters.TicksToMs, "F1");
                AppendF(r.ThreadWaitTicks * Counters.TicksToMs, "F1");
                w.WriteLine(sb.ToString());
            }
        }

        private static void WriteCpuRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("cpu");
            for (int i = 0; w != null && i < LastCpu.Count; i++)
            {
                CpuRow r = LastCpu[i];
                RowStart(ts, uptime, intervalSec);
                sb.Append('\t').Append(r.Thread).Append('\t').Append(r.Area).Append('\t').Append(r.Segment).Append('\t').Append(Clean(r.Job)).Append('\t').Append(Clean(r.Stage));
                sb.Append('\t').Append(Clean(r.Detail)).Append('\t').Append(r.Samples);
                AppendF(r.Ns / 1000000.0, "F3");
                w.WriteLine(sb.ToString());
            }
        }

        private static string TopSegments(long[] seg, int n)
        {
            if (seg == null || seg.Length == 0)
            {
                return "";
            }
            StringBuilder b = new StringBuilder(160);
            bool[] used = new bool[seg.Length];
            for (int k = 0; k < n; k++)
            {
                int best = -1;
                for (int i = 0; i < seg.Length; i++)
                {
                    if (!used[i] && seg[i] > 0L && (best < 0 || seg[i] > seg[best]))
                    {
                        best = i;
                    }
                }
                if (best < 0)
                {
                    break;
                }
                used[best] = true;
                if (b.Length > 0)
                {
                    b.Append(';');
                }
                string nm = (best < PhaseProbe.SegNames.Length) ? PhaseProbe.SegNames[best] : "seg" + best;
                b.Append(nm).Append('=').Append((seg[best] * Counters.TicksToMs).ToString("F1", Inv));
            }
            return b.ToString();
        }

        private static void WriteSpike(SpikeRec s, double upNow)
        {
            StreamWriter w = W("spikes");
            if (w == null)
            {
                return;
            }
            sb.Length = 0;
            sb.Append(TicksTime(s.Ticks));
            AppendF(UptimeAt(s.Ticks, upNow), "F1");
            AppendF(s.FrameMs, "F1");
            AppendF(s.CpuMs, "F1");
            sb.Append('\t').Append(s.GcN);
            sb.Append('\t').Append(s.GcMs);
            AppendF(s.AllocBytes / 1024.0, "F0");
            sb.Append('\t').Append(s.Players);
            sb.Append('\t').Append(s.Zombies);
            sb.Append('\t').Append(s.Entities);
            sb.Append('\t').Append(s.FixedSteps);
            long[] pt = PhaseProbe.PhaseTotals(s.Seg);
            for (int i = 0; i <= headerPhaseCount; i++)
            {
                AppendF((i < pt.Length) ? pt[i] * Counters.TicksToMs : 0.0, "F1");
            }
            for (int i = 0; i < BehaviourProbe.FamilyCount; i++)
            {
                AppendF((i < s.Fam.Length) ? s.Fam[i] * Counters.TicksToMs : 0.0, "F1");
            }
            for (int i = 0; i < Counters.MainProbeCount; i++)
            {
                AppendF((i < s.Probe.Length) ? s.Probe[i] * Counters.TicksToMs : 0.0, "F2");
            }
            sb.Append('\t').Append(TopSegments(s.Seg, 5));
            w.WriteLine(sb.ToString());
        }

        private static void WriteEvent(EventRec e, double upNow)
        {
            StreamWriter w = W("events");
            if (w == null)
            {
                return;
            }
            sb.Length = 0;
            sb.Append(TicksTime(e.Ticks));
            AppendF(UptimeAt(e.Ticks, upNow), "F1");
            sb.Append('\t').Append(e.Name);
            AppendF(e.Ms, "F1");
            sb.Append('\t').Append(Clean(e.Detail));
            w.WriteLine(sb.ToString());
        }

        private static void WriteHeapPartRows(string ts, double uptime, HeapPartsRun r)
        {
            StreamWriter w = W("heapparts");
            if (w == null || r == null)
            {
                return;
            }
            lock (w)
            {
                string stopMs = (r.Stats.RefreshStopUs / 1000.0).ToString("F2", Inv);
                if (r.Rc != 0)
                {
                    w.WriteLine(ts + "\t" + uptime.ToString("F1", Inv) + "\t" + r.Run + "\t*error\t0\t0\t0\t0\t0\t0\t0\t" + r.WallMs.ToString("F1", Inv) + "\t" + stopMs + "\t" + Clean("rc=" + r.Rc + " " + r.Error) + "\t");
                    return;
                }
                for (int i = 0; i < r.Rows.Count; i++)
                {
                    HeapPartRow p = r.Rows[i];
                    sb.Length = 0;
                    sb.Append(ts).Append('\t').Append(uptime.ToString("F1", Inv)).Append('\t').Append(r.Run).Append('\t').Append(p.Part);
                    sb.Append('\t').Append(p.Roots).Append('\t').Append(p.InvalidRoots).Append('\t').Append(p.Objects).Append('\t').Append(p.Bytes);
                    sb.Append('\t').Append(p.Boundary).Append('\t').Append(p.Unknown).Append('\t').Append(p.Truncated);
                    sb.Append('\t').Append(p.Ms.ToString("F1", Inv)).Append('\t').Append(stopMs);
                    sb.Append('\t').Append(Clean(p.Detail)).Append('\t').Append(Clean(p.Top));
                    w.WriteLine(sb.ToString());
                }
                long sum = HeapParts.SumBytes(r);
                string pre = ts + "\t" + uptime.ToString("F1", Inv) + "\t" + r.Run + "\t";
                string walkDetail = string.Format(Inv, "visited={0} peak_stack={1} sections={2} map={3:F1}MB types={4} refreshed={5} gather={6:F0}ms",
                    r.Stats.Visited, r.Stats.PeakStack, r.Stats.Sections, r.Stats.VisitedMapBytes / 1048576.0, r.Stats.TypesTotal, r.Stats.Refreshed, r.GatherMs);
                if (r.Resolve != null)
                {
                    walkDetail += string.Format(Inv, " resolved={0} resolve_ms={1:F1} resolve_tries={2} resolved_total={3}",
                        r.Resolve.OpResolved, r.Resolve.OpUs / 1000.0, r.Resolve.OpAttempts, r.Resolve.ResolvedTotal);
                }
                w.WriteLine(pre + "*sum\t0\t0\t" + r.Stats.Visited + "\t" + sum + "\t0\t0\t0\t" + r.WallMs.ToString("F1", Inv) + "\t" + stopMs + "\t" + walkDetail + "\t");
                w.WriteLine(pre + "*used\t0\t0\t0\t" + r.UsedBytes + "\t0\t0\t0\t0\t" + stopMs + "\t\t");
                w.WriteLine(pre + "*other\t0\t0\t0\t" + (r.UsedBytes - sum) + "\t0\t0\t0\t0\t" + stopMs + "\t\t");
            }
        }

        private static void WriteHeapCensus(HeapCensusRecord c, double upNow)
        {
            StreamWriter w = W("heap");
            StreamWriter o = W("heapobj");
            if (w == null || o == null || c == null)
            {
                return;
            }
            string ts = TicksTime(c.Ticks);
            string up = UptimeAt(c.Ticks, upNow).ToString("F1", Inv);
            string pre = ts + "\t" + up + "\t" + c.Number + "\t";
            HeapCensusResult r = c.Result;
            lock (w)
            {
                for (int i = 0; i < r.Types.Count; i++)
                {
                    HeapTypeRow t = r.Types[i];
                    sb.Length = 0;
                    sb.Append(pre).Append(Clean(t.Assembly)).Append('\t').Append(Clean(t.Type)).Append('\t').Append(t.Count).Append('\t').Append(t.Bytes).Append('\t');
                    long[] p;
                    if (c.Previous != null && c.Previous.TryGetValue(HeapCensus.Key(t), out p))
                    {
                        sb.Append(t.Count - p[0]).Append('\t').Append(t.Bytes - p[1]);
                    }
                    else if (c.Previous != null)
                    {
                        sb.Append("new\tnew");
                    }
                    else
                    {
                        sb.Append('\t');
                    }
                    w.WriteLine(sb.ToString());
                }
            }
            lock (o)
            {
                HeapCensusStats s = r.Stats;
                o.WriteLine(pre + "stats\t0\t" + Clean(string.Format(Inv,
                    "gc_ms={0:F1} stop_ms={1:F1} types_ms={2:F1} walk_ms={3:F1} owners_ms={4:F1} names_ms={5:F1} heap={6} free={7} types={8}/{9} retries={10} nonobject_distinct={11} nonobject_overflow={12} type_overflow={13} gc_no={14}",
                    s.GcUs / 1000.0, s.StopUs / 1000.0, s.RefreshUs / 1000.0, s.EnumUs / 1000.0, s.OwnersUs / 1000.0, s.NamesUs / 1000.0, s.HeapBytes, s.FreeBytes,
                    s.TypesSeen, s.TypesTotal, s.Retries, s.UnknownDistinct, s.UnknownOverflow, s.TypeOverflow, s.GcNoAfter)
                    + (r.Resolve != null ? string.Format(Inv, " resolved={0} resolve_ms={1:F1} resolve_tries={2} resolved_total={3}",
                        r.Resolve.OpResolved, r.Resolve.OpUs / 1000.0, r.Resolve.OpAttempts, r.Resolve.ResolvedTotal) : ""))
                    + "\t" + s.Objects + "\t" + s.Bytes + "\t\t");
                for (int i = 0; i < r.Big.Count; i++)
                {
                    HeapBigRow b = r.Big[i];
                    o.WriteLine(pre + "big\t" + b.Rank + "\t" + Clean(b.Type) + "\t1\t" + b.Bytes + "\t" + b.Referrers + "\t" + Clean(b.Chain));
                }
                for (int i = 0; i < r.Kinds.Count; i++)
                {
                    HeapKindRow k = r.Kinds[i];
                    o.WriteLine(pre + "kind\t" + k.Kind + "\tkind" + k.Kind + "\t" + k.Count + "\t" + k.Bytes + "\t\t");
                }
                for (int i = 0; i < r.Unknown.Count; i++)
                {
                    HeapUnknownRow u = r.Unknown[i];
                    o.WriteLine(pre + "nonobject\t" + u.Kind + "\t0x" + u.Key.ToString("x", Inv) + "\t" + u.Count + "\t" + u.Bytes + "\t\t");
                }
            }
        }

        private static void WriteHeapHolders(HeapHoldersRecord h, double upNow)
        {
            StreamWriter o = W("heapobj");
            if (o == null || h == null)
            {
                return;
            }
            string pre = TicksTime(h.Ticks) + "\t" + UptimeAt(h.Ticks, upNow).ToString("F1", Inv) + "\t" + h.Number + "\t";
            HeapHoldersResult r = h.Result;
            lock (o)
            {
                o.WriteLine(pre + "holders_stats\t" + h.Depth + "\t" + Clean(HeapHolders.StatsLine(h)) + "\t" + h.Samples + "\t0\t\t");
                for (int i = 0; i < r.Totals.Count; i++)
                {
                    HeapHolderTotal t = r.Totals[i];
                    o.WriteLine(pre + "holders_total\t" + t.Target + "\t" + Clean(t.Type) + "\t" + t.Count + "\t" + t.Bytes + "\t" + t.Samples + "\tstep=" + t.Step);
                }
                for (int i = 0; i < r.Rows.Count; i++)
                {
                    HeapHolderRow row = r.Rows[i];
                    string type = row.Target >= 0 && row.Target < r.Totals.Count ? r.Totals[row.Target].Type : "?";
                    int cut = row.Path.LastIndexOf(" <- ", StringComparison.Ordinal);
                    string open = HeapHolders.Open(row.Kind, row.Level, h.Depth, cut >= 0 ? row.Path.Substring(cut + 4) : row.Path) ? " <- ..." : "";
                    o.WriteLine(pre + "holders\t" + row.Level + "\t" + Clean(type) + "\t" + ((long)Math.Round(row.Count)).ToString(Inv) + "\t" + row.Bytes + "\t" + row.Samples + "\t" + Clean(row.Path + open));
                }
            }
        }

        private static void WriteRssRows(string ts, double uptime)
        {
            StreamWriter w = W("rss");
            List<RssRow> rows = LastRss;
            if (w == null || rows == null)
            {
                return;
            }
            string up = uptime.ToString("F1", Inv);
            string sms = MemProbe.LastSmapsMs.ToString("F0", Inv);
            for (int i = 0; i < rows.Count; i++)
            {
                RssRow r = rows[i];
                sb.Length = 0;
                sb.Append(ts).Append('\t').Append(up).Append('\t').Append(sms);
                sb.Append('\t').Append(r.Category).Append('\t').Append(Clean(r.Name));
                sb.Append('\t').Append(r.RssKb).Append('\t').Append(r.AnonKb).Append('\t').Append(r.SwapKb).Append('\t').Append(r.Mappings);
                w.WriteLine(sb.ToString());
            }
        }

        private static void WriteThreadRows(string ts, double uptime, double intervalSec)
        {
            StreamWriter w = W("threads");
            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories("/proc/self/task");
            }
            catch
            {
                return;
            }

            string up = uptime.ToString("F1", Inv);
            string ivs = intervalSec.ToString("F2", Inv);
            Array.Clear(groupThreads, 0, groupThreads.Length);
            Array.Clear(groupCpuNs, 0, groupCpuNs.Length);
            Array.Clear(groupSwitches, 0, groupSwitches.Length);

            for (int i = 0; i < dirs.Length; i++)
            {
                string d = dirs[i];
                int tid;
                string leaf = Path.GetFileName(d);
                if (!int.TryParse(leaf, out tid))
                {
                    continue;
                }

                long jiffies;
                if (!ReadThreadCpu(d, out jiffies))
                {
                    continue;
                }

                string name;
                if (!commOf.TryGetValue(tid, out name) || jiffies < 5L || Rows % 30L == 0L)
                {
                    name = ReadComm(d);
                    commOf[tid] = name;
                }
                long runNs = 0L;
                long delayNs = 0L;
                long switches = 0L;
                ReadSched(d, tid, ref runNs, ref delayNs, ref switches);
                int group = WorkProbe.GroupOfThread(name);
                if (group >= 0)
                {
                    groupThreads[group]++;
                    groupCpuNs[group] += runNs;
                    groupSwitches[group] += switches;
                }
                CpuSampler.Attach(tid, CpuSampler.GroupOfThread(name, tid == MainTid));

                long prev;
                bool had = prevCpu.TryGetValue(tid, out prev);
                prevCpu[tid] = jiffies;
                if (!had)
                {
                    continue;
                }

                long delta = jiffies - prev;
                if (delta < 0L)
                {
                    delta = 0L;
                }
                double cpuMs = delta * 1000.0 / ClkTck;
                if (tid == MainTid)
                {
                    mainCpuMs = cpuMs;
                }
                if (cpuMs < 1.0)
                {
                    continue;
                }
                double pct = cpuMs / (intervalSec * 1000.0) * 100.0;

                sb.Length = 0;
                sb.Append(ts).Append('\t').Append(up).Append('\t').Append(ivs);
                sb.Append('\t').Append(tid).Append('\t').Append(name);
                sb.Append('\t').Append(cpuMs.ToString("F1", Inv));
                sb.Append('\t').Append(pct.ToString("F2", Inv));
                AppendF(runNs / 1000000.0, "F2");
                AppendF(delayNs / 1000000.0, "F2");
                sb.Append('\t').Append(switches);
                w.WriteLine(sb.ToString());
            }
        }

        private static void ReadSched(string dir, int tid, ref long runNs, ref long delayNs, ref long switches)
        {
            try
            {
                string[] f = File.ReadAllText(Path.Combine(dir, "schedstat")).Split(' ');
                long[] now = new long[3];
                for (int i = 0; i < 3; i++)
                {
                    now[i] = long.Parse(f[i], Inv);
                }
                long[] p;
                if (prevSched.TryGetValue(tid, out p) && now[0] >= p[0])
                {
                    runNs = now[0] - p[0];
                    delayNs = now[1] - p[1];
                    switches = now[2] - p[2];
                }
                prevSched[tid] = now;
            }
            catch
            {
            }
        }

        private static bool ReadThreadCpu(string dir, out long jiffies)
        {
            jiffies = 0L;
            try
            {
                string s = File.ReadAllText(Path.Combine(dir, "stat"));
                int close = s.LastIndexOf(')');
                if (close < 0 || close + 2 >= s.Length)
                {
                    return false;
                }
                string[] f = s.Substring(close + 2).Split(' ');
                if (f.Length < 13)
                {
                    return false;
                }
                long u, k;
                if (!long.TryParse(f[11], out u) || !long.TryParse(f[12], out k))
                {
                    return false;
                }
                jiffies = u + k;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadComm(string dir)
        {
            try
            {
                return File.ReadAllText(Path.Combine(dir, "comm")).Trim().Replace('\t', ' ');
            }
            catch
            {
                return "?";
            }
        }

        private static void WriteSummary(double intervalSec, WorldState st)
        {
            long frames = callBuf[(int)Pr.GmUpdate];
            double workMs = (frames > 0L) ? (Ms((int)Pr.GmUpdate) / frames) : 0.0;
            double fps = (intervalSec > 0.0) ? (frames / intervalSec) : 0.0;
            double budgetPct = (st.TargetFps > 0) ? (workMs * st.TargetFps / 10.0) : 0.0;

            Say(string.Format(Inv,
                "work={0:F2}ms/frame ({1:F1}% of budget) fps={2:F1} frames={3}/{4:F0}s ply={5} zom={6} ent={7} chk={8} cgo={9} pathq={10} sdchunks={11} savebl={12} genq={13} heap={14}MB rss={15}MB",
                workMs, budgetPct, fps, frames, intervalSec, st.Players, st.Zombies, st.Entities, st.Chunks,
                st.ChunkGameObjects, st.PathQueue, st.SaveDirChunks, st.SaveBacklog, st.GenQueue,
                st.HeapBytes / 1048576L, st.RssBytes / 1048576L));

            Say("main ms/frame: " + TopString(0, Counters.MainProbeCount, frames));
            Say("worker ms/s:   " + TopString(Counters.MainProbeCount, (int)Pr.MAX, intervalSec));
            SayFrame(intervalSec);
            Say(FramesLine());
            Say(PhasesLine(8));
            Say(GcLine());
            Say(EntitiesLine());
            Say(NetLine(6));
            Say(BuffsLine(6));
            Say(ScopesLine(10));
            Say(WorkLine());
            Say(PathsLine(5));
            Say(CpuLine());
            SayCull(intervalSec, st);
            Say(PoolProbe.SummaryLine(st.Pools));
            Say(PoolProbe.TopClassesLine(6));
            Say(NativeProbe.SummaryLine());
            Say(NativeProbe.TopLine());
            Say(NativeProbe.GrowthLine());
            Say(NativeProbe.BundleLine());
            Say(MemLine(st));
            Say(HeapParts.SummaryLine());
        }

        public static string MemLine(WorldState st)
        {
            ProcStatus ps = LastStatus;
            MallocState m = LastMalloc;
            return string.Format(Inv, "mem: heap={0}MB monoHeap={1}MB monoUsed={2}MB nativeRes={3}MB nativeAlloc={4}MB nativeUnused={5}MB rss={6}MB anon={7:F0}MB file={8:F0}MB swap={9:F0}MB threads={10} malloc arena={11:F0}MB mmap={12:F0}MB inuse={13:F0}MB free={14:F0}MB",
                st.HeapBytes / 1048576L, st.MonoHeapBytes / 1048576L, st.MonoUsedBytes / 1048576L,
                st.NativeReservedBytes / 1048576L, st.NativeAllocBytes / 1048576L, st.NativeUnusedBytes / 1048576L, st.RssBytes / 1048576L,
                ps.AnonKb / 1024.0, ps.FileKb / 1024.0, ps.SwapKb / 1024.0, ps.Threads,
                m.Ok ? m.ArenaBytes / 1048576.0 : -1.0, m.Ok ? m.MmapBytes / 1048576.0 : -1.0,
                m.Ok ? m.InUseBytes / 1048576.0 : -1.0, m.Ok ? m.FreeBytes / 1048576.0 : -1.0);
        }

        public static string FramesLine()
        {
            FrameStats f = LastFrames;
            return string.Format(Inv, "frames: n={0} p50={1:F0}ms p95={2:F0}ms p99={3:F0}ms max={4:F1}ms >=60:{5} >=100:{6} >=250:{7} >=1000:{8} spikes={9}(+{10} dropped) gcFrames={11} gcFrameMax={12:F1}ms",
                f.Frames, f.P50, f.P95, f.P99, f.MaxMs, f.Gt60, f.Gt100, f.Gt250, f.Gt1000, f.Spikes, f.SpikesDropped, f.GcFrames, f.GcMaxMs);
        }

        public static string GcLine()
        {
            GcInterval g = LastGc;
            if (!g.Ok)
            {
                return "gc: " + GcProbe.State;
            }
            double iv = (LastIntervalSec > 0.0) ? LastIntervalSec : 1.0;
            return string.Format(Inv, "gc: n={0} fullGcMs={1} alloc={2:F2}MB/s heap={3:F0}MB free={4:F0}MB unmapped={5:F0}MB sinceGc={6:F0}MB reclaimed={7:F0}MB markers={8}",
                g.Collections, g.GcMs, g.AllocBytes / 1048576.0 / iv, g.HeapBytes / 1048576.0, g.FreeBytes / 1048576.0,
                g.UnmappedBytes / 1048576.0, g.SinceGcBytes / 1048576.0, g.ReclaimedBytes / 1048576.0, g.Markers);
        }

        public static string PhasesLine(int top)
        {
            PhaseInterval ph = LastPhases;
            if (ph == null)
            {
                return "phases: " + PhaseProbe.State;
            }
            long frames = Math.Max(1L, LastFramesCount);
            int n = ph.Wall.Length;
            bool[] used = new bool[n];
            StringBuilder b = new StringBuilder(512);
            b.Append("phases ms/frame wall(cpu):");
            for (int k = 0; k < top; k++)
            {
                int best = -1;
                for (int i = 0; i < n; i++)
                {
                    if (!used[i] && ph.Wall[i] > 0L && (best < 0 || ph.Wall[i] > ph.Wall[best]))
                    {
                        best = i;
                    }
                }
                if (best < 0)
                {
                    break;
                }
                used[best] = true;
                b.Append("  ").Append(PhaseProbe.SegNames[best]).Append('=');
                b.Append((ph.Wall[best] * Counters.TicksToMs / frames).ToString("F2", Inv));
                b.Append('(').Append((ph.Cpu[best] / 1000000.0 / frames).ToString("F2", Inv)).Append(')');
            }
            b.Append("  fixedSteps/frame=").Append((ph.FixedSteps / (double)frames).ToString("F2", Inv));
            return b.ToString();
        }

        public static string EntitiesLine()
        {
            List<BehaviourRow> rows = LastBehaviours;
            long frames = Math.Max(1L, LastFramesCount);
            if (rows == null || rows.Count == 0)
            {
                return "entities: none";
            }
            long[] fam = BehaviourProbe.FamilyTotals(rows);
            StringBuilder b = new StringBuilder(512);
            b.Append("entities ms/frame:");
            for (int i = 0; i < fam.Length; i++)
            {
                if (fam[i] <= 0L)
                {
                    continue;
                }
                b.Append(' ').Append(BehaviourProbe.FamilyNames[i]).Append('=');
                b.Append((fam[i] * Counters.TicksToMs / frames).ToString("F2", Inv));
            }
            Dictionary<string, long> byClass = new Dictionary<string, long>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Group != "entity")
                {
                    continue;
                }
                long v;
                byClass.TryGetValue(rows[i].Key, out v);
                byClass[rows[i].Key] = v + rows[i].Ticks;
            }
            List<KeyValuePair<string, long>> cls = new List<KeyValuePair<string, long>>(byClass);
            cls.Sort((x, y) => y.Value.CompareTo(x.Value));
            b.Append(" | by class:");
            for (int i = 0; i < cls.Count && i < 6; i++)
            {
                b.Append(' ').Append(cls[i].Key).Append('=').Append((cls[i].Value * Counters.TicksToMs / frames).ToString("F2", Inv));
            }
            List<BehaviourRow> scripts = new List<BehaviourRow>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Group == "script")
                {
                    scripts.Add(rows[i]);
                }
            }
            if (scripts.Count > 0)
            {
                scripts.Sort((x, y) => y.Ticks.CompareTo(x.Ticks));
                b.Append(" | scripts:");
                for (int i = 0; i < scripts.Count && i < 6; i++)
                {
                    b.Append(' ').Append(scripts[i].Key).Append('.').Append(scripts[i].Message).Append('=');
                    b.Append((scripts[i].Ticks * Counters.TicksToMs / frames).ToString("F2", Inv));
                }
            }
            return b.ToString();
        }

        public static string NetLine(int top)
        {
            List<NetRow> rows = LastNet;
            if (rows == null || rows.Count == 0)
            {
                return "net: none";
            }
            double iv = (LastIntervalSec > 0.0) ? LastIntervalSec : 1.0;
            StringBuilder b = new StringBuilder(512);
            b.Append("net ms/s:");
            string[] dirs = { "process", "recv_parse", "send_serialize" };
            for (int d = 0; d < dirs.Length; d++)
            {
                List<NetRow> sel = new List<NetRow>();
                long totT = 0L;
                long totB = 0L;
                for (int i = 0; i < rows.Count; i++)
                {
                    if (rows[i].Dir == dirs[d])
                    {
                        sel.Add(rows[i]);
                        totT += rows[i].Ticks;
                        totB += rows[i].Bytes;
                    }
                }
                sel.Sort((x, y) => y.Ticks.CompareTo(x.Ticks));
                b.Append(" | ").Append(dirs[d]).Append(" total=").Append((totT * Counters.TicksToMs / iv).ToString("F1", Inv));
                if (totB > 0L)
                {
                    b.Append(" ").Append((totB / 1024.0 / iv).ToString("F0", Inv)).Append("KB/s");
                }
                for (int i = 0; i < sel.Count && i < top; i++)
                {
                    b.Append(' ').Append(sel[i].Type).Append('=').Append((sel[i].Ticks * Counters.TicksToMs / iv).ToString("F2", Inv));
                }
            }
            return b.ToString();
        }

        public static string BuffsLine(int top)
        {
            List<BuffRow> rows = LastBuffs;
            if (rows == null || rows.Count == 0)
            {
                return "buffs: none";
            }
            long frames = Math.Max(1L, LastFramesCount);
            StringBuilder b = new StringBuilder(512);
            b.Append("buffs ms/frame:");
            int shown = 0;
            for (int i = 0; i < rows.Count && shown < top; i++)
            {
                if (rows[i].Kind != "buff")
                {
                    continue;
                }
                b.Append(' ').Append(rows[i].Name).Append('/').Append(rows[i].Event).Append('=');
                b.Append((rows[i].Ticks * Counters.TicksToMs / frames).ToString("F3", Inv));
                shown++;
            }
            List<BuffRow> ev = new List<BuffRow>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Kind == "event")
                {
                    ev.Add(rows[i]);
                }
            }
            ev.Sort((x, y) => y.Ticks.CompareTo(x.Ticks));
            b.Append(" | events:");
            for (int i = 0; i < ev.Count && i < top; i++)
            {
                b.Append(' ').Append(ev[i].Event).Append('=').Append((ev[i].Ticks * Counters.TicksToMs / frames).ToString("F3", Inv));
            }
            return b.ToString();
        }

        public static string ScopesLine(int top)
        {
            if (LastScopes.Count == 0)
            {
                return "scopes: none";
            }
            double frames = Math.Max(1L, LastFramesCount);
            List<ScopeRow> rows = new List<ScopeRow>(LastScopes);
            rows.Sort((x, y) => y.SelfTicks.CompareTo(x.SelfTicks));
            StringBuilder b = new StringBuilder(512);
            b.Append("scopes self ms/frame:");
            for (int i = 0; i < rows.Count && i < top; i++)
            {
                b.Append(' ').Append(rows[i].Root).Append('/').Append(rows[i].Entity).Append('/').Append(rows[i].Site).Append('=');
                b.Append((rows[i].SelfTicks * Counters.TicksToMs / frames).ToString("F2", Inv));
            }
            rows.RemoveAll(r => r.Root != "coroutine");
            b.Append(" | coroutines:");
            for (int i = 0; i < rows.Count && i < 4; i++)
            {
                b.Append(' ').Append(rows[i].Site).Append('=').Append((rows[i].Ticks * Counters.TicksToMs / frames).ToString("F2", Inv));
                b.Append("(cpu ").Append((Math.Max(0L, rows[i].CpuNs) / 1000000.0 / frames).ToString("F2", Inv)).Append(')');
            }
            return b.ToString();
        }

        public static string WorkLine()
        {
            StringBuilder b = new StringBuilder(512);
            b.Append("worker threads % of a core:");
            for (int i = 0; i < LastWork.Count; i++)
            {
                WorkRow r = LastWork[i];
                if (r.Site == "(thread)")
                {
                    b.Append(" | ").Append(r.Group).Append('=').Append(CorePct(r.CpuNs / 1000000.0).ToString("F1", Inv)).Append(" x").Append(r.N);
                }
                else if (r.SelfCpuNs > 0L)
                {
                    b.Append(' ').Append(r.Site).Append('=').Append(CorePct(r.SelfCpuNs / 1000000.0).ToString("F1", Inv));
                }
            }
            return b.ToString();
        }

        public static string PathsLine(int top)
        {
            StringBuilder b = new StringBuilder(256);
            b.Append("paths:");
            for (int i = 0; i < LastPaths.Count && i < top; i++)
            {
                PathRow r = LastPaths[i];
                b.Append(' ').Append(r.Task).Append('/').Append(r.Entity).Append('=').Append(CorePct(r.CpuNs / 1000000.0).ToString("F1", Inv)).Append('%');
                b.Append("(done ").Append(r.Done).Append(" partial ").Append(r.Partial).Append(" error ").Append(r.Error).Append(')');
            }
            return b.Append((LastPaths.Count == 0) ? " none" : "").ToString();
        }

        public static string CpuLine()
        {
            if (LastCpu.Count == 0)
            {
                return "cpu samples: " + CpuSampler.State;
            }
            Dictionary<string, long> sum = new Dictionary<string, long>();
            for (int i = 0; i < LastCpu.Count; i++)
            {
                string k = LastCpu[i].Thread + " " + LastCpu[i].Area;
                long v;
                sum.TryGetValue(k, out v);
                sum[k] = v + LastCpu[i].Ns;
            }
            List<KeyValuePair<string, long>> l = new List<KeyValuePair<string, long>>(sum);
            l.Sort((x, y) => y.Value.CompareTo(x.Value));
            StringBuilder b = new StringBuilder(512);
            b.Append("cpu samples % of a core:");
            for (int i = 0; i < l.Count && i < 14; i++)
            {
                b.Append(" | ").Append(l[i].Key).Append('=').Append(CorePct(l[i].Value / 1000000.0).ToString("F1", Inv));
            }
            return b.ToString();
        }

        public static List<string> ScopeLines(int top, bool coroutines)
        {
            List<string> o = new List<string>();
            List<ScopeRow> rows = new List<ScopeRow>();
            double frames = Math.Max(1L, LastFramesCount);
            for (int i = 0; i < LastScopes.Count; i++)
            {
                if (!coroutines || LastScopes[i].Root == "coroutine")
                {
                    rows.Add(LastScopes[i]);
                }
            }
            rows.Sort((x, y) => y.SelfTicks.CompareTo(x.SelfTicks));
            for (int i = 0; i < rows.Count && i < top; i++)
            {
                ScopeRow r = rows[i];
                o.Add(string.Format(Inv, "  {0,-9} {1,-12} {2,-52} self={3,7:F3} incl={4,7:F3} ms/frame n={5,7:F1}/frame{6}",
                    r.Root, r.Entity, r.Site, r.SelfTicks * Counters.TicksToMs / frames, r.Ticks * Counters.TicksToMs / frames, r.N / frames,
                    (r.CpuNs >= 0L) ? string.Format(Inv, " cpu={0:F3}", r.CpuNs / 1000000.0 / frames) : ""));
            }
            return o;
        }

        private static double CorePct(double ms)
        {
            return (LastIntervalSec > 0.0) ? ms / LastIntervalSec / 10.0 : 0.0;
        }

        public static List<string> WorkLines()
        {
            List<string> o = new List<string>();
            for (int i = 0; i < LastWork.Count; i++)
            {
                WorkRow r = LastWork[i];
                o.Add(string.Format(Inv, "  {0,-11} {1,-48} {2,7:F2}% of a core n={3} items={4}", r.Group, r.Site,
                    CorePct(((r.SelfCpuNs == -1L) ? r.CpuNs : r.SelfCpuNs) / 1000000.0), r.N, r.Items));
            }
            return o;
        }

        public static List<string> PathLines()
        {
            List<string> o = new List<string>();
            for (int i = 0; i < LastPaths.Count; i++)
            {
                PathRow r = LastPaths[i];
                double d = Math.Max(1L, r.Done);
                o.Add(string.Format(Inv, "  {0,-32} {1,-12} {2,6:F2}% of a core req={3} replaced={4} done={5} ok={6} partial={7} error={8} | avg {9:F1}ms {10:F0} nodes {11:F0}m, max {12:F0}ms, wait game {13:F0}ms thread {14:F0}ms",
                    r.Task, r.Entity, CorePct(r.CpuNs / 1000000.0), r.Requests, r.Replaced, r.Done, r.Complete, r.Partial, r.Error,
                    r.CpuNs / 1000000.0 / d, r.Nodes / d, r.LengthDm / 10.0 / d, r.MaxWallTicks * Counters.TicksToMs,
                    r.GameWaitTicks * Counters.TicksToMs / Math.Max(1L, r.Started), r.ThreadWaitTicks * Counters.TicksToMs / d));
            }
            return o;
        }

        public static List<string> CpuLines(int top)
        {
            List<string> o = new List<string>();
            CpuSamplerStats s = CpuSampler.LastStats;
            o.Add(string.Format(Inv, "signals={0} dropped={1} processed={2} guessed={3} broken={4} overflow={5} threads={6} signal={7} handler={8:F2}ms drain={9:F2}ms",
                s.Signals, s.Dropped, s.Processed, s.Guessed, s.Broken, s.Overflow, s.Threads, s.Signo, s.HandlerNs / 1000000.0, s.DrainNs / 1000000.0));
            for (int i = 0; i < LastCpu.Count && i < top; i++)
            {
                CpuRow r = LastCpu[i];
                o.Add(string.Format(Inv, "  {0,-10} {1,6:F2}% {2,-17} | {3} | {4} | {5} | {6}", r.Thread, CorePct(r.Ns / 1000000.0), r.Area, r.Segment, r.Job, r.Stage, r.Detail));
            }
            return o;
        }

        private static void SayFrame(double intervalSec)
        {
            long wn = callBuf[(int)Pr.FrameWall];
            long on = callBuf[(int)Pr.UpdateOuter];
            long gn = callBuf[(int)Pr.GmUpdate];
            if (wn <= 0L || on <= 0L || gn <= 0L)
            {
                return;
            }

            double wall = Ms((int)Pr.FrameWall) / wn;
            double outer = Ms((int)Pr.UpdateOuter) / on;
            double gm = Ms((int)Pr.GmUpdate) / gn;
            double late = (callBuf[(int)Pr.LateUpdate] > 0L) ? (Ms((int)Pr.LateUpdate) / callBuf[(int)Pr.LateUpdate]) : 0.0;
            double mbm = (callBuf[(int)Pr.MultiBlockMain] > 0L) ? (Ms((int)Pr.MultiBlockMain) / callBuf[(int)Pr.MultiBlockMain]) : 0.0;
            double postfix = outer - gm;
            double offUpdate = wall - outer - late;
            double cpuPerFrame = (on > 0L) ? (mainCpuMs / on) : 0.0;
            double idle = wall - cpuPerFrame;

            Say(string.Format(Inv,
                "frame: wall={0:F2}ms mainCpu={1:F2}ms idle={2:F2}ms | gmUpdate={3:F2} modPostfix={4:F2} lateUpdate={5:F2} offUpdate={6:F2} | mbMainThread={7:F3}ms x{8:F1}/frame",
                wall, cpuPerFrame, idle, gm, postfix, late, offUpdate,
                mbm, (double)callBuf[(int)Pr.MultiBlockMain] / gn));
        }

        private static void SayCull(double intervalSec, WorldState st)
        {
            long n = callBuf[(int)Pr.CullExpired];
            if (n <= 0L)
            {
                return;
            }
            double total = Ms((int)Pr.CullExpired);
            double wait = Ms((int)Pr.CullLockWait);
            double prot = Ms((int)Pr.UpdateProtection);
            double gts = Ms((int)Pr.GroupTimestamps);
            double rem = Ms((int)Pr.RemoveChunks);
            double scan = total - wait - prot - gts - rem;
            double keys = extraBuf[(int)Ex.CullKeys] / (double)n;
            double nsPerKey = (keys > 0.0) ? (scan / n) * 1e6 / keys : 0.0;

            Say(string.Format(Inv,
                "cull: {0:F2}ms/call x{1:F2}/s = {2:F0}ms/s | wait={3:F2} prot={4:F2} gts={5:F2} rem={6:F2} scan={7:F2} ({8:F0}ns/key over {9:F0} keys)",
                total / n, n / intervalSec, total / intervalSec,
                wait / n, prot / n, gts / n, rem / n, scan / n, nsPerKey, keys));

            Say(string.Format(Inv,
                "cull ctx: protDirty={0}/{1} gtsDirty={2}/{1} resetReq={3:F0} protLevels={4:F0} groups={5} groupedChunks={6} lockHeld={7:F1}% victims: isInSave={8:F1}/s getSync={9:F1}/s",
                extraBuf[(int)Ex.CullProtDirty], n, extraBuf[(int)Ex.CullGroupDirty],
                extraBuf[(int)Ex.CullResetReq] / (double)n, extraBuf[(int)Ex.CullProtLevels] / (double)n,
                st.Groups, st.GroupedChunks, 100.0 * total / (intervalSec * 1000.0),
                callBuf[(int)Pr.IsChunkInSave] / intervalSec, callBuf[(int)Pr.GetChunkSyncRfm] / intervalSec));
        }

        private static string TopString(int from, int to, double divisor)
        {
            int n = to - from;
            int[] idx = new int[n];
            for (int i = 0; i < n; i++)
            {
                idx[i] = from + i;
            }
            for (int i = 0; i < n - 1; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    if (tickBuf[idx[j]] > tickBuf[idx[i]])
                    {
                        int t = idx[i];
                        idx[i] = idx[j];
                        idx[j] = t;
                    }
                }
            }

            StringBuilder o = new StringBuilder(256);
            double div = (divisor > 0.0) ? divisor : 1.0;
            int shown = 0;
            for (int i = 0; i < n && shown < 8; i++)
            {
                int k = idx[i];
                if (tickBuf[k] <= 0L)
                {
                    break;
                }
                if (shown > 0)
                {
                    o.Append("  ");
                }
                o.Append(Counters.Names[k]).Append('=');
                o.Append((Ms(k) / div).ToString("F3", Inv)).Append("ms");
                o.Append('/').Append((callBuf[k] / div).ToString("F1", Inv)).Append('n');
                if (allocBuf[k] > 0L)
                {
                    o.Append('/').Append((allocBuf[k] / 1024.0 / div).ToString("F0", Inv)).Append("KB");
                }
                shown++;
            }
            if (shown == 0)
            {
                o.Append("(idle)");
            }
            return o.ToString();
        }

        public static string Status()
        {
            StringBuilder o = new StringBuilder(256);
            o.Append("enabled=").Append(Counters.On);
            o.Append(" sampler=").Append(Running);
            o.Append(" interval=").Append(IntervalSec).Append("s");
            o.Append(" summaryEvery=").Append(SummaryEvery);
            o.Append(" rows=").Append(Rows);
            o.Append(" patched=").Append(PatchTable.Applied.Count);
            o.Append(" failed=").Append(PatchTable.Failed.Count);
            o.Append(" | phases=").Append(PhaseProbe.State).Append(PhaseProbe.Enabled ? "" : " (paused)");
            o.Append(" frameClock=").Append(FrameClock.Faulted ? "FAULTED(" + FrameClock.FaultReason + ")" : (FrameClock.DrivenByPhases ? "playerloop" : "gamemanager"));
            o.Append(" spike>=").Append(SpikeRecorder.ThresholdMs).Append("ms");
            o.Append(" | gc=").Append(GcProbe.State);
            o.Append(" | entity=").Append(BehaviourProbe.EntityPatched).Append(BehaviourProbe.Enabled ? "" : " (off)");
            o.Append(" scripts=").Append(BehaviourProbe.ScriptsState);
            o.Append(" | net=").Append(NetProbe.Enabled ? "on" : "off").Append(' ').Append(NetProbe.Applied.Count).Append('/').Append(NetProbe.Applied.Count + NetProbe.Failed.Count);
            o.Append(" buffs=").Append(BuffProbe.Enabled ? "on" : "off").Append(' ').Append(BuffProbe.Applied.Count).Append('/').Append(BuffProbe.Applied.Count + BuffProbe.Failed.Count);
            o.Append(" events=").Append(EventLog.Applied.Count).Append('/').Append(EventLog.Applied.Count + EventLog.Failed.Count);
            o.Append(" | heap=").Append(HeapNative.Available ? "ok" : HeapNative.State);
            o.Append(" parts every=").Append(HeapParts.EverySec).Append("s ").Append(HeapParts.State);
            return o.ToString();
        }
    }
}
