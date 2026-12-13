using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;

namespace ProfLog
{
    public sealed class NetRow
    {
        public string Dir;
        public string Type;
        public long N;
        public long Bytes;
        public long Ticks;
    }

    public static class NetProbe
    {
        public struct PState
        {
            public long T;
            public long Pos;
        }

        private const int MaxId = 1024;
        private const int Dirs = 3;
        private static readonly string[] DirNames = { "recv_parse", "process", "send_serialize" };

        public static volatile bool Enabled = true;
        public static readonly List<string> Applied = new List<string>();
        public static readonly List<string> Failed = new List<string>();

        private static readonly long[] n = new long[Dirs * MaxId];
        private static readonly long[] bytes = new long[Dirs * MaxId];
        private static readonly long[] ticks = new long[Dirs * MaxId];

        public static void Apply(Harmony h)
        {
            try
            {
                MethodInfo parse = AccessTools.Method(typeof(NetPackageManager), "ParsePackage");
                if (parse == null)
                {
                    Failed.Add("NetPackageManager.ParsePackage [method not found]");
                }
                else
                {
                    h.Patch(parse, new HarmonyMethod(AccessTools.Method(typeof(NetProbe), "PreParse")),
                        new HarmonyMethod(AccessTools.Method(typeof(NetProbe), "PostParse")));
                    Applied.Add("recv_parse -> NetPackageManager.ParsePackage");
                }
            }
            catch (Exception ex)
            {
                Failed.Add("NetPackageManager.ParsePackage [" + ex.GetType().Name + ": " + ex.Message + "]");
            }

            try
            {
                MethodInfo write = AccessTools.Method(typeof(NetConnectionSimple), "WriteToPackageStagingStream");
                if (write == null)
                {
                    Failed.Add("NetConnectionSimple.WriteToPackageStagingStream [method not found]");
                }
                else
                {
                    h.Patch(write, new HarmonyMethod(AccessTools.Method(typeof(NetProbe), "PreWrite")),
                        new HarmonyMethod(AccessTools.Method(typeof(NetProbe), "PostWrite")));
                    Applied.Add("send_serialize -> NetConnectionSimple.WriteToPackageStagingStream");
                }
            }
            catch (Exception ex)
            {
                Failed.Add("NetConnectionSimple.WriteToPackageStagingStream [" + ex.GetType().Name + ": " + ex.Message + "]");
            }

            try
            {
                MethodInfo proc = AccessTools.Method(typeof(ConnectionManager), "ProcessPackages");
                if (proc == null)
                {
                    Failed.Add("ConnectionManager.ProcessPackages [method not found]");
                }
                else
                {
                    replaced = 0;
                    h.Patch(proc, transpiler: new HarmonyMethod(AccessTools.Method(typeof(NetProbe), "ProcessTranspiler")));
                    if (replaced > 0)
                    {
                        Applied.Add("process -> ConnectionManager.ProcessPackages [transpiler, " + replaced + " call site]");
                    }
                    else
                    {
                        Failed.Add("ConnectionManager.ProcessPackages [ProcessPackage call not found]");
                    }
                }
            }
            catch (Exception ex)
            {
                Failed.Add("ConnectionManager.ProcessPackages [" + ex.GetType().Name + ": " + ex.Message + "]");
            }
        }

        private static int replaced;

        public static IEnumerable<CodeInstruction> ProcessTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo target = AccessTools.Method(typeof(NetPackage), "ProcessPackage", new Type[] { typeof(World), typeof(GameManager) });
            MethodInfo repl = AccessTools.Method(typeof(NetProbe), "Process");
            foreach (CodeInstruction ci in instructions)
            {
                if (target != null && (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo mi && mi == target)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = repl;
                    replaced++;
                }
                yield return ci;
            }
        }

        private static int SafeId(NetPackage p)
        {
            try
            {
                int id = p.PackageId;
                return (id >= 0 && id < MaxId) ? id : MaxId - 1;
            }
            catch
            {
                return MaxId - 1;
            }
        }

        private static void Acc(int dir, int id, long b, long t)
        {
            int k = dir * MaxId + id;
            Interlocked.Increment(ref n[k]);
            if (b > 0L)
            {
                Interlocked.Add(ref bytes[k], b);
            }
            if (t > 0L)
            {
                Interlocked.Add(ref ticks[k], t);
            }
        }

        public static void Process(NetPackage p, World w, GameManager g)
        {
            if (!Enabled || !Counters.On || p == null)
            {
                p.ProcessPackage(w, g);
                return;
            }
            int id = SafeId(p);
            long t0 = Stopwatch.GetTimestamp();
            try
            {
                p.ProcessPackage(w, g);
            }
            finally
            {
                Acc(1, id, 0L, Stopwatch.GetTimestamp() - t0);
            }
        }

        public static void PreParse(PooledBinaryReader _reader, out PState __state)
        {
            __state.T = 0L;
            __state.Pos = -1L;
            if (!Enabled || !Counters.On)
            {
                return;
            }
            __state.T = Stopwatch.GetTimestamp();
            try
            {
                __state.Pos = _reader.BaseStream.Position;
            }
            catch
            {
                __state.Pos = -1L;
            }
        }

        public static void PostParse(PooledBinaryReader _reader, NetPackage __result, PState __state)
        {
            if (__state.T == 0L || __result == null)
            {
                return;
            }
            long dt = Stopwatch.GetTimestamp() - __state.T;
            long b = 0L;
            if (__state.Pos >= 0L)
            {
                try
                {
                    b = _reader.BaseStream.Position - __state.Pos;
                }
                catch
                {
                    b = 0L;
                }
            }
            Acc(0, SafeId(__result), b, dt);
        }

        public static void PreWrite(out long __state)
        {
            __state = (Enabled && Counters.On) ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void PostWrite(NetPackage package, int __result, long __state)
        {
            if (__state == 0L || package == null)
            {
                return;
            }
            Acc(2, SafeId(package), __result, Stopwatch.GetTimestamp() - __state);
        }

        private static string TypeName(int id)
        {
            if (id == MaxId - 1)
            {
                return "unknown_or_overflow";
            }
            try
            {
                Type[] map = NetPackageManager.packageIdToClass;
                if (map != null && id < map.Length && map[id] != null)
                {
                    return map[id].Name;
                }
            }
            catch
            {
            }
            return "id" + id;
        }

        public static List<NetRow> Snapshot()
        {
            List<NetRow> rows = new List<NetRow>(128);
            for (int d = 0; d < Dirs; d++)
            {
                for (int id = 0; id < MaxId; id++)
                {
                    int k = d * MaxId + id;
                    long c = Interlocked.Exchange(ref n[k], 0L);
                    long b = Interlocked.Exchange(ref bytes[k], 0L);
                    long t = Interlocked.Exchange(ref ticks[k], 0L);
                    if (c == 0L)
                    {
                        continue;
                    }
                    NetRow r = new NetRow();
                    r.Dir = DirNames[d];
                    r.Type = TypeName(id);
                    r.N = c;
                    r.Bytes = b;
                    r.Ticks = t;
                    rows.Add(r);
                }
            }
            return rows;
        }
    }
}
