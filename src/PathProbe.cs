using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using GamePath;
using HarmonyLib;
using Pathfinding;

namespace ProfLog
{
    public sealed class PathRow
    {
        public string Task;
        public string Entity;
        public long Requests;
        public long Replaced;
        public long Started;
        public long Done;
        public long Complete;
        public long Partial;
        public long Error;
        public long CpuNs;
        public long WallTicks;
        public long MaxWallTicks;
        public long Nodes;
        public long Points;
        public long LengthDm;
        public long GameWaitTicks;
        public long ThreadWaitTicks;
    }

    public static class PathProbe
    {
        private sealed class Req
        {
            public PathRow Row;
            public long Queued;
        }

        public static volatile bool Enabled = true;
        public static readonly List<string> Applied = new List<string>();
        public static readonly List<string> Failed = new List<string>();

        private static readonly object gate = new object();
        private static Dictionary<string, PathRow> rows = new Dictionary<string, PathRow>(64);
        private static readonly Dictionary<Path, Req> live = new Dictionary<Path, Req>(64);
        private static readonly Dictionary<int, long> waiting = new Dictionary<int, long>(256);
        private static AccessTools.FieldRef<Path, int> searched;
        private static PathInfo current;

        [ThreadStatic]
        private static Path active;
        [ThreadStatic]
        private static long activeWall;
        [ThreadStatic]
        private static long activeCpu;

        public static void Apply(Harmony h)
        {
            searched = AccessTools.FieldRefAccess<Path, int>("searchedNodes");
            MethodInfo[] ms = typeof(ASPPathFinderThread).GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < ms.Length; i++)
            {
                if (ms[i].Name == "FindPath")
                {
                    Hook(h, ms[i], "ASPPathFinderThread.FindPath/" + ms[i].GetParameters().Length, (ms[i].GetParameters().Length == 1) ? "PreFindInfo" : "PreFind", null);
                }
            }
            Hook(h, AccessTools.DeclaredMethod(typeof(ASPPathFinder), "Calculate"), "ASPPathFinder.Calculate", "PreCalculate", "PostCalculate");
            Hook(h, AccessTools.DeclaredMethod(typeof(AstarPath), "StartPath"), "AstarPath.StartPath", "PreStartPath", null);
            Hook(h, AccessTools.DeclaredMethod(typeof(Path), "PrepareBase"), "Path.PrepareBase", "PrePrepare", null);
            Hook(h, AccessTools.DeclaredMethod(AccessTools.TypeByName("Pathfinding.PathReturnQueue"), "Enqueue"), "PathReturnQueue.Enqueue", "PreReturn", null);
        }

        private static void Hook(Harmony h, MethodInfo m, string label, string pre, string post)
        {
            try
            {
                if (m == null)
                {
                    Failed.Add(label + " [method not found]");
                    return;
                }
                h.Patch(m, new HarmonyMethod(AccessTools.Method(typeof(PathProbe), pre)),
                    (post != null) ? new HarmonyMethod(AccessTools.Method(typeof(PathProbe), post)) : null);
                Applied.Add(label);
            }
            catch (Exception ex)
            {
                Failed.Add(label + " [" + ex.GetType().Name + ": " + ex.Message + "]");
            }
        }

        private static PathRow RowOf(EAIBase task, Entity e)
        {
            string t = (task != null) ? task.GetType().Name : "(none)";
            string b = BehaviourProbe.BucketNames[BehaviourProbe.Bucket(e)];
            return RowOf(t, b);
        }

        private static PathRow RowOf(string t, string b)
        {
            string key = t + "\t" + b;
            PathRow r;
            if (!rows.TryGetValue(key, out r))
            {
                r = new PathRow();
                r.Task = t;
                r.Entity = b;
                rows[key] = r;
            }
            return r;
        }

        private static void Request(ASPPathFinderThread q, EntityAlive e, EAIBase task)
        {
            if (!Enabled || !Counters.On || e == null || !Counters.IsMain())
            {
                return;
            }
            lock (gate)
            {
                PathRow r = RowOf(task, e);
                r.Requests++;
                if (q.entityWaitQueue.hashSet.Contains(e.entityId))
                {
                    r.Replaced++;
                    return;
                }
                if (waiting.Count > 4096)
                {
                    waiting.Clear();
                }
                waiting[e.entityId] = Stopwatch.GetTimestamp();
            }
        }

