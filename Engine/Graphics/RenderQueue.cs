using System.Runtime.InteropServices;

namespace Engine.Graphics;


/// Collects RenderInfo for a frame, culls, sorts and exposes the sorted visible list.
/// Sorting works on int indices + ulong keys, never on the RenderInfo structs themselves.
public sealed class RenderQueue {

    private readonly List<RenderData> renderInfos = new List<RenderData>();
    private int[] indices = [];
    private ulong[] keys = [];
    /// <summary>True after a depth-only Build: runs are grouped by mesh, ignoring material.</summary>
    private bool depthGrouping;

    /// Number of visible items after Build
    public int Count { get; private set; }

    /// i is the position in the sorted visible list, not in the raw list
    public ref readonly RenderData this[int i] => ref CollectionsMarshal.AsSpan(renderInfos)[indices[i]];

    /// Raw unsorted, unculled items — for debug passes like wireframe
    public IReadOnlyList<RenderData> Items => renderInfos;

    public void Add (RenderData info) {
        renderInfos.Add(info);
    }

    public void Clear () {
        renderInfos.Clear();
        Count = 0;
    }

    /// <summary>Cull + build keys + sort. <paramref name="limit"/> caps the raw items considered.</summary>
    /// <param name="depthOnly">
    /// Depth passes use one fixed material, so grouping by mesh alone batches more instances
    /// than the material-based key does.
    /// </param>
    public void Build (in Frustum frustum, Vector3 camPos, float minSize = 0f, int limit = int.MaxValue, bool depthOnly = false) {
        int total = Math.Min(renderInfos.Count, limit);
        if (indices.Length < total) {
            indices = new int[total];
            keys = new ulong[total];
        }

        depthGrouping = depthOnly;
        Span<RenderData> items = CollectionsMarshal.AsSpan(renderInfos);
        Count = 0;
        for (int i = 0; i < total; i++) {
            ref readonly RenderData info = ref items[i];
            if (info.mesh is null || info.material is null) continue;

            if (info.material.Pass != RenderPass.UI) {
                AABB worldAABB = info.mesh.LocalAABB.Transformed(info.model);
                if (!frustum.Intersects(worldAABB)) continue;
                if (0f < minSize) {
                    Vector3 s = worldAABB.Max - worldAABB.Min;
                    if (MathF.Max(s.X, MathF.Max(s.Y, s.Z)) < minSize) continue;
                }
            } /// UI is screen-space, so the world-space frustum test doesn't apply

            indices[Count] = i;
            keys[Count] = depthOnly ? MakeDepthSortKey(info) : MakeSortKey(info, camPos);
            Count++;
        }

        /// Sorts the keys and moves the indices along with them
        bool sorted = true;
        for (int i = 1; i < Count; i++) {
            if (keys[i] < keys[i - 1]) { sorted = false; break; }
        }
        if (!sorted) Array.Sort(keys, indices, 0, Count);
    }

    /// End (exclusive) of the run sharing mesh, material and index range that starts at start
    public int RunEnd (int start) {
        ref readonly RenderData first = ref this[start];
        int end = start + 1;
        while (end < Count) {
            ref readonly RenderData next = ref this[end];
            if (!ReferenceEquals(next.mesh, first.mesh) || next.indexOffset != first.indexOffset
                || next.indexCount != first.indexCount || next.primitiveType != first.primitiveType) break;

            /// Shading is a per-draw uniform, so an instanced run can only batch draws that
            /// agree on it.
            if (next.shading != first.shading || next.shadingAngle != first.shadingAngle) break;
            if (depthGrouping) {
                /// Depth passes bind one shared depth material, so differing materials don't split
                /// a run — but a run must still never reach across the opaque/transparent boundary
                if (next.material.Pass != first.material.Pass) break;
            } else if (!ReferenceEquals(next.material, first.material)) break;
            end++;
        }
        return end;
    }

    /// <summary>Depth-only ordering: pass | mesh | index range. The material is irrelevant.</summary>
    static ulong MakeDepthSortKey (in RenderData info) {
        return ((ulong)info.material.Pass & 3UL) << 62
            | ((ulong)info.mesh.Id_Renderer & 0xFFFFFFUL) << 40
            | ((ulong)(uint)info.indexOffset & 0xFFFFFUL) << 20
            | ((ulong)(uint)info.indexCount & 0xFFFFFUL);
    }

    /// Opaque/UI: pass 2 bits | shader 22 bits | material 20 bits | mesh 20 bits
    /// Transparent: pass 2 bits | inverted distance 32 bits (back-to-front, required for correct blending)
    /// Relies on RenderPass order Opaque < Transparent < UI and on Id fields in Shader/Material/Mesh
    static ulong MakeSortKey (in RenderData info, Vector3 camPos) {
        ulong pass = (ulong)info.material.Pass & 3UL;

        if (info.material.Pass == RenderPass.Transparent) {
            float d = Vector3.DistanceSquared(camPos, info.model.Translation);
            uint inv = ~BitConverter.SingleToUInt32Bits(d); /// positive floats order as uints; invert for far-first
            return pass << 62 | (ulong)inv << 30;
        }

        return pass << 62
            | ((ulong)info.material.shader.Id_Renderer & 0x3FFFFFUL) << 40
            | ((ulong)info.material.Id_Renderer & 0xFFFFFUL) << 20
            | ((ulong)info.mesh.Id_Renderer & 0xFFFFFUL);
    }

}
