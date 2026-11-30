using System;
using System.Collections.Generic;
using EndlessHorizon.Api;
using Verse;

namespace EndlessHorizon
{
    internal sealed class SmoothTerrainGround
    {
        internal const byte Outside = 1;
        internal const byte Playable = 2;
        internal const byte Polluted = 4;
        internal const byte Bridge = 8;
        internal const byte Water = 16;
        internal const byte Depth = 32;
        internal const byte Hidden = 64;
        internal const byte Covered = 128;

        internal const float HiddenOpacity = 0.97f;

        internal readonly CellRect Bounds;
        internal readonly TerrainDef[] Top;
        internal readonly byte[] Flags;
        internal readonly Dictionary<int, TerrainDef> Under = new Dictionary<int, TerrainDef>();
        internal readonly Dictionary<CellRect, byte> Decided = new Dictionary<CellRect, byte>();
        internal int Strips;

        internal SmoothTerrainGround(CellRect bounds)
        {
            Bounds = bounds;
            int cells = Math.Max(0, bounds.Width) * Math.Max(0, bounds.Height);
            Top = new TerrainDef[cells];
            Flags = new byte[cells];
        }

        internal int IndexOf(int x, int z) =>
            x < Bounds.minX || z < Bounds.minZ || x > Bounds.maxX || z > Bounds.maxZ ? -1 : (z - Bounds.minZ) * Bounds.Width + x - Bounds.minX;

        internal IEnumerable<bool> ReadSteps(Map map)
        {
            int w = Bounds.Width;
            var top = new TerrainDef[w];
            float[] outside = new float[w], distance = new float[w], polluted = new float[w], fog = new float[w];
            bool fogShown = HorizonInfo.FogShown(map);
            for (int z = Bounds.minZ; z <= Bounds.maxZ; z++)
            {
                var row = new CellRect(Bounds.minX, z, w, 1);
                if (!HorizonWorld.CopyTerrain(map, "terrain.top", row, top) || !HorizonWorld.Copy(map, "space.outside", row, outside)
                    || !HorizonWorld.Copy(map, "space.distance", row, distance) || !HorizonWorld.Copy(map, "surface.polluted", row, polluted)
                    || fogShown && !HorizonWorld.Copy(map, "fog.opacity", row, fog))
                    throw new InvalidOperationException("the outside could not be read");
                int first = (z - Bounds.minZ) * w;
                for (int i = 0; i < w; i++)
                {
                    byte f = outside[i] == 1f ? Outside : distance[i] == 0f ? Playable : (byte)0;
                    if (f == 0 || top[i] == null) continue;
                    TerrainDef t = top[i];
                    int at = first + i;
                    Top[at] = t;
                    if (polluted[i] == 1f) f |= Polluted;
                    if (t.bridge || t.isFoundation)
                    {
                        f |= Bridge;
                        Under[at] = HorizonWorld.BaseTerrainAt(map, new IntVec3(Bounds.minX + i, 0, z));
                    }
                    if (IsWater(t)) f |= Water;
                    if (t.waterDepthMaterial != null) f |= Depth;
                    if ((f & Outside) != 0 && fogShown && fog[i] >= HiddenOpacity) f |= Hidden;
                    Flags[at] = f;
                }
                if (((z - Bounds.minZ) & 7) == 7) yield return false;
            }
        }

        private static sbyte[] water = new sbyte[0];

        private static bool IsWater(TerrainDef t)
        {
            if (t.index >= water.Length) Array.Resize(ref water, Math.Max(t.index + 1, water.Length * 2));
            if (water[t.index] == 0) water[t.index] = (sbyte)(t.IsWater ? 1 : -1);
            return water[t.index] > 0;
        }

        internal TerrainDef Shown(int at, bool[] seeThrough, out bool solidFoundation)
        {
            solidFoundation = false;
            TerrainDef top = Top[at];
            if (top == null) return null;
            if (seeThrough != null && top.index < seeThrough.Length && seeThrough[top.index])
                return Under.TryGetValue(at, out TerrainDef under) && under != null ? under : top;
            solidFoundation = (Flags[at] & Bridge) != 0;
            return top;
        }

