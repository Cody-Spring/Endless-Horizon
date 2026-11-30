#if EH_DEV
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LudeonTK;
using Verse;

namespace EndlessHorizon
{
    internal static class SmoothTerrainProbe
    {
        private const string Tag = "EH_STCOST ";

        [DebugAction("Endless Horizon", "Smooth Terrain: time map sections", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void TimeSections()
        {
            try
            {
                Map map = Find.CurrentMap;
                Section[,] sections = map == null ? null : ExtensionSections.SectionsOf(map);
                if (sections == null)
                {
                    Log.Message(HorizonLog.Prefix + Tag + "failed=no sections");
                    return;
                }
                CellRect whole = CellRect.WholeMap(map);
                var interior = new List<double>();
                var edge = new List<double>();
                foreach (Section section in sections)
                {
                    if (section == null) continue;
                    SectionLayer layer = section.GetLayer(typeof(SectionLayer_Terrain));
                    if (layer == null) continue;
                    CellRect window = section.CellRect.ExpandedBy(Compat_SmoothTerrain.Reach);
                    bool inside = whole.Contains(window.Min) && whole.Contains(window.Max);
                    bool onEdge = section.CellRect.minX == 0 || section.CellRect.minZ == 0
                        || section.CellRect.maxX >= whole.maxX || section.CellRect.maxZ >= whole.maxZ;
                    if (!inside && !onEdge) continue;
                    List<double> into = inside ? interior : edge;
                    if (into.Count >= 30) continue;
                    long started = Stopwatch.GetTimestamp();
                    layer.Regenerate();
                    into.Add((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
                }
                Log.Message(HorizonLog.Prefix + Tag + "interior " + Stats(interior) + " | edge " + Stats(edge)
                    + " | smoothterrain=" + Compat_SmoothTerrain.Detail);
            }
            catch (Exception ex)
            {
                Log.Error(HorizonLog.Prefix + Tag + "failed. " + ex);
            }
        }

        [DebugAction("Endless Horizon", "Extensions: toggle own budget per owner (before decision 033)", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void ToggleOwnBudgets()
        {
            ExtensionRing.OwnBudgets = !ExtensionRing.OwnBudgets;
            Log.Message(HorizonLog.Prefix + "EH_BUDGET own=" + ExtensionRing.OwnBudgets);
        }

        private static string Stats(List<double> ms)
        {
            if (ms.Count == 0) return "n=0";
            List<double> sorted = ms.OrderBy(v => v).ToList();
            return $"n={ms.Count} avg={ms.Average():0.00}ms median={sorted[sorted.Count / 2]:0.00}ms max={sorted[sorted.Count - 1]:0.00}ms";
        }
    }
}
#endif
