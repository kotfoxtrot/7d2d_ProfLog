using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;

namespace ProfLog
{
    public sealed class WorkRow
    {
        public string Group;
        public string Site;
        public long N;
        public long WallTicks;
        public long CpuNs;
        public long SelfCpuNs;
        public long Items;
    }

    public static class WorkProbe
    {
        private const int MaxDepth = 32;

        private sealed class Tls
        {
            public int D;
            public readonly int[] Id = new int[MaxDepth];
            public readonly long[] Wall = new long[MaxDepth];
            public readonly long[] Cpu = new long[MaxDepth];
            public readonly long[] Child = new long[MaxDepth];
        }

        private sealed class Site
        {
            public string Group;
            public string Name;
            public long N;
            public long Wall;
            public long Cpu;
            public long Self;
            public long Items;
        }

        public static readonly string[] Groups = { "net_write", "net_read", "net_recv", "net_logic", "chunk_calc", "path" };
        private static readonly string[] Prefixes = { "NCS_Writer", "NCS_Reader", "ReceiveThread", "LogicThread", "ChunkCalc", "Pathfinding" };

        public static volatile bool Enabled = true;
        public static readonly List<string> Applied = new List<string>();
        public static readonly List<string> Failed = new List<string>();

        private static readonly List<Site> sites = new List<Site>();
        private static Site[] table = new Site[0];
        private static int compressId = -1;
        private static int calcId = -1;
        public static int PathId = -1;

        [ThreadStatic]
        private static Tls tls;

        private static readonly MethodInfo enter = AccessTools.Method(typeof(WorkProbe), "Enter");
        private static readonly MethodInfo leave = AccessTools.Method(typeof(WorkProbe), "Leave");

        public static void Apply(Harmony h)
        {
            Add(h, "net_write", "NetConnectionSimple", "WriteToPackageStagingStream", -1);
            Add(h, "net_write", "NetConnectionSimple", "StreamToBuffer", -1);
            compressId = Add(h, "net_write", "NetConnectionAbs", "Compress", -1);
            Add(h, "net_write", "NetConnectionAbs", "Encrypt", -1);
            Add(h, "net_write", "NetConnectionSimple", "SendBuffers", -1);
            Add(h, "net_read", "NetConnectionAbs", "Decrypt", -1);
            Add(h, "net_read", "NetConnectionAbs", "Decompress", -1);
            Add(h, "net_read", "NetPackageManager", "ParsePackage", -1);
            Add(h, "net_recv", "LiteNetLib.NetManager", "OnMessageReceived", -1);
            Add(h, "net_recv", "LiteNetLib.NetManager", "ProcessEvent", -1);
            Add(h, "net_logic", "LiteNetLib.NetPeer", "Update", -1);
            Add(h, "net_logic", "LiteNetLib.NetManager", "SendRaw", 4);
            calcId = Add(h, "chunk_calc", "ChunkManager", "task_CalcChunkPositions", -1);
            Add(h, "chunk_calc", "ChunkManager", "task_Lighting", -1);
            PathId = AddSite("path", "Path.Calculate");
            table = sites.ToArray();
            Extra(h, "NetConnectionAbs", "Compress", "PostCompress");
            Extra(h, "ChunkManager", "task_CalcChunkPositions", "PostCalc");
        }

        private static int AddSite(string group, string name)
        {
            Site s = new Site();
            s.Group = group;
            s.Name = name;
            sites.Add(s);
            return sites.Count - 1;
        }

        private static int Add(Harmony h, string group, string type, string method, int argc)
        {
            string label = type + "." + method;
            try
            {
                Type t = AccessTools.TypeByName(type);
                if (t == null)
                {
                    Failed.Add(label + " [type not found]");
                    return -1;
                }
                MethodInfo[] ms = t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < ms.Length; i++)
                {
                    if (ms[i].Name != method || ms[i].IsAbstract || ms[i].ContainsGenericParameters || (argc >= 0 && ms[i].GetParameters().Length != argc))
                    {
                        continue;
                    }
                    int id = AddSite(group, t.Name + "." + method);
                    table = sites.ToArray();
                    Weave.Patch(h, ms[i], id, enter, leave, -1);
                    Applied.Add(group + " -> " + label);
                    return id;
                }
                Failed.Add(label + " [method not found]");
            }
            catch (Exception ex)
            {
                Exception x = ex.InnerException ?? ex;
                Failed.Add(label + " [" + x.GetType().Name + ": " + x.Message + "]");
            }
            return -1;
        }