        internal int KeyAt(int at, bool[] smoothable, bool[] seeThrough)
        {
            if ((Flags[at] & (Outside | Playable)) == 0) return -1;
            TerrainDef def = Shown(at, seeThrough, out bool solid);
            if (def == null || solid) return -1;
            if (smoothable == null) return def.index;
            return def.index < smoothable.Length && smoothable[def.index] ? def.index : -1;
        }

        internal bool Decide(CellRect strip, int reach, bool[] smoothable, bool[] seeThrough, bool waterKept, out bool depth)
        {
            depth = false;
            bool shows = false;
            for (int z = strip.minZ; z <= strip.maxZ && !shows; z++)
                for (int x = strip.minX; x <= strip.maxX && !shows; x++)
                {
                    int at = IndexOf(x, z);
                    shows = at >= 0 && (Flags[at] & (Outside | Hidden)) == Outside;
                }
            if (!shows) return false;
            CellRect window = strip.ExpandedBy(reach);
            int first = -1;
            bool mixed = false, wet = false;
            for (int z = window.minZ; z <= window.maxZ; z++)
                for (int x = window.minX; x <= window.maxX; x++)
                {
                    int at = IndexOf(x, z);
                    if (at < 0) continue;
                    byte f = Flags[at];
                    if ((f & (Outside | Playable)) == 0) continue;
                    wet |= (f & Water) != 0;
                    depth |= (f & Depth) != 0;
                    if (mixed) continue;
                    int key = KeyAt(at, smoothable, seeThrough);
                    if (key < 0) continue;
                    if (first < 0) first = key;
                    else mixed = key != first;
                }
            return mixed && !(wet && waterKept);
        }

        internal void MarkCovered(CellRect strip)
        {
            for (int z = strip.minZ; z <= strip.maxZ; z++)
                for (int x = strip.minX; x <= strip.maxX; x++)
                {
                    int at = IndexOf(x, z);
                    if (at >= 0) Flags[at] |= Covered;
                }
        }

        internal bool Any(CellRect rect, byte flag)
        {
            for (int z = rect.minZ; z <= rect.maxZ; z++)
                for (int x = rect.minX; x <= rect.maxX; x++)
                {
                    int at = IndexOf(x, z);
                    if (at >= 0 && (Flags[at] & flag) != 0) return true;
                }
            return false;
        }

        internal void Fill(int at, int i, CellTerrain[] terrains, int[] keys, bool[] inBounds, bool[] coversFloor, bool[] foundation,
            TerrainDef[] snowDefs, bool loadMaterials, bool[] smoothable, bool[] seeThrough)
        {
            TerrainDef def = Shown(at, seeThrough, out bool solid);
            if (def == null)
            {
                Clear(i, terrains, keys, inBounds, coversFloor, foundation, snowDefs, loadMaterials);
                return;
            }
            inBounds[i] = true;
            if (loadMaterials) terrains[i] = new CellTerrain(def, (Flags[at] & Polluted) != 0, 0f, 0f, null);
            coversFloor[i] = false;
            foundation[i] = solid;
            bool smooth = smoothable != null && def.index < smoothable.Length && smoothable[def.index];
            keys[i] = smooth && !solid ? def.index : -1;
            if (!loadMaterials && snowDefs != null && i < snowDefs.Length) snowDefs[i] = def;
        }

        internal static void Clear(int i, CellTerrain[] terrains, int[] keys, bool[] inBounds, bool[] coversFloor, bool[] foundation,
            TerrainDef[] snowDefs, bool loadMaterials)
        {
            inBounds[i] = false;
            keys[i] = -1;
            coversFloor[i] = false;
            foundation[i] = false;
            if (loadMaterials) terrains[i] = default;
            else if (snowDefs != null && i < snowDefs.Length) snowDefs[i] = null;
        }
    }
}
