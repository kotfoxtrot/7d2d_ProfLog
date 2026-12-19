using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;

namespace ProfLog
{
    public sealed class ScopeRow
    {
        public string Root;
        public string Entity;
        public string Site;
        public long N;
        public long Ticks;
        public long SelfTicks;
        public long CpuNs;
    }

    public static class Scope
    {
        public const int MaxSites = 768;
        private const int Buckets = 14;
        private const int NoBucket = 13;
        private const int MaxDepth = 256;

        public const int RNone = 0;
        public const int RTick = 1;
        public const int RUpdate = 2;
        public const int RGm = 3;
        public const int RCoroutine = 4;
        private const int Roots = 5;
        private const int Ctxs = Roots * Buckets;

        public static readonly string[] RootNames = { "other", "tick", "update", "gm", "coroutine" };

        private struct Frame
        {
            public int Id;
            public int Ctx;
            public long Start;
            public long Child;
            public long Cpu;
        }

        public static volatile bool Enabled = true;
        public static readonly List<string> Failed = new List<string>();
        public static int Patched;

        private static readonly string[] names = new string[MaxSites];
        private static readonly int[] rootOf = new int[MaxSites];
        private static readonly bool[] cpuOf = new bool[MaxSites];
        private static int siteCount;

        private static readonly long[][] incl = new long[MaxSites][];
        private static readonly long[][] self = new long[MaxSites][];
        private static readonly long[][] calls = new long[MaxSites][];
        private static readonly long[][] cpu = new long[MaxSites][];

        private static readonly Frame[] stack = new Frame[MaxDepth];
        private static int depth;
        private static int ctx = NoBucket;

        private static readonly MethodInfo enter = AccessTools.Method(typeof(Scope), "Enter");
        private static readonly MethodInfo enterOf = AccessTools.Method(typeof(Scope), "EnterOf");
        private static readonly MethodInfo leave = AccessTools.Method(typeof(Scope), "Leave");
        private static readonly MethodInfo enterCoro = AccessTools.Method(typeof(Scope), "EnterCoroutine");

        private static readonly string[] TickFamilies =
        {
            "OnUpdatePosition", "OnUpdateEntity", "OnUpdateLive", "updateTasks", "MoveEntityHeaded", "entityCollision"
        };

        private static readonly string[] UpdateFamilies = { "Update", "updateTransform" };

        private static readonly string[] Sites =
        {
            "EntityAlive.CheckDespawn", "EntityAlive.updateCurrentBlockPosAndValue", "EntityAlive.UpdateDynamicRagdoll",
            "EntityAlive.checkForTeleportOutOfTraderArea", "EntityAlive.CanEntityBeSeen", "EntityStats.Tick", "EntityBuffs.Tick",
            "EntityPlayer.CheckPosition", "EntityPlayer.CheckSleeperTriggers", "EntityPlayer.PrefabTick",
            "PlayerStealth.TickServer", "PlayerStealth.AttractTickServer", "PlayerStealth.SmellTickServer", "LightManager.GetStealthLightLevel",
            "EAIManager.Update", "UAI.UAIBase.Update", "GamePath.ASPPathNavigate.UpdateNavigation", "EntityMoveHelper.UpdateMoveHelper",
            "EntityLookHelper.onUpdateLook", "CharacterControllerKinematic.Move", "CharacterControllerUnity.Move", "Hand.OnUpdate",
            "Chunk.AdJustEntityTracking", "World.EntityActivityUpdate",
            "Entity.animateYaw", "EntityAlive.updateNetworkStats", "Progression.Update", "MovableSharedChunkObserver.SetPosition",
            "GameManager.UpdateTick", "GameManager.updatePauseState", "GameManager.handleGlobalActions", "GameManager.updateBlockParticles",
            "GameManager.updateTimeOfDay", "GameManager.ExplodeGroupFrameUpdate", "AssetLoaderManager.Update", "LoadManager.Update",
            "Platform.PlatformManager.Update", "InviteManager.Update", "LockManager.Update", "SignDataManager.Update", "QuestEventManager.Update",
            "TriggerManager.Update", "Twitch.TwitchVoteScheduler.Update", "Twitch.TwitchManager.Update", "GameEventManager.Update",
            "PowerManager.Update", "PartyManager.Update", "VehicleManager.Update", "DroneManager.Update", "DismembermentManager.Update",
            "TurretTracker.Update", "RaycastPathManager.Update", "TokenManager.Update", "TrajectorySimulation.UpdateSimulationQueue",
            "FactionManager.Update", "NavObjectManager.Update", "Platform.BlockedPlayerList.Update", "ThreadManager.UpdateMainThreadTasks",
            "EntityAsyncManager.Update", "Audio.Manager.FrameUpdate", "WaterSimulationNative.Update", "SignTextureManager.MainThreadUpdate",
            "WaterEvaporationManager.UpdateEvaporation", "ChunkManager.DetermineChunksToLoad", "ChunkManager.GroundAlignFrameUpdate",
            "ChunkManager.CopyChunksToUnity", "PrefabLODManager.FrameUpdate", "ConsoleCmdMem.GetStats", "ChunkProviderGenerateWorld.Update",
            "World.SaveWorldState", "GameObjectPool.FrameUpdate",
            "World.OnUpdateTick", "World.updateChunkAddedRemovedCallbacks", "World.WorldEventUpdateTime", "WaterSplashCubes.Update",
            "DecoManager.UpdateTick", "MultiBlockManager.MainThreadUpdate", "DynamicMusic.Conductor.Update", "World.checkPOIUnculling",
            "World.updateChunksToUncull", "WorldBlockTicker.Tick", "Chunk.UpdateTick", "SpawnManagerBiomes.Update", "SpawnManagerDynamic.Update",
            "AIDirector.Tick", "World.TickSleeperVolumes", "World.TickEntities", "World.TickEntitiesFlush", "World.LetBlocksFall",
            "GameStateManager.OnUpdateTick", "NetEntityDistribution.OnUpdateEntities", "ChunkManager.SendChunksToClients",
            "ChunkProviderGenerateWorld.MainThreadCacheProtectedPositions", "ChunkProviderGenerateWorld.SaveRandomChunks", "World.SaveDecorations",
            "GamePath.ASPPathFinder.Calculate", "GamePath.ASPPathFinder.OnPathFinished", "AstarManager.UpdateGraphs"
        };

