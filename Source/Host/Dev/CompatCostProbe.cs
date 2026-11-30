#if EH_DEV
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LudeonTK;
using UnityEngine;
using Verse;

namespace EndlessHorizon
{
    internal static class CompatCostProbe
    {
        private const string Tag = "EH_COMPATCOST ";
        private const string EhHarmonyId = "jongsh.endlesshorizon";

        private static readonly string[][] Timed =
        {
            new[] { "Patch_MapUpdate", "Postfix" }, new[] { "Patch_MapPostTick", "Postfix" },
            new[] { "QWEffects", "Frame" }, new[] { "QWPuddles", "Draw" }, new[] { "QWLandscape", "Draw" }, new[] { "QWLife", "Draw" },
            new[] { "QWExtra", "Draw" }, new[] { "QWClassics", "Draw" }, new[] { "QWFloors", "Draw" }, new[] { "QWStars", "Draw" },
            new[] { "QWIcicles", "Draw" }, new[] { "QWTreeFall", "Draw" }, new[] { "QWWild", "Draw" }, new[] { "QWNooks", "Draw" },
            new[] { "QWSky", "Draw" }, new[] { "QWPlaces", "Draw" }, new[] { "QWPond", "Draw" },
        };

        private sealed class Cost
        {
            internal string Name;
            internal long Total, Max;
            internal int Calls;
        }

        private static readonly Dictionary<MethodBase, Cost> costs = new Dictionary<MethodBase, Cost>();
        private static Harmony harmony;
        private static bool counting;
        private static int startFrame, startTick;
        private static float startTime;

        private static string N(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

        private static bool Patched()
        {
            if (harmony != null) return true;
            var made = new Harmony("jongsh.endlesshorizon.dev.compatcost");
            var before = new HarmonyMethod(typeof(CompatCostProbe), nameof(Before)) { priority = Priority.First };
            var after = new HarmonyMethod(typeof(CompatCostProbe), nameof(After)) { priority = Priority.Last };
            foreach (string[] t in Timed)
            {
                Type type = AccessTools.TypeByName("QuietWonders." + t[0]);
                if (type == null) continue;
                foreach (MethodInfo m in AccessTools.GetDeclaredMethods(type))
                {
                    if (m.Name != t[1] || m.IsAbstract || m.IsGenericMethodDefinition || m.GetMethodBody() == null) continue;
                    try
                    {
                        made.Patch(m, prefix: before, postfix: after);
                        costs[m] = new Cost { Name = t[0] + "." + t[1] };
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"{HorizonLog.Prefix}{Tag}{t[0]}.{t[1]} cannot be timed. {ex}");
                    }
                }
            }
            harmony = made;
            return true;
        }

        private static void Before(out long __state) => __state = counting ? Stopwatch.GetTimestamp() : 0L;

        private static void After(MethodBase __originalMethod, long __state)
        {
            if (__state == 0L || !counting || !costs.TryGetValue(__originalMethod, out Cost c)) return;
            long took = Stopwatch.GetTimestamp() - __state;
            c.Total += took;
            c.Calls++;
            if (took > c.Max) c.Max = took;
        }

        [DebugAction("Endless Horizon", "Compat cost: start", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void Start()
        {
            try
            {
                if (!Patched()) return;
                foreach (Cost c in costs.Values)
                {
                    c.Total = c.Max = 0;
                    c.Calls = 0;
                }
                startFrame = Time.frameCount;
                startTick = Find.TickManager.TicksGame;
                startTime = Time.realtimeSinceStartup;
                counting = true;
                Log.Message($"{HorizonLog.Prefix}{Tag}started timed={costs.Count}");
            }
            catch (Exception ex)
            {
                Log.Error(HorizonLog.Prefix + Tag + "start failed. " + ex);
            }
        }

        [DebugAction("Endless Horizon", "Compat cost: log", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void Report()
        {
            try
            {
                counting = false;
                int frames = Math.Max(1, Time.frameCount - startFrame), ticks = Find.TickManager.TicksGame - startTick;
                float seconds = Time.realtimeSinceStartup - startTime;
                double ms = 1000.0 / Stopwatch.Frequency;
                CellRect view = Find.CameraDriver.CurrentViewRect;
                var b = new StringBuilder();
                b.Append($"{HorizonLog.Prefix}{Tag}frames={frames} ticks={ticks} seconds={N(seconds)} frameMs={N(seconds * 1000.0 / frames)} ")
                 .Append($"view={view.Width}x{view.Height} at {view.CenterCell.x},{view.CenterCell.z} rootSize={N(Find.CameraDriver.ZoomRootSize)} ")
                 .Append($"ehOnQw={EhPatchesOnQuietWonders()} |");
                foreach (Cost c in costs.Values.Where(c => c.Calls > 0).OrderByDescending(c => c.Total))
                    b.Append($" {c.Name}:{c.Calls}/{N(c.Total * ms / frames)}/{N(c.Max * ms)}");
                Log.Message(b.ToString());
            }
            catch (Exception ex)
            {
                Log.Error(HorizonLog.Prefix + Tag + "log failed. " + ex);
            }
        }

        private static int EhPatchesOnQuietWonders()
        {
            Assembly qw = AccessTools.TypeByName("QuietWonders.QWSky")?.Assembly;
            if (qw == null) return -1;
            return Harmony.GetAllPatchedMethods().Count(m => m.DeclaringType?.Assembly == qw && Harmony.GetPatchInfo(m)?.Owners.Contains(EhHarmonyId) == true);
        }

        [DebugAction("Endless Horizon", "Compat cost: remove EH from Quiet Wonders (until restart)", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void RemoveFromQuietWonders()
        {
            try
            {
                Assembly qw = AccessTools.TypeByName("QuietWonders.QWSky")?.Assembly;
                if (qw == null)
                {
                    Log.Message($"{HorizonLog.Prefix}{Tag}removed none: Quiet Wonders is not loaded");
                    return;
                }
                var eh = new Harmony(EhHarmonyId);
                int removed = 0;
                foreach (MethodBase m in Harmony.GetAllPatchedMethods().ToList())
                {
                    if (m.DeclaringType?.Assembly != qw || Harmony.GetPatchInfo(m)?.Owners.Contains(EhHarmonyId) != true) continue;
                    eh.Unpatch(m, HarmonyPatchType.All, EhHarmonyId);
                    removed++;
                }
                Log.Message($"{HorizonLog.Prefix}{Tag}removed={removed} left={EhPatchesOnQuietWonders()}");
            }
            catch (Exception ex)
            {
                Log.Error(HorizonLog.Prefix + Tag + "remove failed. " + ex);
            }
        }
    }
}
#endif
