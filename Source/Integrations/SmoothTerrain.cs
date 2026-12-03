using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using EndlessHorizon.Api;
using HarmonyLib;
using RimWorld;
using Verse;

namespace EndlessHorizon
{
    internal static class Compat_SmoothTerrain
    {
        private const string Owner = "smoothterrain", Step = Owner + ".strips", Ground = "terrain.surface", Ours = "replaced:" + Owner;

        internal const int Reach = 6;

        internal static string Detail { get; private set; } = "off: not set up";
        internal static bool On { get; private set; }
        private static bool broken;

        private static Func<bool> shaderActive, rimIrisActive;
        private static FieldInfo smoothableField, seeThroughField;
        private static FieldInfo terrainsField, keysField, inBoundsField, coversFloorField, foundationField, snowDefsField, hardEdgesField;
        private static Type watergenType;
        private static AccessTools.FieldRef<SectionLayer, Section> layerSection;
        private static AccessTools.FieldRef<MapDrawer, Section[,]> drawerSections;

        private static readonly StepResult<SmoothTerrainGround> grounds = new StepResult<SmoothTerrainGround>();

        internal sealed class Members
        {
            internal MethodInfo ReadCells, VanillaCell, Quad, RedrawMaps, TerrainRegenerate;
        }

        internal static string Enable(Harmony harmony)
        {
            On = false;
            string problem;
            try
            {
                problem = Bind(out Members m);
                if (problem == null)
                {
                    harmony.Patch(m.ReadCells, postfix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(ReadCellsPostfix)));
                    harmony.Patch(m.VanillaCell, prefix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(VanillaCellPrefix)));
                    harmony.Patch(m.Quad, prefix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(QuadPrefix)));
                    harmony.Patch(m.RedrawMaps, postfix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(RedrawMapsPostfix)));
                    harmony.Patch(m.TerrainRegenerate, prefix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(GuardPrefix)) { priority = Priority.Last },
                        finalizer: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(GuardFinalizer)));
                    if (!HorizonExtensions.RegisterLayer(Owner, typeof(SectionLayer_Terrain), null, WantedGround, joinMapEdge: true, callDrawLayer: false)
                        || !HorizonExtensions.RegisterLayer(Owner, watergenType, null, WantedDepth, joinMapEdge: true, callDrawLayer: true)
                        || !HorizonExtensions.RegisterBuildStep(Owner, Step, BuildSteps,
                            new[] { "terrain.top", "terrain.base", "surface.polluted", "surface.frozen", "water.covered" })
                        || !HorizonExtensions.Replace(Owner, Ground))
                        problem = "registration refused";
                    else HorizonInfo.Observe(Owner, Changed);
                }
            }
            catch (Exception ex)
            {
                Log.Error(IntegrationLog.Prefix + "Smooth Terrain outside the map could not be set up and stays off. " + ex);
                problem = "setup failed: " + ex.GetType().Name;
            }
            if (problem != null)
            {
                Detail = "off: " + problem;
                return problem;
            }
            broken = false;
            On = true;
            Detail = "on: in its shader mode Smooth Terrain draws the outside ground and water depth where there is something to smooth; elsewhere Endless Horizon";
            HorizonInfo.Report(Owner, "outside", Detail);
            return null;
        }

        internal static string Bind(out Members m)
        {
            m = new Members();
            Type shader = AccessTools.TypeByName("ChaoticEnrico.SmoothTerrain.ShaderTerrain");
            Type mod = AccessTools.TypeByName("ChaoticEnrico.SmoothTerrain.SmoothTerrainMod");
            Type iris = AccessTools.TypeByName("ChaoticEnrico.SmoothTerrain.RimIrisWaterEffects");
            Type patch = AccessTools.TypeByName("ChaoticEnrico.SmoothTerrain.SectionLayer_Terrain_Regenerate_Patch");
            Type scratch = shader == null ? null : AccessTools.Inner(shader, "Scratch");
            if (shader == null || mod == null || iris == null || patch == null || scratch == null) return "Smooth Terrain types not found";

            MethodInfo own = AccessTools.Method(patch, "Prefix");
            MethodInfo tryRegenerate = AccessTools.Method(shader, "TryRegenerate", new[] { typeof(SectionLayer_Terrain), typeof(Section) });
            if (own == null || own.ReturnType != typeof(bool) || tryRegenerate == null || !tryRegenerate.IsStatic || tryRegenerate.ReturnType != typeof(bool))
                return "Smooth Terrain's terrain prefix changed";
            m.TerrainRegenerate = AccessTools.DeclaredMethod(typeof(SectionLayer_Terrain), "Regenerate", Type.EmptyTypes);
            watergenType = AccessTools.TypeByName("Verse.SectionLayer_Watergen");
            if (m.TerrainRegenerate == null || watergenType == null || !typeof(SectionLayer_Terrain).IsAssignableFrom(watergenType)
                || watergenType.GetConstructor(new[] { typeof(Section) }) == null || AccessTools.DeclaredMethod(watergenType, "Regenerate", Type.EmptyTypes) != null)
                return "SectionLayer_Watergen changed";

            m.ReadCells = AccessTools.Method(shader, "ReadCells", new[] { scratch, typeof(Section), typeof(bool) });
            if (m.ReadCells == null || !m.ReadCells.IsStatic || !Named(m.ReadCells, "s", "section", "loadMaterials")) return "ShaderTerrain.ReadCells changed";
            if (WindowProblem(m.ReadCells) is string window) return window;
            FieldInfo radius = AccessTools.Field(shader, "DependencyRadius");
            if (radius == null || !radius.IsLiteral || !(radius.GetRawConstantValue() is int r) || r != Reach) return "Smooth Terrain's reach changed";
            m.VanillaCell = AccessTools.Method(shader, "DrawVanillaCell");
            if (m.VanillaCell == null || !Has(m.VanillaCell, "s", scratch) || !Has(m.VanillaCell, "x", typeof(int)) || !Has(m.VanillaCell, "z", typeof(int))
                || !Has(m.VanillaCell, "w", typeof(int)))
                return "ShaderTerrain.DrawVanillaCell changed";
            m.Quad = AccessTools.Method(shader, "DrawQuad", new[] { typeof(SectionLayer_Terrain), typeof(CellTerrain), typeof(IntVec3), typeof(float) });
            if (m.Quad == null || !Has(m.Quad, "terrain", typeof(CellTerrain))) return "ShaderTerrain.DrawQuad changed";
            m.RedrawMaps = AccessTools.Method(shader, "RedrawLoadedMaps", Type.EmptyTypes);
            if (m.RedrawMaps == null || !m.RedrawMaps.IsStatic) return "ShaderTerrain.RedrawLoadedMaps missing";

            smoothableField = AccessTools.Field(shader, "smoothable");
            seeThroughField = AccessTools.Field(shader, "seeThrough");
            if (smoothableField?.FieldType != typeof(bool[]) || !smoothableField.IsStatic || seeThroughField?.FieldType != typeof(bool[]) || !seeThroughField.IsStatic)
                return "ShaderTerrain's terrain table changed";
            terrainsField = Field(scratch, "terrains", typeof(CellTerrain[]));
            snowDefsField = Field(scratch, "snowDefs", typeof(TerrainDef[]));
            keysField = Field(scratch, "keys", typeof(int[]));
            inBoundsField = Field(scratch, "inBounds", typeof(bool[]));
            coversFloorField = Field(scratch, "coversFloor", typeof(bool[]));
            foundationField = Field(scratch, "foundation", typeof(bool[]));
            hardEdgesField = AccessTools.Field(scratch, "hardEdges");
            if (terrainsField == null || snowDefsField == null || keysField == null || inBoundsField == null || coversFloorField == null
                || foundationField == null || hardEdgesField == null || hardEdgesField.FieldType.IsValueType)
                return "ShaderTerrain's scratch changed";

            MethodInfo active = AccessTools.PropertyGetter(mod, "ShaderActive"), irisActive = AccessTools.PropertyGetter(iris, "Active");
            if (active == null || !active.IsStatic || active.ReturnType != typeof(bool) || irisActive == null || !irisActive.IsStatic || irisActive.ReturnType != typeof(bool))
                return "Smooth Terrain's mode switch changed";
            shaderActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), active);
            rimIrisActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), irisActive);
            layerSection = AccessTools.FieldRefAccess<SectionLayer, Section>("section");
            drawerSections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
            return null;
        }

        private static FieldInfo Field(Type type, string name, Type shape)
        {
            FieldInfo f = AccessTools.Field(type, name);
            return f != null && !f.IsStatic && f.FieldType == shape ? f : null;
        }

        private static bool Named(MethodInfo method, params string[] names)
        {
            ParameterInfo[] p = method.GetParameters();
            if (p.Length != names.Length) return false;
            for (int i = 0; i < p.Length; i++)
                if (p[i].Name != names[i]) return false;
            return true;
        }

        private static bool Has(MethodInfo method, string name, Type type) =>
            Array.Exists(method.GetParameters(), p => p.Name == name && p.ParameterType == type);

        internal static string WindowProblem(MethodInfo readCells)
        {
            int six = 0, twelve = 0;
            foreach (CodeInstruction i in PatchProcessor.GetOriginalInstructions(readCells))
            {
                if (i.opcode == OpCodes.Ldc_I4_6) six++;
                else if ((i.opcode == OpCodes.Ldc_I4_S || i.opcode == OpCodes.Ldc_I4) && Convert.ToInt32(i.operand) == 12) twelve++;
            }
            return six >= 2 && twelve >= 2 ? null : "ShaderTerrain.ReadCells reads another window";
        }

        private static bool Presenting() => On && !broken && shaderActive() && !rimIrisActive()
            && HorizonExtensions.StateOf(Owner) == "active" && HorizonExtensions.StateOf(Ground) == Ours;

        private static bool TakenOver(string id) => HorizonExtensions.StateOf(id).StartsWith("replaced:", StringComparison.Ordinal);

        private static bool[] Smoothable => (bool[])smoothableField.GetValue(null);
        private static bool[] SeeThrough => (bool[])seeThroughField.GetValue(null);

        private static IEnumerable<bool> BuildSteps(Map map)
        {
            if (!Presenting())
            {
                grounds.Made(map, null);
                yield break;
            }
            var g = new SmoothTerrainGround(HorizonSpace.Bounds(map));
            foreach (bool step in g.ReadSteps(map)) yield return step;
            grounds.Made(map, g);
        }

        private static void Changed(Map map, string id, CellRect area)
        {
            if (id == Step)
            {
                grounds.Shown(map);
                SmoothTerrainGround g = grounds.Current(map);
                HorizonInfo.Report(Owner, "strips", g == null ? "none" : g.Strips + " drawn by Smooth Terrain");
            }
            else if (id == "disposed") grounds.Disposed(map);
        }

        private static bool WantedGround(Map map, CellRect rect) => Wanted(map, rect, false);

        private static bool WantedDepth(Map map, CellRect rect) => Wanted(map, rect, true);

        private static bool Wanted(Map map, CellRect rect, bool depth)
        {
            if (!Presenting()) return false;
            SmoothTerrainGround g = grounds.Building(map);
            if (g == null) return false;
            if (g.Any(rect, SmoothTerrainGround.Playable)) return HorizonInfo.IsActive(map) && g.Any(rect.ExpandedBy(Reach), SmoothTerrainGround.Covered);
            if (!g.Decided.TryGetValue(rect, out byte d))
            {
                bool made = g.Decide(rect, Reach, Smoothable, SeeThrough, TakenOver("water.surface"), out bool water);
                d = (byte)((made ? 1 : 0) | (water ? 2 : 0));
                g.Decided[rect] = d;
                if (made)
                {
                    g.MarkCovered(rect);
                    g.Strips++;
                }
            }
            return depth ? d == 3 && !TakenOver("water.depth") : (d & 1) != 0;
        }

        private static CellTerrain[] stripCells;

        private static bool StripOf(Map map, Section section, out bool own)
        {
            own = OwnSection(map, section);
            return !own && HorizonInfo.IsBuilding(map);
        }

        private static bool OwnSection(Map map, Section section)
        {
            Section[,] own = map.mapDrawer == null ? null : drawerSections(map.mapDrawer);
            IntVec3 at = section.botLeft;
            if (own == null || at.x < 0 || at.z < 0) return false;
            int ix = at.x / Section.Size, iz = at.z / Section.Size;
            return ix < own.GetLength(0) && iz < own.GetLength(1) && own[ix, iz] == section;
        }

        public static void ReadCellsPostfix(object s, Section section, bool loadMaterials)
        {
            if (loadMaterials) stripCells = null;
            if (!On || broken || s == null || section?.map == null || !UnityData.IsInMainThread) return;
            Map map = section.map;
            bool strip = StripOf(map, section, out bool own);
            if (!strip && !own) return;
            try
            {
                if (strip) FillStrip(s, map, section.CellRect, loadMaterials);
                else if (!HorizonInfo.IsBuilding(map)) FillEdge(s, map, section.CellRect, loadMaterials);
            }
            catch (Exception ex)
            {
                Break("filling Smooth Terrain's cells from the outside failed", ex);
                if (strip) throw;
            }
        }

        internal sealed class Cells
        {
            internal CellTerrain[] Terrains;
            internal int[] Keys;
            internal bool[] InBounds, CoversFloor, Foundation;
            internal TerrainDef[] SnowDefs;
        }

        internal static Cells Read(object s, bool loadMaterials, int n)
        {
            var c = new Cells
            {
                Terrains = (CellTerrain[])terrainsField.GetValue(s), Keys = (int[])keysField.GetValue(s), InBounds = (bool[])inBoundsField.GetValue(s),
                CoversFloor = (bool[])coversFloorField.GetValue(s), Foundation = (bool[])foundationField.GetValue(s),
                SnowDefs = loadMaterials ? null : (TerrainDef[])snowDefsField.GetValue(s),
            };
            if (c.Terrains == null || c.Keys == null || c.InBounds == null || c.CoversFloor == null || c.Foundation == null
                || c.Terrains.Length < n || c.Keys.Length < n || c.InBounds.Length < n || c.CoversFloor.Length < n || c.Foundation.Length < n
                || !loadMaterials && (c.SnowDefs == null || c.SnowDefs.Length < n))
                throw new InvalidOperationException("Smooth Terrain's scratch is smaller than its window");
            return c;
        }

        private static void FillStrip(object s, Map map, CellRect rect, bool loadMaterials)
        {
            SmoothTerrainGround g = grounds.Building(map) ?? throw new InvalidOperationException("no outside ground was read for this strip");
#if EH_DEV
            if (loadMaterials) CountWindow(g, grounds.Current(map), rect);
#endif
            Cells c = Read(s, loadMaterials, WindowCells(rect));
            FillWindow(g, c, rect, loadMaterials, false, Smoothable, SeeThrough);
            if (!loadMaterials) return;
            hardEdgesField.SetValue(s, null);
            stripCells = c.Terrains;
        }

