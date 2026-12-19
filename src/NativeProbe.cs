using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Profiling;

namespace ProfLog
{
    public sealed class NameRow
    {
        public string Type;
        public string Key;
        public long Count;
        public long Delta;
    }

    public static class NativeProbe
    {
        private sealed class Kind
        {
            public string Short;
            public string Full;
            public Type T;
            public bool Component;
            public int NameMode;
            public long Count;
            public long Active = -1L;
            public long Busy = -1L;
            public long Bytes;
            public long PrevCount;
            public long PrevBytes;
            public double ScanMs;
            public bool Sized;
            public Dictionary<string, int> PrevNames;
            public List<NameRow> NameRows;
        }

        public const int IdxMesh = 0;
        public const int IdxTex2d = 1;
        public const int IdxMaterial = 5;
        public const int IdxShader = 6;
        public const int IdxGameObject = 7;
        public const int IdxAnimClip = 10;

        private static readonly string[] AssetFull =
        {
            "UnityEngine.Mesh",
            "UnityEngine.Texture2D",
            "UnityEngine.Texture2DArray",
            "UnityEngine.Cubemap",
            "UnityEngine.RenderTexture",
            "UnityEngine.Material",
            "UnityEngine.Shader",
            "UnityEngine.GameObject",
            "UnityEngine.Sprite",
            "UnityEngine.AudioClip",
            "UnityEngine.AnimationClip",
            "UnityEngine.ScriptableObject",
            "UnityEngine.TextAsset",
            "UnityEngine.Font"
        };

        private static readonly string[] AssetShort =
        {
            "mesh", "tex2d", "tex2darr", "cubemap", "rendertex",
            "material", "shader", "gameobject", "sprite",
            "audioclip", "animclip", "scriptableobj", "textasset", "font"
        };

        private static readonly int[] AssetNameMode =
        {
            1, 0, 0, 0, 0,
            1, 0, 0, 0,
            0, 0, 2, 0, 0
        };

        private const int TopN = 12;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly object stateLock = new object();

        public static volatile bool Enabled = true;
        public static volatile int IntervalSec = 300;
        public static volatile int CheckEveryFrames = 40;
        public static volatile int SizeCap = 300000;
        public static volatile bool TrackNames = true;
        public static volatile bool Components = true;
        public static volatile int NameTop = 25;
        public static volatile int NameGrowthTop = 15;
        public static volatile int WarnMs = 500;

        public static volatile bool Faulted;
        public static string FaultReason = "";

        private static Kind[] kinds;
        private static bool initDone;
        private static int frameTick;
        private static long lastRunTicks;

        public static long Censuses;
        private static double lastCensusMs;
        private static double lastStepMaxMs;
        private static int lastBundles;
        private static string lastBundleList = "";

        private static int step = -1;
        private static double censusSum;
        private static double censusStepMax;
        private static string censusSlowest = "";

        private static readonly long[] topBytes = new long[TopN];
        private static readonly string[] topLabel = new string[TopN];
        private static int topUsed;

        private static FieldInfo abmInstance;
        private static FieldInfo abmDict;
        private static bool bundleInitDone;

        public static int TypeCount
        {
            get { return (kinds != null) ? kinds.Length : 0; }
        }

        public static string TypeName(int i)
        {
            return (kinds != null && i >= 0 && i < kinds.Length) ? kinds[i].Short : "?";
        }

        public static bool Available
        {
            get { return kinds != null && kinds.Length > 0; }
        }

        public static bool InProgress
        {
            get { return step >= 0; }
        }

        public static double SecondsSinceCensus
        {
            get
            {
                if (lastRunTicks == 0L)
                {
                    return -1.0;
                }
                return (Stopwatch.GetTimestamp() - lastRunTicks) / (double)Stopwatch.Frequency;
            }
        }

