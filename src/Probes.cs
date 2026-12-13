using System.Collections.Generic;

namespace ProfLog
{
    public struct AState
    {
        public long T;
        public long B;
    }

    public static class Probes
    {
        public static readonly HashSet<Pr> AllocTracked = new HashSet<Pr>
        {
            Pr.GmUpdate,
            Pr.UpdateTick,
            Pr.WorldTick,
            Pr.TickEntities,
            Pr.EntityActivity,
            Pr.CopyChunks,
            Pr.SendChunks,
            Pr.DetermineChunks,
            Pr.BlockTicker,
            Pr.LetBlocksFall,
            Pr.SleeperTick,
            Pr.AiDirector,
            Pr.MultiBlockMain,
            Pr.PowerUpdate,
            Pr.MapRender,
            Pr.StabilityStep,
            Pr.NetDistrib,
            Pr.ProcessPkgs,
            Pr.SaveSnapMain,
            Pr.MainThreadTasks,
            Pr.WaterSimUpdate,
            Pr.GroundAlign,
            Pr.LateUpdate,
            Pr.ConnUpdate,
            Pr.ConnLateUpdate,
            Pr.ConnFlush
        };

        public static void Pre(out long __state)
        {
            __state = Counters.On ? Counters.Now() : 0L;
        }

        public static void PreA(out AState __state)
        {
            if (!Counters.On)
            {
                __state.T = 0L;
                __state.B = -1L;
                return;
            }
            __state.B = (GcProbe.AllocProbes && Counters.IsMain()) ? GcProbe.TotalBytes() : -1L;
            __state.T = Counters.Now();
        }

        private static void EndA(Pr p, AState s)
        {
            if (s.T == 0L)
            {
                return;
            }
            Counters.Add(p, s.T);
            if (s.B >= 0L)
            {
                long b = GcProbe.TotalBytes();
                if (b > s.B)
                {
                    Counters.AddAlloc(p, b - s.B);
                }
            }
        }

        public static void PostA_GmUpdate(AState __state)
        {
            EndA(Pr.GmUpdate, __state);
        }

        public static void PostA_UpdateTick(AState __state)
        {
            EndA(Pr.UpdateTick, __state);
        }

        public static void PostA_WorldTick(AState __state)
        {
            EndA(Pr.WorldTick, __state);
        }

        public static void PostA_TickEntities(AState __state)
        {
            EndA(Pr.TickEntities, __state);
        }

