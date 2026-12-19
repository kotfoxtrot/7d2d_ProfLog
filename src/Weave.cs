using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace ProfLog
{
    public static class Weave
    {
        private sealed class Plan
        {
            public int Id;
            public MethodInfo Enter;
            public MethodInfo Leave;
            public int Arg;
        }

        private static readonly Dictionary<MethodBase, List<Plan>> plans = new Dictionary<MethodBase, List<Plan>>(512);
        private static readonly MethodInfo self = AccessTools.Method(typeof(Weave), "Transpiler");

        public static void Patch(Harmony h, MethodInfo target, int id, MethodInfo enter, MethodInfo leave, int arg)
        {
            Plan p = new Plan();
            p.Id = id;
            p.Enter = enter;
            p.Leave = leave;
            p.Arg = arg;
            lock (plans)
            {
                List<Plan> l;
                bool first = !plans.TryGetValue(target, out l);
                if (first)
                {
                    l = new List<Plan>(2);
                    plans[target] = l;
                }
                l.Add(p);
                try
                {
                    if (!first)
                    {
                        h.Unpatch(target, self);
                    }
                    h.Patch(target, transpiler: new HarmonyMethod(self));
                }
                catch
                {
                    l.Remove(p);
                    if (l.Count == 0)
                    {
                        plans.Remove(target);
                    }
                    throw;
                }
            }
        }

        public static void Remove(Harmony h, MethodInfo target, MethodInfo enter)
        {
            lock (plans)
            {
                List<Plan> l;
                if (!plans.TryGetValue(target, out l) || l.RemoveAll(p => p.Enter == enter) == 0)
                {
                    return;
                }
                h.Unpatch(target, self);
                if (l.Count == 0)
                {
                    plans.Remove(target);
                    return;
                }
                h.Patch(target, transpiler: new HarmonyMethod(self));
            }
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            List<Plan> l;
            if (!plans.TryGetValue(original, out l) || l.Count == 0)
            {
                return instructions;
            }
            List<CodeInstruction> o = new List<CodeInstruction>(256);
            for (int i = 0; i < l.Count; i++)
            {
                Plan p = l[i];
                if (p.Arg >= 0)
                {
                    o.Add(new CodeInstruction(OpCodes.Ldarg, (short)p.Arg));
                }
                o.Add(new CodeInstruction(OpCodes.Ldc_I4, p.Id));
                o.Add(new CodeInstruction(OpCodes.Call, p.Enter));
            }
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.opcode != OpCodes.Ret)
                {
                    o.Add(ci);
                    continue;
                }
                int at = o.Count;
                for (int i = l.Count - 1; i >= 0; i--)
                {
                    o.Add(new CodeInstruction(OpCodes.Ldc_I4, l[i].Id));
                    o.Add(new CodeInstruction(OpCodes.Call, l[i].Leave));
                }
                o[at].labels.AddRange(ci.labels);
                ci.labels.Clear();
                o.Add(ci);
            }
            return o;
        }

        public static string Pretty(Type t)
        {
            string n = t.Name;
            if (t.DeclaringType == null)
            {
                return n;
            }
            int a = n.IndexOf('<');
            int b = n.IndexOf('>');
            if (a == 0 && b > 1)
            {
                n = n.Substring(1, b - 1);
            }
            return Pretty(t.DeclaringType) + "." + n;
        }
    }
}
