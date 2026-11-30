#if EH_DEV
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;

namespace EndlessHorizon
{
    internal static class StonesProbe
    {
        private const string Tag = "EH_STONES ";

        [DebugAction("Endless Horizon", "Scattered Stones: log rubble and rule check", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void LogRubble()
        {
            try
            {
                Map map = Find.CurrentMap;
                if (map == null)
                {
                    Log.Message(HorizonLog.Prefix + Tag + "failed=no map");
                    return;
                }
                Log.Message(HorizonLog.Prefix + Tag + Compat_ScatteredStones.Summary(map) + " | " + RuleCheck(map) + " | " + ShownFilth(map));
            }
            catch (Exception ex)
            {
                Log.Error(HorizonLog.Prefix + Tag + "failed. " + ex);
            }
        }

        private static string RuleCheck(Map map)
        {
            MethodInfo validate = AccessTools.Method(AccessTools.TypeByName(ScatteredStonesRules.UtilityType), "ValidateCell",
                new[] { typeof(IntVec3), typeof(Map), typeof(bool) });
            if (validate == null) return "rule=no ValidateCell";
            ThingDef rubble = DefDatabase<ThingDef>.GetNamedSilentFail(ScatteredStonesRules.RubbleDefName);
            CellRect whole = CellRect.WholeMap(map);
            int cliffs = 0, allowed = 0, differ = 0, carrying = 0;
            IntVec3 firstDiffer = IntVec3.Invalid;
            var args = new object[3];
            ScatteredStonesRules.Side Near(IntVec3 n) => n.InBounds(map) ? ScatteredStonesRules.OnMap(map, n) : ScatteredStonesRules.Side.Unknown;
            foreach (IntVec3 c in whole)
            {
                Building edifice = c.GetEdifice(map);
                if (edifice == null || !ScatteredStonesRules.IsCliff(edifice.def) || c.Fogged(map) || whole.IsOnEdge(c)) continue;
                cliffs++;
                args[0] = c;
                args[1] = map;
                args[2] = false;
                bool theirs = (bool)validate.Invoke(null, args);
                bool ours = ScatteredStonesRules.Allows(Near(c + IntVec3.North), Near(c + IntVec3.South), Near(c + IntVec3.East), Near(c + IntVec3.West));
                if (theirs) allowed++;
                if (theirs != ours)
                {
                    differ++;
                    if (!firstDiffer.IsValid) firstDiffer = c;
                }
                if (theirs && rubble != null && c.GetFirstThing(map, rubble) != null) carrying++;
            }
            return $"cliffs={cliffs} allowed={allowed} differ={differ}{(firstDiffer.IsValid ? " firstDiffer=" + firstDiffer : "")} "
                + $"allowedCarryingRubble={carrying} mapAgeDays={map.AgeInDays:0.0}";
        }

        private static string ShownFilth(Map map)
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.Filth))
            {
                if (!OutsideSources.IsShown(t)) continue;
                counts.TryGetValue(t.def.defName, out int n);
                counts[t.def.defName] = n + 1;
            }
            var parts = new List<string>();
            foreach (KeyValuePair<string, int> pair in counts) parts.Add(pair.Key + ":" + pair.Value);
            return "shownFilth=" + (parts.Count == 0 ? "none" : string.Join(",", parts));
        }
    }
}
#endif
