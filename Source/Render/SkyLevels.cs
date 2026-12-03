using System;
using System.Collections.Generic;
using System.Diagnostics;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Noise;

namespace EndlessHorizon
{
    // One level above the surface of a stacked map (As above, So below II), as the ring would have it. That mod builds
    // each such level from the one below: cells under mountain rock with a thick natural roof, and the rock joined to
    // them, become solid; solid cells near the edge are ledges, inner ones rock walls, and some inner patches meadow
    // (plateau). The ring is classified the same way from its own mountains (or from the walls of the level below), so
    // its mountains rise level by level like the map's. Only the noise differs: the mod seeds its own at random.
    internal sealed class SkyCells
    {
        internal const byte Outside = 0, Ledge = 1, Wall = 2, Plateau = 3;
        private const int FogDepth = 3;

        internal readonly int Level;
        // The level below (null under the first): what shows through where this level is open.
        internal SkyCells Below { get; private set; }
        private readonly HorizonSurface surface;
        private readonly CellRect box;
        private readonly byte[] kind;
        // Low bits hold the visible kind, including ground inherited from lower levels.
        // The fog bit belongs to this level's own walls.
        private const byte KindMask = 3, FogBit = 4;
        private readonly byte[] visible;
        private readonly ThingDef[] rock;
        private readonly int seed;
        private static TerrainDef mountainTop;
        private static bool lookedUp;

        private SkyCells(HorizonSurface surface, CellRect box, int level, int seed)
        {
            this.surface = surface;
            this.box = box;
            Level = level;
            this.seed = seed;
            int n = box.Width * box.Height;
            kind = new byte[n];
            visible = new byte[n];
            rock = new ThingDef[n];
        }

        private int Index(int x, int z) =>
            x < box.minX || z < box.minZ || x > box.maxX || z > box.maxZ ? -1 : (z - box.minZ) * box.Width + x - box.minX;

        internal byte KindAt(int x, int z)
        {
            int i = Index(x, z);
            return i < 0 ? Outside : kind[i];
        }

        internal bool Covers(int x, int z) => KindAt(x, z) != Outside;

        internal bool IsWall(int x, int z) => KindAt(x, z) == Wall;

        internal bool Fogged(int x, int z)
        {
            int i = Index(x, z);
            return i >= 0 && (visible[i] & FogBit) != 0;
        }

        internal ThingDef RockAt(int x, int z)
        {
            int i = Index(x, z);
            return i < 0 ? null : rock[i];
        }

        // The level whose ground shows at a cell from this level: the highest one, this or below, that has ground
        // there. Null where every level is open and the surface shows.
        internal SkyCells Showing(int x, int z)
        {
            int i = Index(x, z);
            if (i < 0 || visible[i] == Outside) return null;
            for (SkyCells s = this; s != null; s = s.Below)
                if (s.kind[i] != Outside) return s;
            return null;
        }

        // A rock wall shows at the cell from this level (walls of one level only show through open cells above it).
        internal bool WallShown(int x, int z)
        {
            int i = Index(x, z);
            return i >= 0 && (visible[i] & KindMask) == Wall;
        }

        // Ground of some level shows at the cell (not the open drop to the surface): what a mountain-top cap joins to,
        // so a cap only shows its rock edge where the mountain falls away, not where it meets meadow.
        internal bool GroundShown(int x, int z)
        {
            int i = Index(x, z);
            return i >= 0 && visible[i] != Outside;
        }

        // Cap tiles darken toward a drop to their south, where the mod draws the cliff face.
        private static readonly Color32 FaceNear = new Color32(170, 170, 170, 255), FaceFar = new Color32(215, 215, 215, 255);
        private static readonly Color32 Lit = new Color32(255, 255, 255, 255);

        internal Color32 CapShade(int x, int z) => !GroundShown(x, z - 1) ? FaceNear : !GroundShown(x, z - 2) ? FaceFar : Lit;

        internal bool AnyIn(CellRect rect)
        {
            int left = Math.Max(rect.minX, box.minX), right = Math.Min(rect.maxX, box.maxX);
            if (left > right) return false;
            for (int z = Math.Max(rect.minZ, box.minZ); z <= Math.Min(rect.maxZ, box.maxZ); z++)
            {
                int start = (z - box.minZ) * box.Width + left - box.minX;
                if (visible.AsSpan(start, right - left + 1).IndexOfAnyExcept((byte)Outside) >= 0) return true;
            }
            return false;
        }

