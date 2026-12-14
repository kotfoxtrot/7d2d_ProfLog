using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ProfLog
{
    [StructLayout(LayoutKind.Sequential)]
    public struct HeapCensusStats
    {
        public long GcUs;
        public long StopUs;
        public long RefreshUs;
        public long EnumUs;
        public long OwnersUs;
        public long NamesUs;
        public long Objects;
        public long Bytes;
        public long UnknownObjects;
        public long UnknownBytes;
        public long UnknownDistinct;
        public long UnknownOverflow;
        public long TypesTotal;
        public long TypesSeen;
        public long HeapBytes;
        public long FreeBytes;
        public long Retries;
        public long TypeOverflow;
        public long GcNoBefore;
        public long GcNoAfter;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HeapPartStats
    {
        public long Roots;
        public long InvalidRoots;
        public long Objects;
        public long Bytes;
        public long Boundary;
        public long Unknown;
        public long Us;
        public long Truncated;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HeapWalkStats
    {
        public long RefreshUs;
        public long RefreshStopUs;
        public long WalkUs;
        public long Visited;
        public long PeakStack;
        public long TypesTotal;
        public long TypeOverflow;
        public long Refreshed;
        public long VisitedMapBytes;
        public long Sections;
        public long SectionsUs;
        public long SectionOverflow;
    }

    public sealed class HeapTypeRow
    {
        public string Assembly;
        public string Type;
        public long Count;
        public long Bytes;
    }

    public sealed class HeapBigRow
    {
        public int Rank;
        public long Bytes;
        public string Type;
        public long Referrers;
        public string Chain;
    }

    public sealed class HeapKindRow
    {
        public int Kind;
        public long Count;
        public long Bytes;
    }

    public sealed class HeapUnknownRow
    {
        public ulong Key;
        public int Kind;
        public long Count;
        public long Bytes;
    }

    public sealed class HeapTopRow
    {
        public int Part;
        public string Type;
        public long Count;
        public long Bytes;
    }

    public sealed class HeapResolveStats
    {
        public long State;
        public long DomainSlot;
        public long RuntimeInfoOffset;
        public long RuntimeInfoSlot;
        public long ResolvedTotal;
        public long AttemptsTotal;
        public long OpResolved;
        public long OpAttempts;
        public long OpUs;
        public long OpBudgetHits;
        public long Negative;
        public long NegativeOverflow;
        public long CheckOk;
        public long CheckBad;
        public string Note = "";

        public string Short()
        {
            if (State != 1)
            {
                return "vtables " + Note;
            }
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "resolved {0} new types in {1:F1}ms ({2} tries{3}), {4} total",
                OpResolved, OpUs / 1000.0, OpAttempts, OpBudgetHits > 0 ? ", budget hit " + OpBudgetHits : "", ResolvedTotal);
        }
    }

    public sealed class HeapCensusResult
    {
        public int Rc;
        public string Error = "";
        public HeapCensusStats Stats;
        public HeapResolveStats Resolve;
        public double WallMs;
        public readonly List<HeapTypeRow> Types = new List<HeapTypeRow>(32768);
        public readonly List<HeapBigRow> Big = new List<HeapBigRow>();
        public readonly List<HeapKindRow> Kinds = new List<HeapKindRow>();
        public readonly List<HeapUnknownRow> Unknown = new List<HeapUnknownRow>();
    }

    public sealed class HeapWalkResult
    {
        public int Rc;
        public string Error = "";
        public HeapWalkStats Stats;
        public HeapResolveStats Resolve;
        public HeapPartStats[] Parts = new HeapPartStats[0];
        public double WallMs;
        public readonly List<HeapTopRow> Top = new List<HeapTopRow>();
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HeapHoldersStats
    {
        public long GcUs;
        public long StopUs;
        public long RefreshUs;
        public long PickUs;
        public long ScanUs;
        public long NamesUs;
        public long Retries;
        public long Levels;
        public long Nodes;
        public long NodeOverflow;
        public long SampleOverflow;
        public long Thinned;
        public long GcNoBefore;
        public long GcNoAfter;
    }

    public sealed class HeapHolderTotal
    {
        public int Target;
        public string Type;
        public long Count;
        public long Bytes;
        public long Samples;
        public long Step;
    }

    public sealed class HeapHolderRow
    {
        public int Target;
        public int Level;
        public int Kind;
        public long Samples;
        public long Bytes;
        public double Count;
        public string Path;
    }

    public sealed class HeapHoldersResult
    {
        public int Rc;
        public string Error = "";
        public HeapHoldersStats Stats;
        public HeapResolveStats Resolve;
        public double WallMs;
        public readonly List<HeapHolderTotal> Totals = new List<HeapHolderTotal>();
        public readonly List<HeapHolderRow> Rows = new List<HeapHolderRow>(4096);
    }

    public static class HeapNative
    {
        public const string LibraryFile = "libproflogheap.so";

        private static readonly string[] Symbols =
        {
            "GC_base",
            "GC_get_kind_and_size",
            "GC_gcollect",
            "GC_get_gc_no",
            "GC_disable",
            "GC_enable",
            "GC_is_disabled",
            "GC_enumerate_reachable_objects_inner",
            "GC_collection_in_progress",
            "GC_get_heap_size",
            "GC_get_free_bytes",
            "mono_unity_stop_gc_world",
            "mono_unity_start_gc_world",
            "mono_unity_class_for_each",
            "mono_unity_class_try_get_vtable",
            "mono_get_root_domain",
            "mono_class_get_type",
            "mono_type_get_name",
            "mono_free",
            "mono_class_get_image",
            "mono_image_get_name",
            "mono_class_is_subclass_of",
            "mono_class_from_mono_type",
            "mono_unity_vtable_get_static_field_data",
            "GC_foreach_heap_section"
        };

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnVersion();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr FnLastError();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnInit(IntPtr[] fns, int n);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnIsObject(IntPtr p);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnTypesRefresh(out long stopUs);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnAnchorSet(int id, IntPtr[] monoTypes, int n);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void RowCb(IntPtr assembly, IntPtr type, long count, long bytes);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void KindCb(int kind, long count, long bytes);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void UnknownCb(ulong key, int kind, long count, long bytes);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void BigCb(int rank, long bytes, IntPtr type, long referrers, IntPtr chain);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void TopCb(int part, IntPtr type, long count, long bytes);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnCensus(int topK, int depth, out HeapCensusStats stats, RowCb rows, KindCb kinds, UnknownCb unknown, int unknownMax, BigCb big);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void HoldTotalCb(int target, IntPtr type, long count, long bytes, long samples, long step);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void HoldRowCb(int target, int level, int kind, long samples, long bytes, double count, IntPtr path);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnVtres([Out] long[] values, int n);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr FnVtresNote();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnHolders(IntPtr[] monoTypes, int n, int samples, int depth, out HeapHoldersStats stats, HoldTotalCb totals, HoldRowCb rows);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnWalk(IntPtr[] roots, int[] starts, int nparts, ulong[] stopMasks, ulong[] allowMasks, int maxMs, long maxObjects,
            int topN, int refreshSec, [In, Out] HeapPartStats[] parts, out HeapWalkStats stats, TopCb top);

        public static readonly object Gate = new object();
        public static volatile bool Available;
        public static string State = "not loaded";
        public static string LibraryPath = "";
        public static int AddressSlot = -1;
        public static int ArrayHeader = -1;

        private static FnVersion version;
        private static FnLastError lastError;
        private static FnInit init;
        private static FnIsObject isObject;
        private static FnTypesRefresh typesRefresh;
        private static FnAnchorSet anchorSet;
        private static FnCensus census;
        private static FnWalk walk;
        private static FnHolders holders;
        private static FnVtres vtres;
        private static FnVtresNote vtresNote;

        public static bool HoldersAvailable
        {
            get { return Available && holders != null; }
        }

        private static T Bind<T>(IntPtr h, string name) where T : class
        {
            IntPtr p = Native.SymOf(h, name);
            if (p == IntPtr.Zero)
            {
                return null;
            }
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public static void Init(string modDir)
        {
            try
            {
                Available = false;
                string path = string.IsNullOrEmpty(modDir) ? LibraryFile : Path.Combine(modDir, LibraryFile);
                LibraryPath = path;
                if (!string.IsNullOrEmpty(modDir) && !File.Exists(path))
                {
                    State = "library not found: " + path;
                    return;
                }
                IntPtr h = Native.Open(path);
                if (h == IntPtr.Zero)
                {
                    State = "dlopen failed: " + path;
                    return;
                }
                version = Bind<FnVersion>(h, "ph_version");
                lastError = Bind<FnLastError>(h, "ph_last_error");
                init = Bind<FnInit>(h, "ph_init");
                isObject = Bind<FnIsObject>(h, "ph_is_object");
                typesRefresh = Bind<FnTypesRefresh>(h, "ph_types_refresh");
                anchorSet = Bind<FnAnchorSet>(h, "ph_anchor_set");
                census = Bind<FnCensus>(h, "ph_census");
                walk = Bind<FnWalk>(h, "ph_walk");
                holders = Bind<FnHolders>(h, "ph_holders");
                vtres = Bind<FnVtres>(h, "ph_vtres");
                vtresNote = Bind<FnVtresNote>(h, "ph_vtres_note");
                if (version == null || init == null || isObject == null || census == null || walk == null || anchorSet == null || typesRefresh == null)
                {
                    State = "library symbols missing";
                    return;
                }
                IntPtr[] fns = new IntPtr[Symbols.Length];
                for (int i = 0; i < Symbols.Length; i++)
                {
                    fns[i] = Native.Sym(Symbols[i]);
                    if (fns[i] == IntPtr.Zero)
                    {
                        State = "runtime symbol missing: " + Symbols[i];
                        return;
                    }
                }
                int rc = init(fns, fns.Length);
                if (rc != 0)
                {
                    State = "init failed: " + LastError();
                    return;
                }
                if (!Calibrate())
                {
                    State = "object address calibration failed";
                    return;
                }
                Available = true;
                State = "ok v" + version() + ", slot=" + AddressSlot + ", header=" + ArrayHeader;
            }
            catch (Exception ex)
            {
                Available = false;
                State = "failed: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        public static HeapResolveStats Resolve()
        {
            HeapResolveStats r = new HeapResolveStats();
            if (vtres == null)
            {
                r.State = -2;
                r.Note = "not in this library";
                return r;
            }
            try
            {
                long[] v = new long[14];
                vtres(v, v.Length);
                r.State = v[0];
                r.DomainSlot = v[1];
                r.RuntimeInfoOffset = v[2];
                r.RuntimeInfoSlot = v[3];
                r.ResolvedTotal = v[4];
                r.AttemptsTotal = v[5];
                r.OpResolved = v[6];
                r.OpAttempts = v[7];
                r.OpUs = v[8];
                r.OpBudgetHits = v[9];
                r.Negative = v[10];
                r.NegativeOverflow = v[11];
                r.CheckOk = v[12];
                r.CheckBad = v[13];
                r.Note = (vtresNote != null) ? Str(vtresNote()) : "";
            }
            catch (Exception ex)
            {
                r.State = -3;
                r.Note = ex.GetType().Name + ": " + ex.Message;
            }
            return r;
        }

        public static string ResolveLine()
        {
            HeapResolveStats r = Resolve();
            if (r.State != 1)
            {
                return "vtables: " + (r.State == 0 ? "waiting for the first type refresh" : r.Note);
            }
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "vtables: {0} | resolved beyond the class list {1} of {2} tries, negative cache {3}{4}",
                r.Note, r.ResolvedTotal, r.AttemptsTotal, r.Negative, r.NegativeOverflow > 0 ? " (overflow " + r.NegativeOverflow + ")" : "");
        }

        public static string LastError()
        {
            try
            {
                IntPtr p = (lastError != null) ? lastError() : IntPtr.Zero;
                return (p != IntPtr.Zero) ? (Marshal.PtrToStringAnsi(p) ?? "") : "";
            }
            catch
            {
                return "";
            }
        }

        private static unsafe IntPtr Slot(object o, int slot)
        {
            TypedReference tr = __makeref(o);
            IntPtr* p = (IntPtr*)&tr;
            IntPtr cell = p[slot];
            if (cell == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            return *(IntPtr*)cell;
        }

        private static bool Calibrate()
        {
            byte[] probe = new byte[64];
            object plain = new object();
            GCHandle h = GCHandle.Alloc(probe, GCHandleType.Pinned);
            try
            {
                long data = h.AddrOfPinnedObject().ToInt64();
                int[] slots = { 1, 0 };
                for (int i = 0; i < slots.Length; i++)
                {
                    IntPtr a = Slot(probe, slots[i]);
                    long d = data - a.ToInt64();
                    if (d != 16L && d != 24L && d != 32L)
                    {
                        continue;
                    }
                    if (isObject(a) != 1)
                    {
                        continue;
                    }
                    IntPtr b = Slot(plain, slots[i]);
                    if (isObject(b) != 1)
                    {
                        continue;
                    }
                    AddressSlot = slots[i];
                    ArrayHeader = (int)d;
                    return true;
                }
            }
            finally
            {
                h.Free();
                GC.KeepAlive(plain);
            }
            return false;
        }

        public static IntPtr AddressOf(object o)
        {
            if (o == null || AddressSlot < 0)
            {
                return IntPtr.Zero;
            }
            return Slot(o, AddressSlot);
        }

        public static bool IsObject(IntPtr p)
        {
            return Available && isObject(p) == 1;
        }

        public static int RefreshTypes(out long stopUs)
        {
            stopUs = 0L;
            if (!Available)
            {
                return -1;
            }
            if (!Monitor.TryEnter(Gate))
            {
                return -2;
            }
            try
            {
                return typesRefresh(out stopUs);
            }
            finally
            {
                Monitor.Exit(Gate);
            }
        }

        public static int SetAnchor(int id, IList<Type> types)
        {
            if (!Available)
            {
                return -1;
            }
            IntPtr[] handles = new IntPtr[types.Count];
            for (int i = 0; i < types.Count; i++)
            {
                try
                {
                    handles[i] = (types[i] != null) ? types[i].TypeHandle.Value : IntPtr.Zero;
                }
                catch
                {
                    handles[i] = IntPtr.Zero;
                }
            }
            lock (Gate)
            {
                return anchorSet(id, handles, handles.Length);
            }
        }

        private static string Str(IntPtr p)
        {
            return (p != IntPtr.Zero) ? (Marshal.PtrToStringAnsi(p) ?? "") : "";
        }

        public static HeapCensusResult Census(int topK, int depth, int unknownMax)
        {
            HeapCensusResult r = new HeapCensusResult();
            if (!Available)
            {
                r.Rc = -1;
                r.Error = State;
                return r;
            }
            if (!Monitor.TryEnter(Gate))
            {
                r.Rc = -2;
                r.Error = "busy, a heap walk is running";
                return r;
            }
            try
            {
                RowCb rows = (a, t, c, b) => r.Types.Add(new HeapTypeRow { Assembly = Str(a), Type = Str(t), Count = c, Bytes = b });
                KindCb kinds = (k, c, b) => r.Kinds.Add(new HeapKindRow { Kind = k, Count = c, Bytes = b });
                UnknownCb unknown = (key, k, c, b) => r.Unknown.Add(new HeapUnknownRow { Key = key, Kind = k, Count = c, Bytes = b });
                BigCb big = (rank, b, t, refs, chain) => r.Big.Add(new HeapBigRow { Rank = rank, Bytes = b, Type = Str(t), Referrers = refs, Chain = Str(chain) });
                Stopwatch sw = Stopwatch.StartNew();
                r.Rc = census(topK, depth, out r.Stats, rows, kinds, unknown, unknownMax, big);
                r.WallMs = sw.Elapsed.TotalMilliseconds;
                r.Resolve = Resolve();
                GC.KeepAlive(rows);
                GC.KeepAlive(kinds);
                GC.KeepAlive(unknown);
                GC.KeepAlive(big);
                if (r.Rc != 0)
                {
                    r.Error = LastError();
                }
            }
            catch (Exception ex)
            {
                r.Rc = -9;
                r.Error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                Monitor.Exit(Gate);
            }
            return r;
        }

        public static HeapHoldersResult Holders(IList<Type> targets, int samples, int depth)
        {
            HeapHoldersResult r = new HeapHoldersResult();
            if (!HoldersAvailable)
            {
                r.Rc = -1;
                r.Error = Available ? "library has no ph_holders" : State;
                return r;
            }
            IntPtr[] handles = new IntPtr[targets.Count];
            for (int i = 0; i < targets.Count; i++)
            {
                handles[i] = targets[i].TypeHandle.Value;
            }
            if (!Monitor.TryEnter(Gate))
            {
                r.Rc = -2;
                r.Error = "busy, a heap walk is running";
                return r;
            }
            try
            {
                HoldTotalCb totals = (t, type, c, b, s, step) => r.Totals.Add(new HeapHolderTotal { Target = t, Type = Str(type), Count = c, Bytes = b, Samples = s, Step = step });
                HoldRowCb rows = (t, level, kind, s, b, c, path) => r.Rows.Add(new HeapHolderRow { Target = t, Level = level, Kind = kind, Samples = s, Bytes = b, Count = c, Path = Str(path) });
                Stopwatch sw = Stopwatch.StartNew();
                r.Rc = holders(handles, handles.Length, samples, depth, out r.Stats, totals, rows);
                r.WallMs = sw.Elapsed.TotalMilliseconds;
                r.Resolve = Resolve();
                GC.KeepAlive(totals);
                GC.KeepAlive(rows);
                if (r.Rc != 0)
                {
                    r.Error = LastError();
                }
            }
            catch (Exception ex)
            {
                r.Rc = -9;
                r.Error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                Monitor.Exit(Gate);
            }
            return r;
        }

        public static HeapWalkResult Walk(IList<object[]> partRoots, ulong[] stopMasks, ulong[] allowMasks, int maxMs, long maxObjects, int topN, int refreshSec)
        {
            HeapWalkResult r = new HeapWalkResult();
            int nparts = partRoots.Count;
            r.Parts = new HeapPartStats[nparts];
            if (!Available)
            {
                r.Rc = -1;
                r.Error = State;
                return r;
            }
            if (!Monitor.TryEnter(Gate))
            {
                r.Rc = -2;
                r.Error = "busy, a census is running";
                return r;
            }
            try
            {
                int total = 0;
                for (int p = 0; p < nparts; p++)
                {
                    total += (partRoots[p] != null) ? partRoots[p].Length : 0;
                }
                IntPtr[] roots = new IntPtr[Math.Max(1, total)];
                int[] starts = new int[nparts + 1];
                int k = 0;
                for (int p = 0; p < nparts; p++)
                {
                    starts[p] = k;
                    object[] pr = partRoots[p];
                    if (pr == null)
                    {
                        continue;
                    }
                    for (int i = 0; i < pr.Length; i++)
                    {
                        roots[k++] = AddressOf(pr[i]);
                    }
                }
                starts[nparts] = k;
                TopCb top = (part, t, c, b) => r.Top.Add(new HeapTopRow { Part = part, Type = Str(t), Count = c, Bytes = b });
                Stopwatch sw = Stopwatch.StartNew();
                r.Rc = walk(roots, starts, nparts, stopMasks, allowMasks, maxMs, maxObjects, topN, refreshSec, r.Parts, out r.Stats, top);
                r.WallMs = sw.Elapsed.TotalMilliseconds;
                r.Resolve = Resolve();
                GC.KeepAlive(top);
                GC.KeepAlive(partRoots);
                if (r.Rc != 0)
                {
                    r.Error = LastError();
                }
            }
            catch (Exception ex)
            {
                r.Rc = -9;
                r.Error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                Monitor.Exit(Gate);
            }
            return r;
        }
    }
}
