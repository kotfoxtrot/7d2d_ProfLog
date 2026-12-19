using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;

namespace ProfLog
{
    public static class CoroutineProbe
    {
        public static volatile bool Enabled = true;
        public static int BudgetMs = 4;
        public static int Patched;
        public static string State = "not installed";

        private static Harmony harmony;
        private static readonly HashSet<Type> known = new HashSet<Type>();
        private static readonly Queue<Type> pending = new Queue<Type>();

        public static int Known
        {
            get { return known.Count; }
        }

        public static void Apply(Harmony h)
        {
            harmony = h;
            h.Patch(AccessTools.Method(typeof(MonoBehaviour), "StartCoroutine", new Type[] { typeof(IEnumerator) }),
                new HarmonyMethod(AccessTools.Method(typeof(CoroutineProbe), "PreStart")));
            State = "installed";
        }

        public static void PreStart(IEnumerator routine)
        {
            See(routine);
        }

        private static void See(IEnumerator e)
        {
            if (e == null || !Enabled)
            {
                return;
            }
            Type t = e.GetType();
            lock (known)
            {
                if (!known.Add(t) || t.ContainsGenericParameters || t.Assembly == typeof(string).Assembly || t.Assembly == typeof(CoroutineProbe).Assembly)
                {
                    return;
                }
                pending.Enqueue(t);
            }
        }

        public static void MainThreadWork()
        {
            if (harmony == null || pending.Count == 0)
            {
                return;
            }
            long budget = Stopwatch.Frequency * BudgetMs / 1000L;
            long t0 = Stopwatch.GetTimestamp();
            do
            {
                Type t;
                lock (known)
                {
                    if (pending.Count == 0)
                    {
                        return;
                    }
                    t = pending.Dequeue();
                }
                if (Scope.AddCoroutine(harmony, t))
                {
                    Patched++;
                }
            }
            while (Stopwatch.GetTimestamp() - t0 < budget);
        }
    }
}
