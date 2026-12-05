namespace Engine.Graphics;


public class MeshData {
    [Newtonsoft.Json.JsonConstructor]
    public MeshData () { }
    public MeshData (Vertex[] vertices, uint[] indices, Silk.NET.OpenGL.PrimitiveType primitiveType) {
        Vertices = vertices;
        Indices = indices;
        PrimitiveType = primitiveType;
    }
    public MeshData (MeshData data) {
        Vertices = new Vertex[data.Vertices.Length];
        Array.Copy(data.Vertices, Vertices, data.Vertices.Length);

        Indices = new uint[data.Indices.Length];
        Array.Copy(data.Indices, Indices, data.Indices.Length);
        
        SubMeshes = data.SubMeshes is not null
            ? (SubMeshRange[])data.SubMeshes.Clone()
            : null!;

        PrimitiveType = data.PrimitiveType;
    }

    /// Builds a grid mesh from a 2D heightmap array, where array[x, z] is the
    /// vertex height (Y). The mesh spans exactly `scale` units in both X and Z,
    /// centered on the origin. Normals are computed directly from the heightmap
    /// via central differences (not from triangle faces) to avoid diagonal
    /// faceting artifacts on the split quads.
    public static MeshData CreateFromArray (float[,] array, float scale = 1f) {
        int width = array.GetLength(0);
        int depth = array.GetLength(1);

        if (width < 2 || depth < 2)
            throw new ArgumentException("array must be at least 2x2");

        float spacingX = scale/(width - 1);
        float spacingZ = scale/(depth - 1);

        float halfWidth = scale*0.5f;
        float halfDepth = scale*0.5f;

        Vertex[] vertices = new Vertex[width*depth];

        for (int z = 0; z < depth; z++) {
            for (int x = 0; x < width; x++) {
                int i = z*width + x;

                float px = x*spacingX - halfWidth;
                float pz = z*spacingZ - halfDepth;
                float py = array[x, z];

                /// Central difference at borders falls back to one-sided difference
                int xL = Math.Max(x - 1, 0);
                int xR = Math.Min(x + 1, width - 1);
                int zD = Math.Max(z - 1, 0);
                int zU = Math.Min(z + 1, depth - 1);

                float dhx = array[xR, z] - array[xL, z];
                float dhz = array[x, zU] - array[x, zD];

                Vector3 normal = new Vector3(-dhx*spacingZ, 2f*spacingX*spacingZ, -dhz*spacingX);
                normal = Vector3.Normalize(normal);

                float u = (float)x/(width - 1);
                float v = (float)z/(depth - 1);

                vertices[i] = new Vertex {
                    Position = new Vector3(px, py, pz),
                    Normal = normal,
                    UV = new Vector2(u, v)
                };
            }
        }

        uint[] indices = new uint[(width - 1)*(depth - 1)*6];
        int idx = 0;

        for (int z = 0; z < depth - 1; z++) {
            for (int x = 0; x < width - 1; x++) {
                uint i0 = (uint)(z*width + x);
                uint i1 = (uint)(z*width + x + 1);
                uint i2 = (uint)((z + 1)*width + x);
                uint i3 = (uint)((z + 1)*width + x + 1);

                indices[idx++] = i0;
                indices[idx++] = i2;
                indices[idx++] = i1;

                indices[idx++] = i1;
                indices[idx++] = i2;
                indices[idx++] = i3;
            }
        }

        /// No RecalculateNormals() call here - normals are already derived from
        /// the heightmap gradient above, which is smoother than triangle averaging
        return new MeshData(vertices, indices, Silk.NET.OpenGL.PrimitiveType.Triangles);
    }

    public Vertex[] Vertices = null!;
    public uint[] Indices = null!;
    public SubMeshRange[] SubMeshes = null!;
    public Silk.NET.OpenGL.PrimitiveType PrimitiveType = Silk.NET.OpenGL.PrimitiveType.Triangles;


    /// Recomputes per-vertex normals from triangle faces (area-weighted via
    /// the unnormalized cross product, then normalized once accumulated).
    /// Use this after import when a source file has no normals.
    public void RecalculateNormals () {
        if (PrimitiveType != Silk.NET.OpenGL.PrimitiveType.Triangles) return;

        for (int i = 0; i < Vertices.Length; i++)
            Vertices[i].Normal = Vector3.Zero;

        for (int i = 0; i < Indices.Length; i += 3) {
            uint ia = Indices[i];
            uint ib = Indices[i + 1];
            uint ic = Indices[i + 2];

            Vector3 a = Vertices[ia].Position;
            Vector3 b = Vertices[ib].Position;
            Vector3 c = Vertices[ic].Position;

            Vector3 faceNormal = Vector3.Cross(b - a, c - a);
            Vertices[ia].Normal += faceNormal;
            Vertices[ib].Normal += faceNormal;
            Vertices[ic].Normal += faceNormal;
        }

        for (int i = 0; i < Vertices.Length; i++) {
            Vector3 n = Vertices[i].Normal;
            if (0 < n.LengthSquared())
                Vertices[i].Normal = Vector3.Normalize(n);
        }
    }

