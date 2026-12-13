using System;
using System.Diagnostics;
using System.Threading;

namespace ProfLog
{
    public struct FrameStats
    {
        public long Frames;
        public double MaxMs;
        public double P50;
        public double P95;
        public double P99;
        public long Gt60;
        public long Gt75;
        public long Gt100;
        public long Gt250;
        public long Gt500;
        public long Gt1000;
        public long GcFrames;
        public double GcMaxMs;
        public double GcSumMs;
        public long Spikes;
        public long SpikesDropped;
    }

    public static class FrameClock
    {
        private const int HistMs = 300;
        private const int HistLen = HistMs + 5;

        public static volatile bool DrivenByPhases;

        private static long last;
        private static long lastCpu = -1L;
        private static readonly long[] hist = new long[HistLen];
        private static long maxTicks;
        private static long frames;
        private static long gcFrames;
        private static long gcSumTicks;
        private static long gcMaxTicks;

        public static long TotalFrames;

        private static void InterlockedMax(ref long target, long v)
        {
            long cur = Volatile.Read(ref target);
            while (v > cur)
            {
                long seen = Interlocked.CompareExchange(ref target, v, cur);
                if (seen == cur)
                {
                    return;
                }
                cur = seen;
            }
        }

        private static int Bucket(double ms)
        {
            if (ms < HistMs)
            {
                return (ms < 0.0) ? 0 : (int)ms;
            }
            if (ms < 500.0)
            {
                return HistMs;
            }
            if (ms < 1000.0)
            {
                return HistMs + 1;
            }
            if (ms < 2000.0)
            {
                return HistMs + 2;
            }
            if (ms < 5000.0)
            {
                return HistMs + 3;
            }
            return HistMs + 4;
        }

        private static double BucketUpper(int b, double maxMs)
        {
            if (b < HistMs)
            {
                return b + 1.0;
            }
            switch (b - HistMs)
            {
                case 0:
                    return 500.0;
                case 1:
                    return 1000.0;
                case 2:
                    return 2000.0;
                case 3:
                    return 5000.0;
                default:
                    return maxMs;
            }
        }

        public static volatile bool Faulted;
        public static string FaultReason = "";

        public static void Boundary(long now, long cpuNs)
        {
            if (Faulted)
            {
                return;
            }
            try
            {
                BoundaryInner(now, cpuNs);
            }
            catch (Exception ex)
            {
                Faulted = true;
                FaultReason = ex.GetType().Name + ": " + ex.Message;
                Log.Warning("[ProfLog] frame clock disabled after error: " + ex);
            }
        }

        private static void BoundaryInner(long now, long cpuNs)
        {
            if (cpuNs < 0L)
            {
                cpuNs = Native.ThreadCpuNs();
            }
            long gcN;
            long gcMs;
            long alloc;
            GcProbe.FrameSample(out gcN, out gcMs, out alloc);

            if (last != 0L)
            {
                long d = now - last;
                if (d > 0L && Sampler.Running && Counters.On)
                {
                    double ms = d * Counters.TicksToMs;
                    Interlocked.Increment(ref hist[Bucket(ms)]);
                    Interlocked.Increment(ref frames);
                    InterlockedMax(ref maxTicks, d);
                    if (gcN > 0L)
                    {
                        Interlocked.Increment(ref gcFrames);
                        Interlocked.Add(ref gcSumTicks, d);
                        InterlockedMax(ref gcMaxTicks, d);
                    }
                    if (ms >= SpikeRecorder.ThresholdMs)
                    {
                        long cpuDelta = (cpuNs >= 0L && lastCpu >= 0L) ? (cpuNs - lastCpu) : -1L;
                        SpikeRecorder.Capture(now, d, cpuDelta, gcN, gcMs, alloc);
                    }
                }
            }
            last = now;
            lastCpu = cpuNs;
            TotalFrames++;

            Counters.ResetFrame();
            PhaseProbe.ResetFrame();
            BehaviourProbe.ResetFrame();
        }

        public static FrameStats Snapshot()
        {
            FrameStats s = default(FrameStats);
            long[] h = new long[HistLen];
            for (int i = 0; i < HistLen; i++)
            {
                h[i] = Interlocked.Exchange(ref hist[i], 0L);
            }
            s.Frames = Interlocked.Exchange(ref frames, 0L);
            s.MaxMs = Interlocked.Exchange(ref maxTicks, 0L) * Counters.TicksToMs;
            s.GcFrames = Interlocked.Exchange(ref gcFrames, 0L);
            s.GcSumMs = Interlocked.Exchange(ref gcSumTicks, 0L) * Counters.TicksToMs;
            s.GcMaxMs = Interlocked.Exchange(ref gcMaxTicks, 0L) * Counters.TicksToMs;

            long total = 0L;
            for (int i = 0; i < HistLen; i++)
            {
                total += h[i];
                if (i >= 60)
                {
                    s.Gt60 += h[i];
                }
                if (i >= 75)
                {
                    s.Gt75 += h[i];
                }
                if (i >= 100)
                {
                    s.Gt100 += h[i];
                }
                if (i >= 250)
                {
                    s.Gt250 += h[i];
                }
                if (i >= HistMs + 1)
                {
                    s.Gt500 += h[i];
                }
                if (i >= HistMs + 2)
                {
                    s.Gt1000 += h[i];
                }
            }
            if (total > 0L)
            {
                s.P50 = Percentile(h, total, 0.50, s.MaxMs);
                s.P95 = Percentile(h, total, 0.95, s.MaxMs);
                s.P99 = Percentile(h, total, 0.99, s.MaxMs);
            }
            SpikeRecorder.TakeIntervalCounts(out s.Spikes, out s.SpikesDropped);
            return s;
        }

