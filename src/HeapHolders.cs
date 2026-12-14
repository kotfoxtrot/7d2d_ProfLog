using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace ProfLog
{
    public sealed class HeapHoldersRecord
    {
        public int Number;
        public long Ticks;
        public int Samples;
        public int Depth;
        public HeapHoldersResult Result;
    }

    public static class HeapHolders
    {
        public static volatile int Samples = 4096;
        public static volatile int Depth = 4;
        public static volatile int Children = 10;
        public static double MinShare = 0.005;
        public static int Count;
        public static HeapHoldersRecord Last;

        public const int KindTyped = 1;
        public const int KindBlock = 2;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly ConcurrentQueue<HeapHoldersRecord> pending = new ConcurrentQueue<HeapHoldersRecord>();

        private sealed class Node
        {
            public string Path;
            public string Label;
            public int Level;
            public int Kind;
            public long Samples;
            public long Bytes;
            public double Count;
            public readonly List<Node> Kids = new List<Node>();
        }

        public static Type Resolve(string name)
        {
            Type t = null;
            try
            {
                t = Type.GetType(name, false);
            }
            catch
            {
            }
            if (t != null)
            {
                return t;
            }
            Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < all.Length && t == null; i++)
            {
                try
                {
                    t = all[i].GetType(name, false);
                }
                catch
                {
                }
            }
            return t;
        }

        public static string Explain()
        {
            return "holders: forces a full collection, stops every thread, samples objects of the given types in proportion to their bytes and walks up their referrers by type, one heap scan per level.\n"
                + "run it: proflog heap holders <type>[,<type>...] [samples n] [depth d]  (defaults samples=" + Samples + " depth=" + Depth + ", reflection names such as System.Byte[] or System.IO.MemoryStream)";
        }

        public static List<string> Run(string spec, int samples, int depth)
        {
            List<string> o = new List<string>();
            if (!HeapNative.HoldersAvailable)
            {
                o.Add("heap holders unavailable: " + (HeapNative.Available ? "library has no ph_holders" : HeapNative.State));
                return o;
            }
            string[] names = spec.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            List<Type> types = new List<Type>();
            for (int i = 0; i < names.Length; i++)
            {
                Type t = Resolve(names[i].Trim());
                if (t == null)
                {
                    o.Add("type not found: " + names[i].Trim());
                    return o;
                }
                types.Add(t);
            }
            if (types.Count == 0 || types.Count > 8)
            {
                o.Add("between 1 and 8 types, comma separated");
                return o;
            }
            HeapHoldersResult r = HeapNative.Holders(types, samples, depth);
            if (r.Rc != 0)
            {
                o.Add("holders failed rc=" + r.Rc + ": " + r.Error);
                EventLog.Add("heap_holders", "failed rc=" + r.Rc + " " + r.Error, r.WallMs);
                return o;
            }
            HeapHoldersRecord rec = new HeapHoldersRecord
            {
                Number = ++Count,
                Ticks = System.Diagnostics.Stopwatch.GetTimestamp(),
                Samples = samples,
                Depth = depth,
                Result = r
            };
            Last = rec;
            pending.Enqueue(rec);
            List<string> lines = Lines(rec);
            for (int i = 0; i < lines.Count; i++)
            {
                o.Add(lines[i]);
                Sampler.Say("heap " + lines[i]);
            }
            HeapHoldersStats s = r.Stats;
            EventLog.Add("heap_holders", string.Format(Inv, "#{0} {1} depth {2}, stopped {3:F0}ms", rec.Number, spec, depth, s.StopUs / 1000.0), s.GcUs / 1000.0 + s.StopUs / 1000.0);
            o.Add("full rows in " + Sampler.PathOf("heapobj"));
            return o;
        }

        public static string StatsLine(HeapHoldersRecord rec)
        {
            HeapHoldersStats s = rec.Result.Stats;
            string line = string.Format(Inv,
                "holders #{0}: collection {1:F0}ms, stopped {2:F0}ms (types {3:F0}ms, pick {4:F0}ms, scan {5:F0}ms over {6} levels), names {7:F0}ms, nodes {8}, overflow {9}/{10}, thinned {11}, retries {12}",
                rec.Number, s.GcUs / 1000.0, s.StopUs / 1000.0, s.RefreshUs / 1000.0, s.PickUs / 1000.0, s.ScanUs / 1000.0, s.Levels, s.NamesUs / 1000.0,
                s.Nodes, s.NodeOverflow, s.SampleOverflow, s.Thinned, s.Retries);
            if (rec.Result.Resolve != null)
            {
                line += " | " + rec.Result.Resolve.Short();
            }
            return line;
        }

        public static bool Open(int kind, int level, int depth, string label)
        {
            if (level < depth)
            {
                return false;
            }
            if (kind == KindTyped)
            {
                return true;
            }
            return kind == KindBlock && label != null && !label.StartsWith("static ", StringComparison.Ordinal);
        }

        public static List<string> Lines(HeapHoldersRecord rec)
        {
            List<string> o = new List<string>();
            if (rec == null)
            {
                o.Add("no holders run yet");
                return o;
            }
            HeapHoldersResult r = rec.Result;
            o.Add(StatsLine(rec));
            for (int t = 0; t < r.Totals.Count; t++)
            {
                HeapHolderTotal tot = r.Totals[t];
                o.Add(string.Format(Inv, "{0}: {1} objects {2:F1}MB, {3} samples, 1 unit = {4:F0}KB",
                    tot.Type, tot.Count, tot.Bytes / 1048576.0, tot.Samples, tot.Step / 1024.0));
                Node root = Tree(r, tot);
                Print(root, tot.Bytes, rec.Depth, o);
            }
            return o;
        }

        private static Node Tree(HeapHoldersResult r, HeapHolderTotal tot)
        {
            Node root = new Node { Path = tot.Type, Label = tot.Type, Level = 0, Kind = 0, Bytes = tot.Bytes, Count = tot.Count };
            Dictionary<string, Node> map = new Dictionary<string, Node>();
            map[root.Path] = root;
            List<HeapHolderRow> rows = new List<HeapHolderRow>();
            for (int i = 0; i < r.Rows.Count; i++)
            {
                if (r.Rows[i].Target == tot.Target)
                {
                    rows.Add(r.Rows[i]);
                }
            }
            rows.Sort((a, b) => a.Level.CompareTo(b.Level));
            for (int i = 0; i < rows.Count; i++)
            {
                HeapHolderRow row = rows[i];
                Node n;
                if (map.TryGetValue(row.Path, out n))
                {
                    n.Samples += row.Samples;
                    n.Bytes += row.Bytes;
                    n.Count += row.Count;
                    continue;
                }
                int cut = row.Path.LastIndexOf(" <- ", StringComparison.Ordinal);
                string parentPath = cut >= 0 ? row.Path.Substring(0, cut) : tot.Type;
                Node parent;
                if (!map.TryGetValue(parentPath, out parent))
                {
                    parent = root;
                }
                n = new Node
                {
                    Path = row.Path,
                    Label = cut >= 0 ? row.Path.Substring(cut + 4) : row.Path,
                    Level = row.Level,
                    Kind = row.Kind,
                    Samples = row.Samples,
                    Bytes = row.Bytes,
                    Count = row.Count
                };
                map[row.Path] = n;
                parent.Kids.Add(n);
            }
            return root;
        }

        private static void Print(Node n, long total, int depth, List<string> o)
        {
            n.Kids.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            int shown = 0;
            long restBytes = 0;
            int rest = 0;
            for (int i = 0; i < n.Kids.Count; i++)
            {
                Node k = n.Kids[i];
                double share = total > 0 ? (double)k.Bytes / total : 0.0;
                if (shown >= Children || share < MinShare)
                {
                    restBytes += k.Bytes;
                    rest++;
                    continue;
                }
                shown++;
                double avg = k.Count > 0.0 ? k.Bytes / k.Count : 0.0;
                bool open = Open(k.Kind, k.Level, depth, k.Label);
                o.Add(string.Format(Inv, "{0}{1,5:F1}% {2,8:F1}MB ~{3,9:F0} x {4,8} n={5,-5} <- {6}{7}",
                    new string(' ', 2 * k.Level), share * 100.0, k.Bytes / 1048576.0, k.Count, Size(avg), k.Samples, k.Label, open ? " <- ..." : ""));
                Print(k, total, depth, o);
            }
            if (rest > 0)
            {
                o.Add(string.Format(Inv, "{0}       {1,8:F1}MB in {2} more", new string(' ', 2 * (n.Level + 1)), restBytes / 1048576.0, rest));
            }
        }

        private static string Size(double b)
        {
            if (b >= 1048576.0)
            {
                return (b / 1048576.0).ToString("F1", Inv) + "MB";
            }
            if (b >= 1024.0)
            {
                return (b / 1024.0).ToString("F1", Inv) + "KB";
            }
            return b.ToString("F0", Inv) + "B";
        }

        public static int Drain(Action<HeapHoldersRecord> write)
        {
            int n = 0;
            HeapHoldersRecord r;
            while (pending.TryDequeue(out r))
            {
                write(r);
                n++;
            }
            return n;
        }
    }
}