#if EH_DEV
        private static int windowsSame, windowsChanged;

        private static void CountWindow(SmoothTerrainGround building, SmoothTerrainGround shown, CellRect rect)
        {
            bool same = shown != null && shown.Bounds == building.Bounds;
            if (same)
            {
                CellRect window = rect.ExpandedBy(Reach);
                const byte mask = unchecked((byte)~SmoothTerrainGround.Covered);
                for (int z = window.minZ; z <= window.maxZ && same; z++)
                    for (int x = window.minX; x <= window.maxX && same; x++)
                    {
                        int at = building.IndexOf(x, z);
                        if (at < 0) continue;
                        same = building.Top[at] == shown.Top[at] && (building.Flags[at] & mask) == (shown.Flags[at] & mask);
                    }
            }
            if (same) windowsSame++;
            else windowsChanged++;
            HorizonInfo.Report(Owner, "dev strip windows", $"changed={windowsChanged} same={windowsSame}");
        }
#endif

        private static void FillEdge(object s, Map map, CellRect rect, bool loadMaterials)
        {
            if (!Presenting() || !HorizonInfo.IsActive(map)) return;
            SmoothTerrainGround g = grounds.Current(map);
            if (g == null) return;
            int n = WindowCells(rect);
            if (Compat_AsAboveSoBelow.SectionShift(map, rect, out int dz, out int slot, out int levelHeight))
            {
                FillLevelWindow(g, Read(s, loadMaterials, n), rect, loadMaterials, dz, slot, levelHeight, Smoothable, SeeThrough);
                return;
            }
            var inBounds = (bool[])inBoundsField.GetValue(s);
            if (inBounds == null || inBounds.Length < n) throw new InvalidOperationException("Smooth Terrain's scratch is smaller than its window");
            if (Array.IndexOf(inBounds, false, 0, n) < 0) return;
            FillWindow(g, Read(s, loadMaterials, n), rect, loadMaterials, true, Smoothable, SeeThrough);
        }

        // A map section on a level of a stacked map (As above, So below II): only that map's level cells are real. Gutter
        // rows between levels and cells past the map show the ring there, which was built around the surface level, so
        // they are read from the ring shifted by `dz` rows. The section's own cells are always drawn as they are.
        private static void FillLevelWindow(SmoothTerrainGround g, Cells c, CellRect rect, bool loadMaterials, int dz, int slot, int levelHeight,
            bool[] smoothable, bool[] seeThrough)
        {
            int x0 = rect.minX - Reach, z0 = rect.minZ - Reach, w = rect.Width + 2 * Reach, n = WindowCells(rect);
            const byte wanted = SmoothTerrainGround.Outside | SmoothTerrainGround.Covered;
            for (int i = 0; i < n; i++)
            {
                int x = x0 + i % w, z = z0 + i / w;
                if (c.InBounds[i] && (z >= 0 && z % slot < levelHeight || rect.Contains(new IntVec3(x, 0, z)))) continue;
                int at = g.IndexOf(x, z - dz);
                if (at >= 0 && (g.Flags[at] & wanted) == wanted)
                    g.Fill(at, i, c.Terrains, c.Keys, c.InBounds, c.CoversFloor, c.Foundation, c.SnowDefs, loadMaterials, smoothable, seeThrough);
                else
                    SmoothTerrainGround.Clear(i, c.Terrains, c.Keys, c.InBounds, c.CoversFloor, c.Foundation, c.SnowDefs, loadMaterials);
            }
        }

        internal static int WindowCells(CellRect rect) => (rect.Width + 2 * Reach) * (rect.Height + 2 * Reach);

        internal static void FillWindow(SmoothTerrainGround g, Cells c, CellRect rect, bool loadMaterials, bool mapSection, bool[] smoothable, bool[] seeThrough)
        {
            int x0 = rect.minX - Reach, z0 = rect.minZ - Reach, w = rect.Width + 2 * Reach, n = WindowCells(rect);
            byte wanted = mapSection ? (byte)(SmoothTerrainGround.Outside | SmoothTerrainGround.Covered) : SmoothTerrainGround.Outside;
            for (int i = 0; i < n; i++)
            {
                if (mapSection && c.InBounds[i]) continue;
                int at = g.IndexOf(x0 + i % w, z0 + i / w);
                if (at >= 0 && (g.Flags[at] & wanted) == wanted)
                    g.Fill(at, i, c.Terrains, c.Keys, c.InBounds, c.CoversFloor, c.Foundation, c.SnowDefs, loadMaterials, smoothable, seeThrough);
                else if (!c.InBounds[i])
                    SmoothTerrainGround.Clear(i, c.Terrains, c.Keys, c.InBounds, c.CoversFloor, c.Foundation, c.SnowDefs, loadMaterials);
            }
        }

        public static bool VanillaCellPrefix(int x, int z, int w)
        {
            CellTerrain[] cells = stripCells;
            if (cells == null) return true;
            int i = x + z * w;
            return i < 0 || i >= cells.Length || cells[i].def != null;
        }

        public static bool QuadPrefix(CellTerrain terrain) => stripCells == null || terrain.def != null;

        public static bool GuardPrefix(SectionLayer_Terrain __instance, bool __runOriginal)
        {
            if (!__runOriginal || !On) return __runOriginal;
            Type type = __instance.GetType();
            if (type != typeof(SectionLayer_Terrain) && type != watergenType) return true;
            Section section = layerSection(__instance);
            Map map = section?.map;
            if (map == null || !StripOf(map, section, out _)) return true;
            throw new InvalidOperationException("Smooth Terrain did not draw an outside strip of Endless Horizon (see the log above)");
        }

        public static Exception GuardFinalizer(Exception __exception)
        {
            stripCells = null;
            return __exception;
        }

        public static void RedrawMapsPostfix()
        {
            if (!On) return;
            try { AskAgain(); }
            catch (Exception ex)
            {
                Log.ErrorOnce(IntegrationLog.Prefix + "Smooth Terrain outside: following its redraw failed; the outside follows at the next rebuild. " + ex, 0x45485354);
            }
        }

        private static void AskAgain()
        {
            if (Current.Game == null) return;
            foreach (Map map in Find.Maps)
                if (map != null && HorizonInfo.IsBuilt(map)) HorizonInfo.RequestRefresh(map, Owner, HorizonSpace.Bounds(map));
        }

        private static void Break(string what, Exception ex)
        {
            if (!broken) Log.Error(IntegrationLog.Prefix + "Smooth Terrain outside: " + what + "; the outside ground goes back to Endless Horizon for this session. " + ex);
            broken = true;
            Detail = "off: " + what + " (see the log)";
            HorizonInfo.Report(Owner, "outside", Detail);
            try { AskAgain(); }
            catch (Exception again) { Log.ErrorOnce(IntegrationLog.Prefix + "Smooth Terrain outside: handing the strips back failed. " + again, 0x45485355); }
        }
    }
}
