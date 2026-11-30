using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace EndlessHorizon
{
    internal static class ScatteredStonesRules
    {
        internal const string RubbleDefName = "Owl_Filth_Rocks";
        internal const string RocksType = "ScatteredStones.Rocks", UtilityType = "ScatteredStones.ScatteredStonesUtility",
            ComponentType = "ScatteredStones.MapComponent_ScatteredStones";

        internal const int SquareCells = 17;

        internal readonly struct Side
        {
            internal readonly bool Known, Water;
            internal readonly int Blocking;

            internal Side(bool water, int blocking)
            {
                Known = true;
                Water = water;
                Blocking = blocking;
            }

            internal static Side Unknown => default;
        }

        internal readonly struct Spot
        {
            internal readonly int X, Z;
            internal readonly ThingDef Rock;

            internal Spot(int x, int z, ThingDef rock)
            {
                X = x;
                Z = z;
                Rock = rock;
            }
        }

        internal static bool Allows(Side a, Side b, Side c, Side d)
        {
            if (a.Known && a.Water || b.Known && b.Water || c.Known && c.Water || d.Known && d.Water) return false;
            return Count(a) + Count(b) + Count(c) + Count(d) <= 3;
        }

        private static int Count(Side s) => s.Known ? s.Blocking : 0;

        internal static bool Blocks(ThingDef def) => def != null && (def.fillPercent == 1f || def.passability != Traversability.Standable);

        internal static bool IsCliff(ThingDef rock) => rock?.building != null && rock.building.isNaturalRock && !rock.building.isResourceRock;

        internal static Side OnMap(Map map, IntVec3 c)
        {
            TerrainDef terrain = map.terrainGrid.TerrainAt(c);
            if (terrain != null && terrain.IsWater) return new Side(true, 0);
            List<Thing> things = map.thingGrid.ThingsListAtFast(c);
            int blocking = 0;
            for (int i = 0; i < things.Count; i++)
                if (Blocks(things[i].def)) blocking++;
            return new Side(false, blocking);
        }

        internal static Color RockColor(ThingDef rock) => rock?.graphicData?.color ?? Color.white;

        internal static int Variant(int x, int z, ushort defHash, int count) =>
            count <= 1 ? 0 : (Gen.HashCombineInt(Gen.HashCombineInt(x, z), defHash) & int.MaxValue) % count;

        internal static int SquareOf(int v) => v >= 0 ? v / SquareCells : -((-v + SquareCells - 1) / SquareCells);

        internal readonly struct Look
        {
            internal readonly Material Material;
            internal readonly Vector2[] Uvs;
            internal readonly Color32[] Colors;
            internal readonly Vector2 Size;
            internal readonly Vector3 Offset;
            internal readonly float Angle;

            internal Look(Material material, Vector2[] uvs, Color32 tint, Vector2 size, Vector3 offset, float angle)
            {
                Material = material;
                Uvs = uvs;
                Colors = new[] { tint, tint, tint, tint };
                Size = size;
                Offset = offset;
                Angle = angle;
            }
        }

        internal static Vector3 Center(Spot spot, IntVec2 size, float altitude, Look look) =>
            GenThing.TrueCenter(new IntVec3(spot.X, 0, spot.Z), Rot4.North, size, altitude) + look.Offset;

        internal static void Print(SectionLayer layer, Spot spot, IntVec2 size, float altitude, Look look) =>
            Printer_Plane.PrintPlane(layer, Center(spot, size, altitude, look), look.Size, look.Material, look.Angle, false, look.Uvs, look.Colors);

        internal static CellRect Covered(Vector3 center, Vector2 size, float angle)
        {
            float hx = size.x * 0.5f, hz = size.y * 0.5f;
            if (angle % 360f != 0f) hx = hz = Mathf.Sqrt(hx * hx + hz * hz);
            return CellRect.FromLimits(Mathf.FloorToInt(center.x - hx), Mathf.FloorToInt(center.z - hz), Mathf.FloorToInt(center.x + hx), Mathf.FloorToInt(center.z + hz));
        }

        internal static CellRect Union(CellRect a, CellRect b) => a.Width <= 0 ? b : CellRect.FromLimits(Math.Min(a.minX, b.minX), Math.Min(a.minZ, b.minZ),
            Math.Max(a.maxX, b.maxX), Math.Max(a.maxZ, b.maxZ));

        internal sealed class Row
        {
            internal readonly float[] Rock, Outside;
            internal readonly TerrainDef[] Top;
            internal bool Valid;

            internal Row(int width)
            {
                Rock = new float[width];
                Outside = new float[width];
                Top = new TerrainDef[width];
            }
        }

        internal static IEnumerable<bool> Scan(ScatteredStonesReader read, List<Spot> spots)
        {
            CellRect b = read.Bounds;
            int w = b.Width;
            if (w <= 0 || b.Height <= 0) yield break;
            var below = new Row(w);
            var here = new Row(w);
            var above = new Row(w);
            var fogged = new float[w];
            var opacity = new float[w];
            bool fogShown = read.FogShown;
            Fill(read, here, b.minZ, b);
            Fill(read, above, b.minZ + 1, b);
            for (int z = b.minZ; z <= b.maxZ; z++)
            {
                if (z > b.minZ)
                {
                    Row reuse = below;
                    below = here;
                    here = above;
                    above = reuse;
                    Fill(read, above, z + 1, b);
                }
                bool seen = false;
                for (int i = 0; i < w; i++)
                {
                    if (here.Outside[i] != 1f || here.Rock[i] != 1f) continue;
                    if (RockAt(here, i - 1, w) && RockAt(here, i + 1, w) && RockAt(below, i, w) && RockAt(above, i, w)) continue;
                    if (!seen)
                    {
                        read.Seen(z, fogged, opacity);
                        seen = true;
                    }
                    if (fogged[i] == 1f || fogShown && !(opacity[i] < 1f)) continue;
                    int x = b.minX + i;
                    ThingDef rock = read.RockAt(new IntVec3(x, 0, z));
                    if (!IsCliff(rock)) continue;
                    if (!Allows(SideAt(read, here, i - 1, x - 1, z, w), SideAt(read, here, i + 1, x + 1, z, w),
                            SideAt(read, below, i, x, z - 1, w), SideAt(read, above, i, x, z + 1, w))) continue;
                    spots.Add(new Spot(x, z, rock));
                }
                yield return false;
            }
        }

        private static void Fill(ScatteredStonesReader read, Row row, int z, CellRect b)
        {
            row.Valid = z >= b.minZ && z <= b.maxZ;
            if (row.Valid) read.Row(z, row.Rock, row.Outside, row.Top);
        }

        private static bool RockAt(Row row, int i, int w) => row.Valid && i >= 0 && i < w && row.Outside[i] == 1f && row.Rock[i] == 1f;

        private static Side SideAt(ScatteredStonesReader read, Row row, int i, int x, int z, int w)
        {
            if (!row.Valid || i < 0 || i >= w) return Side.Unknown;
            if (row.Outside[i] == 1f)
            {
                TerrainDef top = row.Top[i];
                if (top != null && top.IsWater) return new Side(true, 0);
                if (row.Rock[i] == 1f) return new Side(false, 1);
                return new Side(false, Blocks(read.PlantDefAt(new IntVec3(x, 0, z))) ? 1 : 0);
            }
            var c = new IntVec3(x, 0, z);
            return read.IsPlayable(c) ? read.OnMap(c) : Side.Unknown;
        }

        private const string NotAsRead = " is not as read in Scattered Stones 2026-11-30";

        internal static string ShapeProblem(Type rocks, Type utility, Type component)
        {
            if (rocks == null || utility == null || component == null) return "Scattered Stones types not found";
            if (!typeof(Filth).IsAssignableFrom(rocks)) return "ScatteredStones.Rocks is no longer filth";
            MethodInfo match = AccessTools.Method(rocks, "MatchColor", new[] { typeof(Thing) });
            if (match == null || match.ReturnType != typeof(Color)) return "Rocks.MatchColor(Thing)" + NotAsRead;
            MethodInfo validate = AccessTools.Method(utility, "ValidateCell", new[] { typeof(IntVec3), typeof(Map), typeof(bool) });
            MethodInfo setup = AccessTools.Method(utility, "Setup", Type.EmptyTypes);
            MethodInfo placing = AccessTools.DeclaredMethod(component, "FinalizeInit", Type.EmptyTypes);
            FieldInfo cliffs = AccessTools.Field(utility, "stoneCliff");
            if (cliffs == null || !cliffs.IsStatic || cliffs.FieldType != typeof(HashSet<ushort>)) return "ScatteredStonesUtility.stoneCliff" + NotAsRead;
            return RuleProblem(validate) ?? CliffProblem(setup, cliffs) ?? PlacingProblem(placing, validate, cliffs, match);
        }

        internal static string RuleProblem(MethodInfo validate)
        {
            if (validate == null || !validate.IsStatic || validate.ReturnType != typeof(bool)) return "ScatteredStonesUtility.ValidateCell" + NotAsRead;
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(validate);
            var known = new HashSet<string>
            {
                "Map.thingGrid", "Map.terrainGrid", "ThingGrid.ThingsListAtFast", "Thing.def", "ThingDefOf.Owl_Filth_Rocks",
                "GenAdjFast.AdjacentCellsCardinal", "GenGrid.InBounds", "TerrainGrid.TerrainAt", "TerrainDef.get_IsWater",
                "ThingDef.fillPercent", "BuildableDef.passability", "Entity.DeSpawn",
            };
            var needed = new HashSet<string>
            {
                "GenAdjFast.AdjacentCellsCardinal", "GenGrid.InBounds", "TerrainGrid.TerrainAt", "TerrainDef.get_IsWater",
                "ThingDef.fillPercent", "BuildableDef.passability", "ThingGrid.ThingsListAtFast",
            };
            var unknown = new List<string>();
            foreach (CodeInstruction i in code)
            {
                string name = GameMember(i);
                if (name == null) continue;
                if (!known.Contains(name) && !unknown.Contains(name)) unknown.Add(name);
                needed.Remove(name);
            }
            if (unknown.Count > 0) return "ValidateCell reads " + string.Join(", ", unknown) + ", which the outside does not mirror";
            if (needed.Count > 0) return "ValidateCell no longer reads " + string.Join(", ", needed);
            bool four = false, three = false, full = false;
            foreach (CodeInstruction i in code)
            {
                four |= i.LoadsConstant(4L);
                three |= i.LoadsConstant(3L);
                full |= i.opcode == OpCodes.Ldc_R4 && i.operand is float f && f == 1f;
            }
            if (!four || !three || !full) return "ValidateCell's limits" + NotAsRead;
            return null;
        }

        internal static string CliffProblem(MethodInfo setup, FieldInfo cliffs)
        {
            if (setup == null || !setup.IsStatic) return "ScatteredStonesUtility.Setup" + NotAsRead;
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(setup);
            bool natural = false, resource = false, adds = false;
            foreach (CodeInstruction i in code)
            {
                natural |= i.operand is FieldInfo f && f.DeclaringType == typeof(BuildingProperties) && f.Name == nameof(BuildingProperties.isNaturalRock);
                resource |= i.operand is FieldInfo g && g.DeclaringType == typeof(BuildingProperties) && g.Name == nameof(BuildingProperties.isResourceRock);
                adds |= i.operand is FieldInfo h && h == cliffs;
            }
            return natural && resource && adds ? null : "Scattered Stones' choice of cliffs" + NotAsRead;
        }

        internal static string PlacingProblem(MethodInfo placing, MethodInfo validate, FieldInfo cliffs, MethodInfo match)
        {
            if (placing == null) return "MapComponent_ScatteredStones.FinalizeInit" + NotAsRead;
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(placing);
            bool cliff = false, fog = false, rule = false, colour = false;
            foreach (CodeInstruction i in code)
            {
                cliff |= i.operand is FieldInfo f && f == cliffs;
                fog |= i.operand is MethodInfo m && m.Name == "Fogged";
                rule |= i.operand is MethodInfo v && v == validate;
                colour |= i.operand is MethodInfo c && c == match;
            }
            return cliff && fog && rule && colour ? null : "where Scattered Stones puts cliff rubble" + NotAsRead;
        }

        private static string GameMember(CodeInstruction i)
        {
            if (!(i.operand is MemberInfo member) || member.DeclaringType == null) return null;
            string ns = member.DeclaringType.Namespace;
            if (ns != "Verse" && ns != "RimWorld" && ns != "ScatteredStones") return null;
            return member.DeclaringType.Name + "." + member.Name;
        }
    }

    internal abstract class ScatteredStonesReader
    {
        internal abstract CellRect Bounds { get; }

        internal abstract bool FogShown { get; }

        internal abstract void Row(int z, float[] rock, float[] outside, TerrainDef[] top);

        internal abstract void Seen(int z, float[] fogged, float[] opacity);

        internal abstract ThingDef RockAt(IntVec3 c);

        internal abstract ThingDef PlantDefAt(IntVec3 c);

        internal abstract bool IsPlayable(IntVec3 c);

        internal abstract ScatteredStonesRules.Side OnMap(IntVec3 c);
    }
}
