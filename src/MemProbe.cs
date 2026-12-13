using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace ProfLog
{
    public struct ProcStatus
    {
        public long RssKb;
        public long AnonKb;
        public long FileKb;
        public long ShmemKb;
        public long SwapKb;
        public long HwmKb;
        public int Threads;
    }

    public struct MallocState
    {
        public bool Ok;
        public double AgeSec;
        public long ArenaBytes;
        public long MmapBytes;
        public long InUseBytes;
        public long FreeBytes;
        public long KeepBytes;
    }

    public sealed class RssRow
    {
        public string Category;
        public string Name;
        public long RssKb;
        public long AnonKb;
        public long SwapKb;
        public int Mappings;
    }

    public static class MemProbe
    {
        public static volatile int MallinfoEverySec = 60;
        public static volatile int SmapsEverySec = 300;
        public static volatile int TopFiles = 20;
        public static volatile bool SmapsRequested;

        private static long lastMallinfo;
        private static MallocState lastMalloc;
        private static long lastSmaps;
        public static double LastSmapsMs;

        public static ProcStatus ReadStatus()
        {
            ProcStatus s = default(ProcStatus);
            try
            {
                string[] lines = File.ReadAllLines("/proc/self/status");
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i];
                    if (l.StartsWith("VmRSS:", StringComparison.Ordinal))
                    {
                        s.RssKb = Kb(l);
                    }
                    else if (l.StartsWith("RssAnon:", StringComparison.Ordinal))
                    {
                        s.AnonKb = Kb(l);
                    }
                    else if (l.StartsWith("RssFile:", StringComparison.Ordinal))
                    {
                        s.FileKb = Kb(l);
                    }
                    else if (l.StartsWith("RssShmem:", StringComparison.Ordinal))
                    {
                        s.ShmemKb = Kb(l);
                    }
                    else if (l.StartsWith("VmSwap:", StringComparison.Ordinal))
                    {
                        s.SwapKb = Kb(l);
                    }
                    else if (l.StartsWith("VmHWM:", StringComparison.Ordinal))
                    {
                        s.HwmKb = Kb(l);
                    }
                    else if (l.StartsWith("Threads:", StringComparison.Ordinal))
                    {
                        s.Threads = (int)Kb(l);
                    }
                }
            }
            catch
            {
            }
            return s;
        }

        private static long Kb(string line)
        {
            int i = line.IndexOf(':');
            if (i < 0)
            {
                return 0L;
            }
            string rest = line.Substring(i + 1).Trim();
            int sp = rest.IndexOf(' ');
            if (sp > 0)
            {
                rest = rest.Substring(0, sp);
            }
            long v;
            return long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0L;
        }

        public static MallocState ReadMalloc()
        {
            long now = Stopwatch.GetTimestamp();
            int every = MallinfoEverySec;
            if (every > 0 && (lastMallinfo == 0L || now - lastMallinfo >= Stopwatch.Frequency * every))
            {
                Native.Mallinfo2 mi;
                if (Native.ReadMallinfo(out mi))
                {
                    MallocState m;
                    m.Ok = true;
                    m.AgeSec = 0.0;
                    m.ArenaBytes = (long)mi.Arena.ToUInt64();
                    m.MmapBytes = (long)mi.Hblkhd.ToUInt64();
                    m.InUseBytes = (long)mi.Uordblks.ToUInt64();
                    m.FreeBytes = (long)mi.Fordblks.ToUInt64();
                    m.KeepBytes = (long)mi.Keepcost.ToUInt64();
                    lastMalloc = m;
                }
                lastMallinfo = now;
            }
            MallocState r = lastMalloc;
            if (r.Ok)
            {
                r.AgeSec = (now - lastMallinfo) / (double)Stopwatch.Frequency;
            }
            return r;
        }

        public static bool SmapsDue()
        {
            if (SmapsRequested)
            {
                return true;
            }
            int every = SmapsEverySec;
            if (every <= 0)
            {
                return false;
            }
            long now = Stopwatch.GetTimestamp();
            return lastSmaps == 0L || now - lastSmaps >= Stopwatch.Frequency * every;
        }

        private static string Ext(string name)
        {
            int dot = name.LastIndexOf('.');
            return (dot >= 0) ? name.Substring(dot).ToLowerInvariant() : "";
        }

        private static void Classify(string path, long sizeBytes, out string cat, out string name)
        {
            if (string.IsNullOrEmpty(path))
            {
                cat = "anon";
                if (sizeBytes >= 1L << 30)
                {
                    name = "size>=1G";
                }
                else if (sizeBytes >= 256L << 20)
                {
                    name = "size>=256M";
                }
                else if (sizeBytes >= 64L << 20)
                {
                    name = "size>=64M";
                }
                else if (sizeBytes >= 8L << 20)
                {
                    name = "size>=8M";
                }
                else if (sizeBytes >= 1L << 20)
                {
                    name = "size>=1M";
                }
                else
                {
                    name = "size<1M";
                }
                return;
            }
            if (path == "[heap]")
            {
                cat = "brk";
                name = "[heap]";
                return;
            }
            if (path.StartsWith("[stack", StringComparison.Ordinal))
            {
                cat = "stack";
                name = "[stack]";
                return;
            }
            if (path.StartsWith("[anon:", StringComparison.Ordinal))
            {
                cat = "anon_named";
                name = path;
                return;
            }
            if (path.StartsWith("[", StringComparison.Ordinal))
            {
                cat = "special";
                name = path;
                return;
            }
            name = Path.GetFileName(path.Replace(" (deleted)", ""));
            if (path.EndsWith(" (deleted)", StringComparison.Ordinal))
            {
                cat = "deleted";
                return;
            }
            string ext = Ext(name);
            if (name.Contains(".so"))
            {
                cat = "lib";
            }
            else if (ext == ".dll")
            {
                cat = "dll";
            }
            else if (ext == ".assets" || ext == ".ress" || ext == ".resource" || ext == ".bundle" || ext == ".unity3d")
            {
                cat = "asset";
            }
            else
            {
                cat = "file";
            }
        }

        public static List<RssRow> ScanSmaps()
        {
            SmapsRequested = false;
            lastSmaps = Stopwatch.GetTimestamp();
            long t0 = lastSmaps;
            Dictionary<string, RssRow> byName = new Dictionary<string, RssRow>(256);
            Dictionary<string, RssRow> byCat = new Dictionary<string, RssRow>(16);
            RssRow curRow = null;
            RssRow curCat = null;
            try
            {
                using (StreamReader r = new StreamReader("/proc/self/smaps"))
                {
                    string l;
                    while ((l = r.ReadLine()) != null)
                    {
                        if (l.Length == 0)
                        {
                            continue;
                        }
                        char c0 = l[0];
                        bool header = ((c0 >= '0' && c0 <= '9') || (c0 >= 'a' && c0 <= 'f')) && l.IndexOf('-') > 0 && l.IndexOf(':') != l.IndexOf(' ') - 1;
                        if (header)
                        {
                            int dash = l.IndexOf('-');
                            int sp = l.IndexOf(' ');
                            if (dash <= 0 || sp <= dash)
                            {
                                header = false;
                            }
                            else
                            {
                                long start = 0L;
                                long end = 0L;
                                long.TryParse(l.Substring(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out start);
                                long.TryParse(l.Substring(dash + 1, sp - dash - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out end);
                                string path = PathField(l);
                                string cat;
                                string name;
                                Classify(path, end - start, out cat, out name);
                                string key = cat + "|" + name;
                                if (!byName.TryGetValue(key, out curRow))
                                {
                                    curRow = new RssRow();
                                    curRow.Category = cat;
                                    curRow.Name = name;
                                    byName[key] = curRow;
                                }
                                curRow.Mappings++;
                                if (!byCat.TryGetValue(cat, out curCat))
                                {
                                    curCat = new RssRow();
                                    curCat.Category = cat;
                                    curCat.Name = "*";
                                    byCat[cat] = curCat;
                                }
                                curCat.Mappings++;
                                continue;
                            }
                        }
                        if (curRow == null)
                        {
                            continue;
                        }
                        if (l.StartsWith("Rss:", StringComparison.Ordinal))
                        {
                            long v = Kb(l);
                            curRow.RssKb += v;
                            curCat.RssKb += v;
                        }
                        else if (l.StartsWith("Anonymous:", StringComparison.Ordinal))
                        {
                            long v = Kb(l);
                            curRow.AnonKb += v;
                            curCat.AnonKb += v;
                        }
                        else if (l.StartsWith("Swap:", StringComparison.Ordinal))
                        {
                            long v = Kb(l);
                            curRow.SwapKb += v;
                            curCat.SwapKb += v;
                        }
                    }
                }
            }
            catch
            {
            }

            List<RssRow> rows = new List<RssRow>(64);
            foreach (RssRow c in byCat.Values)
            {
                rows.Add(c);
            }
            List<RssRow> files = new List<RssRow>(256);
            foreach (RssRow v in byName.Values)
            {
                if (v.Category == "anon" || v.Category == "brk" || v.Category == "stack")
                {
                    rows.Add(v);
                }
                else
                {
                    files.Add(v);
                }
            }
            files.Sort((a, b) => b.RssKb.CompareTo(a.RssKb));
            int top = Math.Min(files.Count, Math.Max(1, TopFiles));
            for (int i = 0; i < top; i++)
            {
                rows.Add(files[i]);
            }
            LastSmapsMs = (Stopwatch.GetTimestamp() - t0) * Counters.TicksToMs;
            return rows;
        }

        private static string PathField(string l)
        {
            int fields = 0;
            int i = 0;
            int n = l.Length;
            while (i < n && fields < 5)
            {
                while (i < n && l[i] != ' ')
                {
                    i++;
                }
                while (i < n && l[i] == ' ')
                {
                    i++;
                }
                fields++;
            }
            return (i < n) ? l.Substring(i).Trim() : "";
        }
    }
}
