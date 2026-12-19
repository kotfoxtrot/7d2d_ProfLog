using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEngine.LowLevel;

namespace ProfLog
{
    public sealed class PhaseInterval
    {
        public long[] Wall;
        public long[] Cpu;
        public long[] Alloc;
        public long[] Calls;
        public long FixedSteps;
    }

    public static class PhaseProbe
    {
        private sealed class ProfLogPhaseMarker
        {
        }

        public static bool Installed;
        public static volatile bool Enabled = true;
        public static volatile bool CpuOn = true;
        public static volatile bool AllocOn = true;
        public static string State = "not installed";

        public static int LeafCount;
        public static int SegmentCount;
        public static int PhaseCount;
        public static string[] SegNames = new string[0];
        public static int[] SegPhase = new int[0];
        public static string[] PhaseNames = new string[0];

        private static long[] wall = new long[0];
        private static long[] cpu = new long[0];
        private static long[] alloc = new long[0];
        private static long[] calls = new long[0];
        private static long[] frameWall = new long[0];
        private static long fixedSteps;
        private static long frameFixed;
        private static int fixedFirst = -1;

        private static int cur = -1;
        private static long lastT;
        private static long lastCpu = -1L;
        private static long lastBytes = -1L;

        public static long LastLoopStart;
        private static long gmFramesSinceInstall;

