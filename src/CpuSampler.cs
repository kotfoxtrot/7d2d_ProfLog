using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace ProfLog
{
    public sealed class CpuRow
    {
        public string Thread;
        public string Segment;
        public string Job;
        public string Stage;
        public string Detail;
        public string Area;
        public long Samples;
        public long Ns;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CpuSamplerStats
    {
        public long Signals;
        public long Dropped;
        public long Processed;
        public long Unwound;
        public long Guessed;
        public long Broken;
        public long Overflow;
        public long Threads;
        public long Signo;
        public long HandlerNs;
        public long DrainNs;
    }

    public static class CpuSampler
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void RowCb(int group, int segment, int job, int stage, int detail, int leaf, long samples, long ns);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void StackCb(int group, int segment, long ns, IntPtr frames, int n);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private delegate int FnFind(string name, out ulong lo0, out ulong lo, out ulong hi, byte[] id, int idlen);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnModuleAdd(ulong lo, ulong hi, int id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnSymbols(ulong mbase, ulong lo, ulong hi, int nf, IntPtr start, IntPtr size, IntPtr flags, int nc, IntPtr pc, IntPtr info);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr FnCell();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnStart();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnAttach(int tid, int group, int periodUs);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnStop();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnSnapshot(RowCb cb, out CpuSamplerStats st);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnRaw(int keep);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnRawRead(StackCb cb);

        private const string SymbolFile = "unityplayer.sym.gz";
        private const string EngineModule = "UnityPlayer.so";
        private const string Magic = "PLSYM002";
        private const byte FlagJobExec = 1;
        private const byte FlagWrap = 2;
        private const byte FlagDetail = 4;
        private const byte FlagRoot = 8;
        private const byte FlagWake = 16;

        private static readonly string[] Wraps =
        {
            "physx::Cm::Task::run", "MultithreadedTaskDispatcher::submitTask", "PhysicsScene::Simulate", "physx::Cm::FanoutTask::removeReference"
        };

        public static readonly string[] Groups = { "main", "Job.Worker" };

        public static volatile bool Wanted = true;
        public static volatile int PeriodUs = 8000;
        public static volatile int RawWanted;
        public static bool Running;
        public static string State = "not initialised";
        public static string BuildId = "";
        public static CpuSamplerStats LastStats;

        private static FnModuleAdd moduleAdd;
        private static FnStart start;
        private static FnAttach attach;
        private static FnStop stop;
        private static FnSnapshot snapshot;
        private static FnRaw raw;
        private static FnRawRead rawRead;
        private static IntPtr cell;
        private static bool ready;
        private static int functions;
        private static byte[] blob;
        private static int[] nameAt;
        private static string[] nameCache;
        private static readonly List<string> modules = new List<string>();
        private static readonly RowCb rowCb = OnRow;
        private static readonly StackCb stackCb = OnStack;
        private static Dictionary<string, CpuRow> collect;
        private static List<string> stacks;

        public static void Init(string modDir)
        {
            try
            {
                IntPtr h = Native.Open(HeapNative.LibraryPath);
                if (h == IntPtr.Zero)
                {
                    State = "library not loaded";
                    return;
                }
                FnFind find = Bind<FnFind>(h, "pc_module_find");
                FnSymbols symbols = Bind<FnSymbols>(h, "pc_symbols");
                FnCell cellOf = Bind<FnCell>(h, "pc_segment_cell");
                moduleAdd = Bind<FnModuleAdd>(h, "pc_module_add");
                start = Bind<FnStart>(h, "pc_start");
                attach = Bind<FnAttach>(h, "pc_attach");
                stop = Bind<FnStop>(h, "pc_stop");
                snapshot = Bind<FnSnapshot>(h, "pc_snapshot");
                raw = Bind<FnRaw>(h, "pc_raw");
                rawRead = Bind<FnRawRead>(h, "pc_raw_read");
                if (find == null || symbols == null || cellOf == null || moduleAdd == null || start == null || attach == null
                    || stop == null || snapshot == null || raw == null || rawRead == null)
                {
                    State = "library symbols missing";
                    return;
                }
                byte[] id = new byte[65];
                ulong mbase;
                ulong lo;
                ulong hi;
                if (find(EngineModule, out mbase, out lo, out hi, id, id.Length) != 0)
                {
                    State = EngineModule + " not found in the process";
                    return;
                }
                BuildId = Encoding.ASCII.GetString(id).TrimEnd('\0');
                string path = Path.Combine(modDir ?? ".", SymbolFile);
                if (!File.Exists(path))
                {
                    State = "symbol file not found: " + path;
                    return;
                }
                string why = Load(path, mbase, lo, hi, symbols);
                if (why != null)
                {
                    State = why;
                    return;
                }
                ScanModules();
                cell = cellOf();
                ready = true;
                State = "ready, functions=" + functions;
            }
            catch (Exception ex)
            {
                State = "failed: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        public const int TopRows = 80;

        private static T Bind<T>(IntPtr h, string name) where T : class
        {
            IntPtr p = Native.SymOf(h, name);
            return (p == IntPtr.Zero) ? null : Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        private static byte[] ReadAll(string path)
        {
            using (FileStream f = File.OpenRead(path))
            using (GZipStream g = new GZipStream(f, CompressionMode.Decompress))
            using (MemoryStream m = new MemoryStream())
            {
                g.CopyTo(m);
                return m.ToArray();
            }
        }

        private static string Load(string path, ulong mbase, ulong lo, ulong hi, FnSymbols symbols)
        {
            byte[] d = ReadAll(path);
            if (d.Length < 84 || Encoding.ASCII.GetString(d, 0, 8) != Magic)
            {
                return "bad symbol file";
            }
            string id = Encoding.ASCII.GetString(d, 8, 64).TrimEnd('\0');
            if (id != BuildId)
            {
                return "symbols are for build " + id + ", the engine is " + BuildId;
            }
            int nf = BitConverter.ToInt32(d, 72);
            int nb = BitConverter.ToInt32(d, 76);
            int nc = BitConverter.ToInt32(d, 80);
            int at = 84;
            if (d.Length != at + nf * 12 + nb + nc * 8)
            {
                return "truncated symbol file";
            }
            int aStart = at;
            int aSize = aStart + nf * 4;
            int aName = aSize + nf * 4;
            int aBlob = aName + nf * 4;
            int aPc = aBlob + nb;
            int aInfo = aPc + nc * 4;
            nameAt = new int[nf];
            Buffer.BlockCopy(d, aName, nameAt, 0, nf * 4);
            blob = new byte[nb];
            Buffer.BlockCopy(d, aBlob, blob, 0, nb);
            nameCache = new string[nf];
            functions = nf;

            byte[] flags = new byte[nf];
            for (int i = 0; i < nf; i++)
            {
                flags[i] = FlagsOf(i);
            }
            IntPtr pStart = Copy(d, aStart, nf * 4);
            IntPtr pSize = Copy(d, aSize, nf * 4);
            IntPtr pPc = Copy(d, aPc, nc * 4);
            IntPtr pInfo = Copy(d, aInfo, nc * 4);
            IntPtr pFlags = Copy(flags, 0, nf);
            int rc = symbols(mbase, lo, hi, nf, pStart, pSize, pFlags, nc, pPc, pInfo);
            return (rc == 0) ? null : "pc_symbols rc=" + rc;
        }

        private static IntPtr Copy(byte[] src, int at, int len)
        {
            IntPtr p = Marshal.AllocHGlobal(len);
            Marshal.Copy(src, at, p, len);
            return p;
        }

        private static bool NameStarts(int f, string prefix)
        {
            int at = nameAt[f];
            for (int i = 0; i < prefix.Length; i++)
            {
                if (blob[at + i] != (byte)prefix[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static byte FlagsOf(int f)
        {
            if (NameStarts(f, "ujob_execute_job"))
            {
                return FlagJobExec;
            }
            if (NameStarts(f, "PhysicsManager::Simulate"))
            {
                return FlagRoot;
            }
            if (NameStarts(f, "UnityClassic::Baselib_SystemFutex_Notify"))
            {
                return FlagWake;
            }
            for (int i = 0; i < Wraps.Length; i++)
            {
                if (NameStarts(f, Wraps[i]) && NameOf(f) == Wraps[i])
                {
                    return FlagWrap;
                }
            }
            if (NameStarts(f, "physx::Gu::pcmContact") || NameStarts(f, "physx::Gu::contact") || NameStarts(f, "physx::Gu::legacyContact"))
            {
                return FlagDetail;
            }
            return 0;
        }

        private static string AreaOf(string segment, string job, string stage)
        {
            string s = (job == "-") ? stage : job;
            if (job == "MultithreadedTaskDispatcher::submitTask" || s.StartsWith("physx::", StringComparison.Ordinal)
                || (job == "-" && segment == "FixedUpdate.PhysicsFixedUpdate"))
            {
                if (stage.IndexOf("SyncTransforms", StringComparison.Ordinal) >= 0 || stage.StartsWith("Rigidbody::", StringComparison.Ordinal)
                    || stage.IndexOf("Kinematic", StringComparison.Ordinal) >= 0)
                {
                    return "physx transforms";
                }
                if (stage.IndexOf("CCD", StringComparison.Ordinal) >= 0 || stage.IndexOf("ccd", StringComparison.Ordinal) >= 0)
                {
                    return "physx ccd";
                }
                if (stage.IndexOf("arrowPhase", StringComparison.Ordinal) >= 0 || stage.IndexOf("PxsCM", StringComparison.Ordinal) >= 0
                    || stage.IndexOf("ontact", StringComparison.Ordinal) >= 0)
                {
                    return "physx contacts";
                }
                if (stage.IndexOf("roadPhase", StringComparison.Ordinal) >= 0 || stage.IndexOf("physx::Bp::", StringComparison.Ordinal) >= 0
                    || stage.IndexOf("Overlap", StringComparison.Ordinal) >= 0 || stage.IndexOf("ounds", StringComparison.Ordinal) >= 0)
                {
                    return "physx broadphase";
                }
                if (stage.IndexOf("physx::Dy::", StringComparison.Ordinal) >= 0 || stage.IndexOf("olver", StringComparison.Ordinal) >= 0
                    || stage.IndexOf("sland", StringComparison.Ordinal) >= 0 || stage.IndexOf("Dynamics", StringComparison.Ordinal) >= 0)
                {
                    return "physx solver";
                }
                if (stage.IndexOf("Queries", StringComparison.Ordinal) >= 0 || stage.IndexOf("Pruner", StringComparison.Ordinal) >= 0)
                {
                    return "physx query tree";
                }
                return "physx other";
            }
            if (job == "-")
            {
                return (segment == "-") ? "job queue" : "engine";
            }
            if (s.IndexOf("Animat", StringComparison.Ordinal) >= 0 || s.IndexOf("Playable", StringComparison.Ordinal) >= 0)
            {
                return "animation";
            }
            if (s.IndexOf("Particle", StringComparison.Ordinal) >= 0)
            {
                return "particles";
            }
            if (s.IndexOf("Skin", StringComparison.Ordinal) >= 0 || s.IndexOf("BlendShape", StringComparison.Ordinal) >= 0)
            {
                return "skinning";
            }
            if (s.IndexOf("ManagedJob", StringComparison.Ordinal) >= 0 || s.IndexOf("ToManaged", StringComparison.Ordinal) >= 0 || s[0] == '[')
            {
                return "c# jobs";
            }
            if (s.IndexOf("Futex", StringComparison.Ordinal) >= 0 || s.StartsWith("ujob_", StringComparison.Ordinal) || s.StartsWith("lane_", StringComparison.Ordinal))
            {
                return "job queue";
            }
            return "other jobs";
        }

        private static string NameOf(int f)
        {
            if (f >= 0 && f < functions)
            {
                string s = nameCache[f];
                if (s == null)
                {
                    int a = nameAt[f];
                    int e = a;
                    while (e < blob.Length && blob[e] != 0)
                    {
                        e++;
                    }
                    s = Encoding.ASCII.GetString(blob, a, e - a);
                    nameCache[f] = s;
                }
                return s;
            }
            if (f <= -2 && -2 - f < modules.Count)
            {
                return "[" + modules[-2 - f] + "]";
            }
            return "[jit]";
        }

        private static void ScanModules()
        {
            string[] lines = File.ReadAllLines("/proc/self/maps");
            for (int i = 0; i < lines.Length; i++)
            {
                string l = lines[i];
                int slash = l.IndexOf('/');
                if (slash < 0 || l.IndexOf(" r-xp ", StringComparison.Ordinal) < 0)
                {
                    continue;
                }
                string name = Path.GetFileName(l.Substring(slash));
                if (name == EngineModule)
                {
                    continue;
                }
                int dash = l.IndexOf('-');
                int space = l.IndexOf(' ');
                ulong lo;
                ulong hi;
                if (!ulong.TryParse(l.Substring(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out lo)
                    || !ulong.TryParse(l.Substring(dash + 1, space - dash - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hi))
                {
                    continue;
                }
                int id = modules.IndexOf(name);
                if (id < 0)
                {
                    id = modules.Count;
                    modules.Add(name);
                }
                moduleAdd(lo, hi, id);
            }
        }

        public static unsafe void SetSegment(int id)
        {
            int* p = (int*)cell;
            if (p != null)
            {
                *p = id;
            }
        }

        public static int GroupOfThread(string comm, bool main)
        {
            if (main)
            {
                return 0;
            }
            return comm.StartsWith("Job.Worker", StringComparison.Ordinal) ? 1 : -1;
        }

        public static void Attach(int tid, int group)
        {
            if (Running && group >= 0)
            {
                int rc = attach(tid, group, PeriodUs);
                if (rc < 0)
                {
                    State = "attach tid " + tid + " rc=" + rc;
                }
            }
        }

        public static void Control()
        {
            if (!ready)
            {
                return;
            }
            if (Wanted && !Running)
            {
                int rc = start();
                Running = rc == 0;
                State = Running ? "running, functions=" + functions : "start failed rc=" + rc;
            }
            else if (!Wanted && Running)
            {
                Running = false;
                stop();
                State = "stopped";
            }
            int keep = RawWanted;
            if (keep > 0)
            {
                RawWanted = 0;
                raw(keep);
            }
        }

        public static void Shutdown()
        {
            if (Running)
            {
                Running = false;
                stop();
                State = "stopped";
            }
        }

        public static List<CpuRow> Snapshot()
        {
            List<CpuRow> rows = new List<CpuRow>();
            if (!ready || !Running)
            {
                LastStats = default(CpuSamplerStats);
                return rows;
            }
            collect = new Dictionary<string, CpuRow>(512);
            snapshot(rowCb, out LastStats);
            rows.AddRange(collect.Values);
            collect = null;
            rows.Sort((a, b) => b.Ns.CompareTo(a.Ns));
            if (rows.Count <= TopRows)
            {
                return rows;
            }
            Dictionary<string, CpuRow> rest = new Dictionary<string, CpuRow>(16);
            for (int i = TopRows; i < rows.Count; i++)
            {
                CpuRow r = rows[i];
                CpuRow o;
                if (!rest.TryGetValue(r.Thread + r.Area, out o))
                {
                    o = new CpuRow { Thread = r.Thread, Area = r.Area, Segment = "-", Job = "-", Stage = "(rest)", Detail = "-" };
                    rest[r.Thread + r.Area] = o;
                }
                o.Samples += r.Samples;
                o.Ns += r.Ns;
            }
            rows.RemoveRange(TopRows, rows.Count - TopRows);
            rows.AddRange(rest.Values);
            return rows;
        }

        private static string Opt(int f)
        {
            return (f == -1) ? "-" : NameOf(f);
        }

        private static void OnRow(int group, int segment, int job, int stage, int detail, int leaf, long samples, long ns)
        {
            string seg = (segment >= 0 && segment < PhaseProbe.SegNames.Length) ? PhaseProbe.SegNames[segment] : "-";
            string key = group + "|" + seg + "|" + job + "|" + stage + "|" + detail;
            CpuRow r;
            if (!collect.TryGetValue(key, out r))
            {
                r = new CpuRow();
                r.Thread = (group >= 0 && group < Groups.Length) ? Groups[group] : "?";
                r.Segment = seg;
                r.Job = Opt(job);
                r.Stage = Opt(stage);
                r.Detail = Opt(detail);
                r.Area = AreaOf(seg, r.Job, r.Stage);
                collect[key] = r;
            }
            r.Samples += samples;
            r.Ns += ns;
        }

        private static void OnStack(int group, int segment, long ns, IntPtr frames, int n)
        {
            StringBuilder b = new StringBuilder(512);
            b.Append((group >= 0 && group < Groups.Length) ? Groups[group] : "?").Append('\t');
            b.Append((segment >= 0 && segment < PhaseProbe.SegNames.Length) ? PhaseProbe.SegNames[segment] : "-").Append('\t').Append(ns).Append('\t');
            for (int i = 0; i < n; i++)
            {
                if (i > 0)
                {
                    b.Append(" < ");
                }
                b.Append(NameOf(Marshal.ReadInt32(frames, i * 4)));
            }
            stacks.Add(b.ToString());
        }

        public static List<string> Stacks()
        {
            stacks = new List<string>();
            if (ready)
            {
                rawRead(stackCb);
            }
            List<string> r = stacks;
            stacks = null;
            return r;
        }
    }
}