        private static readonly string[] CpuSites =
        {
            "Pathfinding.PathProcessor.Lock", "Pathfinding.WorkItemProcessor.ProcessWorkItems"
        };

        public static void Apply(Harmony h)
        {
            Add(h, AccessTools.DeclaredMethod(typeof(World), "TickEntity", new Type[] { typeof(Entity), typeof(float) }), "World.TickEntity", RTick, 1, false);
            Add(h, AccessTools.DeclaredMethod(typeof(GameManager), "gmUpdate"), "GameManager.gmUpdate", RGm, -1, false);
            MethodInfo collect = AccessTools.DeclaredMethod(typeof(GC), "Collect", Type.EmptyTypes);
            Add(h, collect, "GC.Collect", -1, -1, false);

            Type[] types;
            try
            {
                types = typeof(Entity).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t == null || !typeof(Entity).IsAssignableFrom(t) || t.ContainsGenericParameters)
                {
                    continue;
                }
                for (int f = 0; f < TickFamilies.Length; f++)
                {
                    AddDeclared(h, t, TickFamilies[f], -1, -1);
                }
                AddDeclared(h, t, UpdateFamilies[0], RUpdate, 0);
                AddDeclared(h, t, UpdateFamilies[1], -1, -1);
            }
            for (int i = 0; i < Sites.Length; i++)
            {
                AddNamed(h, Sites[i], false);
            }
            for (int i = 0; i < CpuSites.Length; i++)
            {
                AddNamed(h, CpuSites[i], true);
            }
        }