        public static void PostTickEntity(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.TickEntity, __state);
            }
        }

        public static void PostA_EntityActivity(AState __state)
        {
            EndA(Pr.EntityActivity, __state);
        }

        public static void PostOnUpdateLive(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.OnUpdateLive, __state);
            }
        }

        public static void PostHumanUpdateLive(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.HumanUpdateLive, __state);
            }
        }

        public static void PostPlayerUpdateLive(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.PlayerUpdateLive, __state);
            }
        }

        public static void PostUpdateTasks(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.UpdateTasks, __state);
            }
        }

        public static void PostMoveHelper(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.MoveHelper, __state);
            }
        }

        public static void PostBuffsTick(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.BuffsTick, __state);
            }
        }

        public static void PostVoxelRaycast(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.VoxelRaycast, __state);
            }
        }

        public static void PostCanBeSeen(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.CanBeSeen, __state);
            }
        }

        public static void PostPathCalc(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.PathCalc, __state);
            }
        }

        public static void PostA_CopyChunks(AState __state)
        {
            EndA(Pr.CopyChunks, __state);
        }

        public static void PostA_SendChunks(AState __state)
        {
            EndA(Pr.SendChunks, __state);
        }

        public static void PostNetChunkSetup(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.NetChunkSetup, __state);
            }
        }

        public static void PostA_DetermineChunks(AState __state)
        {
            EndA(Pr.DetermineChunks, __state);
        }

        public static void PostChunkTeTick(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.ChunkTeTick, __state);
            }
        }

        public static void PostA_BlockTicker(AState __state)
        {
            EndA(Pr.BlockTicker, __state);
        }

        public static void PostA_LetBlocksFall(AState __state)
        {
            EndA(Pr.LetBlocksFall, __state);
        }

        public static void PostA_SleeperTick(AState __state)
        {
            EndA(Pr.SleeperTick, __state);
        }

        public static void PostA_AiDirector(AState __state)
        {
            EndA(Pr.AiDirector, __state);
        }

        public static void PostA_MultiBlockMain(AState __state)
        {
            EndA(Pr.MultiBlockMain, __state);
        }

        public static void PostA_PowerUpdate(AState __state)
        {
            EndA(Pr.PowerUpdate, __state);
        }

        public static void PostA_MapRender(AState __state)
        {
            EndA(Pr.MapRender, __state);
        }

        public static void PostA_StabilityStep(AState __state)
        {
            EndA(Pr.StabilityStep, __state);
        }

        public static void PostA_NetDistrib(AState __state)
        {
            EndA(Pr.NetDistrib, __state);
        }

        public static void PostA_ProcessPkgs(AState __state)
        {
            EndA(Pr.ProcessPkgs, __state);
        }

        public static void PostA_SaveSnapMain(AState __state)
        {
            EndA(Pr.SaveSnapMain, __state);
        }

        public static void PostA_MainThreadTasks(AState __state)
        {
            EndA(Pr.MainThreadTasks, __state);
        }

        public static void PostA_WaterSimUpdate(AState __state)
        {
            EndA(Pr.WaterSimUpdate, __state);
        }

        public static void PostA_GroundAlign(AState __state)
        {
            EndA(Pr.GroundAlign, __state);
        }

        public static void PostA_LateUpdate(AState __state)
        {
            EndA(Pr.LateUpdate, __state);
        }

        public static void PostA_ConnUpdate(AState __state)
        {
            EndA(Pr.ConnUpdate, __state);
        }

        public static void PostA_ConnLateUpdate(AState __state)
        {
            EndA(Pr.ConnLateUpdate, __state);
        }

        public static void PostA_ConnFlush(AState __state)
        {
            EndA(Pr.ConnFlush, __state);
        }

        public static void PostProgressionUpdate(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.ProgressionUpdate, __state);
            }
        }

        public static void PostCullExpired(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.CullExpired, __state);
            }
        }

        public static void PostUpdateProtection(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.UpdateProtection, __state);
            }
        }

        public static void PostDoSaveChunks(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.DoSaveChunks, __state);
            }
        }

        public static void PostLightChunk(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.LightChunk, __state);
            }
        }

        public static void PostRegenChunk(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.RegenChunk, __state);
            }
        }

        public static void PostGenChunk(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.GenChunk, __state);
            }
        }

        public static void PostTakeSnapshot(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.TakeSnapshot, __state);
            }
        }

        public static void PostGroupTimestamps(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.GroupTimestamps, __state);
            }
        }

        public static void PostAddGrouped(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.AddGrouped, __state);
            }
        }

        public static void PostRemoveGrouped(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.RemoveGrouped, __state);
            }
        }

        public static void PostRebuildGroups(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.RebuildGroups, __state);
            }
        }

        public static void PostOptimizeLayouts(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.OptimizeLayouts, __state);
            }
        }

        public static void PostIsChunkInSave(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.IsChunkInSave, __state);
            }
        }

        public static void PostGetChunkSyncRfm(long __state)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.GetChunkSyncRfm, __state);
            }
        }

        public static void PostRemoveChunks(long __state, ICollection<long> _chunks)
        {
            if (__state != 0L)
            {
                Counters.Add(Pr.RemoveChunks, __state);
                if (_chunks != null)
                {
                    Counters.AddExtra(Ex.ChunksRemoved, _chunks.Count);
                }
            }
        }

        public static void PostPoolsCleanup(long __state)
        {
            if (__state == 0L)
            {
                return;
            }
            Counters.Add(Pr.PoolsCleanup, __state);
            if (!Sampler.Running)
            {
                return;
            }
            double ms = (Counters.Now() - __state) * Counters.TicksToMs;
            EventLog.Add("pools_cleanup", "main=" + (Counters.IsMain() ? 1 : 0), ms);
        }
    }
}
