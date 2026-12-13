using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;

namespace ProfLog
{
    public sealed class BuffRow
    {
        public string Kind;
        public string Name;
        public string Event;
        public long N;
        public long Ticks;
    }

    public static class BuffProbe
    {
        private sealed class Acc
        {
            public int Buff;
            public int Event;
            public long N;
            public long T;
        }

        public static volatile bool Enabled = true;
        public static volatile int TopRows = 150;
        public static readonly List<string> Applied = new List<string>();
        public static readonly List<string> Failed = new List<string>();

        private static readonly object lk = new object();
        private static readonly Dictionary<BuffClass, int> buffIdx = new Dictionary<BuffClass, int>(512);
        private static readonly List<string> buffNames = new List<string>(512);
        private static readonly Dictionary<long, Acc> pairs = new Dictionary<long, Acc>(2048);

        private static readonly string[] eventNames = BuildEventNames();
        private static readonly long[] evN = new long[eventNames.Length];
        private static readonly long[] evT = new long[eventNames.Length];

        private static string[] BuildEventNames()
        {
            Array vals = Enum.GetValues(typeof(MinEventTypes));
            int max = 0;
            foreach (object v in vals)
            {
                int i = Convert.ToInt32(v);
                if (i > max)
                {
                    max = i;
                }
            }
            string[] r = new string[max + 1];
            foreach (object v in vals)
            {
                r[Convert.ToInt32(v)] = v.ToString();
            }
            for (int i = 0; i < r.Length; i++)
            {
                if (r[i] == null)
                {
                    r[i] = "ev" + i;
                }
            }
            return r;
        }

        public static void Apply(Harmony h)
        {
            try
            {
                MethodInfo m = AccessTools.DeclaredMethod(typeof(BuffClass), "FireEvent", new Type[] { typeof(MinEventTypes), typeof(MinEventParams) });
                if (m == null)
                {
                    Failed.Add("BuffClass.FireEvent [method not found]");
                }
                else
                {
                    h.Patch(m, new HarmonyMethod(AccessTools.Method(typeof(BuffProbe), "PreBuff")),
                        new HarmonyMethod(AccessTools.Method(typeof(BuffProbe), "PostBuff")));
                    Applied.Add("buff -> BuffClass.FireEvent");
                }
            }
            catch (Exception ex)
            {
                Failed.Add("BuffClass.FireEvent [" + ex.GetType().Name + ": " + ex.Message + "]");
            }

            try
            {
                MethodInfo m = AccessTools.DeclaredMethod(typeof(EntityAlive), "FireEvent", new Type[] { typeof(MinEventTypes), typeof(bool) });
                if (m == null)
                {
                    Failed.Add("EntityAlive.FireEvent [method not found]");
                }
                else
                {
                    h.Patch(m, new HarmonyMethod(AccessTools.Method(typeof(BuffProbe), "PreEv")),
                        new HarmonyMethod(AccessTools.Method(typeof(BuffProbe), "PostEv")));
                    Applied.Add("event -> EntityAlive.FireEvent");
                }
            }
            catch (Exception ex)
            {
                Failed.Add("EntityAlive.FireEvent [" + ex.GetType().Name + ": " + ex.Message + "]");
            }
        }

        public static void PreBuff(out long __state)
        {
            __state = (Enabled && Counters.On && Counters.IsMain()) ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void PostBuff(BuffClass __instance, MinEventTypes _eventType, long __state)
        {
            if (__state == 0L || __instance == null)
            {
                return;
            }
            long dt = Stopwatch.GetTimestamp() - __state;
            if (dt < 0L)
            {
                dt = 0L;
            }
            int ev = (int)_eventType;
            lock (lk)
            {
                int bi;
                if (!buffIdx.TryGetValue(__instance, out bi))
                {
                    bi = buffNames.Count;
                    buffIdx[__instance] = bi;
                    buffNames.Add(__instance.Name ?? "?");
                }
                long key = ((long)bi << 16) | (uint)(ev & 0xFFFF);
                Acc a;
                if (!pairs.TryGetValue(key, out a))
                {
                    a = new Acc();
                    a.Buff = bi;
                    a.Event = ev;
                    pairs[key] = a;
                }
                a.N++;
                a.T += dt;
            }
        }

        public static void PreEv(out long __state)
        {
            __state = (Enabled && Counters.On && Counters.IsMain()) ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void PostEv(MinEventTypes _eventType, long __state)
        {
            if (__state == 0L)
            {
                return;
            }
            int ev = (int)_eventType;
            if (ev < 0 || ev >= evN.Length)
            {
                return;
            }
            long dt = Stopwatch.GetTimestamp() - __state;
            Interlocked.Increment(ref evN[ev]);
            if (dt > 0L)
            {
                Interlocked.Add(ref evT[ev], dt);
            }
        }

        private static string EventName(int ev)
        {
            return (ev >= 0 && ev < eventNames.Length) ? eventNames[ev] : "ev" + ev;
        }

        public static List<BuffRow> Snapshot()
        {
            List<BuffRow> rows = new List<BuffRow>(256);
            List<Acc> taken = new List<Acc>(512);
            lock (lk)
            {
                foreach (KeyValuePair<long, Acc> kv in pairs)
                {
                    Acc a = kv.Value;
                    if (a.N == 0L)
                    {
                        continue;
                    }
                    Acc c = new Acc();
                    c.Buff = a.Buff;
                    c.Event = a.Event;
                    c.N = a.N;
                    c.T = a.T;
                    taken.Add(c);
                    a.N = 0L;
                    a.T = 0L;
                }
                taken.Sort((x, y) => y.T.CompareTo(x.T));
                int limit = Math.Min(taken.Count, Math.Max(1, TopRows));
                for (int i = 0; i < limit; i++)
                {
                    BuffRow r = new BuffRow();
                    r.Kind = "buff";
                    r.Name = buffNames[taken[i].Buff];
                    r.Event = EventName(taken[i].Event);
                    r.N = taken[i].N;
                    r.Ticks = taken[i].T;
                    rows.Add(r);
                }
                if (taken.Count > limit)
                {
                    long on = 0L;
                    long ot = 0L;
                    for (int i = limit; i < taken.Count; i++)
                    {
                        on += taken[i].N;
                        ot += taken[i].T;
                    }
                    BuffRow r = new BuffRow();
                    r.Kind = "buff";
                    r.Name = "(other " + (taken.Count - limit) + ")";
                    r.Event = "*";
                    r.N = on;
                    r.Ticks = ot;
                    rows.Add(r);
                }
            }
            for (int ev = 0; ev < evN.Length; ev++)
            {
                long c = Interlocked.Exchange(ref evN[ev], 0L);
                long t = Interlocked.Exchange(ref evT[ev], 0L);
                if (c == 0L)
                {
                    continue;
                }
                BuffRow r = new BuffRow();
                r.Kind = "event";
                r.Name = "EntityAlive.FireEvent";
                r.Event = EventName(ev);
                r.N = c;
                r.Ticks = t;
                rows.Add(r);
            }
            return rows;
        }
    }
}
