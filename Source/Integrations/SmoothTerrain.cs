using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using EndlessHorizon.Api;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace EndlessHorizon
{
    internal static class Compat_SmoothTerrain
    {
        private const string Owner = "smoothterrain";
        private const string ShaderTerrainClass = "ChaoticEnrico.SmoothTerrain.ShaderTerrain";
        private const string ModClass = "ChaoticEnrico.SmoothTerrain.SmoothTerrainMod";

        private const int Window = 6;

        private static bool enabled, failed;
        private static Func<SectionLayer_Terrain, Section, bool> tryRegenerate;
        private static Func<bool> shaderActive;
        private static FieldInfo smoothableF, seeThroughF, fadeMaterialsF;
        private static FieldInfo terrainsF, keysF, inBoundsF, coversFloorF, foundationF, snowDefsF;

        private static readonly FieldInfo LayerMap = AccessTools.Field(typeof(MapDrawLayer), "map");
        private static readonly FieldInfo LayerSection = AccessTools.Field(typeof(SectionLayer), "section");
        private static readonly FieldInfo SectionMap = AccessTools.Field(typeof(Section), "map");
        private static readonly FieldInfo SectionBotLeft = AccessTools.Field(typeof(Section), "botLeft");
        private static readonly FieldInfo SectionRect = AccessTools.Field(typeof(Section), "calculatedRect");
        private static readonly Type WatergenLayer = AccessTools.TypeByName("Verse.SectionLayer_Watergen");

        private static readonly ConditionalWeakTable<Map, Dictionary<(int, int, bool), Section>> sections =
            new ConditionalWeakTable<Map, Dictionary<(int, int, bool), Section>>();

        private static HashSet<Material> waterMaterials;
        private static readonly HashSet<Material> landMaterials = new HashSet<Material>();

        [ThreadStatic] private static HorizonSurface drawing;

        public static string Enable(Harmony harmony)
        {
            Type shader = GenTypes.GetTypeInAnyAssembly(ShaderTerrainClass);
            Type mod = GenTypes.GetTypeInAnyAssembly(ModClass);
            Type scratch = shader == null ? null : AccessTools.Inner(shader, "Scratch");
            if (shader == null || mod == null || scratch == null) return "ShaderTerrain not found";

            MethodInfo tryRegen = AccessTools.Method(shader, "TryRegenerate", new[] { typeof(SectionLayer_Terrain), typeof(Section) });
            MethodInfo active = AccessTools.PropertyGetter(mod, "ShaderActive");
            MethodInfo readCells = AccessTools.Method(shader, "ReadCells");
            MethodInfo drawSmooth = AccessTools.Method(shader, "DrawSmoothCell");
            MethodInfo drawVanilla = AccessTools.Method(shader, "DrawVanillaCell");
            MethodInfo drawQuad = AccessTools.Method(shader, "DrawQuad");
            MethodInfo redrawMaps = AccessTools.Method(shader, "RedrawLoadedMaps");
            smoothableF = AccessTools.Field(shader, "smoothable");
            seeThroughF = AccessTools.Field(shader, "seeThrough");
            fadeMaterialsF = AccessTools.Field(shader, "fadeMaterials");
            terrainsF = AccessTools.Field(scratch, "terrains");
            keysF = AccessTools.Field(scratch, "keys");
            inBoundsF = AccessTools.Field(scratch, "inBounds");
            coversFloorF = AccessTools.Field(scratch, "coversFloor");
            foundationF = AccessTools.Field(scratch, "foundation");
            snowDefsF = AccessTools.Field(scratch, "snowDefs");

            if (tryRegen == null || active == null || readCells == null || drawSmooth == null || drawVanilla == null || drawQuad == null
                || redrawMaps == null || smoothableF?.FieldType != typeof(bool[]) || seeThroughF?.FieldType != typeof(bool[])
                || terrainsF?.FieldType != typeof(CellTerrain[]) || keysF?.FieldType != typeof(int[]) || inBoundsF?.FieldType != typeof(bool[])
                || coversFloorF?.FieldType != typeof(bool[]) || foundationF?.FieldType != typeof(bool[]) || snowDefsF?.FieldType != typeof(TerrainDef[])
                || !HasCell(drawSmooth) || !HasCell(drawVanilla) || !HasCell(drawQuad) || drawSmooth.ReturnType != typeof(bool)
                || LayerMap == null || LayerSection == null || SectionMap == null || SectionBotLeft == null || SectionRect == null
                || WatergenLayer == null || !typeof(SectionLayer_Terrain).IsAssignableFrom(WatergenLayer))
            {
                return "ShaderTerrain changed";
            }
            tryRegenerate = (Func<SectionLayer_Terrain, Section, bool>)Delegate.CreateDelegate(typeof(Func<SectionLayer_Terrain, Section, bool>), tryRegen);
            shaderActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), active);

            harmony.Patch(readCells, postfix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(ReadCellsPostfix)));
            harmony.Patch(drawSmooth, prefix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(SmoothCellPrefix)));
            harmony.Patch(drawVanilla, prefix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(CellPrefix)));
            harmony.Patch(drawQuad, prefix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(CellPrefix)));
            harmony.Patch(redrawMaps, postfix: new HarmonyMethod(typeof(Compat_SmoothTerrain), nameof(RedrawLoadedMapsPostfix)));
            enabled = true;
            return null;
        }

        private static bool HasCell(MethodInfo m) => Array.Exists(m.GetParameters(), p => p.Name == "c" && p.ParameterType == typeof(IntVec3));

        private static bool Meshing => enabled && !failed && shaderActive();

        internal static bool Active => Meshing && HorizonExtensions.StateOf(Owner) == "active";

        internal static bool TryBuild(HorizonSurface surface, CellRect rect, bool depthPass, List<LayerSubMesh> into, HashSet<LayerSubMesh> water)
        {
            if (!Active || HiddenByFog(surface, rect) || OneTerrain(surface, rect)) return false;
            Map map = surface.Map;
            SectionLayer_Terrain layer;
            Section section;
            try
            {
                section = ScratchSection(map, rect, depthPass);
                layer = (SectionLayer_Terrain)RuntimeHelpers.GetUninitializedObject(depthPass ? WatergenLayer : typeof(SectionLayer_Terrain));
                LayerMap.SetValue(layer, map);
                LayerSection.SetValue(layer, section);
                layer.subMeshes = new List<LayerSubMesh>();
            }
            catch (Exception ex)
            {
                Fail("Preparing a chunk for Smooth Terrain failed", ex);
                return false;
            }
            bool drawn;
            HorizonSurface before = drawing;
            drawing = surface;
            try
            {
                drawn = tryRegenerate(layer, section);
            }
            catch (Exception ex)
            {
                Fail("Smooth Terrain could not draw a chunk outside the map", ex);
                drawn = false;
            }
            finally
            {
                drawing = before;
            }
            foreach (LayerSubMesh sm in layer.subMeshes)
            {
                if (drawn && sm.finalized && sm.tris.Count > 0)
                {
                    into.Add(sm);
                    if (!depthPass && IsWater(map, sm.material)) water.Add(sm);
                }
                else if (sm.mesh != null)
                {
                    UnityEngine.Object.Destroy(sm.mesh);
                }
            }
            return drawn;
        }

        private static bool HiddenByFog(HorizonSurface surface, CellRect rect)
        {
            if (!HorizonSettings.Current.fog || HorizonDebug.HideFog) return false;
            float covered = FogRamp.CoveredFrom(surface.FogStart, surface.Ring, FogRamp.HiddenAlpha);
            HorizonDomain domain = surface.Domain;
            foreach (IntVec3 c in rect)
            {
                if (domain.Drawn(c) && domain.Steps(c) <= covered) return false;
            }
            return true;
        }

        private const int SmoothReach = 3;

        private static bool OneTerrain(HorizonSurface surface, CellRect rect)
        {
            HorizonDomain domain = surface.Domain;
            TerrainDef only = null;
            bool polluted = false;
            foreach (IntVec3 c in rect.ExpandedBy(SmoothReach))
            {
                if (!domain.InGrid(c)) continue;
                if (!domain.Drawn(c)) return false;
                TerrainDef def = surface.Top(c);
                if (def == null || surface.OutsideRock(c.x, c.z) || surface.HasFoundation(c)) return false;
                bool dirty = surface.Polluted(c);
                if (only == null)
                {
                    only = def;
                    polluted = dirty;
                }
                else if (def != only || dirty != polluted)
                {
                    return false;
                }
            }
            return only != null;
        }

        private static Section ScratchSection(Map map, CellRect rect, bool depthPass)
        {
            Dictionary<(int, int, bool), Section> byRect = sections.GetValue(map, _ => new Dictionary<(int, int, bool), Section>());
            if (byRect.TryGetValue((rect.minX, rect.minZ, depthPass), out Section section)) return section;
            section = (Section)RuntimeHelpers.GetUninitializedObject(typeof(Section));
            SectionMap.SetValue(section, map);
            SectionBotLeft.SetValue(section, new IntVec3(rect.minX, 0, rect.minZ));
            // Section.CellRect returns this once set, instead of clipping a fresh rect to the map.
            SectionRect.SetValue(section, rect);
            byRect[(rect.minX, rect.minZ, depthPass)] = section;
            return section;
        }

        private static void ReadCellsPostfix(object s, Section section, bool loadMaterials)
        {
            if (!enabled || failed || s == null || section?.map == null) return;
            Map map = section.map;
            HorizonSurface surface = drawing;
            bool own = surface != null && surface.Map == map;
            CellRect rect = section.CellRect;
            int x0 = rect.minX - Window, z0 = rect.minZ - Window, w = rect.Width + 2 * Window, h = rect.Height + 2 * Window;
            if (!own)
            {
                if (x0 >= 0 && z0 >= 0 && x0 + w <= map.Size.x && z0 + h <= map.Size.z) return;
                if (HorizonExtensions.StateOf(Owner) != "active") return;
                surface = EdgeRock.SurfaceFor(map);
                if (surface == null || !surface.Built) return;
            }
            try
            {
                Fill(s, surface, own, x0, z0, w, h, loadMaterials);
            }
            catch (Exception ex)
            {
                Fail("Reading the ring's land for Smooth Terrain failed", ex);
            }
        }

        private static void Fill(object s, HorizonSurface surface, bool own, int x0, int z0, int w, int h, bool loadMaterials)
        {
            var smoothable = (bool[])smoothableF.GetValue(null);
            var seeThrough = (bool[])seeThroughF.GetValue(null);
            var terrains = (CellTerrain[])terrainsF.GetValue(s);
            var keys = (int[])keysF.GetValue(s);
            var inBounds = (bool[])inBoundsF.GetValue(s);
            var coversFloor = (bool[])coversFloorF.GetValue(s);
            var foundation = (bool[])foundationF.GetValue(s);
            var snowDefs = (TerrainDef[])snowDefsF.GetValue(s);
            if (smoothable == null || seeThrough == null || keys == null || inBounds == null || coversFloor == null || foundation == null) return;
            bool SeeThrough(TerrainDef d) => d != null && d.index < seeThrough.Length && seeThrough[d.index];
            HorizonDomain domain = surface.Domain;
            Map map = surface.Map;
            for (int zi = 0; zi < h; zi++)
            {
                for (int xi = 0; xi < w; xi++)
                {
                    var c = new IntVec3(x0 + xi, 0, z0 + zi);
                    if (!domain.Drawn(c) || !own && c.InBounds(map)) continue;
                    TerrainDef def = surface.Top(c);
                    if (SeeThrough(def)) def = surface.Ground(c);
                    if (def == null) continue;
                    int i = xi + zi * w;
                    if (i >= keys.Length) return;
                    bool smooth = def.index < smoothable.Length && smoothable[def.index];
                    inBounds[i] = true;
                    if (loadMaterials && terrains != null) terrains[i] = new CellTerrain(def, surface.Polluted(c), 0f, 0f, null);
                    if (!smooth && !loadMaterials)
                    {
                        keys[i] = -1;
                        continue;
                    }
                    bool rock = surface.OutsideRock(c.x, c.z);
                    TerrainDef bridge = surface.HasFoundation(c) ? surface.Floor(c) : null;
                    bool solidFoundation = bridge != null && !SeeThrough(bridge);
                    coversFloor[i] = rock;
                    foundation[i] = solidFoundation;
                    keys[i] = smooth && !rock && !solidFoundation ? def.index : -1;
                    if (!loadMaterials && snowDefs != null && i < snowDefs.Length) snowDefs[i] = def;
                }
            }
        }

        private static bool Skips(IntVec3 c)
        {
            HorizonSurface surface = drawing;
            return surface != null && (!surface.Domain.Drawn(c) || surface.Top(c) == null);
        }

        private static bool CellPrefix(IntVec3 c) => !Skips(c);

        private static bool SmoothCellPrefix(IntVec3 c, ref bool __result)
        {
            if (!Skips(c)) return true;
            __result = true;
            return false;
        }

        private static void RedrawLoadedMapsPostfix()
        {
            waterMaterials = null;
            landMaterials.Clear();
            HorizonRegistry.InvalidateAll();
        }

        internal static void RedrawSeam(Map map, HorizonDomain domain)
        {
            if (!enabled || failed || map?.mapDrawer == null || !shaderActive()) return;
            ulong terrain = (ulong)MapMeshFlagDefOf.Terrain;
            for (int z = 0; z < domain.H; z++)
            {
                for (int x = 0; x < domain.W; x++)
                {
                    if (domain.NearEdge(x, z, Window + 1)) map.mapDrawer.MapMeshDirty(new IntVec3(x, 0, z), terrain, false, false);
                }
            }
        }

        private static bool IsWater(Map map, Material mat)
        {
            if (mat == null) return false;
            if (waterMaterials == null)
            {
                waterMaterials = new HashSet<Material>();
                foreach (TerrainDef def in DefDatabase<TerrainDef>.AllDefsListForReading)
                {
                    if (!def.IsWater) continue;
                    waterMaterials.Add(map.terrainGrid.GetMaterial(def, false, null));
                    if (def.graphicPolluted != BaseContent.BadGraphic) waterMaterials.Add(map.terrainGrid.GetMaterial(def, true, null));
                }
            }
            if (waterMaterials.Contains(mat)) return true;
            if (landMaterials.Contains(mat)) return false;
            if (fadeMaterialsF?.GetValue(null) is Dictionary<(Material, int), Material> fades)
            {
                foreach (KeyValuePair<(Material, int), Material> kv in fades)
                {
                    if (kv.Value == mat && waterMaterials.Contains(kv.Key.Item1))
                    {
                        waterMaterials.Add(mat);
                        return true;
                    }
                }
            }

            landMaterials.Add(mat);
            return false;
        }

        private static void Fail(string what, Exception ex)
        {
            if (failed) return;
            failed = true;
            Log.Error(IntegrationLog.Prefix + what + "; the ring goes back to its own terrain drawing.\n" + ex);
            HorizonRegistry.InvalidateAll();
        }
    }
}
