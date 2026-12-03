using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using EndlessHorizon.Api;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace EndlessHorizon
{
    internal sealed class ScatteredStonesRubble
    {
        internal sealed class Square
        {
            internal readonly CellRect Rect;
            internal readonly List<LayerSubMesh> Meshes;
            private readonly ShrinkSpans shrink;

            internal Square(CellRect rect, List<LayerSubMesh> meshes, ShrinkSpans shrink = null)
            {
                Rect = rect;
                Meshes = meshes;
                this.shrink = shrink;
            }

            internal void Draw()
            {
                shrink?.Apply(DrawShift.Shrink);
                for (int i = 0; i < Meshes.Count; i++)
                {
                    LayerSubMesh sm = Meshes[i];
                    if (sm.finalized && !sm.disabled) Graphics.DrawMesh(sm.mesh, DrawShift.Matrix, sm.material, sm.renderLayer);
                }
            }

            internal void Destroy()
            {
                foreach (LayerSubMesh sm in Meshes)
                    if (sm.mesh != null) UnityEngine.Object.Destroy(sm.mesh);
                Meshes.Clear();
            }
        }

        internal readonly List<Square> Squares;
        internal readonly int Planes;

        internal ScatteredStonesRubble(List<Square> squares, int planes)
        {
            Squares = squares;
            Planes = planes;
        }

        internal void Destroy()
        {
            foreach (Square square in Squares) square.Destroy();
            Squares.Clear();
        }
    }

    internal static class Compat_ScatteredStones
    {
        private const string Owner = "scatteredstones", Step = Owner + ".rubble";

        private const string Stage = "beforeLighting";

        private static readonly FieldInfo LayerMap = AccessTools.Field(typeof(MapDrawLayer), "map");
        private static readonly StepResult<ScatteredStonesRubble> rubbles = new StepResult<ScatteredStonesRubble>(r => r.Destroy());
        private static Type rocksType;
        private static ThingDef rubbleDef;
        private static bool on, looked;

        internal static string Detail { get; private set; } = "";

        internal static bool On => on;

        public static string Enable()
        {
            on = false;
            try
            {
                rocksType = AccessTools.TypeByName(ScatteredStonesRules.RocksType);
                string problem = ScatteredStonesRules.ShapeProblem(rocksType, AccessTools.TypeByName(ScatteredStonesRules.UtilityType),
                    AccessTools.TypeByName(ScatteredStonesRules.ComponentType));
                if (problem == null && (!HorizonExtensions.RegisterBuildStep(Owner, Step, BuildSteps, new[] { "surface.rock", "surface.fogged" })
                    || !HorizonExtensions.RegisterDraw(Owner, Stage, Draw)))
                    problem = "registration refused";
                if (problem != null)
                {
                    Detail = "off: " + problem;
                    return problem;
                }
                HorizonInfo.Observe(Owner, Changed);
            }
            catch (Exception ex)
            {
                Log.Error(IntegrationLog.Prefix + "Scattered Stones outside the map could not be set up and stays off. " + ex);
                Detail = "off: setup failed";
                return "setup failed: " + ex.GetType().Name;
            }
            on = true;
            Detail = "on: cliff rubble outside, by Scattered Stones' own rule";
            return null;
        }

        private static ThingDef Rubble()
        {
            if (looked) return rubbleDef;
            looked = true;
            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(ScatteredStonesRules.RubbleDefName);
            string problem = def == null ? "not found"
                : def.graphicData == null || def.filth == null ? "no filth with a picture"
                : rocksType == null || !rocksType.IsAssignableFrom(def.thingClass) ? "not of the class ScatteredStones.Rocks"
                : null;
            if (problem != null)
            {
                Detail = "off: " + ScatteredStonesRules.RubbleDefName + " " + problem;
                HorizonInfo.Report(Owner, "rubble", Detail);
                Log.Error(IntegrationLog.Prefix + "Scattered Stones' rubble " + ScatteredStonesRules.RubbleDefName + ": " + problem
                    + ". The cliffs outside the map stay without rubble.");
                return null;
            }
            return rubbleDef = def;
        }

        private sealed class ApiReader : ScatteredStonesReader
        {
            private readonly Map map;
            private readonly CellRect bounds;
            private readonly bool fogShown;

            internal ApiReader(Map map)
            {
                this.map = map;
                bounds = HorizonSpace.Bounds(map);
                fogShown = HorizonInfo.FogShown(map);
            }

            internal override CellRect Bounds => bounds;

            internal override bool FogShown => fogShown;

            private CellRect RowOf(int z) => new CellRect(bounds.minX, z, bounds.Width, 1);

            internal override void Row(int z, float[] rock, float[] outside, TerrainDef[] top)
            {
                CellRect row = RowOf(z);
                if (!HorizonWorld.Copy(map, "surface.rock", row, rock) || !HorizonWorld.Copy(map, "space.outside", row, outside)
                    || !HorizonWorld.CopyTerrain(map, "terrain.top", row, top))
                    throw new InvalidOperationException("the outside could not be read");
            }

            internal override void Seen(int z, float[] fogged, float[] opacity)
            {
                CellRect row = RowOf(z);
                if (!HorizonWorld.Copy(map, "surface.fogged", row, fogged) || !HorizonWorld.Copy(map, "fog.opacity", row, opacity))
                    throw new InvalidOperationException("the outside's fog could not be read");
            }

            internal override ThingDef RockAt(IntVec3 c) => HorizonWorld.RockAt(map, c);

            internal override ThingDef PlantDefAt(IntVec3 c) => HorizonWorld.PlantAt(map, c)?.def;

            internal override bool IsPlayable(IntVec3 c) => HorizonSpace.IsPlayable(map, c);

            internal override ScatteredStonesRules.Side OnMap(IntVec3 c) => ScatteredStonesRules.OnMap(map, c);
        }

        private static IEnumerable<bool> BuildSteps(Map map)
        {
            ThingDef rubble = on ? Rubble() : null;
            if (rubble == null)
            {
                rubbles.Made(map, null);
                yield break;
            }
            var clock = new Stopwatch();
            var longest = new double[1];
            var spots = new List<ScatteredStonesRules.Spot>();
            foreach (bool step in Timed(clock, longest, ScatteredStonesRules.Scan(new ApiReader(map), spots))) yield return step;
            double scanMs = clock.Elapsed.TotalMilliseconds;
            var made = new List<ScatteredStonesRubble.Square>();
            var printing = new Printing { Rubble = rubble };
            bool handed = false;
            try
            {
                foreach (bool step in Timed(clock, longest, PrintSteps(map, spots, made, printing))) yield return step;
                handed = true;
                rubbles.Made(map, new ScatteredStonesRubble(made, spots.Count));
            }
            finally
            {
                if (printing.Layer != null) Free(printing.Layer.subMeshes);
                if (!handed)
                    foreach (ScatteredStonesRubble.Square square in made) square.Destroy();
            }
            string N(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
            HorizonInfo.Report(Owner, "rubble", $"{spots.Count} planes in {made.Count} squares (last ring built); "
                + $"scan {N(scanMs)} ms, meshes {N(clock.Elapsed.TotalMilliseconds - scanMs)} ms, longest step {N(longest[0])} ms");
        }

        private static IEnumerable<bool> Timed(Stopwatch clock, double[] longest, IEnumerable<bool> steps)
        {
            using IEnumerator<bool> e = steps.GetEnumerator();
            while (true)
            {
                double before = clock.Elapsed.TotalMilliseconds;
                clock.Start();
                bool more;
                try { more = e.MoveNext(); }
                finally { clock.Stop(); }
                longest[0] = Math.Max(longest[0], clock.Elapsed.TotalMilliseconds - before);
                if (!more) yield break;
                yield return e.Current;
            }
        }

        private sealed class Printing
        {
            internal ThingDef Rubble;
            internal SectionLayer Layer;
        }

        private static IEnumerable<bool> PrintSteps(Map map, List<ScatteredStonesRules.Spot> spots, List<ScatteredStonesRubble.Square> made, Printing printing)
        {
            ThingDef rubble = printing.Rubble;
            var bySquare = new Dictionary<(int, int), List<ScatteredStonesRules.Spot>>();
            var order = new List<(int, int)>();
            foreach (ScatteredStonesRules.Spot spot in spots)
            {
                var key = (ScatteredStonesRules.SquareOf(spot.X), ScatteredStonesRules.SquareOf(spot.Z));
                if (!bySquare.TryGetValue(key, out List<ScatteredStonesRules.Spot> list))
                {
                    bySquare[key] = list = new List<ScatteredStonesRules.Spot>();
                    order.Add(key);
                }
                list.Add(spot);
            }
            Graphic picture = rubble.graphicData.Graphic;
            int variants = picture is Graphic_Random random && random.SubGraphicsCount > 0 ? random.SubGraphicsCount : 1;
            var looks = new Dictionary<(ThingDef, int), ScatteredStonesRules.Look>();
            float altitude = rubble.Altitude;
            // On a stacked map the rubble is ground seen from the level in view, and shrinks with the rest of it.
            bool shrinks = Compat_AsAboveSoBelow.Banded(map);
            var counts = new List<int>();
            foreach ((int, int) key in order)
            {
                SectionLayer layer = printing.Layer = Scratch(map);
                CellRect covered = CellRect.Empty;
                ShrinkSpans shrink = shrinks ? new ShrinkSpans() : null;
                foreach (ScatteredStonesRules.Spot spot in bySquare[key])
                {
                    int variant = ScatteredStonesRules.Variant(spot.X, spot.Z, rubble.shortHash, variants);
                    if (!looks.TryGetValue((spot.Rock, variant), out ScatteredStonesRules.Look look))
                        looks[(spot.Rock, variant)] = look = LookOf(rubble, spot.Rock, variant);
                    if (shrink != null) ShrinkSpans.Before(layer.subMeshes, counts);
                    ScatteredStonesRules.Print(layer, spot, rubble.size, altitude, look);
                    Vector3 centre = ScatteredStonesRules.Center(spot, rubble.size, altitude, look);
                    shrink?.Record(layer.subMeshes, counts, centre.x, centre.z);
                    covered = ScatteredStonesRules.Union(covered, ScatteredStonesRules.Covered(centre, look.Size, look.Angle));
                }
                var meshes = new List<LayerSubMesh>();
                foreach (LayerSubMesh sm in layer.subMeshes)
                {
                    if (sm.verts.Count == 0 || sm.tris.Count == 0) continue;
                    sm.FinalizeMesh(MeshParts.All);
                    sm.mesh.bounds = covered.ToBounds();
                    meshes.Add(sm);
                }
                layer.subMeshes.RemoveAll(sm => meshes.Contains(sm));
                Free(layer.subMeshes);
                printing.Layer = null;
                shrink?.Keep(meshes);
                made.Add(new ScatteredStonesRubble.Square(covered, meshes, shrink == null || shrink.Empty ? null : shrink));
                yield return false;
            }
        }

        private static ScatteredStonesRules.Look LookOf(ThingDef rubble, ThingDef rock, int variant)
        {
            GraphicData data = rubble.graphicData;
            Graphic graphic = data.Graphic;
            Color color = ScatteredStonesRules.RockColor(rock);
            if (!data.ignoreThingDrawColor && !(color.IndistinguishableFrom(graphic.Color) && data.colorTwo.IndistinguishableFrom(graphic.ColorTwo)))
                graphic = graphic.GetColoredVersion(graphic.Shader, color, data.colorTwo);
            if (graphic is Graphic_Random random && random.SubGraphicsCount > 0) graphic = random.SubGraphicAtIndex(variant);
            Material material = graphic.MatAt(Rot4.North);
            Graphic.TryGetTextureAtlasReplacementInfo(material, rubble.category.ToAtlasGroup(), false, true, out Material atlas, out Vector2[] uvs, out Color32 tint);
            float angle = graphic.ShouldDrawRotated ? graphic.DrawRotatedExtraAngleOffset : 0f;
            return new ScatteredStonesRules.Look(atlas, uvs, tint, graphic.drawSize, graphic.DrawOffset(Rot4.North), angle);
        }

        private static SectionLayer Scratch(Map map)
        {
            var layer = (SectionLayer)RuntimeHelpers.GetUninitializedObject(typeof(SectionLayer_ThingsGeneral));
            LayerMap?.SetValue(layer, map);
            layer.subMeshes = new List<LayerSubMesh>();
            return layer;
        }

        private static void Free(List<LayerSubMesh> meshes)
        {
            foreach (LayerSubMesh sm in meshes)
                if (sm.mesh != null) UnityEngine.Object.Destroy(sm.mesh);
            meshes.Clear();
        }

        private static void Draw(Map map, CellRect view)
        {
            ScatteredStonesRubble rubble = rubbles.Current(map);
            if (rubble == null || HorizonExtensions.StateOf(Owner) != "active") return;
            CellRect seen = view.ExpandedBy(1);
            foreach (ScatteredStonesRubble.Square square in rubble.Squares)
                if (square.Rect.Overlaps(seen)) square.Draw();
        }

        private static void Changed(Map map, string id, CellRect area)
        {
            if (id == Step) rubbles.Shown(map);
            else if (id == "disposed") rubbles.Disposed(map);
        }

        internal static string Summary(Map map)
        {
            ScatteredStonesRubble rubble = map == null ? null : rubbles.Current(map);
            string head = $"on={on} rubbleDef={rubbleDef?.defName ?? "-"} state={HorizonExtensions.StateOf(Owner)}";
            if (rubble == null) return head + $" rubble=none detail=\"{Detail}\"";
            CellRect view = map == null ? CellRect.Empty : HorizonView.ViewOf(map);
            int inView = 0, meshes = 0;
            foreach (ScatteredStonesRubble.Square square in rubble.Squares)
            {
                meshes += square.Meshes.Count;
                if (square.Rect.Overlaps(view)) inView++;
            }
            return head + $" planes={rubble.Planes} squares={rubble.Squares.Count} meshes={meshes} squaresInView={inView}";
        }
    }
}