        // The ground of a covered cell: the rock's own floor under walls, the mod's mountain-top ground on ledges, and
        // meadow from the biome's soils on plateaus.
        internal TerrainDef TerrainAt(int x, int z)
        {
            int i = Index(x, z);
            if (i < 0 || kind[i] == Outside) return null;
            ThingDef stone = rock[i];
            TerrainDef floor = stone?.building?.naturalTerrain ?? TerrainDefOf.Soil;
            switch (kind[i])
            {
                case Wall:
                    return floor;
                case Ledge:
                    if (!lookedUp)
                    {
                        lookedUp = true;
                        mountainTop = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_MountainTop");
                    }
                    return mountainTop ?? floor;
                default:
                    float n = Hash01(x, z, 0x51);
                    List<TerrainThreshold> soils = surface.Map.Biome?.terrainsByFertility;
                    TerrainDef meadow = soils == null ? null : TerrainThreshold.TerrainAtValue(soils, Mathf.Lerp(0.6f, 1f, n));
                    return meadow != null && !meadow.IsWater ? meadow : TerrainDefOf.Soil;
            }
        }

        // A ring cell nearby whose plant a plateau cell borrows, so plateaus grow what the land around them grows.
        internal bool TryPlantSource(int x, int z, out IntVec3 source)
        {
            HorizonDomain domain = surface.Domain;
            for (int a = 0; a < 3; a++)
            {
                int h = Gen.HashCombineInt(Gen.HashCombineInt(Gen.HashCombineInt(x, z), seed), a) & int.MaxValue;
                var s = new IntVec3(x + h % 25 - 12, 0, z + h / 25 % 25 - 12);
                if (!domain.Drawn(s) || Covers(s.x, s.z) || surface.OutsideRock(s.x, s.z)) continue;
                if (surface.PlantAt(s) == null) continue;
                source = s;
                return true;
            }
            source = IntVec3.Invalid;
            return false;
        }

        private float Hash01(int x, int z, int salt) =>
            (Gen.HashCombineInt(Gen.HashCombineInt(Gen.HashCombineInt(x, z), seed), salt) & 0xFFFF) / 65535f;

