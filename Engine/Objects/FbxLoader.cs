using System.Collections.Generic;
using Assimp;
using Silk.NET.OpenGL;
using AssimpScene = Assimp.Scene;

namespace Engine.Graphics;


public static class FbxLoader {

    private const float FbxCentimetersToMeters = 0.01f;

    public static MeshData Load (string path) {
        using AssimpContext importer = new AssimpContext();
        AssimpScene scene = importer.ImportFile(path,
            PostProcessSteps.Triangulate
            | PostProcessSteps.GenerateSmoothNormals
            | PostProcessSteps.MakeLeftHanded
            | PostProcessSteps.FlipUVs
            | PostProcessSteps.FlipWindingOrder
            | PostProcessSteps.PreTransformVertices);

        List<Vertex> vertices = new List<Vertex>();
        List<uint> indices = new List<uint>();
        List<SubMeshRange> subMeshes = new List<SubMeshRange>();

        foreach (Assimp.Mesh source in scene.Meshes) {
            uint vertexOffset = (uint)vertices.Count;
            int indexStart = indices.Count;
            bool hasUVs = 0 < source.TextureCoordinateChannelCount
                && source.TextureCoordinateChannels[0] is not null;

            for (int i = 0; i < source.VertexCount; i++) {
                Vector3D position = source.Vertices[i];
                Vector3D normal = source.HasNormals ? source.Normals[i] : new Vector3D(0f, 1f, 0f);
                Vector3D uv = hasUVs ? source.TextureCoordinateChannels[0][i] : default;
                Vector3 enginePosition = new Vector3(position.X, position.Y, position.Z);
                Vector3 engineNormal = new Vector3(normal.X, normal.Y, normal.Z);
                vertices.Add(new Vertex {
                    Position = enginePosition*FbxCentimetersToMeters,
                    Normal = engineNormal,
                    UV = new Vector2(uv.X, uv.Y),
                });
            }

            foreach (Face face in source.Faces) {
                if (face.IndexCount != 3) continue;
                foreach (int index in face.Indices)
                    indices.Add(vertexOffset + (uint)index);
            }

            int indexCount = indices.Count - indexStart;
            if (indexCount == 0) continue;

            string materialName = 0 <= source.MaterialIndex && source.MaterialIndex < scene.MaterialCount
                ? scene.Materials[source.MaterialIndex].Name
                : source.Name;
            subMeshes.Add(new SubMeshRange {
                MaterialName = string.IsNullOrWhiteSpace(materialName) ? "default" : materialName,
                IndexStart = indexStart,
                IndexCount = indexCount,
            });
        }

        if (vertices.Count == 0 || indices.Count == 0)
            throw new InvalidDataException($"FBX file contains no triangle mesh data: {path}");

        MeshData data = new MeshData(vertices.ToArray(), indices.ToArray(), Silk.NET.OpenGL.PrimitiveType.Triangles) {
            SubMeshes = subMeshes.ToArray(),
        };
        /// GenerateSmoothNormals does not override normals the file already carries, and the
        /// Suzanne export ships per-face normals: it rendered as separated flat planes. Smooth
        /// within a crease angle so real hard edges (cubes, gizmo arrows) keep their sharp
        /// corners while organic low-poly meshes shade coherently.
        data.SmoothNormals();
        return data;
    }
}
