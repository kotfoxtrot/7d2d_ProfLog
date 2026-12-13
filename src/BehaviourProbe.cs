using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace ProfLog
{
    public sealed class BehaviourRow
    {
        public string Group;
        public string Key;
        public string Message;
        public long N;
        public long Ticks;
    }

    public static class BehaviourProbe
    {
        public const int FamilyCount = 10;
        public const int FamTick = 9;

        public static readonly string[] FamilyNames =
        {
            "Entity.Update", "Entity.FixedUpdate", "Entity.LateUpdate",
            "Avatar.Update", "Avatar.FixedUpdate", "Avatar.LateUpdate",
            "EModel.Update", "EModel.FixedUpdate", "EModel.LateUpdate",
            "World.TickEntity"
        };

        public static readonly string[] BucketNames =
        {
            "player", "zombie", "bandit", "enemyanimal", "animal", "drone", "npc",
            "vehicle", "turret", "item", "fallingblock", "container", "other"
        };

        private const int Buckets = 13;
        private const int BOther = 12;

        private static readonly string[] Messages = { "Update", "FixedUpdate", "LateUpdate" };

        public static volatile bool Enabled = true;
        public static int EntityPatched;
        public static readonly List<string> EntityFailed = new List<string>();

        private static readonly long[] ticks = new long[FamilyCount * Buckets];
        private static readonly long[] calls = new long[FamilyCount * Buckets];
        private static readonly long[] frameFam = new long[FamilyCount];
        private static readonly int[] depth = new int[9];
        private static readonly long[] start = new long[9];
        private static readonly Dictionary<Type, int> bucketCache = new Dictionary<Type, int>(64);

        private static Harmony harmony;

        public static void ApplyEntityFamilies(Harmony h)
        {
            harmony = h;
            Assembly asm = typeof(Entity).Assembly;
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t == null || t.IsGenericTypeDefinition)
                {
                    continue;
                }
                int root;
                if (typeof(Entity).IsAssignableFrom(t))
                {
                    root = 0;
                }
                else if (typeof(AvatarController).IsAssignableFrom(t))
                {
                    root = 1;
                }
                else if (typeof(EModelBase).IsAssignableFrom(t))
                {
                    root = 2;
                }
                else
                {
                    continue;
                }
                for (int m = 0; m < Messages.Length; m++)
                {
                    MethodInfo mi = DeclaredMessage(t, Messages[m]);
                    if (mi == null)
                    {
                        continue;
                    }
                    string suffix = "" + "EAM"[root] + m;
                    try
                    {
                        MethodInfo pre = AccessTools.Method(typeof(BehaviourProbe), "Pre" + suffix);
                        MethodInfo post = AccessTools.Method(typeof(BehaviourProbe), "Post" + suffix);
                        h.Patch(mi, new HarmonyMethod(pre), new HarmonyMethod(post));
                        EntityPatched++;
                    }
                    catch (Exception ex)
                    {
                        EntityFailed.Add(t.Name + "." + Messages[m] + " [" + ex.GetType().Name + ": " + ex.Message + "]");
                    }
                }
            }
            try
            {
                MethodInfo tick = AccessTools.DeclaredMethod(typeof(World), "TickEntity", new Type[] { typeof(Entity), typeof(float) });
                if (tick != null)
                {
                    h.Patch(tick, new HarmonyMethod(AccessTools.Method(typeof(BehaviourProbe), "PreTick")),
                        new HarmonyMethod(AccessTools.Method(typeof(BehaviourProbe), "PostTick")));
                    EntityPatched++;
                }
                else
                {
                    EntityFailed.Add("World.TickEntity [method not found]");
                }
            }
            catch (Exception ex)
            {
                EntityFailed.Add("World.TickEntity [" + ex.GetType().Name + ": " + ex.Message + "]");
            }
        }

        private static MethodInfo DeclaredMessage(Type t, string name)
        {
            try
            {
                MethodInfo mi = t.GetMethod(name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (mi == null || mi.IsAbstract || mi.ContainsGenericParameters || mi.GetMethodBody() == null)
                {
                    return null;
                }
                return mi;
            }
            catch
            {
                return null;
            }
        }

        private static int Bucket(Entity e)
        {
            if (e == null)
            {
                return BOther;
            }
            Type t = e.GetType();
            int b;
            if (bucketCache.TryGetValue(t, out b))
            {
                return b;
            }
            if (e is EntityPlayer)
            {
                b = 0;
            }
            else if (e is EntityZombie)
            {
                b = 1;
            }
            else if (e is EntityBandit)
            {
                b = 2;
            }
            else if (e is EntityEnemyAnimal || e is EntityFlying)
            {
                b = 3;
            }
            else if (e is EntityAnimal)
            {
                b = 4;
            }
            else if (e is EntityDrone)
            {
                b = 5;
            }
            else if (e is EntityNPC)
            {
                b = 6;
            }
            else if (e is EntityVehicle)
            {
                b = 7;
            }
            else if (e is EntityTurret)
            {
                b = 8;
            }
            else if (e is EntityItem)
            {
                b = 9;
            }
            else if (e is EntityFallingBlock || e is EntityFallingBlocks)
            {
                b = 10;
            }
            else if (e is EntityContainerAbs || e is EntitySupplyCrate)
            {
                b = 11;
            }
            else
            {
                b = BOther;
            }
            bucketCache[t] = b;
            return b;
        }

        private static void Enter(int f)
        {
            if (depth[f]++ == 0 && Enabled)
            {
                start[f] = Stopwatch.GetTimestamp();
            }
        }

        private static void Leave(int f, Entity e)
        {
            int d = --depth[f];
            if (d != 0)
            {
                if (d < 0)
                {
                    depth[f] = 0;
                }
                return;
            }
            if (!Enabled || !Counters.On)
            {
                return;
            }
            long dt = Stopwatch.GetTimestamp() - start[f];
            if (dt < 0L)
            {
                dt = 0L;
            }
            int k = f * Buckets + Bucket(e);
            Interlocked.Add(ref ticks[k], dt);
            Interlocked.Increment(ref calls[k]);
            frameFam[f] += dt;
        }

        public static void PreE0() { Enter(0); }
        public static void PostE0(Entity __instance) { Leave(0, __instance); }
        public static void PreE1() { Enter(1); }
        public static void PostE1(Entity __instance) { Leave(1, __instance); }
        public static void PreE2() { Enter(2); }
        public static void PostE2(Entity __instance) { Leave(2, __instance); }

        public static void PreA0() { Enter(3); }
        public static void PostA0(AvatarController __instance) { Leave(3, (__instance != null) ? __instance.entity : null); }
        public static void PreA1() { Enter(4); }
        public static void PostA1(AvatarController __instance) { Leave(4, (__instance != null) ? __instance.entity : null); }
        public static void PreA2() { Enter(5); }
        public static void PostA2(AvatarController __instance) { Leave(5, (__instance != null) ? __instance.entity : null); }

        public static void PreM0() { Enter(6); }
        public static void PostM0(EModelBase __instance) { Leave(6, (__instance != null) ? __instance.entity : null); }
        public static void PreM1() { Enter(7); }
        public static void PostM1(EModelBase __instance) { Leave(7, (__instance != null) ? __instance.entity : null); }
        public static void PreM2() { Enter(8); }
        public static void PostM2(EModelBase __instance) { Leave(8, (__instance != null) ? __instance.entity : null); }

        public static void PreTick(out long __state)
        {
            __state = (Enabled && Counters.On) ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void PostTick(Entity e, long __state)
        {
            if (__state == 0L)
            {
                return;
            }
            long dt = Stopwatch.GetTimestamp() - __state;
            if (dt < 0L)
            {
                dt = 0L;
            }
            int k = FamTick * Buckets + Bucket(e);
            Interlocked.Add(ref ticks[k], dt);
            Interlocked.Increment(ref calls[k]);
            frameFam[FamTick] += dt;
        }

        public static void ResetFrame()
        {
            Array.Clear(frameFam, 0, frameFam.Length);
            for (int i = 0; i < depth.Length; i++)
            {
                depth[i] = 0;
            }
            for (int i = 0; i < sdepth.Length; i++)
            {
                sdepth[i] = 0;
            }
            ScriptsMainThreadWork();
        }

        public static void CopyFrame(long[] dst)
        {
            Array.Copy(frameFam, dst, Math.Min(dst.Length, frameFam.Length));
        }

        public static long[] FamilyTotals(List<BehaviourRow> rows)
        {
            long[] t = new long[FamilyCount];
            if (rows == null)
            {
                return t;
            }
            for (int i = 0; i < rows.Count; i++)
            {
                BehaviourRow r = rows[i];
                if (r.Group != "entity")
                {
                    continue;
                }
                int f = Array.IndexOf(FamilyNames, r.Message);
                if (f >= 0)
                {
                    t[f] += r.Ticks;
                }
            }
            return t;
        }

        public static List<BehaviourRow> Snapshot()
        {
            List<BehaviourRow> rows = new List<BehaviourRow>(64);
            for (int f = 0; f < FamilyCount; f++)
            {
                for (int b = 0; b < Buckets; b++)
                {
                    int k = f * Buckets + b;
                    long n = Interlocked.Exchange(ref calls[k], 0L);
                    long tk = Interlocked.Exchange(ref ticks[k], 0L);
                    if (n == 0L && tk == 0L)
                    {
                        continue;
                    }
                    BehaviourRow r = new BehaviourRow();
                    r.Group = "entity";
                    r.Key = BucketNames[b];
                    r.Message = FamilyNames[f];
                    r.N = n;
                    r.Ticks = tk;
                    rows.Add(r);
                }
            }
            SnapshotScripts(rows);
            return rows;
        }

        private sealed class ScriptTarget
        {
            public MethodInfo Method;
            public int Msg;
            public string Key;
            public bool Patched;
        }

        public static volatile bool ScriptsWanted;
        public static bool ScriptsActive;
        public static string ScriptsState = "off";
        public static volatile int ScriptsBudgetMs = 4;

        private static readonly int[] sdepth = new int[3];
        private static readonly long[] sstart = new long[3];
        private static readonly Dictionary<MethodBase, int> scriptIndex = new Dictionary<MethodBase, int>(512);
        private static ScriptTarget[] scriptTargets;
        private static long[] scriptTicks = new long[0];
        private static long[] scriptCalls = new long[0];
        private static int scriptCursor;
        private static int scriptFailed;
        private static readonly object scriptLock = new object();

        private static bool SkipAssembly(Assembly a)
        {
            string n;
            try
            {
                n = a.GetName().Name;
            }
            catch
            {
                return true;
            }
            return n.StartsWith("System", StringComparison.Ordinal)
                || n.StartsWith("Mono.", StringComparison.Ordinal)
                || n == "mscorlib" || n == "netstandard"
                || n.StartsWith("UnityEngine", StringComparison.Ordinal)
                || n.StartsWith("Unity.", StringComparison.Ordinal)
                || n.StartsWith("Microsoft", StringComparison.Ordinal)
                || n == "0Harmony" || n == "ProfLog"
                || n.StartsWith("Harmony", StringComparison.Ordinal);
        }

        private static ScriptTarget[] EnumerateScripts()
        {
            List<ScriptTarget> list = new List<ScriptTarget>(512);
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int a = 0; a < asms.Length; a++)
            {
                if (SkipAssembly(asms[a]))
                {
                    continue;
                }
                Type[] types;
                try
                {
                    types = asms[a].GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types;
                }
                catch
                {
                    continue;
                }
                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null || t.IsGenericTypeDefinition || t.ContainsGenericParameters)
                    {
                        continue;
                    }
                    if (!typeof(MonoBehaviour).IsAssignableFrom(t))
                    {
                        continue;
                    }
                    if (typeof(Entity).IsAssignableFrom(t) || typeof(AvatarController).IsAssignableFrom(t)
                        || typeof(EModelBase).IsAssignableFrom(t) || t == typeof(GameManager))
                    {
                        continue;
                    }
                    for (int m = 0; m < Messages.Length; m++)
                    {
                        MethodInfo mi = DeclaredMessage(t, Messages[m]);
                        if (mi == null)
                        {
                            continue;
                        }
                        ScriptTarget st = new ScriptTarget();
                        st.Method = mi;
                        st.Msg = m;
                        st.Key = t.FullName;
                        list.Add(st);
                    }
                }
            }
            return list.ToArray();
        }

        public static string RequestScripts(bool on)
        {
            lock (scriptLock)
            {
                if (on && scriptTargets == null)
                {
                    ScriptTarget[] st = EnumerateScripts();
                    long[] tk = new long[st.Length];
                    long[] cl = new long[st.Length];
                    scriptTicks = tk;
                    scriptCalls = cl;
                    scriptTargets = st;
                }
                scriptCursor = 0;
                ScriptsWanted = on;
                ScriptsState = (on ? "patching " : "unpatching ") + ((scriptTargets != null) ? scriptTargets.Length : 0) + " methods, " + ScriptsBudgetMs + "ms per frame";
                return ScriptsState;
            }
        }

        private static void ScriptsMainThreadWork()
        {
            ScriptTarget[] st = scriptTargets;
            if (st == null || harmony == null)
            {
                return;
            }
            bool want = ScriptsWanted;
            if (scriptCursor >= st.Length)
            {
                return;
            }
            long budget = Stopwatch.Frequency * ScriptsBudgetMs / 1000L;
            long t0 = Stopwatch.GetTimestamp();
            MethodInfo pre = null;
            MethodInfo post = null;
            while (scriptCursor < st.Length && Stopwatch.GetTimestamp() - t0 < budget)
            {
                ScriptTarget t = st[scriptCursor];
                try
                {
                    pre = AccessTools.Method(typeof(BehaviourProbe), "SPre" + t.Msg);
                    post = AccessTools.Method(typeof(BehaviourProbe), "SPost" + t.Msg);
                    if (want && !t.Patched)
                    {
                        scriptIndex[t.Method] = scriptCursor;
                        harmony.Patch(t.Method, new HarmonyMethod(pre), new HarmonyMethod(post));
                        t.Patched = true;
                    }
                    else if (!want && t.Patched)
                    {
                        harmony.Unpatch(t.Method, pre);
                        harmony.Unpatch(t.Method, post);
                        t.Patched = false;
                    }
                }
                catch
                {
                    scriptFailed++;
                }
                scriptCursor++;
            }
            if (scriptCursor >= st.Length)
            {
                ScriptsActive = want;
                int patched = 0;
                for (int i = 0; i < st.Length; i++)
                {
                    if (st[i].Patched)
                    {
                        patched++;
                    }
                }
                ScriptsState = (want ? "on" : "off") + ", patched=" + patched + "/" + st.Length + " failed=" + scriptFailed;
                EventLog.Add("scripts_probe", ScriptsState, -1.0);
            }
        }

        private static void SEnter(int m)
        {
            if (sdepth[m]++ == 0)
            {
                sstart[m] = Stopwatch.GetTimestamp();
            }
        }

        private static void SLeave(int m, MethodBase orig)
        {
            int d = --sdepth[m];
            if (d != 0)
            {
                if (d < 0)
                {
                    sdepth[m] = 0;
                }
                return;
            }
            if (!Counters.On || orig == null)
            {
                return;
            }
            int idx;
            if (!scriptIndex.TryGetValue(orig, out idx))
            {
                return;
            }
            long dt = Stopwatch.GetTimestamp() - sstart[m];
            long[] tk = scriptTicks;
            long[] cl = scriptCalls;
            if (idx < tk.Length && dt >= 0L)
            {
                Interlocked.Add(ref tk[idx], dt);
                Interlocked.Increment(ref cl[idx]);
            }
        }

        public static void SPre0() { SEnter(0); }
        public static void SPost0(MethodBase __originalMethod) { SLeave(0, __originalMethod); }
        public static void SPre1() { SEnter(1); }
        public static void SPost1(MethodBase __originalMethod) { SLeave(1, __originalMethod); }
        public static void SPre2() { SEnter(2); }
        public static void SPost2(MethodBase __originalMethod) { SLeave(2, __originalMethod); }

        private static void SnapshotScripts(List<BehaviourRow> rows)
        {
            ScriptTarget[] st = scriptTargets;
            if (st == null)
            {
                return;
            }
            long[] tk = scriptTicks;
            long[] cl = scriptCalls;
            for (int i = 0; i < st.Length && i < tk.Length; i++)
            {
                long n = Interlocked.Exchange(ref cl[i], 0L);
                long t = Interlocked.Exchange(ref tk[i], 0L);
                if (n == 0L)
                {
                    continue;
                }
                BehaviourRow r = new BehaviourRow();
                r.Group = "script";
                r.Key = st[i].Key;
                r.Message = Messages[st[i].Msg];
                r.N = n;
                r.Ticks = t;
                rows.Add(r);
            }
        }
    }
}