        private static void AddDeclared(Harmony h, Type t, string name, int root, int arg)
        {
            MethodInfo[] ms = t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < ms.Length; i++)
            {
                if (ms[i].Name == name)
                {
                    Add(h, ms[i], t.Name + "." + name, root, arg, false);
                }
            }
        }

        private static void AddNamed(Harmony h, string path, bool withCpu)
        {
            int dot = path.LastIndexOf('.');
            string tn = path.Substring(0, dot);
            string mn = path.Substring(dot + 1);
            Type t = AccessTools.TypeByName(tn);
            if (t == null)
            {
                Failed.Add(path + " [type not found]");
                return;
            }
            int found = 0;
            string shortName = t.Name + "." + mn;
            MethodInfo[] ms = t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < ms.Length; i++)
            {
                if (ms[i].Name != mn)
                {
                    continue;
                }
                found++;
                Add(h, ms[i], shortName, -1, -1, withCpu);
            }
            if (found == 0)
            {
                Failed.Add(path + " [method not found]");
            }
        }

        private static bool Usable(MethodInfo m)
        {
            return m != null && !m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null;
        }

        private static int Register(string name, int root, bool withCpu)
        {
            if (siteCount >= MaxSites)
            {
                return -1;
            }
            int id = siteCount;
            names[id] = name;
            rootOf[id] = root;
            cpuOf[id] = withCpu;
            incl[id] = new long[Ctxs];
            self[id] = new long[Ctxs];
            calls[id] = new long[Ctxs];
            cpu[id] = new long[Ctxs];
            siteCount = id + 1;
            return id;
        }

        private static bool Add(Harmony h, MethodInfo m, string name, int root, int arg, bool withCpu)
        {
            if (!Usable(m))
            {
                if (m == null || !m.IsAbstract)
                {
                    Failed.Add(name + " [not patchable]");
                }
                return false;
            }
            int id = Register(name, root, withCpu);
            if (id < 0)
            {
                Failed.Add(name + " [site table full]");
                return false;
            }
            try
            {
                MethodInfo e = (root == RCoroutine) ? enterCoro : ((arg >= 0) ? enterOf : enter);
                Weave.Patch(h, m, id, e, leave, arg);
                Patched++;
                return true;
            }
            catch (Exception ex)
            {
                Exception x = ex.InnerException ?? ex;
                Failed.Add(name + " [" + x.GetType().Name + ": " + x.Message + "]");
                return false;
            }
        }

        public static bool AddCoroutine(Harmony h, Type t)
        {
            MethodInfo m = t.GetMethod("MoveNext", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return Add(h, m, Weave.Pretty(t), RCoroutine, 0, true);
        }

        private static void Push(int id, int c)
        {
            int d = depth;
            if (d >= MaxDepth)
            {
                return;
            }
            stack[d].Id = id;
            stack[d].Ctx = c;
            stack[d].Child = 0L;
            stack[d].Cpu = cpuOf[id] ? Native.ThreadCpuNs() : -1L;
            stack[d].Start = Stopwatch.GetTimestamp();
            ctx = c;
            depth = d + 1;
        }

        public static void Enter(int id)
        {
            if (!Enabled || !Counters.IsMain())
            {
                return;
            }
            int r = rootOf[id];
            Push(id, (r < 0) ? ctx : r * Buckets + NoBucket);
        }

        public static void EnterOf(object o, int id)
        {
            if (!Enabled || !Counters.IsMain())
            {
                return;
            }
            int r = rootOf[id];
            int c = ctx;
            if (c / Buckets != r)
            {
                c = r * Buckets + BehaviourProbe.Bucket(o as Entity);
            }
            Push(id, c);
        }

        public static void EnterCoroutine(object o, int id)
        {
            if (!Enabled || !Counters.IsMain())
            {
                return;
            }
            Push(id, RCoroutine * Buckets + NoBucket);
        }

        public static void Leave(int id)
        {
            int d = depth;
            if (d == 0 || !Counters.IsMain())
            {
                return;
            }
            d--;
            while (d >= 0 && stack[d].Id != id)
            {
                d--;
            }
            if (d < 0)
            {
                return;
            }
            long dt = Stopwatch.GetTimestamp() - stack[d].Start;
            int c = stack[d].Ctx;
            long own = dt - stack[d].Child;
            if (Counters.On)
            {
                Interlocked.Increment(ref calls[id][c]);
                Interlocked.Add(ref incl[id][c], dt);
                Interlocked.Add(ref self[id][c], (own > 0L) ? own : 0L);
                if (stack[d].Cpu >= 0L)
                {
                    long now = Native.ThreadCpuNs();
                    if (now > stack[d].Cpu)
                    {
                        Interlocked.Add(ref cpu[id][c], now - stack[d].Cpu);
                    }
                }
            }
            depth = d;
            if (d > 0)
            {
                stack[d - 1].Child += dt;
                ctx = stack[d - 1].Ctx;
            }
            else
            {
                ctx = NoBucket;
            }
        }

        public static void ResetFrame()
        {
            depth = 0;
            ctx = NoBucket;
        }

        public static List<ScopeRow> Snapshot()
        {
            List<ScopeRow> rows = new List<ScopeRow>(256);
            Dictionary<string, ScopeRow> merge = new Dictionary<string, ScopeRow>(256);
            int n = siteCount;
            for (int s = 0; s < n; s++)
            {
                for (int c = 0; c < Ctxs; c++)
                {
                    long k = Interlocked.Exchange(ref calls[s][c], 0L);
                    if (k == 0L)
                    {
                        continue;
                    }
                    int b = c % Buckets;
                    string root = RootNames[c / Buckets];
                    string ent = (b == NoBucket) ? "-" : BehaviourProbe.BucketNames[b];
                    string key = root + "\t" + ent + "\t" + names[s];
                    ScopeRow r;
                    if (!merge.TryGetValue(key, out r))
                    {
                        r = new ScopeRow();
                        r.Root = root;
                        r.Entity = ent;
                        r.Site = names[s];
                        r.CpuNs = cpuOf[s] ? 0L : -1L;
                        merge[key] = r;
                        rows.Add(r);
                    }
                    r.N += k;
                    r.Ticks += Interlocked.Exchange(ref incl[s][c], 0L);
                    r.SelfTicks += Interlocked.Exchange(ref self[s][c], 0L);
                    long cn = Interlocked.Exchange(ref cpu[s][c], 0L);
                    if (r.CpuNs >= 0L)
                    {
                        r.CpuNs += cn;
                    }
                }
            }
            return rows;
        }
    }
}
