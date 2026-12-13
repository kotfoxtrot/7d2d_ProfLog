using System;
using System.Threading;
using HarmonyLib;

namespace ProfLog
{
    public class Init : IModApi
    {
        public static bool Ready;
        public static Harmony HarmonyInstance;

        public void InitMod(Mod modInstance)
        {
            try
            {
                Log.Out("[ProfLog] init v" + typeof(Init).Assembly.GetName().Version);
                Counters.MainThreadId = Thread.CurrentThread.ManagedThreadId;
                GcProbe.Init();
                Log.Out("[ProfLog] gc: " + GcProbe.State);
                HeapNative.Init(modInstance != null ? modInstance.Path : null);
                Log.Out("[ProfLog] heap: " + HeapNative.State);
                Harmony harmony = new Harmony("com.proflog");
                HarmonyInstance = harmony;
                PatchTable.ApplyAll(harmony);
                ApplyExtra("entity", () => BehaviourProbe.ApplyEntityFamilies(harmony));
                ApplyExtra("net", () => NetProbe.Apply(harmony));
                ApplyExtra("buffs", () => BuffProbe.Apply(harmony));
                ApplyExtra("events", () => EventLog.Apply(harmony));
                Log.Out(string.Format("[ProfLog] extra patches: entity={0} failed={1}, net={2}/{3}, buffs={4}/{5}, events={6}/{7}",
                    BehaviourProbe.EntityPatched, BehaviourProbe.EntityFailed.Count,
                    NetProbe.Applied.Count, NetProbe.Failed.Count,
                    BuffProbe.Applied.Count, BuffProbe.Failed.Count,
                    EventLog.Applied.Count, EventLog.Failed.Count));
                ModEvents.GameStartDone.RegisterHandler(OnGameStartDone);
                ModEvents.GameShutdown.RegisterHandler(OnGameShutdown);
                Ready = true;
                Log.Out("[ProfLog] ready, console: proflog");
            }
            catch (Exception ex)
            {
                Log.Error("[ProfLog] init failed: " + ex);
            }
        }

        private static void ApplyExtra(string name, Action a)
        {
            try
            {
                a();
            }
            catch (Exception ex)
            {
                Log.Warning("[ProfLog] " + name + " patches failed: " + ex.Message);
            }
        }

        private void OnGameStartDone(ref ModEvents.SGameStartDoneData data)
        {
            try
            {
                PhaseProbe.Install();
                Log.Out("[ProfLog] phases: " + PhaseProbe.State);
                SpikeRecorder.Init();
                Log.Out("[ProfLog] env: " + StateReader.Environment());
                Sampler.Start();
            }
            catch (Exception ex)
            {
                Log.Error("[ProfLog] start failed: " + ex);
            }
        }

        private void OnGameShutdown(ref ModEvents.SGameShutdownData data)
        {
            try
            {
                Sampler.Stop();
                Sampler.FlushNow();
                Log.Out("[ProfLog] stopped, rows=" + Sampler.Rows);
            }
            catch
            {
            }
        }
    }
}