        private static double Percentile(long[] h, long total, double q, double maxMs)
        {
            long need = (long)Math.Ceiling(total * q);
            long acc = 0L;
            for (int i = 0; i < h.Length; i++)
            {
                acc += h[i];
                if (acc >= need)
                {
                    return Math.Min(BucketUpper(i, maxMs), maxMs > 0.0 ? maxMs : BucketUpper(i, maxMs));
                }
            }
            return maxMs;
        }
    }

    public sealed class SpikeRec
    {
        public long Ticks;
        public double FrameMs;
        public double CpuMs;
        public long GcN;
        public long GcMs;
        public long AllocBytes;
        public int Players;
        public int Zombies;
        public int Entities;
        public long FixedSteps;
        public long[] Probe;
        public long[] Seg;
        public long[] Fam;
    }

    public static class SpikeRecorder
    {
        private const int Ring = 64;

        public static volatile int ThresholdMs = 100;
        public static volatile int MaxPerInterval = 32;

        private static SpikeRec[] ring;
        private static long head;
        private static long tail;
        private static long intervalCount;
        private static long intervalDropped;
        private static long lost;

        public static bool Ready
        {
            get { return ring != null; }
        }

        public static void Init()
        {
            if (ring != null)
            {
                return;
            }
            SpikeRec[] r = new SpikeRec[Ring];
            for (int i = 0; i < Ring; i++)
            {
                SpikeRec s = new SpikeRec();
                s.Probe = new long[Counters.MainProbeCount];
                s.Seg = new long[PhaseProbe.SegmentCount];
                s.Fam = new long[BehaviourProbe.FamilyCount];
                r[i] = s;
            }
            ring = r;
        }

        public static void Capture(long now, long frameTicks, long cpuNs, long gcN, long gcMs, long alloc)
        {
            SpikeRec[] r = ring;
            if (r == null)
            {
                return;
            }
            if (Interlocked.Read(ref intervalCount) >= MaxPerInterval)
            {
                Interlocked.Increment(ref intervalDropped);
                return;
            }
            long h = Volatile.Read(ref head);
            SpikeRec s = r[h % Ring];
            s.Ticks = now;
            s.FrameMs = frameTicks * Counters.TicksToMs;
            s.CpuMs = (cpuNs >= 0L) ? cpuNs / 1000000.0 : -1.0;
            s.GcN = gcN;
            s.GcMs = gcMs;
            s.AllocBytes = alloc;
            s.Players = -1;
            s.Zombies = -1;
            s.Entities = -1;
            try
            {
                GameManager gm = GameManager.Instance;
                if (gm != null && gm.World != null)
                {
                    s.Players = gm.World.Players.Count;
                    s.Entities = gm.World.Entities.Count;
                    s.Zombies = GameStats.GetInt(EnumGameStats.EnemyCount);
                }
            }
            catch
            {
            }
            Array.Copy(Counters.FrameTicks, s.Probe, Math.Min(s.Probe.Length, Counters.FrameTicks.Length));
            PhaseProbe.CopyFrame(s.Seg, out s.FixedSteps);
            BehaviourProbe.CopyFrame(s.Fam);
            Interlocked.Increment(ref intervalCount);
            Volatile.Write(ref head, h + 1L);
        }

        public static void TakeIntervalCounts(out long count, out long dropped)
        {
            count = Interlocked.Exchange(ref intervalCount, 0L);
            dropped = Interlocked.Exchange(ref intervalDropped, 0L);
        }

        public static long Lost
        {
            get { return Interlocked.Read(ref lost); }
        }

        public static int Drain(Action<SpikeRec> write)
        {
            SpikeRec[] r = ring;
            if (r == null)
            {
                return 0;
            }
            long h = Volatile.Read(ref head);
            if (h - tail > Ring)
            {
                Interlocked.Add(ref lost, h - tail - Ring);
                tail = h - Ring;
            }
            int n = 0;
            while (tail < h)
            {
                write(r[tail % Ring]);
                tail++;
                n++;
            }
            return n;
        }

        public static SpikeRec[] Recent(int max)
        {
            SpikeRec[] r = ring;
            if (r == null)
            {
                return new SpikeRec[0];
            }
            long h = Volatile.Read(ref head);
            int n = (int)Math.Min(Math.Min(max, Ring), h);
            SpikeRec[] o = new SpikeRec[n];
            for (int i = 0; i < n; i++)
            {
                o[i] = r[(h - 1 - i) % Ring];
            }
            return o;
        }
    }
}
