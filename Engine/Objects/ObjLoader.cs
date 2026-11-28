using System.Linq;

namespace Engine.Graphics;


public static class ObjLoader {

    public static MeshData Load (string path, Silk.NET.OpenGL.PrimitiveType primitiveType = Silk.NET.OpenGL.PrimitiveType.Triangles) {
        List<Vector3> positions = new List<Vector3>();
        List<Vector2> uvs = new List<Vector2>();
        List<Vector3> normals = new List<Vector3>();

        List<Vertex> vertices = new List<Vertex>();
        List<uint> indices = new List<uint>();
        Dictionary<(int, int, int), uint> cache = new Dictionary<(int, int, int), uint>();
        List<SubMeshRange> subMeshes = new List<SubMeshRange>();
        //bool hasAnyNormal = false;

        string currentMat = "default";
        int rangeStart = 0;

        /// What the file contains. Line-only files (wireframe gizmos) are drawn as Lines.
        bool hasFaces = false;
        bool hasLines = false;

        uint ResolveVertex (string token) {
            string[] parts = token.Split('/');
            int pi = ParseObjIndex(parts[0], positions.Count);
            int ti = 1 < parts.Length && 0 < parts[1].Length ? ParseObjIndex(parts[1], uvs.Count) : -1;
            int ni = 2 < parts.Length && 0 < parts[2].Length ? ParseObjIndex(parts[2], normals.Count) : -1;

            var key = (pi, ti, ni);
            if (cache.TryGetValue(key, out uint existing)) return existing;

            Vertex vert = new Vertex {
                Position = positions[pi],
                UV = 0 <= ti ? uvs[ti] : Vector2.Zero,
                Normal = 0 <= ni ? normals[ni] : Vector3.Zero,
            };

            uint newIndex = (uint)vertices.Count;
            vertices.Add(vert);
            cache[key] = newIndex;
            return newIndex;
        }

        foreach (string rawLine in File.ReadLines(path)) {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;

            string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) continue;

            switch (tokens[0]) {
                case "v":
                    positions.Add(new Vector3(
                        ParseFloat(tokens[1]), ParseFloat(tokens[2]), -ParseFloat(tokens[3])));
                    break;
                case "vt":
                    uvs.Add(new Vector2(ParseFloat(tokens[1]), 1f - ParseFloat(tokens[2])));
                    break;
                case "vn":
                    normals.Add(new Vector3(
                        ParseFloat(tokens[1]), ParseFloat(tokens[2]), -ParseFloat(tokens[3])));
                    //hasAnyNormal = true;
                    break;
                case "usemtl":
                    if (rangeStart < indices.Count) {
                        subMeshes.Add(new SubMeshRange {
                            MaterialName = currentMat,
                            IndexStart = rangeStart,
                            IndexCount = indices.Count - rangeStart,
                        });
                        rangeStart = indices.Count;
                    }
                    currentMat = tokens[1];
                    break;
                case "f": {
                        hasFaces = true;
                        uint[] faceIndices = new uint[tokens.Length - 1];
                        for (int i = 1; i < tokens.Length; i++)
                            faceIndices[i - 1] = ResolveVertex(tokens[i]);

                        for (int i = 1; i < faceIndices.Length - 1; i++) {
                            indices.Add(faceIndices[0]);
                            indices.Add(faceIndices[i + 1]);
                            indices.Add(faceIndices[i]);
                        }
                        break;
                    }
                case "l": {
                        /// "l 1 2 3" is a polyline: consecutive vertices are joined as segments
                        hasLines = true;
                        for (int i = 1; i < tokens.Length - 1; i++) {
                            indices.Add(ResolveVertex(tokens[i]));
                            indices.Add(ResolveVertex(tokens[i + 1]));
                        }
                        break;
                    }
            }
        }

        if (rangeStart < indices.Count) {
            subMeshes.Add(new SubMeshRange {
                MaterialName = currentMat,
                IndexStart = rangeStart,
                IndexCount = indices.Count - rangeStart,
            });
        }

        if (vertices.Count == 0 || indices.Count == 0)
            throw new InvalidDataException("OBJ has no faces or lines: " + path);

        return new MeshData {
            Vertices = vertices.ToArray(),
            Indices = indices.ToArray(),
            SubMeshes = subMeshes.ToArray(),
            PrimitiveType = hasLines && !hasFaces ? Silk.NET.OpenGL.PrimitiveType.Lines : primitiveType,
        };
    }

    public static void Save (string path, MeshData data) {
        using StreamWriter writer = new StreamWriter(path);

        writer.WriteLine("# Exported by Engine.Graphics.ObjLoader");

        foreach (Vertex vert in data.Vertices)
            writer.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "v {0} {1} {2}", vert.Position.X, vert.Position.Y, vert.Position.Z));

        foreach (Vertex vert in data.Vertices)
            writer.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "vt {0} {1}", vert.UV.X, vert.UV.Y));

        foreach (Vertex vert in data.Vertices)
            writer.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "vn {0} {1} {2}", vert.Normal.X, vert.Normal.Y, vert.Normal.Z));

        /// OBJ indices are 1-based; position/uv/normal share the same index
        /// here since we write one of each per vertex.
        if (data.PrimitiveType == Silk.NET.OpenGL.PrimitiveType.Lines) {
            for (int i = 0; i + 1 < data.Indices.Length; i += 2) {
                uint a = data.Indices[i] + 1;
                uint b = data.Indices[i + 1] + 1;
                writer.WriteLine($"l {a} {b}");
            }
            return;
        }

        for (int i = 0; i < data.Indices.Length; i += 3) {
            uint a = data.Indices[i] + 1;
            uint b = data.Indices[i + 1] + 1;
            uint c = data.Indices[i + 2] + 1;
            writer.WriteLine($"f {a}/{a}/{a} {b}/{b}/{b} {c}/{c}/{c}");
        }
    }

    private static float ParseFloat (string s) {
        return float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// OBJ indices are 1-based; negative indices count back from the end of the list so far.
    private static int ParseObjIndex (string s, int count) {
        int i = int.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        return 0 < i ? i - 1 : count + i;
    }
}