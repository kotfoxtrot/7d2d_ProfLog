using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using UnityEngine.Scripting;

namespace ProfLog
{
    [Preserve]
    public class ConsoleCmdProfLog : ConsoleCmdAbstract
    {
        public override bool IsExecuteOnClient => false;

        public override int DefaultPermissionLevel => 0;

        public override string[] getCommands()
        {
            return new string[1] { "proflog" };
        }

        public override string getDescription()
        {
            return "ProfLog sampling control";
        }

        public override string getHelp()
        {
            return "proflog                 show status\n"
                + "proflog on | off        enable or disable counter recording\n"
                + "proflog interval <sec>  set sampling interval, minimum 1\n"
                + "proflog summary <n>     write a log summary every n samples, 0 disables\n"
                + "proflog flush           flush output files to disk\n"
                + "proflog where           print output file paths\n"
                + "proflog patches         list patched and failed call sites\n"
                + "proflog env             print environment and settings line\n"
                + "proflog missing         list reflection members that failed to resolve\n"
                + "proflog reset           zero all counters\n"
                + "proflog cull            RegionFileManager state snapshot\n"
                + "proflog cullbench [n]   benchmark the CullExpiredChunks loop on live data, n iterations (default 3)\n"
                + "proflog lockprobe on|off  enable or disable the lock-wait measurement prefix\n"
                + "proflog pools           MemoryPools free-list snapshot with per size class breakdown\n"
                + "proflog pooldetail on|off  write the per size class pools TSV, on by default\n"
                + "proflog native          last native object census, counts and native bytes per Unity type\n"
                + "proflog native now      force a census right now, blocks the calling frame\n"
                + "proflog native on|off   enable or disable the periodic census\n"
                + "proflog native every <sec>  seconds between censuses, default 300\n"
                + "proflog native cap <n>  skip byte sizing for a type with more than n objects, default 300000\n"
                + "proflog native names on|off  collect the top objects by native size and the name groups, on by default\n"
                + "proflog native components on|off  census Animator, Rigidbody, colliders and other components, on by default\n"
                + "proflog bundles         list the AssetBundles currently held by AssetBundleManager\n"
                + "proflog phases          PlayerLoop subsystems of the last interval, ms per frame wall(cpu)\n"
                + "proflog phases on|off   pause or resume the PlayerLoop markers\n"
                + "proflog phases cpu on|off  main-thread CPU per subsystem, on by default\n"
                + "proflog phases alloc on|off  allocated bytes per subsystem, on by default\n"
                + "proflog spike <ms>      record frames at least this slow into the spikes TSV, default 100\n"
                + "proflog spikes [n]      the last n recorded spike frames, default 5\n"
                + "proflog frames          frame time distribution of the last interval\n"
                + "proflog gc              Boehm collector state right now and the last interval\n"
                + "proflog alloc on|off    allocated bytes per main-thread probe, on by default\n"
                + "proflog entities        entity Unity callbacks and World.TickEntity by class, last interval\n"
                + "proflog entities on|off enable or disable the entity callback timing\n"
                + "proflog scripts on|off  time Update/FixedUpdate/LateUpdate of every other MonoBehaviour, patched a few ms per frame\n"
                + "proflog scripts budget <ms>  patching budget per frame for scripts on|off, default 4\n"
                + "proflog scopes [n]      main-thread call tree: tick, update, gm and coroutines, top n rows by self time, default 25\n"
                + "proflog scopes on|off   enable or disable the call tree timing\n"
                + "proflog coroutines [n]  coroutine types by time, last interval\n"
                + "proflog coroutines on|off  pick up coroutine types not seen before, on by default\n"
                + "proflog work            network, chunk calculation and pathfinding threads by site, last interval\n"
                + "proflog work on|off     enable or disable the worker thread timing\n"
                + "proflog paths           pathfinding by requesting AI task, last interval\n"
                + "proflog paths on|off    enable or disable the path tracking\n"
                + "proflog cpu [n]         native CPU samples: PhysX and Job.Worker by job and stage, last interval\n"
                + "proflog cpu on|off      start or stop the native CPU sampler\n"
                + "proflog cpu stacks      print the stacks kept since the previous call and keep the next 200\n"
                + "proflog net             network packages by type, last interval\n"
                + "proflog net on|off      enable or disable the package timing\n"
                + "proflog buffs           buff and MinEvent cost, last interval\n"
                + "proflog buffs on|off    enable or disable the buff timing\n"
                + "proflog rss             /proc status, mallinfo2 and the last smaps breakdown\n"
                + "proflog rss now         run an smaps breakdown at the next sample\n"
                + "proflog rss every <sec> seconds between smaps breakdowns, 0 disables, default 300\n"
                + "proflog rss mallinfo <sec>  seconds between mallinfo2 reads, 0 disables, default 60\n"
                + "proflog events [n]      the last n journal events, default 15\n"
                + "proflog heap            heap tools state, the last part walk and the last census top\n"
                + "proflog heap parts      the last walk of the managed heap by part\n"
                + "proflog heap parts now  walk the parts at the next sample\n"
                + "proflog heap parts every <sec>  seconds between part walks, 0 disables, minimum 60, default 300\n"
                + "proflog heap parts budget <ms>  time budget of one part walk, default 5000\n"
                + "proflog heap census     what a full census does and what it cost last time, runs nothing\n"
                + "proflog heap census now [owners <k>] [depth <n>]  full census by type, stops every thread for its duration\n"
                + "proflog heap census top [n]  the n largest types of the last census, default 25\n"
                + "proflog heap holders    what a holders run does and its last result, runs nothing\n"
                + "proflog heap holders <type>[,<type>...] [samples <n>] [depth <d>]  who holds the objects of a type, by referrer type path, stops every thread for its duration";
        }