        // `inMap`: the kind of a map cell on this level, read from the map, so edges and fog run on across the map's
        // edge (null when the level cannot be read). `levelRock`: the rock this level's walls are made of near a cell,
        // read from the map's level (the mod picks it per level with noise that cannot be rebuilt); null keeps the rock
        // of the mountain below. A cell's `rock` stays the rock of the mass under it, which is what caps are cut from.
        internal static SkyCells Build(HorizonSurface surface, CellRect box, SkyCells below, int level, Compat_AsAboveSoBelow.Peaks peaks, int seed,
            Func<int, int, byte> inMap, Func<int, int, ThingDef> levelRock = null)
        {
            var cells = new SkyCells(surface, box, level, seed) { Below = below };
            HorizonDomain domain = surface.Domain;
            int w = box.Width, h = box.Height, n = w * h;
            var valid = new bool[n];
            var reach = new bool[n];
            var candidate = below == null ? new bool[n] : null;
            var solid = new bool[n];
            var queue = new Queue<int>();
            if (inMap != null)
            {
                for (int i = 0; i < n; i++)
                {
                    int x = box.minX + i % w, z = box.minZ + i / w;
                    if (!domain.Inside(x, z)) continue;
                    reach[i] = true;
                    cells.kind[i] = inMap(x, z);
                    solid[i] = cells.kind[i] != Outside;
                }
            }
            ThingDef fallbackRock = null;
            foreach (ThingDef d in Find.World.NaturalRockTypesIn(surface.Map.Tile))
            {
                fallbackRock = d;
                break;
            }
            fallbackRock ??= ThingDefOf.Granite;
            for (int i = 0; i < n; i++)
            {
                int x = box.minX + i % w, z = box.minZ + i / w;
                if (!domain.Drawn(x, z)) continue;
                valid[i] = reach[i] = true;
                bool seedCell;
                if (below == null)
                {
                    var c = new IntVec3(x, 0, z);
                    RoofDef roof = surface.Roof(c);
                    seedCell = roof != null && roof.isThickRoof && roof.isNatural;
                    candidate[i] = seedCell || surface.OutsideRock(x, z);
                    if (candidate[i]) cells.rock[i] = surface.PrintedRock(x, z) ?? surface.Rock(c) ?? fallbackRock;
                }
                else
                {
                    seedCell = below.kind[i] == Wall;
                    if (seedCell) cells.rock[i] = below.rock[i] ?? fallbackRock;
                }
                if (seedCell)
                {
                    solid[i] = true;
                    if (below == null) queue.Enqueue(i);
                }
            }
            // Solid: the seeds and every candidate joined to them.
            while (queue.Count > 0)
            {
                int i = queue.Dequeue();
                int x = i % w, z = i / w;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, nz = z + dz;
                        if ((dx | dz) == 0 || nx < 0 || nz < 0 || nx >= w || nz >= h) continue;
                        int j = nz * w + nx;
                        if (!valid[j] || !candidate[j] || solid[j]) continue;
                        solid[j] = true;
                        queue.Enqueue(j);
                    }
            }
            var distance = new byte[n];
            Distance(distance, queue, reach, i => !solid[i], w, h, peaks.Natural ? peaks.TerraceMax : 1);
            var meadow = new Perlin(peaks.Scale, 2.0, 0.5, 5, Gen.HashCombineInt(seed, 0x4D45), QualityMode.Medium);
            var terrace = new Perlin(0.035, 2.0, 0.5, 4, Gen.HashCombineInt(seed, 0x5445), QualityMode.Medium);
            for (int i = 0; i < n; i++)
            {
                if (!valid[i] || !solid[i]) continue;
                var c = new IntVec3(box.minX + i % w, 0, box.minZ + i / w);
                int d = distance[i];
                if (d <= 1) cells.kind[i] = Ledge;
                else if (!peaks.Natural) cells.kind[i] = Wall;
                else if (Noise01(meadow, c) > peaks.Cutoff) cells.kind[i] = Plateau;
                else cells.kind[i] = d > peaks.TerraceMax || d > TerraceWidth(terrace, c, peaks.TerraceMax) ? Wall : Ledge;
            }
            if (peaks.Natural) Despeckle(cells.kind, valid, reach, solid, w, h, 2);
            Distance(distance, queue, reach, i => cells.kind[i] != Wall, w, h, FogDepth - 1);
            for (int i = 0; i < n; i++)
            {
                byte own = cells.kind[i];
                cells.visible[i] = own == Outside && below != null ? (byte)(below.visible[i] & KindMask) : own;
                if (own != Wall || !valid[i]) continue;
                if (distance[i] >= FogDepth) cells.visible[i] |= FogBit;
                if (levelRock != null)
                    cells.rock[i] = levelRock(box.minX + i % w, box.minZ + i / w) ?? cells.rock[i];
            }
            return cells;
        }