        public static void Install()
        {
            if (Installed)
            {
                return;
            }
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                if (root.subSystemList == null || root.subSystemList.Length == 0)
                {
                    State = "player loop has no phases";
                    return;
                }

                List<string> names = new List<string>(256);
                List<int> phaseOf = new List<int>(256);
                List<string> phases = new List<string>(16);
                PlayerLoopSystem[] newPhases = new PlayerLoopSystem[root.subSystemList.Length];
                int fixedIdx = -1;

                for (int p = 0; p < root.subSystemList.Length; p++)
                {
                    PlayerLoopSystem ph = root.subSystemList[p];
                    string pname = NameOf(ph, "Phase" + p);
                    phases.Add(pname);
                    int before = names.Count;
                    ph.subSystemList = Instrument(ph.subSystemList, pname, p, names, phaseOf);
                    if (pname == "FixedUpdate" && names.Count > before)
                    {
                        fixedIdx = before;
                    }
                    newPhases[p] = ph;
                }

                int endId = names.Count;
                PlayerLoopSystem lastPhase = newPhases[newPhases.Length - 1];
                PlayerLoopSystem[] tailList = lastPhase.subSystemList ?? new PlayerLoopSystem[0];
                PlayerLoopSystem[] extended = new PlayerLoopSystem[tailList.Length + 1];
                Array.Copy(tailList, extended, tailList.Length);
                extended[tailList.Length] = MakeMarker(endId);
                lastPhase.subSystemList = extended;
                newPhases[newPhases.Length - 1] = lastPhase;

                LeafCount = names.Count;
                SegmentCount = LeafCount + 1;
                PhaseCount = phases.Count;
                string[] segNames = new string[SegmentCount];
                int[] segPhase = new int[SegmentCount];
                for (int i = 0; i < LeafCount; i++)
                {
                    segNames[i] = names[i];
                    segPhase[i] = phaseOf[i];
                }
                segNames[LeafCount] = "OutsideLoop";
                segPhase[LeafCount] = PhaseCount;
                SegNames = segNames;
                SegPhase = segPhase;
                PhaseNames = phases.ToArray();
                wall = new long[SegmentCount];
                cpu = new long[SegmentCount];
                alloc = new long[SegmentCount];
                calls = new long[SegmentCount];
                frameWall = new long[SegmentCount];
                fixedFirst = fixedIdx;

                root.subSystemList = newPhases;
                PlayerLoop.SetPlayerLoop(root);
                Installed = true;
                FrameClock.DrivenByPhases = true;
                State = "installed, phases=" + PhaseCount + " subsystems=" + LeafCount;
            }
            catch (Exception ex)
            {
                Installed = false;
                SegmentCount = 0;
                State = "install failed: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        private static string NameOf(PlayerLoopSystem s, string fallback)
        {
            return (s.type != null) ? s.type.Name : fallback;
        }

        private static PlayerLoopSystem[] Instrument(PlayerLoopSystem[] list, string prefix, int phaseIdx, List<string> names, List<int> phaseOf)
        {
            if (list == null || list.Length == 0)
            {
                return list;
            }
            List<PlayerLoopSystem> o = new List<PlayerLoopSystem>(list.Length * 2);
            for (int i = 0; i < list.Length; i++)
            {
                PlayerLoopSystem s = list[i];
                string nm = prefix + "." + NameOf(s, "Sub" + i);
                if (s.subSystemList != null && s.subSystemList.Length > 0)
                {
                    s.subSystemList = Instrument(s.subSystemList, nm, phaseIdx, names, phaseOf);
                    o.Add(s);
                    continue;
                }
                int id = names.Count;
                names.Add(nm);
                phaseOf.Add(phaseIdx);
                o.Add(MakeMarker(id));
                o.Add(s);
            }
            return o.ToArray();
        }

        private static PlayerLoopSystem MakeMarker(int id)
        {
            int captured = id;
            PlayerLoopSystem m = default(PlayerLoopSystem);
            m.type = typeof(ProfLogPhaseMarker);
            m.updateDelegate = delegate { Mark(captured); };
            return m;
        }

        private static void Mark(int id)
        {
            if (!Enabled)
            {
                cur = -1;
                CpuSampler.SetSegment(-1);
                return;
            }
            try
            {
                MarkInner(id);
            }
            catch (Exception ex)
            {
                Enabled = false;
                cur = -1;
                FrameClock.DrivenByPhases = false;
                State = "disabled after error: " + ex.GetType().Name + ": " + ex.Message;
                Log.Warning("[ProfLog] phase markers disabled after error: " + ex);
            }
        }

        private static void MarkInner(int id)
        {
            long now = Stopwatch.GetTimestamp();
            long c = CpuOn ? Native.ThreadCpuNs() : -1L;
            long b = AllocOn ? GcProbe.TotalBytes() : -1L;
            int prev = cur;
            if (prev >= 0 && Counters.On)
            {
                long d = now - lastT;
                if (d > 0L)
                {
                    Interlocked.Add(ref wall[prev], d);
                    frameWall[prev] += d;
                }
                Interlocked.Increment(ref calls[prev]);
                if (c >= 0L && lastCpu >= 0L && c >= lastCpu)
                {
                    Interlocked.Add(ref cpu[prev], c - lastCpu);
                }
                if (b >= 0L && lastBytes >= 0L && b > lastBytes)
                {
                    Interlocked.Add(ref alloc[prev], b - lastBytes);
                }
            }
            cur = id;
            CpuSampler.SetSegment(id);
            lastT = now;
            lastCpu = c;
            lastBytes = b;
            if (id == fixedFirst)
            {
                Interlocked.Increment(ref fixedSteps);
                frameFixed++;
            }
            if (id == 0)
            {
                LastLoopStart = now;
                if (FrameClock.DrivenByPhases)
                {
                    FrameClock.Boundary(now, c);
                }
            }
        }

        public static void CheckAlive(long now)
        {
            if (!Installed || !FrameClock.DrivenByPhases)
            {
                return;
            }
            gmFramesSinceInstall++;
            bool lost = (LastLoopStart == 0L && gmFramesSinceInstall > 200L)
                || (LastLoopStart != 0L && now - LastLoopStart > Stopwatch.Frequency * 2L);
            if (!lost)
            {
                return;
            }
            FrameClock.DrivenByPhases = false;
            State = "markers stopped firing, frame clock moved to GameManager.Update";
            EventLog.Add("phases_lost", State, -1.0);
        }

        public static void ResetFrame()
        {
            long[] f = frameWall;
            if (f.Length > 0)
            {
                Array.Clear(f, 0, f.Length);
            }
            frameFixed = 0L;
        }

        public static void CopyFrame(long[] dst, out long steps)
        {
            long[] f = frameWall;
            int n = Math.Min(dst.Length, f.Length);
            if (n > 0)
            {
                Array.Copy(f, dst, n);
            }
            steps = frameFixed;
        }

        public static PhaseInterval Snapshot()
        {
            PhaseInterval r = new PhaseInterval();
            int n = SegmentCount;
            r.Wall = new long[n];
            r.Cpu = new long[n];
            r.Alloc = new long[n];
            r.Calls = new long[n];
            for (int i = 0; i < n; i++)
            {
                r.Wall[i] = Interlocked.Exchange(ref wall[i], 0L);
                r.Cpu[i] = Interlocked.Exchange(ref cpu[i], 0L);
                r.Alloc[i] = Interlocked.Exchange(ref alloc[i], 0L);
                r.Calls[i] = Interlocked.Exchange(ref calls[i], 0L);
            }
            r.FixedSteps = Interlocked.Exchange(ref fixedSteps, 0L);
            return r;
        }

        public static long[] PhaseTotals(long[] perSeg)
        {
            long[] t = new long[PhaseCount + 1];
            if (perSeg == null)
            {
                return t;
            }
            for (int i = 0; i < perSeg.Length && i < SegPhase.Length; i++)
            {
                t[SegPhase[i]] += perSeg[i];
            }
            return t;
        }
    }
}