        public static void PreFind(ASPPathFinderThread __instance, EntityAlive _entity, EAIBase _aiTask)
        {
            Request(__instance, _entity, _aiTask);
        }

        public static void PreFindInfo(ASPPathFinderThread __instance, PathInfo _pathInfo)
        {
            if (_pathInfo != null)
            {
                Request(__instance, _pathInfo.entity, _pathInfo.aiTask);
            }
        }

        public static void PreCalculate(ASPPathFinder __instance)
        {
            current = Counters.IsMain() ? __instance.pathInfo : null;
        }

        public static void PostCalculate()
        {
            current = null;
        }

        public static void PreStartPath(Path path)
        {
            if (!Enabled || !Counters.On || path == null)
            {
                return;
            }
            PathInfo pi = Counters.IsMain() ? current : null;
            long now = Stopwatch.GetTimestamp();
            lock (gate)
            {
                Req q = new Req();
                q.Queued = now;
                if (pi != null && (object)pi.entity != null)
                {
                    q.Row = RowOf(pi.aiTask, pi.entity);
                    long since;
                    if (waiting.TryGetValue(pi.entity.entityId, out since))
                    {
                        waiting.Remove(pi.entity.entityId);
                        q.Row.GameWaitTicks += now - since;
                    }
                }
                else
                {
                    q.Row = RowOf("(direct)", "-");
                }
                q.Row.Started++;
                if (live.Count > 8192)
                {
                    live.Clear();
                }
                live[path] = q;
            }
        }

        public static void PrePrepare(Path __instance)
        {
            if (!Enabled)
            {
                active = null;
                return;
            }
            active = __instance;
            activeWall = Stopwatch.GetTimestamp();
            activeCpu = Native.ThreadCpuNs();
        }

        public static void PreReturn(Path path)
        {
            if (path == null || !ReferenceEquals(active, path))
            {
                return;
            }
            active = null;
            long cpu = Native.ThreadCpuNs() - activeCpu;
            long wall = Stopwatch.GetTimestamp() - activeWall;
            if (!Counters.On)
            {
                return;
            }
            int nodes = searched(path);
            PathCompleteState st = path.CompleteState;
            List<UnityEngine.Vector3> v = path.vectorPath;
            int points = (v != null) ? v.Count : 0;
            float len = (st != PathCompleteState.Error && points > 1) ? path.GetTotalLength() : 0f;
            WorkProbe.Account(WorkProbe.PathId, wall, cpu, cpu);
            lock (gate)
            {
                Req q;
                PathRow r;
                if (live.TryGetValue(path, out q))
                {
                    live.Remove(path);
                    PathRow cur;
                    r = rows.TryGetValue(q.Row.Task + "\t" + q.Row.Entity, out cur) ? cur : RowOf(q.Row.Task, q.Row.Entity);
                    r.ThreadWaitTicks += Math.Max(0L, activeWall - q.Queued);
                }
                else
                {
                    r = RowOf("(unknown)", "-");
                }
                r.Done++;
                r.CpuNs += cpu;
                r.WallTicks += wall;
                r.MaxWallTicks = Math.Max(r.MaxWallTicks, wall);
                r.Nodes += nodes;
                r.Points += points;
                r.LengthDm += (long)(len * 10f);
                if (st == PathCompleteState.Complete)
                {
                    r.Complete++;
                }
                else if (st == PathCompleteState.Partial)
                {
                    r.Partial++;
                }
                else
                {
                    r.Error++;
                }
            }
        }

        public static List<PathRow> Snapshot()
        {
            lock (gate)
            {
                List<PathRow> o = new List<PathRow>(rows.Values);
                rows = new Dictionary<string, PathRow>(64);
                o.Sort((a, b) => b.CpuNs.CompareTo(a.CpuNs));
                return o;
            }
        }
    }
}