        private static bool OnOff(List<string> p, int idx, out bool v)
        {
            v = false;
            if (p.Count <= idx)
            {
                return false;
            }
            string s = p[idx].ToLowerInvariant();
            if (s == "on")
            {
                v = true;
                return true;
            }
            if (s == "off")
            {
                return true;
            }
            return false;
        }

        private static int IntArg(List<string> p, int idx, int def)
        {
            int v;
            if (p.Count > idx && int.TryParse(p[idx], out v))
            {
                return v;
            }
            return def;
        }

        private static bool ExecuteExtra(string a, List<string> p)
        {
            bool v;
            CultureInfo inv = CultureInfo.InvariantCulture;
            switch (a)
            {
                case "phases":
                    if (p.Count >= 2 && p[1].ToLowerInvariant() == "cpu" && OnOff(p, 2, out v))
                    {
                        PhaseProbe.CpuOn = v;
                        Out("phase cpu " + (v ? "on" : "off"));
                        return true;
                    }
                    if (p.Count >= 2 && p[1].ToLowerInvariant() == "alloc" && OnOff(p, 2, out v))
                    {
                        PhaseProbe.AllocOn = v;
                        Out("phase alloc " + (v ? "on" : "off"));
                        return true;
                    }
                    if (OnOff(p, 1, out v))
                    {
                        PhaseProbe.Enabled = v;
                        FrameClock.DrivenByPhases = v && PhaseProbe.Installed;
                        Out("phases " + (v ? "on" : "off") + ", frame clock " + (FrameClock.DrivenByPhases ? "playerloop" : "gamemanager"));
                        return true;
                    }
                    Out(PhaseProbe.State + (PhaseProbe.Enabled ? "" : " (paused)") + " cpu=" + PhaseProbe.CpuOn + " alloc=" + PhaseProbe.AllocOn);
                    Out(Sampler.PhasesLine(20));
                    return true;

                case "spike":
                    {
                        int ms = IntArg(p, 1, -1);
                        if (ms < 51)
                        {
                            Out("usage: proflog spike <ms>, minimum 51, currently " + SpikeRecorder.ThresholdMs);
                            return true;
                        }
                        SpikeRecorder.ThresholdMs = ms;
                        Out("spike threshold " + ms + "ms");
                        return true;
                    }

                case "spikes":
                    {
                        SpikeRec[] rs = SpikeRecorder.Recent(Math.Max(1, IntArg(p, 1, 5)));
                        if (rs.Length == 0)
                        {
                            Out("no spikes recorded");
                            return true;
                        }
                        for (int i = 0; i < rs.Length; i++)
                        {
                            SpikeRec s = rs[i];
                            double ago = (Stopwatch.GetTimestamp() - s.Ticks) / (double)Stopwatch.Frequency;
                            Out(string.Format(inv, "{0:F0}s ago frame={1:F1}ms cpu={2:F1}ms gc={3}/{4}ms alloc={5:F0}KB ply={6} zom={7} ent={8} gm={9:F1}ms",
                                ago, s.FrameMs, s.CpuMs, s.GcN, s.GcMs, s.AllocBytes / 1024.0, s.Players, s.Zombies, s.Entities,
                                s.Probe.Length > (int)Pr.GmUpdate ? s.Probe[(int)Pr.GmUpdate] * Counters.TicksToMs : 0.0));
                        }
                        Out("lost=" + SpikeRecorder.Lost + ", full rows in " + Sampler.PathOf("spikes"));
                        return true;
                    }

                case "frames":
                    Out(Sampler.FramesLine());
                    return true;

                case "gc":
                    Out(GcProbe.NowLine());
                    Out(Sampler.GcLine());
                    Out(GcProbe.Describe());
                    return true;

                case "alloc":
                    if (OnOff(p, 1, out v))
                    {
                        GcProbe.AllocProbes = v;
                        Out("probe alloc " + (v ? "on" : "off"));
                        return true;
                    }
                    Out("usage: proflog alloc on|off, currently " + (GcProbe.AllocProbes ? "on" : "off"));
                    return true;

                case "entities":
                    if (OnOff(p, 1, out v))
                    {
                        BehaviourProbe.Enabled = v;
                        Out("entity timing " + (v ? "on" : "off"));
                        return true;
                    }
                    Out("patched=" + BehaviourProbe.EntityPatched + " failed=" + BehaviourProbe.EntityFailed.Count);
                    for (int i = 0; i < BehaviourProbe.EntityFailed.Count && i < 10; i++)
                    {
                        Out("  " + BehaviourProbe.EntityFailed[i]);
                    }
                    Out(Sampler.EntitiesLine());
                    return true;

                case "scripts":
                    if (p.Count >= 3 && p[1].ToLowerInvariant() == "budget")
                    {
                        int b = IntArg(p, 2, -1);
                        if (b < 1 || b > 50)
                        {
                            Out("usage: proflog scripts budget <1..50 ms>");
                            return true;
                        }
                        BehaviourProbe.ScriptsBudgetMs = b;
                        Out("scripts patch budget " + b + "ms per frame");
                        return true;
                    }
                    if (OnOff(p, 1, out v))
                    {
                        Out(BehaviourProbe.RequestScripts(v));
                        return true;
                    }
                    Out("scripts " + BehaviourProbe.ScriptsState);
                    return true;

                case "scopes":
                    if (OnOff(p, 1, out v))
                    {
                        Scope.Enabled = v;
                        Out("scopes " + (v ? "on" : "off"));
                        return true;
                    }
                    Out("sites=" + Scope.Patched + " failed=" + Scope.Failed.Count + (Scope.Enabled ? "" : " (off)"));
                    for (int i = 0; i < Scope.Failed.Count; i++)
                    {
                        Out("  FAILED " + Scope.Failed[i]);
                    }
                    OutAll(Sampler.ScopeLines(Math.Max(1, IntArg(p, 1, 25)), false));
                    return true;

                case "coroutines":
                    if (OnOff(p, 1, out v))
                    {
                        CoroutineProbe.Enabled = v;
                        Out("coroutine discovery " + (v ? "on" : "off"));
                        return true;
                    }
                    Out("coroutines " + CoroutineProbe.State + ", types seen=" + CoroutineProbe.Known + " timed=" + CoroutineProbe.Patched);
                    OutAll(Sampler.ScopeLines(Math.Max(1, IntArg(p, 1, 25)), true));
                    return true;

                case "work":
                    if (OnOff(p, 1, out v))
                    {
                        WorkProbe.Enabled = v;
                        Out("worker timing " + (v ? "on" : "off"));
                        return true;
                    }
                    for (int i = 0; i < WorkProbe.Failed.Count; i++)
                    {
                        Out("  FAILED " + WorkProbe.Failed[i]);
                    }
                    OutAll(Sampler.WorkLines());
                    return true;

                case "paths":
                    if (OnOff(p, 1, out v))
                    {
                        PathProbe.Enabled = v;
                        Out("path tracking " + (v ? "on" : "off"));
                        return true;
                    }
                    for (int i = 0; i < PathProbe.Failed.Count; i++)
                    {
                        Out("  FAILED " + PathProbe.Failed[i]);
                    }
                    OutAll(Sampler.PathLines());
                    return true;

                case "cpu":
                    if (OnOff(p, 1, out v))
                    {
                        CpuSampler.Wanted = v;
                        Out("cpu sampler " + (v ? "on" : "off") + " at the next sample");
                        return true;
                    }
                    if (p.Count >= 2 && p[1].ToLowerInvariant() == "stacks")
                    {
                        OutAll(CpuSampler.Stacks());
                        CpuSampler.RawWanted = 200;
                        Out("keeping the next 200 stacks, starts at the next sample");
                        return true;
                    }
                    Out("cpu sampler: " + CpuSampler.State + ", build id " + CpuSampler.BuildId);
                    OutAll(Sampler.CpuLines(Math.Max(1, IntArg(p, 1, 25))));
                    return true;

                case "net":
                    if (OnOff(p, 1, out v))
                    {
                        NetProbe.Enabled = v;
                        Out("net timing " + (v ? "on" : "off"));
                        return true;
                    }
                    for (int i = 0; i < NetProbe.Applied.Count; i++)
                    {
                        Out("  ok " + NetProbe.Applied[i]);
                    }
                    for (int i = 0; i < NetProbe.Failed.Count; i++)
                    {
                        Out("  FAILED " + NetProbe.Failed[i]);
                    }
                    Out(Sampler.NetLine(10));
                    return true;

                case "buffs":
                    if (OnOff(p, 1, out v))
                    {
                        BuffProbe.Enabled = v;
                        Out("buff timing " + (v ? "on" : "off"));
                        return true;
                    }
                    for (int i = 0; i < BuffProbe.Failed.Count; i++)
                    {
                        Out("  FAILED " + BuffProbe.Failed[i]);
                    }
                    Out(Sampler.BuffsLine(12));
                    return true;

                case "rss":
                    if (p.Count >= 2)
                    {
                        string b = p[1].ToLowerInvariant();
                        if (b == "now")
                        {
                            MemProbe.SmapsRequested = true;
                            Out("smaps breakdown at the next sample");
                            return true;
                        }
                        if (b == "every")
                        {
                            int s = IntArg(p, 2, -1);
                            if (s < 0 || (s > 0 && s < 30))
                            {
                                Out("usage: proflog rss every <sec>, 0 disables, minimum 30");
                                return true;
                            }
                            MemProbe.SmapsEverySec = s;
                            Out("smaps every " + s + "s");
                            return true;
                        }
                        if (b == "mallinfo")
                        {
                            int s = IntArg(p, 2, -1);
                            if (s < 0)
                            {
                                Out("usage: proflog rss mallinfo <sec>, 0 disables");
                                return true;
                            }
                            MemProbe.MallinfoEverySec = s;
                            Out("mallinfo2 every " + s + "s");
                            return true;
                        }
                    }
                    {
                        ProcStatus ps = MemProbe.ReadStatus();
                        Out(string.Format(inv, "status: rss={0:F0}MB anon={1:F0}MB file={2:F0}MB shmem={3:F0}MB swap={4:F0}MB hwm={5:F0}MB threads={6}",
                            ps.RssKb / 1024.0, ps.AnonKb / 1024.0, ps.FileKb / 1024.0, ps.ShmemKb / 1024.0, ps.SwapKb / 1024.0, ps.HwmKb / 1024.0, ps.Threads));
                        MallocState m = Sampler.LastMalloc;
                        Out(m.Ok
                            ? string.Format(inv, "malloc: arena={0:F0}MB mmap={1:F0}MB inuse={2:F0}MB free={3:F0}MB age={4:F0}s",
                                m.ArenaBytes / 1048576.0, m.MmapBytes / 1048576.0, m.InUseBytes / 1048576.0, m.FreeBytes / 1048576.0, m.AgeSec)
                            : "malloc: not read yet or unavailable");
                        List<RssRow> rows = Sampler.LastRss;
                        if (rows == null || rows.Count == 0)
                        {
                            Out("smaps: no breakdown yet, 'proflog rss now'");
                            return true;
                        }
                        Out("smaps (" + MemProbe.LastSmapsMs.ToString("F0", inv) + "ms):");
                        for (int i = 0; i < rows.Count && i < 40; i++)
                        {
                            RssRow r = rows[i];
                            Out(string.Format(inv, "  {0,-10} {1,-40} rss={2,8:F1}MB anon={3,8:F1}MB swap={4,6:F1}MB maps={5}",
                                r.Category, r.Name, r.RssKb / 1024.0, r.AnonKb / 1024.0, r.SwapKb / 1024.0, r.Mappings));
                        }
                        return true;
                    }

                case "heap":
                    ExecuteHeap(p);
                    return true;

                case "events":
                    {
                        EventRec[] ev = EventLog.Recent(Math.Max(1, IntArg(p, 1, 15)));
                        for (int i = 0; i < ev.Length; i++)
                        {
                            double ago = (Stopwatch.GetTimestamp() - ev[i].Ticks) / (double)Stopwatch.Frequency;
                            Out(string.Format(inv, "{0,6:F0}s ago {1,-18} {2,8:F1}ms {3}", ago, ev[i].Name, ev[i].Ms, ev[i].Detail));
                        }
                        if (ev.Length == 0)
                        {
                            Out("no events yet");
                        }
                        for (int i = 0; i < EventLog.Failed.Count; i++)
                        {
                            Out("  hook FAILED " + EventLog.Failed[i]);
                        }
                        return true;
                    }
            }
            return false;
        }