        // Only distances up to the largest rendering threshold matter. Start at the inner edge
        // so the open space surrounding a mountain never enters the queue.
        private static void Distance(byte[] dist, Queue<int> queue, bool[] valid, Predicate<int> from, int w, int h, int limit)
        {
            for (int i = 0; i < dist.Length; i++)
                dist[i] = valid[i] && from(i) ? (byte)0 : byte.MaxValue;
            for (int i = 0; i < dist.Length; i++)
            {
                if (!valid[i] || dist[i] == 0) continue;
                int x = i % w, z = i / w;
                bool edge = false;
                for (int nz = Math.Max(0, z - 1); !edge && nz <= Math.Min(h - 1, z + 1); nz++)
                    for (int nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1); nx++)
                        if (dist[nz * w + nx] == 0) { edge = true; break; }
                if (!edge) continue;
                dist[i] = 1;
                if (limit > 1) queue.Enqueue(i);
            }
            while (queue.Count > 0)
            {
                int i = queue.Dequeue(), x = i % w, z = i / w;
                byte next = (byte)(dist[i] + 1);
                for (int nz = Math.Max(0, z - 1); nz <= Math.Min(h - 1, z + 1); nz++)
                    for (int nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1); nx++)
                    {
                        int j = nz * w + nx;
                        if (!valid[j] || dist[j] != byte.MaxValue) continue;
                        dist[j] = next;
                        if (next < limit) queue.Enqueue(j);
                    }
            }
        }

        private static float Noise01(Perlin noise, IntVec3 c) => (float)(noise.GetValue(c.x, 0.0, c.z) + 1.0) * 0.5f;

        private static int TerraceWidth(Perlin noise, IntVec3 c, int max)
        {
            float v = Noise01(noise, c);
            if (v < 0.5f || max <= 1) return 1;
            return Mathf.Clamp(1 + Mathf.FloorToInt(Mathf.Pow(Mathf.InverseLerp(0.5f, 1f, v), 1.6f) * max), 1, max);
        }

        // Lone walls in open ground become ledge, and ledge mostly hemmed in by walls becomes wall. Only ring cells
        // (`valid`) change; map cells (`reach` only) count as neighbours.
        private static void Despeckle(byte[] kind, bool[] valid, bool[] reach, bool[] solid, int w, int h, int passes)
        {
            var next = (byte[])kind.Clone();
            for (int pass = 0; pass < passes; pass++)
            {
                for (int z = 0; z < h; z++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = z * w + x;
                        if (!valid[i] || !solid[i]) continue;
                        next[i] = kind[i];
                        int walls = 0, others = 0, around = 0;
                        for (int dz = -1; dz <= 1; dz++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = x + dx, nz = z + dz;
                                if ((dx | dz) == 0 || nx < 0 || nz < 0 || nx >= w || nz >= h) continue;
                                int j = nz * w + nx;
                                if (!reach[j] || !solid[j]) continue;
                                around++;
                                if (kind[j] == Wall) walls++;
                                else others++;
                            }
                        if (around < 8) continue;
                        if (kind[i] == Wall) { if (others >= 7) next[i] = Ledge; }
                        else if (walls >= 6) next[i] = Wall;
                    }
                (kind, next) = (next, kind);
            }
            if ((passes & 1) != 0)
            {
                Array.Copy(kind, next, kind.Length);
            }
        }
    }

    // A ring chunk as seen from one level above the surface: drawn instead of the surface chunk while that level is in view.
    internal sealed class SkyChunk : IDisposable
    {
        internal readonly CellRect Rect;
        internal readonly HorizonChunk Terrain;
        internal readonly HorizonThingsChunk Things;
        internal readonly Mesh Light;

        internal SkyChunk(CellRect rect, HorizonChunk terrain, HorizonThingsChunk things, Mesh light)
        {
            Rect = rect;
            Terrain = terrain;
            Things = things;
            Light = light;
        }

        public void Dispose()
        {
            Terrain?.Dispose();
            Things?.Dispose();
            if (Light != null) UnityEngine.Object.Destroy(Light);
        }
    }

    // The levels above the surface for one ring: classified the first time each is viewed, and their chunks made a few
    // at a time (those in view first). A chunk not made yet is drawn from the surface until it is.
    internal sealed class SkyLevels : IDisposable
    {
        internal sealed class LevelView
        {
            internal readonly SkyCells Cells;
            internal readonly Dictionary<(int, int), SkyChunk> Built = new Dictionary<(int, int), SkyChunk>();
            internal List<int> Needed;

            internal LevelView(SkyCells cells) => Cells = cells;

            internal SkyChunk At(CellRect rect) => Built.TryGetValue((rect.minX, rect.minZ), out SkyChunk chunk) ? chunk : null;

            // A strip of ground touching a chunk drawn for this level.
            internal bool Overlaps(CellRect strip)
            {
                int size = Section.Size;
                for (int z = FloorTo(strip.minZ, size); z <= strip.maxZ; z += size)
                    for (int x = FloorTo(strip.minX, size); x <= strip.maxX; x += size)
                        if (Built.ContainsKey((x, z))) return true;
                return false;
            }
        }

        private readonly HorizonSurface surface;
        private readonly RockRender rocks;
        private readonly FogTint tint;
        private readonly CellRect box;
        private readonly int seed;
        private readonly List<LevelView> levels = new List<LevelView>();
        private bool failed;

        internal SkyLevels(HorizonSurface surface, RockRender rocks, FogTint tint, CellRect box)
        {
            this.surface = surface;
            this.rocks = rocks;
            this.tint = tint;
            this.box = box;
            seed = Gen.HashCombineInt(surface.Map.ConstantRandSeed, 0x534B59);
        }

        private static int FloorTo(int v, int size) => v >= 0 ? v / size * size : -((-v + size - 1) / size) * size;

        // The level `level` (1 is the first above the surface), with chunks made within `budgetMs` this frame.
        internal LevelView View(int level, List<CellRect> rects, List<HorizonChunk> terrain, CellRect view, double budgetMs)
        {
            if (failed || level <= 0) return null;
            try
            {
                if (levels.Count < level)
                {
                    SkyCells below = levels.Count == 0 ? null : levels[levels.Count - 1].Cells;
                    var clock = Stopwatch.StartNew();
                    int next = levels.Count + 1;
                    Func<int, int, byte> inMap = Compat_AsAboveSoBelow.LevelReader(surface.Map, next);
                    SkyCells cells = SkyCells.Build(surface, box, below, next, Compat_AsAboveSoBelow.PeakSettings(), Gen.HashCombineInt(seed, next), inMap,
                        Compat_AsAboveSoBelow.RockReader(surface.Map, next));
                    HorizonPerf.Record("sky level classify", clock.Elapsed.TotalMilliseconds);
                    levels.Add(new LevelView(cells));
                    if (levels.Count < level) return null;
                    budgetMs -= clock.Elapsed.TotalMilliseconds;
                }
                LevelView lv = levels[level - 1];
                if (lv.Needed == null)
                {
                    lv.Needed = new List<int>();
                    for (int i = 0; i < rects.Count; i++)
                        if (lv.Cells.AnyIn(rects[i].ExpandedBy(1))) lv.Needed.Add(i);
                }
                if (lv.Built.Count < lv.Needed.Count && budgetMs > 0)
                    Make(lv, rects, terrain, view, budgetMs);
                return lv;
            }
            catch (Exception ex)
            {
                failed = true;
                Log.Error(HorizonLog.Prefix + "Building the ring for a level above the surface failed; those levels show the surface's ring. " + ex);
                return null;
            }
        }

        private void Make(LevelView lv, List<CellRect> rects, List<HorizonChunk> terrain, CellRect view, double budgetMs)
        {
            var clock = Stopwatch.StartNew();
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (int i in lv.Needed)
                {
                    if (i >= rects.Count || i >= terrain.Count) continue;
                    CellRect rect = rects[i];
                    if (lv.Built.ContainsKey((rect.minX, rect.minZ)) || pass == 0 && !rect.Overlaps(view)) continue;
                    if (clock.Elapsed.TotalMilliseconds > budgetMs) return;
                    MakeOne(lv, i, rects, terrain);
                }
            }
        }

        private void MakeOne(LevelView lv, int i, List<CellRect> rects, List<HorizonChunk> terrain)
        {
            CellRect rect = rects[i];
            HorizonChunk ground = terrain[i].ForLevel(lv.Cells);
            ground.Regenerate();
            int printed = 0, fogCells = 0;
            HorizonThingsChunk things = HorizonThings.Build(surface, rect, rocks, tint, ref printed, ref fogCells, lv.Cells);
            Mesh light = RingLighting.BuildChunk(surface, rect, lv.Cells);
            lv.Built[(rect.minX, rect.minZ)] = new SkyChunk(rect, ground, things, light);
        }

        // Makes every level above the surface ahead of time, one level's classification or one chunk per step, so the
        // ring is ready before anyone looks up: as part of the ring's own build (with the game loading, or a little each
        // frame for a rebuild). Viewing a level still makes whatever this has not reached.
        internal IEnumerable<bool> PrepareSteps(int levelCount, List<CellRect> rects, List<HorizonChunk> terrain)
        {
            for (int level = 1; level <= levelCount && !failed; level++)
            {
                LevelView lv;
                try
                {
                    lv = View(level, rects, terrain, CellRect.Empty, 0.0);
                }
                catch (Exception ex)
                {
                    failed = true;
                    Log.Error(HorizonLog.Prefix + "Preparing the ring for a level above the surface failed; it is made when that level is viewed. " + ex);
                    yield break;
                }
                yield return false;
                if (lv?.Needed == null) yield break;
                foreach (int i in lv.Needed)
                {
                    if (failed || i >= rects.Count || i >= terrain.Count) continue;
                    CellRect rect = rects[i];
                    if (lv.Built.ContainsKey((rect.minX, rect.minZ))) continue;
                    try
                    {
                        MakeOne(lv, i, rects, terrain);
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        Log.Error(HorizonLog.Prefix + "Preparing the ring for a level above the surface failed; those levels show the surface's ring. " + ex);
                        yield break;
                    }
                    yield return false;
                }
            }
        }

        // A surface chunk was rebuilt; its levels' chunks are made again from it when next needed.
        internal void Forget(CellRect rect)
        {
            foreach (LevelView lv in levels)
            {
                if (!lv.Built.TryGetValue((rect.minX, rect.minZ), out SkyChunk chunk)) continue;
                lv.Built.Remove((rect.minX, rect.minZ));
                chunk.Dispose();
            }
        }

        public void Dispose()
        {
            foreach (LevelView lv in levels)
            {
                foreach (SkyChunk chunk in lv.Built.Values) chunk.Dispose();
                lv.Built.Clear();
            }
            levels.Clear();
        }
    }
}
