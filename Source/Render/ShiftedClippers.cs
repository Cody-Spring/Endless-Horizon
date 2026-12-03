using System;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace EndlessHorizon
{
    internal static class ShiftedClippers
    {
        private const float ClipSize = 500f;
        private static readonly MaterialPropertyBlock vertBlock = new MaterialPropertyBlock();
        private static readonly MaterialPropertyBlock horBlock = new MaterialPropertyBlock();

        public static void Draw(Map map, HorizonDomain domain, Material overrideMat = null)
        {
            if (!map.DrawMapClippers || domain.Limited)
            {
                return;
            }
            DrawAround(map, new CellRect(0, 0, domain.W, domain.H), domain.R, overrideMat);
        }

        // Covers everything further than `offset` cells from `inner`.
        internal static void DrawAround(Map map, CellRect inner, int offset, Material overrideMat = null)
        {
            if (!map.DrawMapClippers)
            {
                return;
            }
            Material mat = overrideMat ?? map.MapEdgeMaterial;
            float x0 = inner.minX, z0 = inner.minZ, w = inner.Width, h = inner.Height;
            float alt = AltitudeLayer.WorldClipper.AltitudeFor();
            float half = ClipSize / 2f;

            var scale = new Vector3(ClipSize, 1f, h + 2f * offset);
            DrawPlane(mat, horBlock, scale, new Vector3(x0 - offset - half, 0f, z0 + h / 2f), alt);
            DrawPlane(mat, horBlock, scale, new Vector3(x0 + w + offset + half, 0f, z0 + h / 2f), alt);

            scale = new Vector3(w + 2f * offset + 2f * ClipSize, 1f, ClipSize);
            DrawPlane(mat, vertBlock, scale, new Vector3(x0 + w / 2f, 0f, z0 + h + offset + half), alt);
            DrawPlane(mat, vertBlock, scale, new Vector3(x0 + w / 2f, 0f, z0 - offset - half), alt);
        }

        private static void DrawPlane(Material mat, MaterialPropertyBlock block, Vector3 scale, Vector3 center, float alt)
        {
            block.SetVector(ShaderPropertyIDs.MainTextureScale, scale);
            block.SetVector(ShaderPropertyIDs.MainTextureOffset, center);
            Matrix4x4 matrix = default;
            matrix.SetTRS(center.WithYOffset(alt), Quaternion.identity, scale);
            Graphics.DrawMesh(MeshPool.plane10, matrix, mat, 0, null, 0, block);
        }
    }
}
