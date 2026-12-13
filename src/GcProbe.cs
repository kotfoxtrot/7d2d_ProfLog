using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ProfLog
{
    public struct GcInterval
    {
        public bool Ok;
        public long Collections;
        public long GcMs;
        public long AllocBytes;
        public long HeapBytes;
        public long FreeBytes;
        public long UnmappedBytes;
        public long SinceGcBytes;
        public long ReclaimedBytes;
        public long OsBytes;
        public long Markers;
    }

    public static class GcProbe
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate UIntPtr FnWord();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnVoid();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint FnU32();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnI32();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long FnI64();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate UIntPtr FnProf(IntPtr buf, UIntPtr size);

        private const int ProfWords = 16;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static volatile bool AllocProbes = true;
        public static bool Available;
        public static string State = "not initialised";

        private static FnWord gcNo;
        private static FnWord fullTime;
        private static FnWord totalBytes;
        private static FnWord heapSize;
        private static FnWord freeBytes;
        private static FnWord unmappedBytes;
        private static FnWord sinceGc;
        private static FnWord freeDivisor;
        private static FnU32 version;
        private static FnI32 parallel;
        private static FnI32 incrementalMode;
        private static FnI64 sliceNs;
        private static FnProf profStats;
        private static IntPtr profBuf;
        private static readonly object profLock = new object();

        private static long frameGcNo = -1L;
        private static long frameGcMs = -1L;
        private static long frameBytes = -1L;

        private static long ivGcNo = -1L;
        private static long ivGcMs = -1L;
        private static long ivBytes = -1L;
        private static long ivReclaimed = -1L;

        private static T Bind<T>(string name) where T : class
        {
            IntPtr p = Native.Sym(name);
            if (p == IntPtr.Zero)
            {
                return null;
            }
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public static void Init()
        {
            try
            {
                gcNo = Bind<FnWord>("GC_get_gc_no");
                fullTime = Bind<FnWord>("GC_get_full_gc_total_time");
                totalBytes = Bind<FnWord>("GC_get_total_bytes");
                heapSize = Bind<FnWord>("GC_get_heap_size");
                freeBytes = Bind<FnWord>("GC_get_free_bytes");
                unmappedBytes = Bind<FnWord>("GC_get_unmapped_bytes");
                sinceGc = Bind<FnWord>("GC_get_bytes_since_gc");
                freeDivisor = Bind<FnWord>("GC_get_free_space_divisor");
                version = Bind<FnU32>("GC_get_version");
                parallel = Bind<FnI32>("GC_get_parallel");
                incrementalMode = Bind<FnI32>("GC_is_incremental_mode");
                sliceNs = Bind<FnI64>("mono_gc_get_max_time_slice_ns");
                profStats = Bind<FnProf>("GC_get_prof_stats");
                FnVoid start = Bind<FnVoid>("GC_start_performance_measurement");

                if (gcNo == null || totalBytes == null)
                {
                    State = "symbols not found (" + Native.HandleSource + ")";
                    return;
                }
                if (start != null)
                {
                    start();
                }
                if (profStats != null)
                {
                    profBuf = Marshal.AllocHGlobal(ProfWords * 8);
                }
                long probe = (long)gcNo().ToUInt64();
                long probeBytes = (long)totalBytes().ToUInt64();
                Available = probe >= 0L && probeBytes > 0L;
                State = Available
                    ? "ok via " + Native.HandleSource + (start != null ? ", timing on" : ", timing unavailable")
                    : "symbols resolved but returned nothing";
            }
            catch (Exception ex)
            {
                Available = false;
                State = "failed: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        public static long TotalBytes()
        {
            FnWord f = totalBytes;
            if (f == null || !Available)
            {
                return -1L;
            }
            return (long)f().ToUInt64();
        }

        public static void FrameSample(out long collections, out long gcMs, out long allocBytes)
        {
            collections = 0L;
            gcMs = 0L;
            allocBytes = 0L;
            if (!Available)
            {
                return;
            }
            long n = (long)gcNo().ToUInt64();
            long t = (fullTime != null) ? (long)fullTime().ToUInt64() : 0L;
            long b = (long)totalBytes().ToUInt64();
            if (frameGcNo >= 0L)
            {
                collections = n - frameGcNo;
                gcMs = t - frameGcMs;
                allocBytes = b - frameBytes;
                if (collections < 0L)
                {
                    collections = 0L;
                }
                if (gcMs < 0L)
                {
                    gcMs = 0L;
                }
                if (allocBytes < 0L)
                {
                    allocBytes = 0L;
                }
            }
            frameGcNo = n;
            frameGcMs = t;
            frameBytes = b;
        }

        private static long W(FnWord f)
        {
            return (f != null) ? (long)f().ToUInt64() : -1L;
        }

        public static GcInterval ReadInterval()
        {
            GcInterval r = default(GcInterval);
            r.Markers = -1L;
            r.OsBytes = -1L;
            r.ReclaimedBytes = -1L;
            if (!Available)
            {
                return r;
            }
            try
            {
                long n = W(gcNo);
                long t = W(fullTime);
                long b = W(totalBytes);
                r.HeapBytes = W(heapSize);
                r.FreeBytes = W(freeBytes);
                r.UnmappedBytes = W(unmappedBytes);
                r.SinceGcBytes = W(sinceGc);
                if (ivGcNo >= 0L)
                {
                    r.Collections = Math.Max(0L, n - ivGcNo);
                    r.GcMs = (t >= 0L && ivGcMs >= 0L) ? Math.Max(0L, t - ivGcMs) : -1L;
                    r.AllocBytes = Math.Max(0L, b - ivBytes);
                }
                ivGcNo = n;
                ivGcMs = t;
                ivBytes = b;

                long[] ps = ReadProfStats();
                if (ps != null)
                {
                    if (ps.Length > 7)
                    {
                        r.Markers = ps[7] + 1L;
                    }
                    if (ps.Length > 9)
                    {
                        long reclaimed = ps[8] + ps[9];
                        if (ivReclaimed >= 0L && reclaimed >= ivReclaimed)
                        {
                            r.ReclaimedBytes = reclaimed - ivReclaimed;
                        }
                        ivReclaimed = reclaimed;
                    }
                    if (ps.Length > 11 && ps[11] >= 0L)
                    {
                        r.OsBytes = ps[11];
                    }
                }
                r.Ok = true;
            }
            catch
            {
            }
            return r;
        }

        private static long[] ReadProfStats()
        {
            if (profStats == null || profBuf == IntPtr.Zero)
            {
                return null;
            }
            lock (profLock)
            {
                for (int i = 0; i < ProfWords; i++)
                {
                    Marshal.WriteInt64(profBuf, i * 8, -1L);
                }
                long filled = (long)profStats(profBuf, new UIntPtr((ulong)(ProfWords * 8))).ToUInt64();
                int words = (int)Math.Min(ProfWords, filled / 8);
                if (words <= 0)
                {
                    return null;
                }
                long[] r = new long[words];
                for (int i = 0; i < words; i++)
                {
                    r[i] = Marshal.ReadInt64(profBuf, i * 8);
                }
                return r;
            }
        }

        public static string Describe()
        {
            StringBuilder b = new StringBuilder(256);
            b.Append("bdwgc=").Append(State);
            try
            {
                if (version != null)
                {
                    uint v = version();
                    b.Append(" version=").Append(v >> 16).Append('.').Append((v >> 8) & 0xFF).Append('.').Append(v & 0xFF);
                }
                if (incrementalMode != null)
                {
                    b.Append(" bdwIncremental=").Append(incrementalMode());
                }
                if (sliceNs != null)
                {
                    b.Append(" monoSliceNs=").Append(sliceNs());
                }
                if (parallel != null)
                {
                    b.Append(" parallelMark=").Append(parallel());
                }
                if (freeDivisor != null)
                {
                    b.Append(" freeSpaceDivisor=").Append(W(freeDivisor));
                }
            }
            catch
            {
            }
            try
            {
                b.Append(" unityGcMode=").Append(UnityEngine.Scripting.GarbageCollector.GCMode);
                b.Append(" unityIncremental=").Append(UnityEngine.Scripting.GarbageCollector.isIncremental);
                b.Append(" unitySliceNs=").Append(UnityEngine.Scripting.GarbageCollector.incrementalTimeSliceNanoseconds);
            }
            catch
            {
            }
            return b.ToString();
        }

        public static string NowLine()
        {
            if (!Available)
            {
                return "gc: " + State;
            }
            try
            {
                long[] ps = ReadProfStats();
                StringBuilder b = new StringBuilder(256);
                b.Append(string.Format(Inv, "gc: no={0} fullTotalMs={1} totalAllocMB={2:F0} heapMB={3:F0} freeMB={4:F0} unmappedMB={5:F0} sinceGcMB={6:F1}",
                    W(gcNo), W(fullTime), W(totalBytes) / 1048576.0, W(heapSize) / 1048576.0, W(freeBytes) / 1048576.0,
                    W(unmappedBytes) / 1048576.0, W(sinceGc) / 1048576.0));
                if (ps != null)
                {
                    b.Append(" profWords=").Append(ps.Length);
                    if (ps.Length > 7)
                    {
                        b.Append(" markers=").Append(ps[7] + 1L);
                    }
                    if (ps.Length > 5)
                    {
                        b.Append(" nonGcMB=").Append((ps[5] / 1048576.0).ToString("F1", Inv));
                    }
                    if (ps.Length > 11 && ps[11] >= 0L)
                    {
                        b.Append(" fromOsMB=").Append((ps[11] / 1048576.0).ToString("F0", Inv));
                    }
                }
                return b.ToString();
            }
            catch (Exception ex)
            {
                return "gc: read failed " + ex.Message;
            }
        }
    }
}
