using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace ProfLog
{
    public struct EventRec
    {
        public long Ticks;
        public string Name;
        public string Detail;
        public double Ms;
    }

    public static class EventLog
    {
        private const int RecentMax = 40;

        public static volatile bool Enabled = true;
        public static readonly List<string> Applied = new List<string>();
        public static readonly List<string> Failed = new List<string>();

        private static readonly ConcurrentQueue<EventRec> queue = new ConcurrentQueue<EventRec>();
        private static readonly EventRec[] recent = new EventRec[RecentMax];
        private static int recentHead;
        private static readonly object recentLock = new object();

        public static void Add(string name, string detail, double ms)
        {
            if (!Enabled)
            {
                return;
            }
            EventRec r;
            r.Ticks = Stopwatch.GetTimestamp();
            r.Name = name;
            r.Detail = detail ?? "";
            r.Ms = ms;
            queue.Enqueue(r);
            lock (recentLock)
            {
                recent[recentHead % RecentMax] = r;
                recentHead++;
            }
        }

        public static int Drain(Action<EventRec> write)
        {
            int n = 0;
            EventRec r;
            while (queue.TryDequeue(out r))
            {
                write(r);
                n++;
            }
            return n;
        }

        public static EventRec[] Recent(int max)
        {
            lock (recentLock)
            {
                int n = Math.Min(Math.Min(max, RecentMax), recentHead);
                EventRec[] o = new EventRec[n];
                for (int i = 0; i < n; i++)
                {
                    o[i] = recent[(recentHead - 1 - i) % RecentMax];
                }
                return o;
            }
        }

        private static void Patch(Harmony h, Type t, string method, Type[] args, string pre, string post, string label)
        {
            try
            {
                MethodInfo m = (args != null) ? AccessTools.DeclaredMethod(t, method, args) : AccessTools.DeclaredMethod(t, method);
                if (m == null)
                {
                    Failed.Add(label + " [method not found]");
                    return;
                }
                HarmonyMethod hp = (pre != null) ? new HarmonyMethod(AccessTools.Method(typeof(EventLog), pre)) : null;
                HarmonyMethod hq = (post != null) ? new HarmonyMethod(AccessTools.Method(typeof(EventLog), post)) : null;
                h.Patch(m, hp, hq);
                Applied.Add(label);
            }
            catch (Exception ex)
            {
                Failed.Add(label + " [" + ex.GetType().Name + ": " + ex.Message + "]");
            }
        }

        public static void Apply(Harmony h)
        {
            Patch(h, typeof(AIDirectorBloodMoonComponent), "StartBloodMoon", null, null, "PostBloodMoonStart", "AIDirectorBloodMoonComponent.StartBloodMoon");
            Patch(h, typeof(AIDirectorBloodMoonComponent), "EndBloodMoon", null, null, "PostBloodMoonEnd", "AIDirectorBloodMoonComponent.EndBloodMoon");
            Patch(h, typeof(AIDirectorWanderingHordeComponent), "StartSpawning", null, null, "PostHorde", "AIDirectorWanderingHordeComponent.StartSpawning");
            Patch(h, typeof(SdtdConsole), "executeCommand", new Type[] { typeof(string), typeof(CommandSenderInfo) }, "PreCmd", "PostCmd", "SdtdConsole.executeCommand");

            try
            {
                ModEvents.PlayerSpawnedInWorld.RegisterHandler(OnSpawned);
                ModEvents.PlayerDisconnected.RegisterHandler(OnDisconnected);
                Applied.Add("ModEvents.PlayerSpawnedInWorld, ModEvents.PlayerDisconnected");
            }
            catch (Exception ex)
            {
                Failed.Add("ModEvents player handlers [" + ex.GetType().Name + ": " + ex.Message + "]");
            }
        }

        private static int PlayerCount()
        {
            try
            {
                GameManager gm = GameManager.Instance;
                if (gm != null && gm.World != null)
                {
                    return gm.World.Players.Count;
                }
            }
            catch
            {
            }
            return -1;
        }

        private static void OnSpawned(ref ModEvents.SPlayerSpawnedInWorldData data)
        {
            try
            {
                Add("player_spawn", "entity=" + data.EntityId + " type=" + data.RespawnType + " players=" + PlayerCount(), -1.0);
            }
            catch
            {
            }
        }

        private static void OnDisconnected(ref ModEvents.SPlayerDisconnectedData data)
        {
            try
            {
                int id = (data.ClientInfo != null) ? data.ClientInfo.entityId : -1;
                Add("player_disconnect", "entity=" + id + " shutdown=" + data.GameShuttingDown + " players=" + PlayerCount(), -1.0);
            }
            catch
            {
            }
        }

        public static void PostBloodMoonStart()
        {
            Add("bloodmoon_start", "players=" + PlayerCount(), -1.0);
        }

        public static void PostBloodMoonEnd()
        {
            Add("bloodmoon_end", "players=" + PlayerCount(), -1.0);
        }

        public static void PostHorde(AIWanderingHordeSpawner.SpawnType _spawnType)
        {
            Add("horde_start", "type=" + _spawnType, -1.0);
        }

        public static void PreCmd(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        public static void PostCmd(string _command, CommandSenderInfo _senderInfo, long __state)
        {
            try
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * Counters.TicksToMs;
                string cmd = _command ?? "";
                int sp = cmd.IndexOf(' ');
                if (sp > 0)
                {
                    cmd = cmd.Substring(0, sp);
                }
                string src = (_senderInfo.RemoteClientInfo != null) ? "player"
                    : (_senderInfo.NetworkConnection != null) ? "remote"
                    : "server";
                Add("console", "cmd=" + cmd + " src=" + src + " main=" + (Counters.IsMain() ? 1 : 0), ms);
            }
            catch
            {
            }
        }
    }
}
