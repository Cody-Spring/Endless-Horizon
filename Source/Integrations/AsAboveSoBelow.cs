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
    internal static class Compat_AsAboveSoBelow
    {
        private const string Owner = "asabovesobelow";

        private static bool enabled, failed;
        private static Func<Map, bool> bandedOf;
        private static Func<Map, int> surfaceBandOf, renderBandOf, bandCountOf;
        private static Func<Map, int, CellRect> rectOfBand;
        private static Func<Map, IntVec3, int> bandOf;
        private static Func<int, float> scaleForLevels;
        private static Func<Map, IntVec3, bool> inGutterOf;
        private static readonly AccessTools.FieldRef<SectionLayer, Section> LayerSection = AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private sealed class MapBands
        {
            internal bool Confirmed, Active;
            internal int Frame = -1;
        }

        private static readonly ConditionalWeakTable<Map, MapBands> known = new();
        private static readonly ConditionalWeakTable<Map, StrongBox<int>> regionRing = new();

        private static bool curtainOn;
        private static float curtainLow, curtainHigh, curtainGap;

        public static string Enable(Harmony harmony)
        {
            Type bands = GenTypes.GetTypeInAnyAssembly("AsAboveSoBelow.ABBands");
            Type view = GenTypes.GetTypeInAnyAssembly("AsAboveSoBelow.ABBandView");
            Type curtain = GenTypes.GetTypeInAnyAssembly("AsAboveSoBelow.ABBandCurtain");
            if (bands == null || view == null || curtain == null) return "band types not found";
            try
            {
                bandedOf = Bind<Func<Map, bool>>(bands, "Banded", typeof(Map));
                surfaceBandOf = Bind<Func<Map, int>>(bands, "SurfaceBand", typeof(Map));
                bandCountOf = Bind<Func<Map, int>>(bands, "BandCount", typeof(Map));
                rectOfBand = Bind<Func<Map, int, CellRect>>(bands, "RectOfBand", typeof(Map), typeof(int));
                bandOf = Bind<Func<Map, IntVec3, int>>(bands, "BandOf", typeof(Map), typeof(IntVec3));
                renderBandOf = Bind<Func<Map, int>>(view, "RenderBand", typeof(Map));
            }
            catch (Exception ex)
            {
                return "band lookups changed (" + ex.GetType().Name + ")";
            }
            // Optional: without it the ring's things keep their full size on levels above the surface.
            try
            {
                Type depth = GenTypes.GetTypeInAnyAssembly("AsAboveSoBelow.ABDepthView");
                if (depth != null) scaleForLevels = Bind<Func<int, float>>(depth, "ScaleForLevels", typeof(int));
            }
            catch (Exception)
            {
                scaleForLevels = null;
            }
            MethodInfo draw = AccessTools.Method(curtain, "Draw", new[] { typeof(Map) });
            MethodInfo quad = AccessTools.Method(curtain, "DrawQuad");
            MethodInfo stamp = AccessTools.Method(curtain, "DrawExteriorStamp");
            if (draw == null || !Spans(quad) || !Spans(stamp)) return "band curtain changed";
            harmony.Patch(draw, prefix: new HarmonyMethod(typeof(Compat_AsAboveSoBelow), nameof(CurtainPrefix)),
                finalizer: new HarmonyMethod(typeof(Compat_AsAboveSoBelow), nameof(CurtainFinalizer)));
            harmony.Patch(quad, prefix: new HarmonyMethod(typeof(Compat_AsAboveSoBelow), nameof(CurtainSpanPrefix)));
            harmony.Patch(stamp, prefix: new HarmonyMethod(typeof(Compat_AsAboveSoBelow), nameof(CurtainSpanPrefix)));
            // With the curtain pushed back, map sections that straddle the level's edge would show their rows of the
            // gutter and the neighbouring level over the ring; they are drawn trimmed to the level instead.
            harmony.Patch(AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer)),
                prefix: new HarmonyMethod(typeof(Compat_AsAboveSoBelow), nameof(DrawLayerPrefix)) { priority = Priority.Last });
            // Optional: the mod's own lighting layer, drawn by itself rather than as other layers are.
            try
            {
                Type lighting = GenTypes.GetTypeInAnyAssembly("AsAboveSoBelow.SectionLayer_ABBelowLighting");
                MethodInfo drawLighting = lighting == null ? null : AccessTools.DeclaredMethod(lighting, "DrawLayer");
                FieldInfo meshField = lighting == null ? null : AccessTools.Field(lighting, "mesh");
                FieldInfo offsetField = lighting == null ? null : AccessTools.Field(lighting, "offset");
                if (drawLighting != null && meshField?.FieldType == typeof(LayerSubMesh) && offsetField?.FieldType == typeof(Vector3))
                {
                    belowLightMesh = AccessTools.FieldRefAccess<object, LayerSubMesh>(meshField);
                    belowLightOffset = AccessTools.FieldRefAccess<object, Vector3>(offsetField);
                    harmony.Patch(drawLighting, prefix: new HarmonyMethod(typeof(Compat_AsAboveSoBelow), nameof(BelowLightingPrefix)));
                }
            }
            catch (Exception)
            {
                belowLightMesh = null;
            }
            // Optional: the fog fringe the mod draws where ground seen from above meets the map's edge or a gutter.
            try
            {
                inGutterOf = Bind<Func<Map, IntVec3, bool>>(bands, "InGutter", typeof(Map), typeof(IntVec3));
                Type below = GenTypes.GetTypeInAnyAssembly("AsAboveSoBelow.SectionLayer_ABBelowV2");
                MethodInfo fogged = below == null ? null : AccessTools.Method(below, "FoggedForView");
                if (fogged != null && fogged.ReturnType == typeof(bool)
                    && Array.Exists(fogged.GetParameters(), p => p.Name == "map" && p.ParameterType == typeof(Map))
                    && Array.Exists(fogged.GetParameters(), p => p.Name == "b" && p.ParameterType == typeof(IntVec3)))
                    harmony.Patch(fogged, postfix: new HarmonyMethod(typeof(Compat_AsAboveSoBelow), nameof(FoggedForViewPostfix)));
            }
            catch (Exception)
            {
                inGutterOf = null;
            }
            enabled = true;
            return null;
        }

        private static T Bind<T>(Type type, string name, params Type[] args) where T : Delegate
        {
            MethodInfo m = AccessTools.Method(type, name, args);
            if (m == null || !m.IsStatic) throw new MissingMethodException(type.Name, name);
            return (T)Delegate.CreateDelegate(typeof(T), m);
        }

        private static bool Spans(MethodInfo m)
        {
            if (m == null) return false;
            ParameterInfo[] ps = m.GetParameters();
            return Array.Exists(ps, p => p.Name == "bottom" && p.ParameterType == typeof(float))
                && Array.Exists(ps, p => p.Name == "top" && p.ParameterType == typeof(float));
        }

        // A stacked map that this integration looks after. Being stacked never changes once a map is made, so a yes is kept.
        internal static bool Banded(Map map)
        {
            if (!enabled || failed || map == null) return false;
            MapBands bands = known.GetValue(map, static _ => new MapBands());
            int frame = Time.frameCount;
            if (bands.Frame == frame) return bands.Active;
            try
            {
                bands.Active = HorizonExtensions.StateOf(Owner) == "active" && (bands.Confirmed || bandedOf(map));
                bands.Confirmed |= bands.Active;
                bands.Frame = frame;
                return bands.Active;
            }
            catch (Exception ex)
            {
                Fail("Reading the map's levels failed", ex);
                return false;
            }
        }

        // Makes the surface band the playable map, with the ring allowed one ring width above and below it.
        internal static void EnsureRegion(Map map)
        {
            if (!Banded(map)) return;
            int ring = HorizonActivity.RingWidth;
            if (regionRing.TryGetValue(map, out StrongBox<int> set) && set.Value == ring) return;
            try
            {
                string other = HorizonDomain.RegionOwner(map);
                if (other != null && other != Owner)
                {
                    Log.WarningOnce(IntegrationLog.Prefix + "As above, So below II: '" + other + "' already shapes this map, so the ring keeps its shape.", 0x45484142);
                    regionRing.AddOrUpdate(map, new StrongBox<int>(ring));
                    return;
                }
                CellRect surface = rectOfBand(map, surfaceBandOf(map));
                CellRect inside = surface;
                inside.ClipInsideMap(map);
                if (inside.IsEmpty) return;
                int width = map.Size.x;
                var playable = new bool[width * map.Size.z];
                for (int z = inside.minZ; z <= inside.maxZ; z++)
                    Array.Fill(playable, true, z * width + inside.minX, inside.Width);
                float x0 = -ring - 2f, x1 = map.Size.x + ring + 2f, z0 = surface.minZ - ring, z1 = surface.maxZ + 1 + ring;
                var area = new (float x, float z)[] { (x0, z0), (x1, z0), (x1, z1), (x0, z1) };
                regionRing.AddOrUpdate(map, new StrongBox<int>(ring));
                if (HorizonDomain.SetRegion(map, ring, Owner, playable, area)) ExtensionMaps.RegionChanged?.Invoke(map);
            }
            catch (Exception ex)
            {
                Fail("Shaping the ring around the surface level failed", ex);
            }
        }

        private static bool Underground(Map map, int band) => band < surfaceBandOf(map);

        internal readonly struct BandView
        {
            internal readonly CellRect Rect;
            internal readonly int Dz, Levels;
            internal readonly bool Banded;

            internal BandView(CellRect rect, int dz, int levels)
            {
                Rect = rect;
                Dz = dz;
                Levels = levels;
                Banded = true;
            }

            internal CellRect RingView(CellRect shown)
            {
                if (!Banded) return shown;
                int reach = HorizonActivity.RingWidth + 2;
                return new CellRect(shown.minX, shown.minZ - reach - Dz, shown.Width, shown.Height + 2 * reach);
            }
        }

        // A snapshot for one draw. Underground bands have no ring; ordinary maps use the default view.
        internal static bool TryView(Map map, out BandView view)
        {
            view = default;
            if (!Banded(map)) return true;
            try
            {
                int band = renderBandOf(map), surface = surfaceBandOf(map);
                if (band < surface) return false;
                CellRect rect = rectOfBand(map, band);
                int dz = band == surface ? 0 : rect.minZ - rectOfBand(map, surface).minZ;
                view = new BandView(rect, dz, band - surface);
            }
            catch (Exception ex)
            {
                Fail("Placing the ring around the level in view failed", ex);
            }
            return true;
        }

        // How many levels the map has above its surface.
        internal static int SkyLevelCount(Map map)
        {
            if (!Banded(map)) return 0;
            try { return Math.Max(0, bandCountOf(map) - 1 - surfaceBandOf(map)); }
            catch (Exception ex)
            {
                Fail("Counting the levels above the surface failed", ex);
                return 0;
            }
        }

        // The ring around the surface level, where levels above it are classified (SkyLevels).
        internal static bool SurfaceBox(Map map, int ring, out CellRect box)
        {
            box = default;
            if (!Banded(map)) return false;
            try
            {
                CellRect surface = rectOfBand(map, surfaceBandOf(map));
                box = new CellRect(-ring, surface.minZ - ring, map.Size.x + 2 * ring, surface.Height + 2 * ring);
                return true;
            }
            catch (Exception ex)
            {
                Fail("Reading the surface level failed", ex);
                return false;
            }
        }

        // Reads a map cell on level `level` above the surface (given in the ring's coordinates, those of the surface)
        // as SkyCells kinds: rock is wall, the mod's mountain-top ground is ledge, open air is open, other ground plateau.
        internal static Func<int, int, byte> LevelReader(Map map, int level)
        {
            if (!Banded(map) || level <= 0) return null;
            try
            {
                int surface = surfaceBandOf(map), band = surface + level;
                if (band >= bandCountOf(map)) return null;
                CellRect rows = rectOfBand(map, band);
                int dz = rows.minZ - rectOfBand(map, surface).minZ;
                TerrainDef top = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_MountainTop");
                TerrainDef air = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_OpenAir");
                return (x, z) =>
                {
                    var c = new IntVec3(x, 0, z + dz);
                    if (!rows.Contains(c)) return SkyCells.Outside;
                    Building edifice = map.edificeGrid[c];
                    if (edifice != null && edifice.def.mineable) return SkyCells.Wall;
                    TerrainDef t = map.terrainGrid.TerrainAt(c);
                    if (t == null || t == air) return SkyCells.Outside;
                    return t == top ? SkyCells.Ledge : SkyCells.Plateau;
                };
            }
            catch (Exception ex)
            {
                Fail("Reading a level above the surface failed", ex);
                return null;
            }
        }

        // The rock the walls of level `level` above the surface are made of near a ring cell (in the ring's coordinates):
        // the natural rock found by stepping into that level from the nearest point of the map's edge. The mod picks a
        // level's rock with noise it only has while generating, so the map's own rock is the only lasting record; reading
        // it keeps a mountain the same stone where it crosses the map's edge. Null where none is near.
        private const int RockSearch = 16;

        internal static Func<int, int, ThingDef> RockReader(Map map, int level)
        {
            if (!Banded(map) || level <= 0) return null;
            try
            {
                int surface = surfaceBandOf(map), band = surface + level;
                if (band >= bandCountOf(map)) return null;
                CellRect rows = rectOfBand(map, band);
                int dz = rows.minZ - rectOfBand(map, surface).minZ, w = map.Size.x;
                var found = new Dictionary<(int, int), ThingDef>();
                return (x, zRing) =>
                {
                    int z = zRing + dz;
                    int cx = Mathf.Clamp(x, 0, w - 1), cz = Mathf.Clamp(z, rows.minZ, rows.maxZ);
                    if (found.TryGetValue((cx, cz), out ThingDef rock)) return rock;
                    int sx = x < 0 ? 1 : x >= w ? -1 : 0, sz = z < rows.minZ ? 1 : z > rows.maxZ ? -1 : 0;
                    for (int step = 0; step < RockSearch; step++)
                    {
                        var c = new IntVec3(cx + sx * step, 0, cz + sz * step);
                        if (!rows.Contains(c)) break;
                        ThingDef def = map.edificeGrid[c]?.def;
                        if (def?.building != null && def.building.isNaturalRock && !def.building.isResourceRock)
                        {
                            rock = def;
                            break;
                        }
                        if (sx == 0 && sz == 0) break;
                    }
                    found[(cx, cz)] = rock;
                    return rock;
                };
            }
            catch (Exception ex)
            {
                Fail("Reading the rock of a level above the surface failed", ex);
                return null;
            }
        }

        // How the mod shapes the tops of mountains on levels above the surface; its own defaults when unreadable.
        internal struct Peaks
        {
            internal bool Natural;
            internal float Cutoff, Scale;
            internal int TerraceMax;
        }

        internal static Peaks PeakSettings()
        {
            var peaks = new Peaks { Natural = true, Cutoff = 0.62f, Scale = 0.024f, TerraceMax = 4 };
            try
            {
                Type mod = GenTypes.GetTypeInAnyAssembly("AsAboveSoBelow.ABMod");
                object settings = mod == null ? null : AccessTools.PropertyGetter(mod, "Settings")?.Invoke(null, null);
                if (settings != null)
                {
                    Type t = settings.GetType();
                    if (AccessTools.Field(t, "naturalPeaks")?.GetValue(settings) is bool natural) peaks.Natural = natural;
                    if (AccessTools.Field(t, "peakMeadowCutoff")?.GetValue(settings) is float cutoff) peaks.Cutoff = cutoff;
                    if (AccessTools.Field(t, "peakMeadowScale")?.GetValue(settings) is float scale) peaks.Scale = scale;
                    if (AccessTools.Field(t, "peakTerraceMax")?.GetValue(settings) is int terraces) peaks.TerraceMax = terraces;
                }
            }
            catch (Exception)
            {
                // Defaults stand.
            }
            peaks.Cutoff = Mathf.Clamp(peaks.Cutoff, 0.45f, 0.75f);
            peaks.Scale = Mathf.Clamp(peaks.Scale, 0.012f, 0.048f);
            peaks.TerraceMax = Mathf.Clamp(peaks.TerraceMax, 1, 6);
            return peaks;
        }

        internal static float ThingScale(int levels)
        {
            if (levels <= 0 || scaleForLevels == null) return 1f;
            try { return Mathf.Clamp(scaleForLevels(levels), 0.1f, 1f); }
            catch (Exception ex)
            {
                scaleForLevels = null;
                Log.Warning(IntegrationLog.Prefix + "As above, So below II: reading its depth falloff failed; the ring's things keep their size. " + ex);
                return 1f;
            }
        }

        // For a map section of a level above ground: the shift from that level to the ring, and the slot layout, so a
        // reader can tell level cells (real) from gutter rows and cells past the map (both the ring's). A section can
        // straddle two levels; it takes the level of its middle row. False on other maps and underground.
        internal static bool SectionShift(Map map, CellRect section, out int dz, out int slot, out int levelHeight)
        {
            dz = slot = levelHeight = 0;
            if (!Banded(map)) return false;
            try
            {
                int surface = surfaceBandOf(map), band = bandOf(map, section.CenterCell);
                if (band < surface) return false;
                CellRect first = rectOfBand(map, 0);
                levelHeight = first.Height;
                slot = bandCountOf(map) > 1 ? rectOfBand(map, 1).minZ - first.minZ : map.Size.z;
                if (slot <= 0 || levelHeight <= 0) return false;
                dz = rectOfBand(map, band).minZ - rectOfBand(map, surface).minZ;
                return true;
            }
            catch (Exception ex)
            {
                Fail("Reading the levels around a map section failed", ex);
                return false;
            }
        }

        // Out-of-map cells next to a level's rock, in the ring's coordinates. False leaves the cell to the game: inside
        // the map (other levels are real cells) or beside an underground level.
        internal static bool ToRing(Map map, IntVec3 from, ref IntVec3 c)
        {
            if (c.InBounds(map)) return false;
            try
            {
                int band = bandOf(map, from), surface = surfaceBandOf(map);
                if (band < surface) return false;
                c.z -= rectOfBand(map, band).minZ - rectOfBand(map, surface).minZ;
                return true;
            }
            catch (Exception ex)
            {
                Fail("Linking rock beside a level to the ring failed", ex);
                return false;
            }
        }

        // Levels above the surface read the ring at their edges (rock on the side edges links to it, and Smooth Terrain
        // rounds their border cells into it), so those edges are redrawn with the ring. The surface's own edges are
        // EH's map edge and are redrawn by EH already.
        private const int TerrainReach = 7;

        internal static void RedrawLevelEdges(Map map)
        {
            if (!Banded(map) || map.mapDrawer == null) return;
            try
            {
                int surface = surfaceBandOf(map), count = bandCountOf(map), w = map.Size.x;
                ulong rockFlags = (ulong)MapMeshFlagDefOf.Things | (ulong)MapMeshFlagDefOf.Buildings;
                ulong terrain = (ulong)MapMeshFlagDefOf.Terrain;
                var terrainSections = new HashSet<(int x, int z)>();
                void DirtyStrip(int x0, int z0, int x1, int z1)
                {
                    x0 = Math.Max(0, x0);
                    z0 = Math.Max(0, z0);
                    x1 = Math.Min(w - 1, x1);
                    z1 = Math.Min(map.Size.z - 1, z1);
                    if (x0 > x1 || z0 > z1) return;
                    for (int sz = z0 / Section.Size; sz <= z1 / Section.Size; sz++)
                        for (int sx = x0 / Section.Size; sx <= x1 / Section.Size; sx++)
                            if (terrainSections.Add((sx, sz)))
                            {
                                var cell = new IntVec3(Math.Max(x0, sx * Section.Size), 0, Math.Max(z0, sz * Section.Size));
                                map.mapDrawer.MapMeshDirty(cell, terrain);
                            }
                }
                void DirtyRock(int x, int z)
                {
                    var cell = new IntVec3(x, 0, z);
                    if (!cell.InBounds(map)) return;
                    Building building = cell.GetEdifice(map);
                    if (building != null && building.def.mineable) map.mapDrawer.MapMeshDirty(cell, rockFlags);
                }
                for (int band = surface + 1; band < count; band++)
                {
                    CellRect rect = rectOfBand(map, band);
                    for (int z = rect.minZ; z <= rect.maxZ; z++)
                    {
                        DirtyRock(0, z);
                        if (w > 1) DirtyRock(w - 1, z);
                    }
                    int bottomEnd = Math.Min(rect.maxZ, rect.minZ + TerrainReach - 1);
                    int topStart = Math.Max(rect.minZ, rect.maxZ - TerrainReach + 1);
                    DirtyStrip(0, rect.minZ, w - 1, bottomEnd);
                    DirtyStrip(0, topStart, w - 1, rect.maxZ);
                    DirtyStrip(0, bottomEnd + 1, TerrainReach - 1, topStart - 1);
                    DirtyStrip(w - TerrainReach, bottomEnd + 1, w - 1, topStart - 1);
                }
            }
            catch (Exception ex)
            {
                Fail("Redrawing rock beside the levels failed", ex);
            }
        }

        // The level in view when the ring is drawn around it: a stacked map, the ring shown, and a level above ground.
        private static bool RingAround(Map map, out CellRect level)
        {
            level = default;
            if (!Banded(map) || HorizonDebug.HideRing || !HorizonActivity.Shows(map)) return false;
            try
            {
                int band = renderBandOf(map);
                if (Underground(map, band)) return false;
                level = rectOfBand(map, band);
                return true;
            }
            catch (Exception ex)
            {
                Fail("Reading the level in view failed", ex);
                return false;
            }
        }

        private static void CurtainPrefix(Map map)
        {
            curtainOn = false;
            if (!RingAround(map, out CellRect rect)) return;
            curtainLow = rect.minZ;
            curtainHigh = rect.maxZ + 1;
            curtainGap = HorizonActivity.RingWidth;
            curtainOn = true;
        }

        // Rows [clipLow, clipHigh) of the level in view this frame, while the ring is drawn around it.
        private static int clipFrame = -1, clipLow, clipHigh;
        private static Map clipMap;
        private static bool clipOn;

        private static bool ClipRows(out Map map, out int low, out int high)
        {
            int frame = Time.frameCount;
            if (frame != clipFrame)
            {
                clipFrame = frame;
                clipMap = Find.CurrentMap;
                CellRect level = default;
                clipOn = clipMap != null && RingAround(clipMap, out level);
                clipLow = clipOn ? level.minZ : 0;
                clipHigh = clipOn ? level.maxZ + 1 : 0;
            }
            map = clipMap;
            low = clipLow;
            high = clipHigh;
            return clipOn;
        }

        // How a mesh is drawn trimmed to the level: not at all, whole, or by its trimmed copy of its triangles, kept as
        // a second submesh of the same mesh so its vertices, colours and uvs are shared.
        private const int TrimNone = 0, TrimWhole = 1, TrimSub = 2;

        private sealed class Clip
        {
            internal int Low, High, Verts, Result;
            internal float Dz;
            internal uint Tris;
        }

        private static readonly ConditionalWeakTable<Mesh, Clip> clips = new ConditionalWeakTable<Mesh, Clip>();
        private static readonly List<int> clipTris = new List<int>();
        private static readonly List<Vector3> clipVerts = new List<Vector3>();

        // A map section that reaches past the level in view draws only what belongs to the level: a triangle is kept
        // when one of its corners lies strictly inside the level's rows, so the level's own cells and anything leaning
        // out from them stay, and the gutter's and the neighbouring level's cells go.
        private static bool DrawLayerPrefix(MapDrawLayer __instance)
        {
            if (!enabled || failed || !(__instance is SectionLayer layer) || !ClipRows(out Map map, out int low, out int high)) return true;
            Section section = LayerSection(layer);
            if (section == null || section.map != map) return true;
            CellRect rect = section.CellRect;
            if (rect.minZ >= low && rect.maxZ + 1 <= high) return true;
            if (rect.maxZ + 1 <= low || rect.minZ >= high || !layer.Visible) return false;
            try
            {
                List<LayerSubMesh> subs = layer.subMeshes;
                for (int i = 0; i < subs.Count; i++)
                {
                    LayerSubMesh sm = subs[i];
                    if (sm.finalized && !sm.disabled) DrawTrimmed(sm.mesh, Matrix4x4.identity, 0f, sm.material, sm.renderLayer, low, high);
                }
            }
            catch (Exception ex)
            {
                Fail("Trimming a map section to the level in view failed", ex);
            }
            return false;
        }

        // The mod's own lighting layer draws its one mesh itself, moved by `offset`; it is trimmed the same way.
        private static AccessTools.FieldRef<object, LayerSubMesh> belowLightMesh;
        private static AccessTools.FieldRef<object, Vector3> belowLightOffset;

        private static bool BelowLightingPrefix(SectionLayer __instance)
        {
            if (!enabled || failed || belowLightMesh == null || !ClipRows(out Map map, out int low, out int high)) return true;
            Section section = LayerSection(__instance);
            if (section == null || section.map != map) return true;
            CellRect rect = section.CellRect;
            if (rect.minZ >= low && rect.maxZ + 1 <= high) return true;
            if (rect.maxZ + 1 <= low || rect.minZ >= high || !__instance.Visible) return false;
            try
            {
                LayerSubMesh sm = belowLightMesh(__instance);
                if (sm == null || sm.disabled || sm.mesh == null) return false;
                Vector3 offset = belowLightOffset(__instance);
                DrawTrimmed(sm.mesh, Matrix4x4.Translate(offset), offset.z, sm.material, sm.renderLayer, low, high);
            }
            catch (Exception ex)
            {
                Fail("Trimming the level lighting to the level in view failed", ex);
            }
            return false;
        }

        private static void DrawTrimmed(Mesh mesh, Matrix4x4 matrix, float dz, Material material, int layer, int low, int high)
        {
            if (mesh == null) return;
            int result = Trim(mesh, dz, low, high);
            if (result == TrimWhole) Graphics.DrawMesh(mesh, matrix, material, layer);
            else if (result == TrimSub) Graphics.DrawMesh(mesh, matrix, material, layer, null, 1);
        }

        // Keeps the triangles with a corner strictly inside the level's rows [low, high), in world rows (`dz` moves
        // the mesh's own). The result is cached on the mesh until it, its vertices or its triangles change.
        private static int Trim(Mesh mesh, float dz, int low, int high)
        {
            int verts = mesh.vertexCount;
            uint tris = mesh.GetIndexCount(0);
            if (clips.TryGetValue(mesh, out Clip clip) && clip.Low == low && clip.High == high && clip.Dz == dz && clip.Verts == verts && clip.Tris == tris
                && (clip.Result != TrimSub || mesh.subMeshCount >= 2))
                return clip.Result;
            if (clip == null)
            {
                clip = new Clip();
                clips.Add(mesh, clip);
            }
            clip.Dz = dz;
            clip.Low = low;
            clip.High = high;
            clip.Verts = verts;
            clip.Tris = tris;
            mesh.GetVertices(clipVerts);
            float lo = low + 0.001f - dz, hi = high - 0.001f - dz;
            int n = clipVerts.Count;
            bool anyInside = false, anyOutside = false;
            for (int i = 0; i < n; i++)
            {
                float z = clipVerts[i].z;
                if (z > lo && z < hi) anyInside = true;
                else anyOutside = true;
                if (anyInside && anyOutside) break;
            }
            if (!anyInside || !anyOutside || tris == 0)
                return clip.Result = anyInside && tris != 0 ? TrimWhole : TrimNone;
            int[] indices = mesh.GetIndices(0);
            bool In(int v) => v < n && clipVerts[v].z > lo && clipVerts[v].z < hi;
            clipTris.Clear();
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                if (!In(indices[t]) && !In(indices[t + 1]) && !In(indices[t + 2])) continue;
                clipTris.Add(indices[t]);
                clipTris.Add(indices[t + 1]);
                clipTris.Add(indices[t + 2]);
            }
            if (clipTris.Count == indices.Length) clip.Result = TrimWhole;
            else if (clipTris.Count == 0) clip.Result = TrimNone;
            else
            {
                if (mesh.subMeshCount < 2) mesh.subMeshCount = 2;
                mesh.SetTriangles(clipTris, 1, false);
                clip.Result = TrimSub;
            }
            clipVerts.Clear();
            clipTris.Clear();
            return clip.Result;
        }

        // Ground seen from a level above meets the map's edge or a gutter; the mod fogs those cells to fade into its
        // void, but with the ring there they are open ground, so the fringe is dropped.
        private static void FoggedForViewPostfix(Map map, IntVec3 b, ref bool __result)
        {
            if (!__result || inGutterOf == null || !enabled || failed || map == null || HorizonDebug.HideRing) return;
            try
            {
                if (Banded(map) && (!b.InBounds(map) || inGutterOf(map, b)) && HorizonActivity.Shows(map))
                    __result = false;
            }
            catch (Exception)
            {
                inGutterOf = null;
            }
        }

        private static Exception CurtainFinalizer(Exception __exception)
        {
            curtainOn = false;
            return __exception;
        }

        // The curtain covers from far below up to the level and from the level up to far above; each part now stops
        // a ring width short of the level, where the ring has faded into its fog.
        private static bool CurtainSpanPrefix(ref float bottom, ref float top)
        {
            if (!curtainOn) return true;
            if (top <= curtainLow + 0.01f) top = Mathf.Min(top, curtainLow - curtainGap);
            else if (bottom >= curtainHigh - 0.01f) bottom = Mathf.Max(bottom, curtainHigh + curtainGap);
            return top > bottom;
        }

        private static void Fail(string what, Exception ex)
        {
            if (failed) return;
            failed = true;
            curtainOn = false;
            Log.Error(IntegrationLog.Prefix + "As above, So below II: " + what + "; the ring goes back to treating the whole column as the map.\n" + ex);
            try
            {
                foreach (Map map in Find.Maps)
                {
                    if (HorizonDomain.RegionOwner(map) == Owner && HorizonDomain.ClearRegion(map, HorizonActivity.RingWidth)) ExtensionMaps.RegionChanged?.Invoke(map);
                }
            }
            catch (Exception clearing)
            {
                Log.Error(IntegrationLog.Prefix + "As above, So below II: clearing the ring's shape failed. " + clearing);
            }
            HorizonRegistry.InvalidateAll();
        }
    }
}
