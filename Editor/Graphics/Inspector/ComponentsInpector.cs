using ImGuiNET;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Editor;


public static class ComponentsInpector {

    private static Transform? _eulerDragTransform = null;
    private static Vector3 _eulerDragValue = Vector3.Zero;
    private const string format = "%.2f";
    private static readonly Dictionary<Transform, (Quaternion rotation, Vector3 euler)> _eulerDisplayCache = new();


    extension(Component component) {
        public void DrawInspector () {
            Graphics.EditorUI.DrawObject(component);
        }
    }

    extension(Transform transform) {
        public void DrawInspector () {
            Vector3 localPosition = transform.LocalPosition;
            Graphics.EditorUI.DrawVar(nameof(transform.LocalPosition), ref localPosition);
            transform.LocalPosition = localPosition;

            Vector3 localEuler = transform.LocalEuler;

            string label = nameof(transform.LocalEuler);
            Graphics.EditorUI.InvertedOrder(ref label);
            if (ImGui.DragFloat3(label, ref localEuler, 1f, 0f, 0f, format))
                transform.LocalEuler = localEuler;

            Vector3 localScale = transform.LocalScale;
            Graphics.EditorUI.DrawVar(nameof(transform.LocalScale), ref localScale);
            transform.LocalScale = localScale;
        }
    }

    extension(Engine.Graphics.UI.RectTransform component) {
        public void DrawInspector () {
            Graphics.EditorUI.DrawObject(component);
        }
    }

    extension(ChunksGrid component) {
        public void DrawInspector () {
            if (ImGui.Button("Save")) {
                component.gameObject.Save("src/Prefabs/ChunksGrid.json");
            }
            Graphics.EditorUI.DrawObject(component);
        }
    }

    extension(Engine.Graphics.MeshComponent component) {
        public void DrawInspector () {
            Graphics.EditorUI.DrawMember(component, nameof(component.Mesh));
            DrawMeshMaterials(component);
            Graphics.EditorUI.DrawMember(component, nameof(component.Shading));
        }
    }