        private static void Extra(Harmony h, string type, string method, string post)
        {
            try
            {
                h.Patch(AccessTools.DeclaredMethod(AccessTools.TypeByName(type), method), postfix: new HarmonyMethod(AccessTools.Method(typeof(WorkProbe), post)));
            }
            catch (Exception ex)
            {
                Failed.Add(type + "." + method + " items [" + ex.GetType().Name + ": " + ex.Message + "]");
            }
        }

        public static void PostCompress(bool __result, MemoryStream _uncompressedSourceStream)
        {
            if (__result && compressId >= 0)
            {
                Interlocked.Add(ref table[compressId].Items, _uncompressedSourceStream.Length);
            }
        }

        public static void PostCalc(ChunkManager __instance)
        {
            if (calcId >= 0)
            {
                Interlocked.Add(ref table[calcId].Items, __instance.viewingChunkPositionsCopy.Count + __instance.collisionChunkPositionsCopy.Count + __instance.lightingChunkPositionsCopy.Count);
            }
        }

        public static void Enter(int id)
        {
            if (!Enabled)
            {
                return;
            }
            Tls t = tls;
            if (t == null)
            {
                t = new Tls();
                tls = t;
            }
            int d = t.D;
            if (d >= MaxDepth)
            {
                t.D = 0;
                d = 0;
            }
            t.Id[d] = id;
            t.Child[d] = 0L;
            t.Wall[d] = Stopwatch.GetTimestamp();
            t.Cpu[d] = Native.ThreadCpuNs();
            t.D = d + 1;
        }

        public static void Leave(int id)
        {
            Tls t = tls;
            if (t == null)
            {
                return;
            }
            int d = t.D - 1;
            while (d >= 0 && t.Id[d] != id)
            {
                d--;
            }
            if (d < 0)
            {
                return;
            }
            long c = Native.ThreadCpuNs() - t.Cpu[d];
            long w = Stopwatch.GetTimestamp() - t.Wall[d];
            long own = c - t.Child[d];
            t.D = d;
            if (d > 0)
            {
                t.Child[d - 1] += c;
            }
            if (!Counters.On)
            {
                return;
            }
            Account(id, w, c, own);
        }

        public static void Account(int id, long wallTicks, long cpuNs, long selfNs)
        {
            Site s = table[id];
            Interlocked.Increment(ref s.N);
            Interlocked.Add(ref s.Wall, wallTicks);
            Interlocked.Add(ref s.Cpu, (cpuNs > 0L) ? cpuNs : 0L);
            Interlocked.Add(ref s.Self, (selfNs > 0L) ? selfNs : 0L);
        }

        public static int GroupOfThread(string comm)
        {
            for (int i = 0; i < Prefixes.Length; i++)
            {
                if (comm.StartsWith(Prefixes[i], StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return -1;
        }

        public static List<WorkRow> Snapshot(long[] threads, long[] cpuNs, long[] switches)
        {
            List<WorkRow> rows = new List<WorkRow>(32);
            Site[] t = table;
            for (int g = 0; g < Groups.Length; g++)
            {
                WorkRow total = new WorkRow();
                total.Group = Groups[g];
                total.Site = "(thread)";
                total.N = threads[g];
                total.WallTicks = -1L;
                total.CpuNs = cpuNs[g];
                total.SelfCpuNs = -1L;
                total.Items = switches[g];
                rows.Add(total);
                long covered = 0L;
                for (int i = 0; i < t.Length; i++)
                {
                    Site s = t[i];
                    if (s.Group != Groups[g])
                    {
                        continue;
                    }
                    WorkRow r = new WorkRow();
                    r.Group = s.Group;
                    r.Site = s.Name;
                    r.N = Interlocked.Exchange(ref s.N, 0L);
                    r.WallTicks = Interlocked.Exchange(ref s.Wall, 0L);
                    r.CpuNs = Interlocked.Exchange(ref s.Cpu, 0L);
                    r.SelfCpuNs = Interlocked.Exchange(ref s.Self, 0L);
                    r.Items = Interlocked.Exchange(ref s.Items, 0L);
                    covered += r.SelfCpuNs;
                    if (r.N > 0L)
                    {
                        rows.Add(r);
                    }
                }
                WorkRow rest = new WorkRow();
                rest.Group = Groups[g];
                rest.Site = "(rest)";
                rest.N = switches[g];
                rest.WallTicks = -1L;
                rest.CpuNs = cpuNs[g] - covered;
                rest.SelfCpuNs = rest.CpuNs;
                rows.Add(rest);
            }
            return rows;
        }
    }
}