        public static void Init()
        {
            if (initDone)
            {
                return;
            }
            initDone = true;
            try
            {
                List<Kind> k = new List<Kind>(32);
                for (int i = 0; i < AssetFull.Length; i++)
                {
                    Kind e = new Kind();
                    e.Short = AssetShort[i];
                    e.Full = AssetFull[i];
                    e.T = ResolveType(AssetFull[i]);
                    e.NameMode = AssetNameMode[i];
                    k.Add(e);
                }
                AddComponent(k, "animator", typeof(Animator), 0);
                AddComponent(k, "rigidbody", typeof(Rigidbody), 3);
                AddComponent(k, "charctrl", typeof(CharacterController), 0);
                AddComponent(k, "meshcollider", typeof(MeshCollider), 3);
                AddComponent(k, "boxcollider", typeof(BoxCollider), 3);
                AddComponent(k, "capsulecollider", typeof(CapsuleCollider), 3);
                AddComponent(k, "spherecollider", typeof(SphereCollider), 3);
                AddComponent(k, "meshrenderer", typeof(MeshRenderer), 0);
                AddComponent(k, "skinnedmesh", typeof(SkinnedMeshRenderer), 0);
                AddComponent(k, "particlesys", typeof(ParticleSystem), 0);
                AddComponent(k, "audiosource", typeof(AudioSource), 0);
                AddComponent(k, "light", typeof(Light), 0);
                AddComponent(k, "monobehaviour", typeof(MonoBehaviour), 2);
                kinds = k.ToArray();
            }
            catch (Exception ex)
            {
                Fault(ex);
            }
        }

        private static void AddComponent(List<Kind> k, string shortName, Type t, int nameMode)
        {
            Kind e = new Kind();
            e.Short = shortName;
            e.Full = t.FullName;
            e.T = t;
            e.Component = true;
            e.NameMode = nameMode;
            k.Add(e);
        }