    /// <summary>
    /// Smooths flat-shaded imported normals within a crease angle, using the file's own
    /// normals as the reference. Assimp's GenerateSmoothNormals only fills missing normals,
    /// so a model exported with per-face normals (the Suzanne FBX) renders as separated
    /// faceted planes. Faces whose normal is within <paramref name="maxAngleDegrees"/> of the
    /// vertex normal average together; real hard edges (cube corners at 90 degrees) stay sharp.
    /// </summary>
    public void SmoothNormals (float maxAngleDegrees = 60f) {
        if (PrimitiveType != Silk.NET.OpenGL.PrimitiveType.Triangles) return;

        float cosLimit = MathF.Cos(maxAngleDegrees*MathF.PI/180f);
        Dictionary<Vector3, List<Vector3>> facesAt = new();
        void AddFace (Vector3 position, Vector3 faceNormal) {
            if (!facesAt.TryGetValue(position, out List<Vector3>? list))
                facesAt[position] = list = new List<Vector3>();
            list.Add(faceNormal);
        }

        for (int i = 0; i < Indices.Length; i += 3) {
            Vector3 a = Vertices[Indices[i]].Position;
            Vector3 b = Vertices[Indices[i + 1]].Position;
            Vector3 c = Vertices[Indices[i + 2]].Position;

            Vector3 faceNormal = Vector3.Cross(b - a, c - a);
            if (faceNormal.LengthSquared() <= 1e-12f) continue;
            faceNormal = Vector3.Normalize(faceNormal);

            AddFace(a, faceNormal);
            AddFace(b, faceNormal);
            AddFace(c, faceNormal);
        }

        for (int i = 0; i < Vertices.Length; i++) {
            Vector3 position = Vertices[i].Position;
            if (!facesAt.TryGetValue(position, out List<Vector3>? faces)) continue;

            Vector3 normal = Vertices[i].Normal;
            Vector3 sum = Vector3.Zero;
            if (normal.LengthSquared() > 0f) {
                Vector3 reference = Vector3.Normalize(normal);
                foreach (Vector3 face in faces)
                    if (cosLimit <= Vector3.Dot(face, reference)) sum += face;
            } else {
                foreach (Vector3 face in faces) sum += face;
            }

            if (0f < sum.LengthSquared()) Vertices[i].Normal = Vector3.Normalize(sum);
        }
    }

    public void RecalculateOutlineNormals () {
        // Accumulate unnormalized face normals (area-weighted) per unique position
        // and normalize once at the end. This avoids using individually normalized
        // face normals which can cause visible seams when faces are offset for
        // outline rendering.
        Dictionary<Vector3, Vector3> sums = new();

        for (int i = 0; i < Indices.Length; i += 3) {
            Vector3 a = Vertices[Indices[i]].Position;
            Vector3 b = Vertices[Indices[i + 1]].Position;
            Vector3 c = Vertices[Indices[i + 2]].Position;

            // Use the unnormalized cross product so larger faces contribute more
            // to the vertex normal (area-weighted). This yields smoother, more
            // stable normals for the outline offset.
            Vector3 faceNormal = Vector3.Cross(b - a, c - a);

            if (sums.TryGetValue(a, out var sa)) sums[a] = sa + faceNormal; else sums[a] = faceNormal;
            if (sums.TryGetValue(b, out var sb)) sums[b] = sb + faceNormal; else sums[b] = faceNormal;
            if (sums.TryGetValue(c, out var sc)) sums[c] = sc + faceNormal; else sums[c] = faceNormal;
        }

        for (int i = 0; i < Vertices.Length; i++) {
            Vector3 pos = Vertices[i].Position;

            if (sums.TryGetValue(pos, out Vector3 normal) && normal.LengthSquared() > 0f)
                Vertices[i].Normal = Vector3.Normalize(normal);
        }
    }

    /// Vertex clustering: snaps positions onto a grid of `cellSize` and merges every
    /// vertex that lands in the same cell into one averaged vertex. Triangles that
    /// collapse to zero area (two or more corners landing in the same cell) are dropped.
    /// Cheap and robust, but rough at large cell sizes — fine for a distant LOD, not for
    /// close-up detail. SubMeshes are not preserved; the result draws as one piece.
    /// Call this at load/import time, not per frame — it allocates and isn't free.
    public MeshData Simplify (float cellSize) {
        if (cellSize <= 0f) return new MeshData(this);

        Dictionary<(long, long, long), int> clusterOf = new Dictionary<(long, long, long), int>();
        List<Vector3> posSum = new List<Vector3>();
        List<Vector2> uvSum = new List<Vector2>();
        List<int> counts = new List<int>();
        int[] remap = new int[Vertices.Length];

        long Cell (float v) => (long)MathF.Floor(v/cellSize);

        for (int i = 0; i < Vertices.Length; i++) {
            Vector3 p = Vertices[i].Position;
            (long, long, long) key = (Cell(p.X), Cell(p.Y), Cell(p.Z));

            if (!clusterOf.TryGetValue(key, out int idx)) {
                idx = posSum.Count;
                clusterOf[key] = idx;
                posSum.Add(Vector3.Zero);
                uvSum.Add(Vector2.Zero);
                counts.Add(0);
            }

            posSum[idx] += p;
            uvSum[idx] += Vertices[i].UV;
            counts[idx]++;
            remap[i] = idx;
        }

        Vertex[] newVerts = new Vertex[posSum.Count];
        for (int i = 0; i < newVerts.Length; i++) {
            int n = counts[i];
            newVerts[i] = new Vertex {
                Position = posSum[i]/n,
                UV = uvSum[i]/n,
                Normal = Vector3.UnitY, /// placeholder — caller should RecalculateNormals() after
            };
        }

        List<uint> newIndices = new List<uint>(Indices.Length);
        for (int i = 0; i < Indices.Length; i += 3) {
            int a = remap[Indices[i]];
            int b = remap[Indices[i + 1]];
            int c = remap[Indices[i + 2]];
            if (a == b || b == c || a == c) continue; /// collapsed to zero area — drop the triangle
            newIndices.Add((uint)a);
            newIndices.Add((uint)b);
            newIndices.Add((uint)c);
        }

        return new MeshData(newVerts, newIndices.ToArray(), PrimitiveType);
    }


