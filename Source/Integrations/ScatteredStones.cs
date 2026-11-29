using System;
using System.Collections.Generic;
using EndlessHorizon.Api;
using RimWorld;
using UnityEngine;
using Verse;

namespace EndlessHorizon
{
    internal static class Compat_ScatteredStones
    {
        private const string Owner = "scatteredstones";
        private const string RubbleDefName = "Owl_Filth_Rocks";
        private const string RubbleClass = "ScatteredStones.Rocks";

        private static bool enabled, resolved, failed;
        private static ThingDef rubble;
        private static readonly Dictionary<ThingDef, Graphic> graphicByRock = new Dictionary<ThingDef, Graphic>();
        private static readonly Color32[] vertexColors = new Color32[4];

        public static string Enable()
        {
            Type rocks = GenTypes.GetTypeInAnyAssembly(RubbleClass);
            if (rocks == null || !typeof(Filth).IsAssignableFrom(rocks)) return RubbleClass + " not found";
            enabled = true;
            return null;
        }

        private static ThingDef Rubble
        {
            get
            {
                if (!resolved && enabled)
                {
                    resolved = true;
                    rubble = DefDatabase<ThingDef>.GetNamedSilentFail(RubbleDefName);
                    if (rubble?.graphicData == null)
                    {
                        rubble = null;
                        Log.Warning(IntegrationLog.Prefix + "Scattered Stones: " + RubbleDefName + " not found; its rubble stays inside the map.");
                    }
                }
                return rubble;
            }
        }

        internal static bool Active => enabled && !failed && Rubble != null && HorizonExtensions.StateOf(Owner) == "active";

        internal static bool IsRubble(ThingDef def) => enabled && def != null && def == Rubble;

        internal static void PrintCliffRubble(HorizonSurface surface, SectionLayer layer, IntVec3 c)
        {
            ThingDef rock = surface.PrintedRock(c.x, c.z);
            if (rock?.building == null || !rock.building.isNaturalRock || rock.building.isResourceRock) return;
            if (surface.Fogged(c) || !BordersOpenGround(surface, c)) return;
            try
            {
                Graphic graphic = GraphicFor(rock);
                if (graphic is Graphic_Random random && random.SubGraphicsCount > 0)
                {
                    int pick = (Gen.HashCombineInt(Gen.HashCombineInt(c.x, c.z), rubble.shortHash) & int.MaxValue) % random.SubGraphicsCount;
                    graphic = random.SubGraphicAtIndex(pick);
                }
                Vector3 center = c.ToVector3Shifted();
                center.y = rubble.Altitude;
                // Same atlas swap as Graphic.Print, so outside rubble batches with the map's for no additional draw calls.
                Graphic.TryGetTextureAtlasReplacementInfo(graphic.MatSingle, rubble.category.ToAtlasGroup(), false, true,
                    out Material mat, out Vector2[] uvs, out Color32 tint);
                for (int i = 0; i < 4; i++) vertexColors[i] = tint;
                Printer_Plane.PrintPlane(layer, center, graphic.drawSize, mat, 0f, false, uvs, vertexColors);
            }
            catch (Exception ex)
            {
                failed = true;
                Log.Error(IntegrationLog.Prefix + "Drawing Scattered Stones rubble outside the map failed; outside cliff rubble stays off.\n" + ex);
            }
        }

        // Scattered Stones tints a cliff's rubble with the rock's own color.
        private static Graphic GraphicFor(ThingDef rock)
        {
            if (graphicByRock.TryGetValue(rock, out Graphic graphic)) return graphic;
            graphic = rubble.graphicData.Graphic;
            Color color = rock.graphicData?.color ?? Color.white;
            if (!color.IndistinguishableFrom(graphic.Color))
            {
                graphic = graphic.GetColoredVersion(graphic.Shader, color, graphic.ColorTwo);
            }
            graphicByRock[rock] = graphic;
            return graphic;
        }

        // Mirrors ScatteredStonesUtility.ValidateCell: no rubble next to water, nor when all four sides are blocked.
        private static bool BordersOpenGround(HorizonSurface surface, IntVec3 c)
        {
            int blocked = 0;
            for (int i = 0; i < 4; i++)
            {
                IntVec3 n = c + GenAdj.CardinalDirections[i];
                if (!surface.Domain.InGrid(n)) continue;
                if (surface.IsRock(n.x, n.z))
                {
                    blocked++;
                    continue;
                }
                if (surface.Top(n)?.IsWater == true) return false;
                if (Blocks(surface, n)) blocked++;
            }
            return blocked <= 3;
        }

        private static bool Blocks(HorizonSurface surface, IntVec3 n)
        {
            if (surface.Domain.Inside(n))
            {
                List<Thing> things = surface.Map.thingGrid.ThingsListAtFast(n);
                for (int i = 0; i < things.Count; i++)
                {
                    ThingDef def = things[i].def;
                    if (def.fillPercent == 1f || def.passability != Traversability.Standable) return true;
                }
                return false;
            }
            ThingDef road = surface.RoadBuildingAt(n);
            if (road != null && (road.fillPercent == 1f || road.passability != Traversability.Standable)) return true;
            Plant plant = surface.PlantAt(n);
            return plant != null && (plant.def.fillPercent == 1f || plant.def.passability != Traversability.Standable);
        }
    }
}
