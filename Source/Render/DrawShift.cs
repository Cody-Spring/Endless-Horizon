using UnityEngine;

namespace EndlessHorizon
{
    // Where the ring is drawn relative to where it was built, and how large its small things are drawn. Zero and full
    // size everywhere except on stacked maps, where the ring is built around one level and drawn around whichever level
    // is in view, with its things as small as that mod draws ground seen from there (see Compat_AsAboveSoBelow).
    internal static class DrawShift
    {
        internal static Matrix4x4 Matrix = Matrix4x4.identity;
        internal static int Dz { get; private set; }
        internal static float Shrink { get; private set; } = 1f;

        internal static void Set(int dz, float shrink = 1f)
        {
            Shrink = shrink;
            if (Dz == dz) return;
            Dz = dz;
            Matrix = dz == 0 ? Matrix4x4.identity : Matrix4x4.Translate(new Vector3(0f, 0f, dz));
        }
    }
}