    /// Builds this mesh in place from a 2D heightmap array, where array[x, z] is the
    /// vertex height (Y). Spans exactly `scale` units in X and Z, centered on origin.
    /// Normals are computed from the heightmap via central differences.
    public static MeshData FromHeightmap (float[,] array, float scale = 1f) {
        int width = array.GetLength(0);
        int depth = array.GetLength(1);

        if (width < 2 || depth < 2)
            throw new ArgumentException("array must be at least 2x2");

        float spacingX = scale/(width - 1);
        float spacingZ = scale/(depth - 1);

        float halfWidth = scale*0.5f;
        float halfDepth = scale*0.5f;

        Vertex[] Vertices = new Vertex[width*depth];

        for (int z = 0; z < depth; z++) {
            for (int x = 0; x < width; x++) {
                int i = z*width + x;

                float px = x*spacingX - halfWidth;
                float pz = z*spacingZ - halfDepth;
                float py = array[x, z];

                int xL = Math.Max(x - 1, 0);
                int xR = Math.Min(x + 1, width - 1);
                int zD = Math.Max(z - 1, 0);
                int zU = Math.Min(z + 1, depth - 1);

                float dhx = array[xR, z] - array[xL, z];
                float dhz = array[x, zU] - array[x, zD];

                Vector3 normal = new Vector3(-dhx*spacingZ, 2f*spacingX*spacingZ, -dhz*spacingX);
                normal = Vector3.Normalize(normal);

                Vertices[i] = new Vertex {
                    Position = new Vector3(px, py, pz),
                    Normal = normal,
                    UV = new Vector2((float)x/(width - 1), (float)z/(depth - 1))
                };
            }
        }

        uint[] Indices = new uint[(width - 1)*(depth - 1)*6];
        int idx = 0;

        for (int z = 0; z < depth - 1; z++) {
            for (int x = 0; x < width - 1; x++) {
                uint i0 = (uint)(z*width + x);
                uint i1 = (uint)(z*width + x + 1);
                uint i2 = (uint)((z + 1)*width + x);
                uint i3 = (uint)((z + 1)*width + x + 1);

                Indices[idx++] = i0;
                Indices[idx++] = i2;
                Indices[idx++] = i1;

                Indices[idx++] = i1;
                Indices[idx++] = i2;
                Indices[idx++] = i3;
            }
        }

        //PrimitiveType = Silk.NET.OpenGL.PrimitiveType.Triangles;

        MeshData data = new MeshData(Vertices, Indices, Silk.NET.OpenGL.PrimitiveType.Triangles);
        return data;
    }



    /// Weld vertices that share the same position (within an epsilon) into a single
    /// vertex so that outline offsets remain connected. Returns a new MeshData
    /// instance with remapped indices.
    public MeshData Weld (float epsilon = 1e-5f) {
        if (Vertices.Length == 0) return new MeshData(new Vertex[0], new uint[0], PrimitiveType);

        var map = new Dictionary<(long, long, long), int>();
        var newVerts = new List<Vertex>();
        uint[] newIndices = new uint[Indices.Length];

        long Quantize(float v) => (long)Math.Round(v/epsilon);

        for (int i = 0; i < Vertices.Length; i++) {
            var p = Vertices[i].Position;
            var key = (Quantize(p.X), Quantize(p.Y), Quantize(p.Z));

            if (!map.TryGetValue(key, out int idx)) {
                idx = newVerts.Count;
                map[key] = idx;
                // copy vertex (keep first encountered attributes)
                newVerts.Add(Vertices[i]);
            }
        }

        for (int i = 0; i < Indices.Length; i++) {
            uint oldIndex = Indices[i];
            var p = Vertices[oldIndex].Position;
            var key = (Quantize(p.X), Quantize(p.Y), Quantize(p.Z));
            newIndices[i] = (uint)map[key];
        }

        return new MeshData(newVerts.ToArray(), newIndices, PrimitiveType);
    }

}