    /// <summary>
    /// Materials of a mesh made of several submeshes (the bush is sticks + blades). The generic
    /// reflection walk drew "Material" and "Materials" side by side with anonymous
    /// "Material[0]" rows, so a bush with one override looked like the same material twice while
    /// the second group silently used the fallback. One row per submesh — labelled with the
    /// model's group name and the file that actually renders — answers "what do the sticks and
    /// the blades use?" directly, and dragging onto a row writes that submesh's override.
    /// </summary>
    private static void DrawMeshMaterials (Engine.Graphics.MeshComponent component) {
        Engine.Graphics.Mesh? mesh = component.Mesh;
        Engine.Graphics.Mesh.SubMesh[] subMeshes = mesh?.SubMeshes ?? [];

        if (subMeshes.Length <= 1) {
            /// Single-group models keep the familiar one-slot editor.
            Graphics.EditorUI.DrawMember(component, nameof(component.Material));
            /// A stale array on a mesh that no longer has groups must not become invisible.
            if (component.Materials is { Length: > 0 })
                Graphics.EditorUI.DrawMember(component, nameof(component.Materials));
            return;
        }

        string label = $"Materials  ·  {subMeshes.Length} submeshes";
        if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
            for (int i = 0; i < subMeshes.Length; i++)
                DrawSubMeshMaterialRow(component, i, subMeshes[i]);

            /// Only offer the fallback slot when some group actually renders with it. A bush
            /// with both sticks and blades assigned has no use for it, and a permanent
            /// "Fallback" row under a fully-assigned mesh reads as if something were missing.
            if (UsesFallback(component, subMeshes)) {
                DrawFallbackMaterialRow(component);
            } else {
                ImGui.PushStyleColor(ImGuiCol.Text, Graphics.EditorUIStyle.MutedTextColor);
                ImGui.TextWrapped("Every submesh has its own material.");
                ImGui.PopStyleColor();
            }
            ImGui.TreePop();
        }
    }

    /// <summary>True when at least one submesh has no override and no material from the model
    /// file, so it renders with the object-wide fallback.</summary>
    private static bool UsesFallback (Engine.Graphics.MeshComponent component,
        Engine.Graphics.Mesh.SubMesh[] subMeshes) {
        Engine.Graphics.Material[]? defaults = component.Mesh?.DefaultMaterials;
        for (int i = 0; i < subMeshes.Length; i++) {
            if (component.ResolveSubMeshOverride(i, subMeshes[i]) is not null) continue;
            if (defaults is not null && i < defaults.Length && defaults[i] is not null) continue;
            return true;
        }
        return false;
    }

    private static void DrawSubMeshMaterialRow (Engine.Graphics.MeshComponent component,
        int index, Engine.Graphics.Mesh.SubMesh sub) {
        /// The same lookup rendering uses, not just <c>Materials[index]</c>: name-matched
        /// entries (old one-override scenes) sit at no particular index, and a null index
        /// entry still lets a later name match apply.
        Engine.Graphics.Material? assigned = component.ResolveSubMeshOverride(index, sub);
        Engine.Graphics.Material? resolved = component.ResolveSubMeshMaterial(index, sub);

        /// Say where an unassigned group's material comes from. The old blanket "(fallback)"
        /// was wrong whenever the model's own .mtl supplied the group, and it never answered
        /// the two questions this row exists to answer: which file renders here, and why.
        string source = "";
        if (assigned is null) {
            source = ReferenceEquals(resolved, component.Material)
                ? "  (uses Fallback)"
                : "  (from model)";
        }

        string subName = string.IsNullOrEmpty(sub.MaterialName) ? $"Submesh {index}" : sub.MaterialName;
        string effective = resolved?.Name ?? "None";
        /// The display and the id are separate: the three-argument TreeNodeEx does not strip a
        /// "##id" suffix from the displayed text the way the id-only overload does.
        string display = $"{subName}  ·  {effective}{source}";
        string id = $"{display}##submesh{index}";

        if (!ImGui.TreeNodeEx(id, ImGuiTreeNodeFlags.None, display)) return;

        if (assigned is null && resolved is not null) {
            ImGui.PushStyleColor(ImGuiCol.Text, Graphics.EditorUIStyle.MutedTextColor);
            ImGui.TextWrapped(ReferenceEquals(resolved, component.Material)
                ? $"This group has no override and this mesh ships no material of its own, so it renders with the Fallback material ({resolved.Name}). Drag a material onto the slot below to give it its own."
                : $"This group has no override of its own; it renders with the material that came with the model file ({resolved.Name}). Drag a material onto the slot below to override it.");
            ImGui.PopStyleColor();
        }

        object? picked = Graphics.EditorUI.DrawAssetReference("Material", assigned,
            typeof(Engine.Graphics.Material));
        if (picked is Engine.Graphics.Material pickedMaterial && !ReferenceEquals(pickedMaterial, assigned))
            AssignSubMeshMaterial(component, index, pickedMaterial);

        if (assigned is not null && ImGui.Button("Clear override##submesh", new Vector2(-1f, 0f)))
            AssignSubMeshMaterial(component, index, null);

        /// The same editing block the single-material slot offers, for the material that
        /// actually renders this group.
        if (resolved is not null) {
            ImGui.Separator();
            Graphics.EditorUI.DrawMaterialShaderSlot(resolved);
            Graphics.EditorUI.DrawMaterialTextures(resolved);
            Graphics.EditorUI.DrawMaterialObject(resolved);
        }

        ImGui.TreePop();
    }

    /// <summary>
    /// The object-wide material: what a submesh gets when it has no override and the model
    /// ships no material of its own. Kept as a named row so it cannot be mistaken for the
    /// whole object's material.
    /// </summary>
    private static void DrawFallbackMaterialRow (Engine.Graphics.MeshComponent component) {
        object? picked = Graphics.EditorUI.DrawAssetReference("Fallback", component.Material,
            typeof(Engine.Graphics.Material));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Every submesh without an override of its own renders with this material —\n"
                + "it is separate from the submesh rows above."
                + (component.Material?.Path is { Length: > 0 } path ? "\n" + path : ""));
        if (picked is not Engine.Graphics.Material pickedMaterial || ReferenceEquals(pickedMaterial, component.Material))
            return;

        Engine.Graphics.Material? previous = component.Material;
        component.Material = pickedMaterial;
        SceneManager.ActiveScene?.MarkDirty();
        Graphics.EditorHistory.Record($"mesh-fallback-material:{RuntimeHelpers.GetHashCode(component)}",
            () => ApplyFallbackMaterial(component, previous),
            () => ApplyFallbackMaterial(component, pickedMaterial));
    }

    private static void ApplyFallbackMaterial (Engine.Graphics.MeshComponent component,
        Engine.Graphics.Material? material) {
        component.Material = material;
        SceneManager.ActiveScene?.MarkDirty();
    }

    /// <summary>
    /// Writes one submesh's override, growing the array to cover every group so
    /// <see cref="Engine.Graphics.MeshComponent.ResolveSubMeshMaterial"/> switches to index
    /// matching — a material named "Bush" can serve the "Blade" group that way, which
    /// name matching alone could never do.
    /// </summary>
    private static void AssignSubMeshMaterial (Engine.Graphics.MeshComponent component, int index,
        Engine.Graphics.Material? material) {
        Engine.Graphics.Material[]? previous = component.Materials;
        int groupCount = component.Mesh?.SubMeshes.Length ?? 0;
        int length = Math.Max(Math.Max(groupCount, previous?.Length ?? 0), index + 1);

        /// Null entries are meaningful (a cleared override falls through to the fallback), so
        /// the array keeps the engine's declared element type and parks nulls in it.
        Engine.Graphics.Material[] next = new Engine.Graphics.Material[length];
        for (int i = 0; i < length; i++)
            next[i] = previous is not null && i < previous.Length ? previous[i] : null!;
        next[index] = material!;

        ApplySubMeshMaterials(component, next);
        Graphics.EditorHistory.Record($"mesh-material:{RuntimeHelpers.GetHashCode(component)}:{index}",
            () => ApplySubMeshMaterials(component, previous),
            () => ApplySubMeshMaterials(component, next));
    }

    private static void ApplySubMeshMaterials (Engine.Graphics.MeshComponent component,
        Engine.Graphics.Material[]? materials) {
        component.Materials = materials;
        SceneManager.ActiveScene?.MarkDirty();
    }

    extension(PhysicsComponent component) {
        public void DrawInspector () {
            ((Component)component).DrawInspector();

            Graphics.EditorUI.DrawLabel("Mode", component.Rigidbody.Kinematic ? "Kinematic" : "Dynamic");
            Graphics.EditorUI.DrawLabel("Velocity", component.Rigidbody.Velocity.Linear);
            Graphics.EditorUI.DrawLabel("Angular Velocity", component.Rigidbody.Velocity.Angular);

            BepuPhysics.BodyInertia inertia = component.Rigidbody.LocalInertia;
            Vector3 invInertia = new Vector3(inertia.InverseInertiaTensor.XX, inertia.InverseInertiaTensor.YY, inertia.InverseInertiaTensor.ZZ);
            Graphics.EditorUI.DrawLabel("InvInertia", invInertia);
        }
    }

    private static float ShortestAngle (float from, float to) {
        float delta = (to - from)%360f;

        if (180f < delta) delta -= 360f;
        if (delta < -180f) delta += 360f;

        return delta;
    }

    private static Vector3 GetDisplayEuler (Transform transform) {
        Quaternion rotation = transform.LocalQuaternion;

        if (_eulerDragTransform == transform)
            return _eulerDragValue;

        if (_eulerDisplayCache.TryGetValue(transform, out (Quaternion rotation, Vector3 euler) cached)
            && Quaternion.Dot(cached.rotation, rotation) > 0.99999f)
            return cached.euler;

        Vector3 euler = transform.LocalEuler;
        _eulerDisplayCache[transform] = (rotation, euler);
        return euler;
    }

    private static IEnumerable<Attribute> GetPropertyAttributes<T> (string propertyName) {
        return typeof(T)
            .GetProperty(propertyName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetCustomAttributes();
    }

}