        private static void OutAll(List<string> lines)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                Out(lines[i]);
            }
        }

        private static void ExecuteHeap(List<string> p)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            string b = p.Count >= 2 ? p[1].ToLowerInvariant() : "";
            string c = p.Count >= 3 ? p[2].ToLowerInvariant() : "";
            if (b == "")
            {
                Out("heap: " + HeapNative.State + " | library " + HeapNative.LibraryPath);
                Out(HeapNative.ResolveLine());
                Out("parts: every " + HeapParts.EverySec + "s, budget " + HeapParts.BudgetMs + "ms, " + HeapParts.State + ", missing types: " + HeapParts.MissingTypes());
                Out(HeapParts.SummaryLine());
                HeapCensusRecord last = HeapCensus.Last;
                Out(last == null ? "census: none yet, see 'proflog heap census'" : "census #" + last.Number + " top:");
                if (last != null)
                {
                    List<string> top = HeapCensus.TopLines(last, 10);
                    for (int i = 0; i < top.Count; i++)
                    {
                        Out(top[i]);
                    }
                }
                return;
            }
            if (b == "parts")
            {
                if (c == "now")
                {
                    HeapParts.Requested = true;
                    Out("part walk at the next sample");
                    return;
                }
                if (c == "every")
                {
                    int s = IntArg(p, 3, -1);
                    if (s < 0 || (s > 0 && s < 60))
                    {
                        Out("usage: proflog heap parts every <sec>, 0 disables, minimum 60");
                        return;
                    }
                    HeapParts.EverySec = s;
                    Out("part walk every " + s + "s");
                    return;
                }
                if (c == "budget")
                {
                    int ms = IntArg(p, 3, -1);
                    if (ms < 100 || ms > 60000)
                    {
                        Out("usage: proflog heap parts budget <100..60000 ms>");
                        return;
                    }
                    HeapParts.BudgetMs = ms;
                    Out("part walk budget " + ms + "ms");
                    return;
                }
                HeapPartsRun r = HeapParts.Last;
                if (r == null)
                {
                    Out("no part walk yet, 'proflog heap parts now'");
                    return;
                }
                Out(HeapParts.SummaryLine());
                for (int i = 0; i < r.Rows.Count; i++)
                {
                    HeapPartRow row = r.Rows[i];
                    Out(string.Format(inv, "  {0,-18} {1,8:F1}MB {2,10} objects {3,8} roots{4} | {5}",
                        row.Part, row.Bytes / 1048576.0, row.Objects, row.Roots, row.Truncated != 0 ? " TRUNCATED" : "", row.Detail));
                    if (row.Top.Length > 0)
                    {
                        Out("      " + row.Top);
                    }
                }
                return;
            }
            if (b == "census")
            {
                if (c == "now")
                {
                    int k = HeapCensus.TopK;
                    int d = HeapCensus.Depth;
                    for (int i = 3; i + 1 < p.Count; i += 2)
                    {
                        string key = p[i].ToLowerInvariant();
                        int v;
                        if (!int.TryParse(p[i + 1], out v))
                        {
                            continue;
                        }
                        if (key == "owners")
                        {
                            k = Math.Max(0, Math.Min(256, v));
                        }
                        else if (key == "depth")
                        {
                            d = Math.Max(0, Math.Min(6, v));
                        }
                    }
                    List<string> lines = HeapCensus.Run(k, d);
                    for (int i = 0; i < lines.Count; i++)
                    {
                        Out(lines[i]);
                    }
                    return;
                }
                if (c == "top")
                {
                    List<string> top = HeapCensus.TopLines(HeapCensus.Last, Math.Max(1, IntArg(p, 3, 25)));
                    for (int i = 0; i < top.Count; i++)
                    {
                        Out(top[i]);
                    }
                    return;
                }
                string[] ex = HeapCensus.Explain().Split('\n');
                for (int i = 0; i < ex.Length; i++)
                {
                    Out(ex[i]);
                }
                return;
            }
            if (b == "holders")
            {
                if (p.Count < 3)
                {
                    string[] ex = HeapHolders.Explain().Split('\n');
                    for (int i = 0; i < ex.Length; i++)
                    {
                        Out(ex[i]);
                    }
                    List<string> last = HeapHolders.Lines(HeapHolders.Last);
                    for (int i = 0; i < last.Count; i++)
                    {
                        Out(last[i]);
                    }
                    return;
                }
                int s = HeapHolders.Samples;
                int d = HeapHolders.Depth;
                for (int i = 3; i + 1 < p.Count; i += 2)
                {
                    string key = p[i].ToLowerInvariant();
                    int v;
                    if (!int.TryParse(p[i + 1], out v))
                    {
                        continue;
                    }
                    if (key == "samples")
                    {
                        s = Math.Max(16, Math.Min(16384, v));
                    }
                    else if (key == "depth")
                    {
                        d = Math.Max(1, Math.Min(6, v));
                    }
                }
                List<string> lines = HeapHolders.Run(p[2], s, d);
                for (int i = 0; i < lines.Count; i++)
                {
                    Out(lines[i]);
                }
                return;
            }
            Out("usage: proflog heap [parts [now|every <sec>|budget <ms>] | census [now [owners <k>] [depth <n>] | top [n]] | holders <type>[,<type>...] [samples <n>] [depth <d>]]");
        }

        private static void Out(string s)
        {
            SingletonMonoBehaviour<SdtdConsole>.Instance.Output(s);
        }

        public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
        {
            try
            {
                if (_params.Count == 0)
                {
                    Out(Sampler.Status());
                    return;
                }

                string a = _params[0].ToLowerInvariant();

                if (a == "on")
                {
                    Counters.On = true;
                    Sampler.Start();
                    Out("recording on");
                    return;
                }

                if (a == "off")
                {
                    Counters.On = false;
                    Out("recording off, sampler still writing rows");
                    return;
                }

                if (a == "interval")
                {
                    int v;
                    if (_params.Count < 2 || !int.TryParse(_params[1], out v) || v < 1)
                    {
                        Out("usage: proflog interval <seconds >= 1>");
                        return;
                    }
                    Sampler.IntervalSec = v;
                    Out("interval = " + v + "s");
                    return;
                }

                if (a == "summary")
                {
                    int v;
                    if (_params.Count < 2 || !int.TryParse(_params[1], out v) || v < 0)
                    {
                        Out("usage: proflog summary <n >= 0>");
                        return;
                    }
                    Sampler.SummaryEvery = v;
                    Out("summary every " + v + " samples");
                    return;
                }

                if (a == "flush")
                {
                    Sampler.FlushNow();
                    Out("flushed, rows=" + Sampler.Rows);
                    return;
                }

                if (a == "where")
                {
                    string[] keys = Sampler.FileKeys();
                    for (int i = 0; i < keys.Length; i++)
                    {
                        Out(keys[i].PadRight(10) + " " + Sampler.PathOf(keys[i]));
                    }
                    return;
                }

                if (ExecuteExtra(a, _params))
                {
                    return;
                }

                if (a == "patches")
                {
                    Out("applied " + PatchTable.Applied.Count + ":");
                    for (int i = 0; i < PatchTable.Applied.Count; i++)
                    {
                        Out("  " + PatchTable.Applied[i]);
                    }
                    Out("failed " + PatchTable.Failed.Count + ":");
                    for (int i = 0; i < PatchTable.Failed.Count; i++)
                    {
                        Out("  " + PatchTable.Failed[i]);
                    }
                    Out("entity callbacks patched " + BehaviourProbe.EntityPatched + ", failed " + BehaviourProbe.EntityFailed.Count);
                    for (int i = 0; i < BehaviourProbe.EntityFailed.Count; i++)
                    {
                        Out("  " + BehaviourProbe.EntityFailed[i]);
                    }
                    List<string> ok = new List<string>();
                    ok.AddRange(NetProbe.Applied);
                    ok.AddRange(BuffProbe.Applied);
                    ok.AddRange(EventLog.Applied);
                    List<string> bad = new List<string>();
                    bad.AddRange(NetProbe.Failed);
                    bad.AddRange(BuffProbe.Failed);
                    bad.AddRange(EventLog.Failed);
                    Out("net/buff/event hooks applied " + ok.Count + ":");
                    for (int i = 0; i < ok.Count; i++)
                    {
                        Out("  " + ok[i]);
                    }
                    Out("net/buff/event hooks failed " + bad.Count + ":");
                    for (int i = 0; i < bad.Count; i++)
                    {
                        Out("  " + bad[i]);
                    }
                    Out("phases: " + PhaseProbe.State + " | gc: " + GcProbe.State + " | threadCpu=" + Native.CpuOk);
                    Out("heap: " + HeapNative.State + " | heap part types missing: " + HeapParts.MissingTypes());
                    return;
                }

                if (a == "missing")
                {
                    Out("unresolved members: " + StateReader.MissingMembers());
                    return;
                }

                if (a == "env")
                {
                    Out(StateReader.Environment());
                    return;
                }

                if (a == "cull")
                {
                    Out(CullProbe.Snapshot());
                    return;
                }

                if (a == "pools")
                {
                    string[] pl = PoolProbe.Snapshot().Split('\n');
                    for (int i = 0; i < pl.Length; i++)
                    {
                        if (pl[i].Length > 0)
                        {
                            Out(pl[i]);
                        }
                    }
                    return;
                }

                if (a == "native")
                {
                    if (_params.Count < 2)
                    {
                        Out(NativeProbe.Describe());
                        Out(NativeProbe.SummaryLine());
                        Out(NativeProbe.TopLine());
                        Out(NativeProbe.GrowthLine());
                        Out(NativeProbe.BundleLine());
                        Out("missing types: " + NativeProbe.MissingTypes());
                        return;
                    }

                    string b = _params[1].ToLowerInvariant();
                    if (b == "now")
                    {
                        NativeProbe.ClearFault();
                        Out(NativeProbe.RunNow());
                        Out(NativeProbe.TopLine());
                        Out(NativeProbe.BundleLine());
                        return;
                    }
                    if (b == "on" || b == "off")
                    {
                        NativeProbe.Enabled = b == "on";
                        if (NativeProbe.Enabled)
                        {
                            NativeProbe.ClearFault();
                        }
                        Out("native census " + b);
                        return;
                    }
                    if (b == "every" && _params.Count >= 3)
                    {
                        int sec;
                        if (int.TryParse(_params[2], out sec) && sec >= 10)
                        {
                            NativeProbe.IntervalSec = sec;
                            Out("native census every " + sec + "s");
                        }
                        else
                        {
                            Out("usage: proflog native every <sec>, minimum 10");
                        }
                        return;
                    }
                    if (b == "cap" && _params.Count >= 3)
                    {
                        int cap;
                        if (int.TryParse(_params[2], out cap) && cap >= 0)
                        {
                            NativeProbe.SizeCap = cap;
                            Out("native size cap " + cap);
                        }
                        else
                        {
                            Out("usage: proflog native cap <n>");
                        }
                        return;
                    }
                    if (b == "names" && _params.Count >= 3)
                    {
                        NativeProbe.TrackNames = _params[2].ToLowerInvariant() == "on";
                        Out("native name tracking " + (NativeProbe.TrackNames ? "on" : "off"));
                        return;
                    }
                    if (b == "components" && _params.Count >= 3)
                    {
                        NativeProbe.Components = _params[2].ToLowerInvariant() == "on";
                        Out("native component census " + (NativeProbe.Components ? "on" : "off"));
                        return;
                    }
                    Out("usage: proflog native [now|on|off|every <sec>|cap <n>|names on|off|components on|off]");
                    return;
                }

                if (a == "bundles")
                {
                    Out(NativeProbe.BundleLine());
                    return;
                }

                if (a == "pooldetail")
                {
                    if (_params.Count < 2)
                    {
                        Out("usage: proflog pooldetail on|off, currently " + (Sampler.PoolDetail ? "on" : "off"));
                        return;
                    }
                    Sampler.PoolDetail = _params[1].ToLowerInvariant() == "on";
                    Out("pool detail rows " + (Sampler.PoolDetail ? "on" : "off"));
                    return;
                }

                if (a == "cullbench")
                {
                    int n = 3;
                    if (_params.Count >= 2)
                    {
                        int.TryParse(_params[1], out n);
                    }
                    string report = CullProbe.Bench(n);
                    string[] lines = report.Split('\n');
                    for (int i = 0; i < lines.Length; i++)
                    {
                        Out(lines[i]);
                        Sampler.Say("cullbench| " + lines[i]);
                    }
                    return;
                }

                if (a == "lockprobe")
                {
                    if (_params.Count < 2)
                    {
                        Out("usage: proflog lockprobe on|off, currently " + (CullProbe.LockProbe ? "on" : "off"));
                        return;
                    }
                    CullProbe.LockProbe = _params[1].ToLowerInvariant() == "on";
                    Out("lockprobe " + (CullProbe.LockProbe ? "on" : "off"));
                    return;
                }

                if (a == "reset")
                {
                    Counters.Reset();
                    Out("counters zeroed");
                    return;
                }

                if (a == "status")
                {
                    Out(Sampler.Status());
                    return;
                }

                Out("unknown subcommand '" + _params[0] + "', see 'help proflog'");
            }
            catch (Exception ex)
            {
                Out("proflog error: " + ex.Message);
            }
        }
    }
}
