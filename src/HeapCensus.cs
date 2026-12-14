using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ProfLog
{
    public sealed class HeapCensusRecord
    {
        public int Number;
        public long Ticks;
        public HeapCensusResult Result;
        public Dictionary<string, long[]> Previous;
    }

    public static class HeapCensus
    {
        public static volatile int TopK = 32;
        public static volatile int Depth = 4;
        public static volatile int UnknownMax = 20;
        public static int Count;
        public static HeapCensusRecord Last;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly ConcurrentQueue<HeapCensusRecord> pending = new ConcurrentQueue<HeapCensusRecord>();
        private static Dictionary<string, long[]> previous;

        public static string Key(HeapTypeRow r)
        {
            return r.Assembly + "|" + r.Type;
        }

        public static string Explain()
        {
            long used = GC.GetTotalMemory(false);
            HeapCensusRecord last = Last;
            StringBuilder b = new StringBuilder(512);
            b.Append("census: forces a full collection, then stops every thread, walks all live objects and, with owners on, scans the heap once per depth level for who references the largest objects.\n");
            b.Append(string.Format(Inv, "managed heap in use now: {0:F0}MB. ", used / 1048576.0));
            if (last != null && last.Result.Rc == 0)
            {
                HeapCensusStats s = last.Result.Stats;
                b.Append(string.Format(Inv, "last census #{0}: collection {1:F0}ms, threads stopped {2:F0}ms (walk {3:F0}ms, owners {4:F0}ms) on {5:F0}MB.\n",
                    last.Number, s.GcUs / 1000.0, s.StopUs / 1000.0, s.EnumUs / 1000.0, s.OwnersUs / 1000.0, s.Bytes / 1048576.0));
            }
            else
            {
                b.Append("no census yet; measured on a 2.7GB test heap: collection 0.12s, stop 0.12s walk + 0.09s per owner level.\n");
            }
            b.Append("run it: proflog heap census now [owners k] [depth n]  (defaults k=" + TopK + " depth=" + Depth + ", depth 0 skips the owner scan)");
            return b.ToString();
        }

        public static List<string> Run(int topK, int depth)
        {
            List<string> o = new List<string>();
            if (!HeapNative.Available)
            {
                o.Add("heap census unavailable: " + HeapNative.State);
                return o;
            }
            HeapCensusResult r = HeapNative.Census(topK, depth, UnknownMax);
            if (r.Rc != 0)
            {
                o.Add("census failed rc=" + r.Rc + ": " + r.Error);
                EventLog.Add("heap_census", "failed rc=" + r.Rc + " " + r.Error, r.WallMs);
                return o;
            }
            r.Types.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            HeapCensusRecord rec = new HeapCensusRecord
            {
                Number = ++Count,
                Ticks = System.Diagnostics.Stopwatch.GetTimestamp(),
                Result = r,
                Previous = previous
            };
            Dictionary<string, long[]> now = new Dictionary<string, long[]>(r.Types.Count);
            for (int i = 0; i < r.Types.Count; i++)
            {
                HeapTypeRow t = r.Types[i];
                now[Key(t)] = new long[] { t.Count, t.Bytes };
            }
            previous = now;
            Last = rec;
            pending.Enqueue(rec);

            HeapCensusStats s = r.Stats;
            string head = string.Format(Inv,
                "census #{0}: {1} objects {2:F0}MB in {3} types, non-object {4:F0}MB, heap {5:F0}MB free {6:F0}MB | collection {7:F0}ms, stopped {8:F0}ms (types {9:F0}ms, walk {10:F0}ms, owners {11:F0}ms), names {12:F0}ms, retries {13}",
                rec.Number, s.Objects, s.Bytes / 1048576.0, s.TypesSeen, s.UnknownBytes / 1048576.0, s.HeapBytes / 1048576.0, s.FreeBytes / 1048576.0,
                s.GcUs / 1000.0, s.StopUs / 1000.0, s.RefreshUs / 1000.0, s.EnumUs / 1000.0, s.OwnersUs / 1000.0, s.NamesUs / 1000.0, s.Retries);
            if (r.Resolve != null)
            {
                head += " | " + r.Resolve.Short();
            }
            o.Add(head);
            Sampler.Say("heap " + head);
            List<string> top = TopLines(rec, 15);
            for (int i = 0; i < top.Count; i++)
            {
                o.Add(top[i]);
                Sampler.Say("heap " + top[i]);
            }
            for (int i = 0; i < r.Big.Count && i < 10; i++)
            {
                HeapBigRow bg = r.Big[i];
                string line = string.Format(Inv, "  big#{0} {1,8:F1}MB {2} refs={3} <- {4}", bg.Rank, bg.Bytes / 1048576.0, bg.Type, bg.Referrers, bg.Chain);
                o.Add(line);
                Sampler.Say("heap " + line);
            }
            EventLog.Add("heap_census", string.Format(Inv, "#{0} {1:F0}MB {2} types, stopped {3:F0}ms", rec.Number, s.Bytes / 1048576.0, s.TypesSeen, s.StopUs / 1000.0), s.GcUs / 1000.0 + s.StopUs / 1000.0);
            o.Add("full rows in " + Sampler.PathOf("heap") + " and " + Sampler.PathOf("heapobj"));
            return o;
        }

        public static List<string> TopLines(HeapCensusRecord rec, int n)
        {
            List<string> o = new List<string>();
            if (rec == null)
            {
                o.Add("no census yet");
                return o;
            }
            List<HeapTypeRow> rows = rec.Result.Types;
            for (int i = 0; i < rows.Count && i < n; i++)
            {
                HeapTypeRow t = rows[i];
                long[] p = null;
                string delta = "";
                if (rec.Previous != null && rec.Previous.TryGetValue(Key(t), out p))
                {
                    delta = string.Format(Inv, " ({0:+0.0;-0.0;0}MB {1:+0;-0;0})", (t.Bytes - p[1]) / 1048576.0, t.Count - p[0]);
                }
                else if (rec.Previous != null)
                {
                    delta = " (new)";
                }
                o.Add(string.Format(Inv, "  {0,9:F1}MB {1,10} {2} [{3}]{4}", t.Bytes / 1048576.0, t.Count, t.Type, t.Assembly, delta));
            }
            return o;
        }

        public static int Drain(Action<HeapCensusRecord> write)
        {
            int n = 0;
            HeapCensusRecord r;
            while (pending.TryDequeue(out r))
            {
                write(r);
                n++;
            }
            return n;
        }
    }
}