        private static Type ResolveType(string full)
        {
            try
            {
                Type t = Type.GetType(full + ", UnityEngine.CoreModule", false);
                if (t != null)
                {
                    return t;
                }
            }
            catch
            {
            }
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    try
                    {
                        Type t = asms[i].GetType(full, false);
                        if (t != null)
                        {
                            return t;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        public static void Tick()
        {
            if (Faulted || !Enabled || !Sampler.Running)
            {
                return;
            }
            try
            {
                if (step >= 0)
                {
                    RunStep();
                    return;
                }
                int period = CheckEveryFrames;
                if (period < 1)
                {
                    period = 1;
                }
                if (++frameTick < period)
                {
                    return;
                }
                frameTick = 0;
                long now = Stopwatch.GetTimestamp();
                if (lastRunTicks != 0L)
                {
                    double since = (now - lastRunTicks) / (double)Stopwatch.Frequency;
                    if (since < IntervalSec)
                    {
                        return;
                    }
                }
                Begin(now);
            }
            catch (Exception ex)
            {
                step = -1;
                Fault(ex);
            }
        }

        public static string RunNow()
        {
            try
            {
                Init();
                if (!Available)
                {
                    return "no types resolved";
                }
                if (step < 0)
                {
                    Begin(Stopwatch.GetTimestamp());
                }
                while (step >= 0)
                {
                    RunStep();
                }
                return SummaryLine();
            }
            catch (Exception ex)
            {
                step = -1;
                return "failed: " + ex.Message;
            }
        }

        private static void Begin(long now)
        {
            Init();
            if (kinds == null)
            {
                return;
            }
            lastRunTicks = now;
            censusSum = 0.0;
            censusStepMax = 0.0;
            censusSlowest = "";
            lock (stateLock)
            {
                topUsed = 0;
                for (int i = 0; i < TopN; i++)
                {
                    topBytes[i] = 0L;
                    topLabel[i] = null;
                }
            }
            step = 0;
        }

        private static void RunStep()
        {
            if (kinds == null)
            {
                step = -1;
                return;
            }
            if (step < kinds.Length)
            {
                Kind k = kinds[step];
                step++;
                if (k.Component && !Components)
                {
                    return;
                }
                long t0 = Stopwatch.GetTimestamp();
                Scan(k);
                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                censusSum += ms;
                if (ms > censusStepMax)
                {
                    censusStepMax = ms;
                    censusSlowest = k.Short;
                }
                return;
            }

            long tb = Stopwatch.GetTimestamp();
            ReadBundles();
            censusSum += (Stopwatch.GetTimestamp() - tb) * 1000.0 / Stopwatch.Frequency;
            lock (stateLock)
            {
                lastCensusMs = censusSum;
                lastStepMaxMs = censusStepMax;
                Censuses++;
            }
            step = -1;

            string line = string.Format(Inv, "census #{0} total={1:F0}ms max_step={2:F0}ms ({3}) types={4} bundles={5}",
                Censuses, lastCensusMs, lastStepMaxMs, censusSlowest, ResolvedCount(), lastBundles);
            EventLog.Add("census", line, lastCensusMs);
            if (Censuses == 1L || lastStepMaxMs > WarnMs)
            {
                Log.Out("[ProfLog] native " + line);
            }
        }

        private static void Scan(Kind k)
        {
            long count = 0L;
            long bytes = 0L;
            long active = -1L;
            long busy = -1L;
            bool sized = false;
            List<NameRow> nameRows = null;
            Dictionary<string, int> names = null;
            long t0 = Stopwatch.GetTimestamp();

            if (k.T != null)
            {
                try
                {
                    UnityEngine.Object[] all = k.Component
                        ? UnityEngine.Object.FindObjectsByType(k.T, FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                        : Resources.FindObjectsOfTypeAll(k.T);
                    if (all != null)
                    {
                        count = all.Length;
                        if (TrackNames && k.NameMode != 0)
                        {
                            names = (k.NameMode == 3) ? BodyNames(all) : new Dictionary<string, int>(256);
                        }
                        if (k.Component)
                        {
                            CountFlags(k.Short, all, out active, out busy);
                        }
                        int cap = SizeCap;
                        bool size = !k.Component && cap > 0 && all.Length <= cap;
                        sized = size;
                        for (int i = 0; i < all.Length; i++)
                        {
                            UnityEngine.Object o = all[i];
                            if (o == null)
                            {
                                continue;
                            }
                            if (names != null && k.NameMode != 3)
                            {
                                string key;
                                try
                                {
                                    key = (k.NameMode == 1) ? o.name : o.GetType().FullName;
                                }
                                catch
                                {
                                    key = "?";
                                }
                                if (string.IsNullOrEmpty(key))
                                {
                                    key = "(unnamed)";
                                }
                                int c;
                                names.TryGetValue(key, out c);
                                names[key] = c + 1;
                            }
                            if (!size)
                            {
                                continue;
                            }
                            long b = 0L;
                            try
                            {
                                b = Profiler.GetRuntimeMemorySizeLong(o);
                            }
                            catch
                            {
                            }
                            if (b <= 0L)
                            {
                                continue;
                            }
                            bytes += b;
                            if (TrackNames && b > topBytes[TopN - 1])
                            {
                                lock (stateLock)
                                {
                                    OfferTop(k.Short, o, b);
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            if (names != null)
            {
                nameRows = BuildNameRows(k, names);
            }

            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            lock (stateLock)
            {
                k.PrevCount = k.Count;
                k.PrevBytes = k.Bytes;
                k.Count = count;
                k.Bytes = bytes;
                k.Active = active;
                k.Busy = busy;
                k.Sized = sized;
                k.ScanMs = ms;
                if (names != null)
                {
                    k.PrevNames = names;
                    k.NameRows = nameRows;
                }
            }
        }

        private static void CountFlags(string shortName, UnityEngine.Object[] all, out long active, out long busy)
        {
            active = 0L;
            busy = -1L;
            try
            {
                switch (shortName)
                {
                    case "animator":
                        busy = 0L;
                        for (int i = 0; i < all.Length; i++)
                        {
                            Animator a = all[i] as Animator;
                            if (a == null || !a.isActiveAndEnabled)
                            {
                                continue;
                            }
                            active++;
                            if (a.cullingMode == AnimatorCullingMode.AlwaysAnimate)
                            {
                                busy++;
                            }
                        }
                        break;
                    case "rigidbody":
                        busy = 0L;
                        for (int i = 0; i < all.Length; i++)
                        {
                            Rigidbody r = all[i] as Rigidbody;
                            if (r == null)
                            {
                                continue;
                            }
                            active++;
                            if (!r.isKinematic && !r.IsSleeping())
                            {
                                busy++;
                            }
                        }
                        break;
                    case "skinnedmesh":
                        busy = 0L;
                        for (int i = 0; i < all.Length; i++)
                        {
                            SkinnedMeshRenderer s = all[i] as SkinnedMeshRenderer;
                            if (s == null || !s.enabled)
                            {
                                continue;
                            }
                            active++;
                            if (s.updateWhenOffscreen)
                            {
                                busy++;
                            }
                        }
                        break;
                    case "particlesys":
                        busy = 0L;
                        for (int i = 0; i < all.Length; i++)
                        {
                            ParticleSystem p = all[i] as ParticleSystem;
                            if (p == null)
                            {
                                continue;
                            }
                            active++;
                            if (p.isPlaying)
                            {
                                busy++;
                            }
                        }
                        break;
                    case "audiosource":
                        busy = 0L;
                        for (int i = 0; i < all.Length; i++)
                        {
                            AudioSource s = all[i] as AudioSource;
                            if (s == null || !s.isActiveAndEnabled)
                            {
                                continue;
                            }
                            active++;
                            if (s.isPlaying)
                            {
                                busy++;
                            }
                        }
                        break;
                    default:
                        for (int i = 0; i < all.Length; i++)
                        {
                            UnityEngine.Object o = all[i];
                            Behaviour b = o as Behaviour;
                            if (b != null)
                            {
                                if (b.isActiveAndEnabled)
                                {
                                    active++;
                                }
                                continue;
                            }
                            Collider c = o as Collider;
                            if (c != null)
                            {
                                if (c.enabled)
                                {
                                    active++;
                                }
                                continue;
                            }
                            Renderer r = o as Renderer;
                            if (r != null)
                            {
                                if (r.enabled)
                                {
                                    active++;
                                }
                                continue;
                            }
                            if (o != null)
                            {
                                active++;
                            }
                        }
                        break;
                }
            }
            catch
            {
            }
        }

        private static readonly string[] BodyKinds =
        {
            "kinematic", "dynamic asleep", "dynamic awake", "static",
            "on kinematic", "on dynamic", "trigger", "trigger on body"
        };

        private static Dictionary<string, int> BodyNames(UnityEngine.Object[] all)
        {
            int[] n = new int[32 * 8];
            for (int i = 0; i < all.Length; i++)
            {
                int kind;
                int layer;
                Rigidbody r = all[i] as Rigidbody;
                if ((object)r != null)
                {
                    layer = r.gameObject.layer;
                    kind = r.isKinematic ? 0 : (r.IsSleeping() ? 1 : 2);
                }
                else
                {
                    Collider c = all[i] as Collider;
                    if ((object)c == null || !c.enabled)
                    {
                        continue;
                    }
                    layer = c.gameObject.layer;
                    Rigidbody on = c.attachedRigidbody;
                    bool body = on != null;
                    kind = c.isTrigger ? (body ? 7 : 6) : (!body ? 3 : (on.isKinematic ? 4 : 5));
                }
                n[layer * 8 + kind]++;
            }
            Dictionary<string, int> o = new Dictionary<string, int>(64);
            for (int i = 0; i < n.Length; i++)
            {
                if (n[i] > 0)
                {
                    string layerName = LayerMask.LayerToName(i / 8);
                    o["layer " + (i / 8) + " " + (string.IsNullOrEmpty(layerName) ? "?" : layerName) + ": " + BodyKinds[i % 8]] = n[i];
                }
            }
            return o;
        }

        private static List<NameRow> BuildNameRows(Kind k, Dictionary<string, int> names)
        {
            List<KeyValuePair<string, int>> byCount = new List<KeyValuePair<string, int>>(names);
            byCount.Sort((a, b) => b.Value.CompareTo(a.Value));
            Dictionary<string, int> prev = k.PrevNames;
            List<NameRow> rows = new List<NameRow>(64);
            HashSet<string> seen = new HashSet<string>();
            int top = Math.Min(byCount.Count, Math.Max(0, NameTop));
            for (int i = 0; i < top; i++)
            {
                rows.Add(MakeRow(k.Short, byCount[i].Key, byCount[i].Value, prev));
                seen.Add(byCount[i].Key);
            }
            if (prev != null)
            {
                List<NameRow> growth = new List<NameRow>(64);
                foreach (KeyValuePair<string, int> kv in names)
                {
                    if (seen.Contains(kv.Key))
                    {
                        continue;
                    }
                    int p;
                    prev.TryGetValue(kv.Key, out p);
                    if (kv.Value > p)
                    {
                        growth.Add(MakeRow(k.Short, kv.Key, kv.Value, prev));
                    }
                }
                growth.Sort((a, b) => b.Delta.CompareTo(a.Delta));
                int gt = Math.Min(growth.Count, Math.Max(0, NameGrowthTop));
                for (int i = 0; i < gt; i++)
                {
                    rows.Add(growth[i]);
                }
            }
            return rows;
        }

        private static NameRow MakeRow(string type, string key, int count, Dictionary<string, int> prev)
        {
            NameRow r = new NameRow();
            r.Type = type;
            r.Key = key;
            r.Count = count;
            if (prev != null)
            {
                int p;
                prev.TryGetValue(key, out p);
                r.Delta = count - p;
            }
            else
            {
                r.Delta = count;
            }
            return r;
        }

        private static void OfferTop(string typeShort, UnityEngine.Object o, long bytes)
        {
            int pos = TopN - 1;
            while (pos > 0 && topBytes[pos - 1] < bytes)
            {
                topBytes[pos] = topBytes[pos - 1];
                topLabel[pos] = topLabel[pos - 1];
                pos--;
            }
            string nm;
            try
            {
                nm = o.name;
            }
            catch
            {
                nm = "?";
            }
            if (string.IsNullOrEmpty(nm))
            {
                nm = "(unnamed)";
            }
            topBytes[pos] = bytes;
            topLabel[pos] = typeShort + ":" + nm;
            if (topUsed < TopN)
            {
                topUsed++;
            }
        }

        private static void ReadBundles()
        {
            int count = 0;
            string list = "";
            if (!bundleInitDone)
            {
                bundleInitDone = true;
                try
                {
                    Type t = ResolveGameType("AssetBundleManager");
                    if (t != null)
                    {
                        abmInstance = t.GetField("instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        abmDict = t.GetField("dictAssetBundleRefs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                }
                catch
                {
                }
            }
            if (abmInstance != null && abmDict != null)
            {
                try
                {
                    object inst = abmInstance.GetValue(null);
                    IDictionary d = (inst != null) ? abmDict.GetValue(inst) as IDictionary : null;
                    if (d != null)
                    {
                        count = d.Count;
                        StringBuilder b = new StringBuilder(256);
                        int n = 0;
                        foreach (object key in d.Keys)
                        {
                            if (n >= 40)
                            {
                                b.Append(" ...");
                                break;
                            }
                            if (n > 0)
                            {
                                b.Append(' ');
                            }
                            b.Append(Basename(key as string));
                            n++;
                        }
                        list = b.ToString();
                    }
                }
                catch
                {
                }
            }
            lock (stateLock)
            {
                lastBundles = count;
                lastBundleList = list;
            }
        }

        private static string Basename(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return "?";
            }
            int i = s.LastIndexOf('/');
            int j = s.LastIndexOf('\\');
            if (j > i)
            {
                i = j;
            }
            return (i >= 0 && i + 1 < s.Length) ? s.Substring(i + 1) : s;
        }

        private static Type ResolveGameType(string name)
        {
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    try
                    {
                        Type t = asms[i].GetType(name, false);
                        if (t != null)
                        {
                            return t;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        public static bool CopyRow(int i, out long count, out long bytes, out long dCount, out long dBytes, out bool sized, out double scanMs, out long active, out long busy)
        {
            count = 0L;
            bytes = 0L;
            dCount = 0L;
            dBytes = 0L;
            sized = false;
            scanMs = 0.0;
            active = -1L;
            busy = -1L;
            if (kinds == null || i < 0 || i >= kinds.Length)
            {
                return false;
            }
            lock (stateLock)
            {
                Kind k = kinds[i];
                if (k.T == null || (k.Component && !Components))
                {
                    return false;
                }
                count = k.Count;
                bytes = k.Bytes;
                dCount = k.Count - k.PrevCount;
                dBytes = k.Bytes - k.PrevBytes;
                sized = k.Sized;
                scanMs = k.ScanMs;
                active = k.Active;
                busy = k.Busy;
            }
            return true;
        }

        public static List<NameRow> NameRows()
        {
            List<NameRow> all = new List<NameRow>(256);
            if (kinds == null)
            {
                return all;
            }
            lock (stateLock)
            {
                for (int i = 0; i < kinds.Length; i++)
                {
                    if (kinds[i].NameRows != null)
                    {
                        all.AddRange(kinds[i].NameRows);
                    }
                }
            }
            return all;
        }

        public static void Snapshot(out long totalCount, out long totalBytes, out int bundles, out double censusMs, out double ageSec, out double stepMaxMs)
        {
            totalCount = 0L;
            totalBytes = 0L;
            bundles = 0;
            censusMs = 0.0;
            stepMaxMs = 0.0;
            ageSec = SecondsSinceCensus;
            if (kinds == null)
            {
                return;
            }
            lock (stateLock)
            {
                for (int i = 0; i < kinds.Length; i++)
                {
                    if (kinds[i].Component)
                    {
                        continue;
                    }
                    totalCount += kinds[i].Count;
                    totalBytes += kinds[i].Bytes;
                }
                bundles = lastBundles;
                censusMs = lastCensusMs;
                stepMaxMs = lastStepMaxMs;
            }
        }

        public static long CountOf(int i)
        {
            if (kinds == null || i < 0 || i >= kinds.Length)
            {
                return 0L;
            }
            return kinds[i].Count;
        }

        public static long BytesOf(int i)
        {
            if (kinds == null || i < 0 || i >= kinds.Length)
            {
                return 0L;
            }
            return kinds[i].Bytes;
        }

        public static long CountByName(string shortName, out long active, out long busy)
        {
            active = -1L;
            busy = -1L;
            if (kinds == null)
            {
                return -1L;
            }
            for (int i = 0; i < kinds.Length; i++)
            {
                if (kinds[i].Short == shortName)
                {
                    active = kinds[i].Active;
                    busy = kinds[i].Busy;
                    return kinds[i].Count;
                }
            }
            return -1L;
        }

        public static int Bundles
        {
            get { return lastBundles; }
        }

        public static double LastCensusMs
        {
            get { return lastCensusMs; }
        }

        public static double Mb(long bytes)
        {
            return bytes / 1048576.0;
        }

        public static string SummaryLine()
        {
            if (kinds == null || Censuses == 0L)
            {
                return "native: no census yet";
            }
            StringBuilder b = new StringBuilder(480);
            b.Append("native: bundles=").Append(lastBundles);
            b.Append(" census=").Append(lastCensusMs.ToString("F0", Inv)).Append("ms maxStep=");
            b.Append(lastStepMaxMs.ToString("F0", Inv)).Append("ms age=");
            double age = SecondsSinceCensus;
            b.Append(age < 0.0 ? "n/a" : age.ToString("F0", Inv) + "s");
            lock (stateLock)
            {
                for (int i = 0; i < kinds.Length; i++)
                {
                    Kind k = kinds[i];
                    if (k.T == null || k.Count == 0L)
                    {
                        continue;
                    }
                    b.Append(" | ").Append(k.Short).Append('=').Append(k.Count);
                    if (k.Sized && k.Bytes > 0L)
                    {
                        b.Append('/').Append(Mb(k.Bytes).ToString("F1", Inv)).Append("MB");
                    }
                    if (k.Component && k.Active >= 0L)
                    {
                        b.Append(" act=").Append(k.Active);
                        if (k.Busy >= 0L)
                        {
                            b.Append(" busy=").Append(k.Busy);
                        }
                    }
                    long d = k.Count - k.PrevCount;
                    if (d != 0L && k.PrevCount != 0L)
                    {
                        b.Append(d > 0L ? " +" : " ").Append(d);
                    }
                }
            }
            return b.ToString();
        }

        public static string TopLine()
        {
            if (topUsed == 0)
            {
                return "native top: none";
            }
            StringBuilder b = new StringBuilder(256);
            b.Append("native top:");
            lock (stateLock)
            {
                for (int i = 0; i < topUsed && i < TopN; i++)
                {
                    if (topLabel[i] == null)
                    {
                        break;
                    }
                    b.Append(' ').Append(topLabel[i]).Append('=');
                    b.Append(Mb(topBytes[i]).ToString("F1", Inv)).Append("MB");
                }
            }
            return b.ToString();
        }

        public static string GrowthLine()
        {
            List<NameRow> rows = NameRows();
            rows.Sort((a, b) => b.Delta.CompareTo(a.Delta));
            StringBuilder b = new StringBuilder(256);
            b.Append("native growth:");
            int shown = 0;
            for (int i = 0; i < rows.Count && shown < 8; i++)
            {
                if (rows[i].Delta <= 0L)
                {
                    break;
                }
                b.Append(' ').Append(rows[i].Type).Append(':').Append(rows[i].Key).Append('=').Append(rows[i].Count);
                b.Append(" +").Append(rows[i].Delta);
                shown++;
            }
            if (shown == 0)
            {
                b.Append(" none");
            }
            return b.ToString();
        }

        public static string BundleLine()
        {
            return "native bundles: " + lastBundles + (lastBundleList.Length > 0 ? " [" + lastBundleList + "]" : "");
        }

        public static string Describe()
        {
            return "enabled=" + (Enabled ? "on" : "off")
                + " every=" + IntervalSec + "s check=" + CheckEveryFrames + "f"
                + " sizeCap=" + SizeCap + " names=" + (TrackNames ? "on" : "off")
                + " components=" + (Components ? "on" : "off")
                + " types=" + ResolvedCount() + "/" + TypeCount
                + (InProgress ? " in-progress step=" + step : "")
                + (Faulted ? " FAULTED(" + FaultReason + ")" : "");
        }

        public static int ResolvedCount()
        {
            if (kinds == null)
            {
                return 0;
            }
            int n = 0;
            for (int i = 0; i < kinds.Length; i++)
            {
                if (kinds[i].T != null)
                {
                    n++;
                }
            }
            return n;
        }

        public static string MissingTypes()
        {
            if (kinds == null)
            {
                return "not initialised";
            }
            StringBuilder b = new StringBuilder(128);
            for (int i = 0; i < kinds.Length; i++)
            {
                if (kinds[i].T == null)
                {
                    if (b.Length > 0)
                    {
                        b.Append(' ');
                    }
                    b.Append(kinds[i].Full);
                }
            }
            return (b.Length == 0) ? "none" : b.ToString();
        }

        private static void Fault(Exception ex)
        {
            Faulted = true;
            FaultReason = ex.Message;
            Log.Warning("[ProfLog] native probe disabled after error: " + ex);
        }

        public static void ClearFault()
        {
            Faulted = false;
            FaultReason = "";
        }
    }
}
