using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace EndlessHorizon
{
    // Which vertices of baked meshes belong to which small thing, so the things can be drawn smaller without a rebuild.
    // On a stacked map (As above, So below II) the ring is ground seen from the level in view, and that mod draws ground
    // things seen from above smaller the further down they are; the ring's things follow (DrawShift.Shrink). Each thing
    // shrinks in x and z around its own centre. The meshes' own vertex lists keep the full-size positions.
    internal sealed class ShrinkSpans
    {
        private readonly struct Span
        {
            internal readonly int Start, End;
            internal readonly float X, Z;

            internal Span(int start, int end, float x, float z)
            {
                Start = start;
                End = end;
                X = x;
                Z = z;
            }
        }

        private readonly Dictionary<LayerSubMesh, List<Span>> spans = new Dictionary<LayerSubMesh, List<Span>>();
        private float applied = 1f;
        private static readonly List<Vector3> buffer = new List<Vector3>();

        // As above, So below II's rule (ABDepthView.CanShrink): items, plants and filth, unless their graphic links.
        internal static bool Shrinks(Thing t)
        {
            ThingDef def = t?.def;
            if (def == null) return false;
            if (def.category != ThingCategory.Item && def.category != ThingCategory.Plant && def.category != ThingCategory.Filth) return false;
            return def.graphicData == null || def.graphicData.linkType == LinkDrawerType.None;
        }

        // Counts of every mesh's vertices, taken before printing one thing.
        internal static void Before(List<LayerSubMesh> meshes, List<int> counts)
        {
            counts.Clear();
            for (int m = 0; m < meshes.Count; m++) counts.Add(meshes[m].verts.Count);
        }

        // The vertices printed since `counts` were taken belong to one thing centred at (x, z).
        internal void Record(List<LayerSubMesh> meshes, List<int> counts, float x, float z)
        {
            for (int m = 0; m < meshes.Count; m++)
            {
                LayerSubMesh sm = meshes[m];
                int start = m < counts.Count ? counts[m] : 0, end = sm.verts.Count;
                if (end <= start) continue;
                if (!spans.TryGetValue(sm, out List<Span> list)) spans[sm] = list = new List<Span>();
                list.Add(new Span(start, end, x, z));
            }
        }

        // Forgets meshes that were dropped after printing.
        internal void Keep(List<LayerSubMesh> kept)
        {
            var gone = new List<LayerSubMesh>();
            foreach (LayerSubMesh sm in spans.Keys)
                if (!kept.Contains(sm)) gone.Add(sm);
            foreach (LayerSubMesh sm in gone) spans.Remove(sm);
        }

        internal bool Empty => spans.Count == 0;

        // Redraws the meshes at `scale` if they are not at it already; 1 is full size.
        internal void Apply(float scale)
        {
            if (scale >= 0.999f) scale = 1f;
            if (Math.Abs(scale - applied) < 0.0005f) return;
            foreach (KeyValuePair<LayerSubMesh, List<Span>> kv in spans)
            {
                LayerSubMesh sm = kv.Key;
                if (sm.mesh == null) continue;
                if (scale < 1f)
                {
                    buffer.Clear();
                    buffer.AddRange(sm.verts);
                    foreach (Span s in kv.Value)
                    {
                        int end = Math.Min(s.End, buffer.Count);
                        for (int v = s.Start; v < end; v++)
                        {
                            Vector3 p = buffer[v];
                            buffer[v] = new Vector3(s.X + (p.x - s.X) * scale, p.y, s.Z + (p.z - s.Z) * scale);
                        }
                    }
                }
                Bounds bounds = sm.mesh.bounds;
                sm.mesh.SetVertices(scale < 1f ? buffer : sm.verts);
                sm.mesh.bounds = bounds;
            }
            buffer.Clear();
            applied = scale;
        }
    }
}
