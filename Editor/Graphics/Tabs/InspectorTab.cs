using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ImGuiNET;

namespace Editor.Graphics;


public class InspectorTab : IEditorTab {

    public string Name { get; set; } = "Inspector";
    public bool isActive { get; set; } = true;

    private static List<Type>? _addableComponents;
    private static string _componentFilter = "";


    public void Draw () {
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        /// A file selected in the Explorer takes over the pane: the inspector then shows
        /// what the asset actually is — its shader and editable uniforms for a material,
        /// its sources for a shader, its size for a texture — instead of a scene object.
        if (EditorUI.selectedAssetPath is { Length: > 0 } assetPath && File.Exists(assetPath)) {
            DrawAsset(assetPath);
            ImGui.End();
            return;
        }

        /// Multi-selection: draw every selected object, so all of them can be inspected
        /// and edited in place. The primary object is shown first.
        List<GameObject> selection = new();
        if (Gizmos._gizmo_Selected.go_selected is GameObject primary) selection.Add(primary);
        foreach (GameObject go in Gizmos._gizmo_Selected.selection)
            if (!selection.Contains(go)) selection.Add(go);

        for (int i = 0; i < selection.Count; i++) {
            if (selection[i] is null or { Destroyed: true }) continue;
            if (1 < selection.Count) {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.AccentColor);
                ImGui.TextUnformatted(selection[i].Name);
                ImGui.PopStyleColor();
            }
            DrawGameObject(selection[i]);
            if (i < selection.Count - 1) ImGui.Separator();
        }

        ImGui.End();
    }

    /// <summary>The loaded asset shown in the pane; reloaded only when the path changes.</summary>
    private static string? _inspectorAssetPath;
    private static object? _inspectorAsset;

    private static void DrawAsset (string path) {
        object? asset = LoadInspectorAsset(path);

        float iconSize = ImGui.GetTextLineHeight() + 8f;
        Vector2 header = ImGui.GetCursorScreenPos();
        AssetIcons.Draw(header + new Vector2(0f, 2f), header + new Vector2(iconSize, iconSize + 2f), path);
        ImGui.Indent(iconSize + 10f);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.AccentColor);
        ImGui.TextUnformatted(Path.GetFileName(path));
        ImGui.PopStyleColor();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.MutedTextColor);
        ImGui.TextUnformatted(ExplorerTab.GetDisplayPath(path));
        ImGui.PopStyleColor();
        ImGui.Unindent(iconSize + 10f);

        /// Authored graphics assets are best judged on a lit sphere, not by their fields.
        if (asset is Material or Shader) DrawSpherePreview(path);

        /// A font is best judged by the atlas it actually bakes into: glyph grid, packing
        /// order and padding all at a glance, instead of an opaque "no inspector" note.
        if (string.Equals(Path.GetExtension(path), ".ttf", StringComparison.OrdinalIgnoreCase)) {
            DrawFontAtlas(path);
            ImGui.Separator();
        }

        /// Plain text files (and scenes/prefabs, which have no structured inspector) are
        /// edited right here — a full-height text field in the pane rather than a separate
        /// editor tab.
        if (asset is null && ExplorerTab.IsTextAsset(path)) {
            ImGui.Separator();
            DrawInlineTextEditor(path);
            return;
        }

        if (asset is null) {
            ImGui.Separator();
            ImGui.TextDisabled("This file type has no editable inspector yet.");
            return;
        }

        ImGui.Separator();

        if (asset is Material material) {
            /// Shader slot, texture slots, then every editable value (uniforms, blend/depth flags).
            EditorUI.DrawMaterialShaderSlot(material);
            EditorUI.DrawMaterialTextures(material);
            EditorUI.DrawMaterialObject(material);

            ImGui.Separator();
            if (ImGui.Button("Save material to disk")) SaveInspectorAsset(material, material.Path);
        }
        else if (asset is Shader shader) {
            EditorUI.DrawObject(shader);
            ImGui.Separator();
            if (ImGui.Button("Save shader to disk")) SaveInspectorAsset(shader, shader.Path);

            /// The parsed fields above are for quick inspection; the GLSL lives in a text
            /// area right here, so fixing a shader never needs a second tab.
            if (ImGui.CollapsingHeader("Edit source")) DrawInlineTextEditor(path, () => SaveShaderSource(path));
        }
        else {
            /// Models, textures and the like are imported data; a raw member editor on them
            /// invites edits that the next import or reload throws away. Only authored
            /// assets (materials, shaders) get editable fields.
            ImGui.TextDisabled($"{asset.GetType().Name} assets are read-only here.");
            ImGui.TextDisabled("Edit the source file, then reimport or reload.");
            ImGui.Separator();
            ImGui.TextUnformatted(Path.GetFileName(path));
            ImGui.TextDisabled(Path.GetFullPath(path));
        }

        if (asset is Material or Shader)
            ImGui.TextDisabled("Drag this file onto an asset slot to assign it.");
    }

    /// <summary>
    /// Plain-text editing inside the Inspector. The buffer reloads when another file is
    /// selected or when the file changes on disk underneath an untouched buffer; Ctrl+S
    /// saves. The text area takes the remaining pane height, so it is close to a full tab.
    /// </summary>
    private static string? _textEditorPath;
    private static string _textEditorBuffer = "";
    private static DateTime _textEditorStamp;
    private static bool _textEditorDirty;

    private static void DrawInlineTextEditor (string path, Action? onSaved = null) {
        DateTime stamp = SafeStamp(path);
        if (!string.Equals(_textEditorPath, path, StringComparison.OrdinalIgnoreCase)) {
            _textEditorPath = path;
            _textEditorBuffer = SafeRead(path);
            _textEditorStamp = stamp;
            _textEditorDirty = false;
        } else if (!_textEditorDirty && stamp != _textEditorStamp) {
            /// Changed on disk (git checkout, another editor): show the new text.
            _textEditorBuffer = SafeRead(path);
            _textEditorStamp = stamp;
        }

        float footer = ImGui.GetFrameHeightWithSpacing() * 2f;
        Vector2 avail = ImGui.GetContentRegionAvail();
        float height = MathF.Max(120f, avail.Y - footer);
        /// Capacity has to be generous: ImGui clamps typing at the passed size.
        uint capacity = (uint)Math.Max(4096, _textEditorBuffer.Length + 4096);
        if (ImGui.InputTextMultiline("##InlineTextEditor", ref _textEditorBuffer, capacity,
                new Vector2(-1f, height), ImGuiInputTextFlags.AllowTabInput))
            _textEditorDirty = true;

        bool save = ImGui.Button("Save") || (ImGui.GetIO().KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.S));
        if (save && _textEditorDirty) {
            try {
                File.WriteAllText(path, _textEditorBuffer);
                _textEditorStamp = SafeStamp(path);
                _textEditorDirty = false;
                Log.log($"Saved {path}");
                onSaved?.Invoke();
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Log.log($"Could not save '{path}': {ex.Message}", LogType.error);
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Revert")) {
            _textEditorBuffer = SafeRead(path);
            _textEditorStamp = SafeStamp(path);
            _textEditorDirty = false;
        }
        ImGui.SameLine();
        ImGui.TextDisabled(_textEditorDirty ? "Unsaved changes (Ctrl+S)" : $"{_textEditorBuffer.Length:N0} chars");
    }

    private static string SafeRead (string path) {
        try {
            return File.ReadAllText(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return $"// Could not read {path}: {ex.Message}";
        }
    }

    private static DateTime SafeStamp (string path) {
        try {
            return File.GetLastWriteTimeUtc(path);
        } catch (IOException) {
            return DateTime.MinValue;
        }
    }

    private static void SaveShaderSource (string path) {
        try {
            Assets.Load<Shader>(path)?.Recompile();
        } catch (Exception ex) {
            Log.log($"Shader '{path}' failed to recompile: {ex.Message}", LogType.error);
        }
    }

    private static void SaveInspectorAsset (object asset, string? relativePath) {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        try {
            string fullPath = Dirs.ResolveAssetPath(relativePath);
            switch (asset) {
                case Material material:
                    material.Save(fullPath);
                    material.Dirty = true;
                    break;
                case Shader shader:
                    shader.Save(fullPath);
                    break;
            }
            Log.log($"Saved {relativePath}");
        } catch (Exception ex) {
            Log.log($"Could not save '{relativePath}': {ex.Message}", LogType.error);
        }
    }

    private static object? LoadInspectorAsset (string path) {
        if (string.Equals(_inspectorAssetPath, path, StringComparison.OrdinalIgnoreCase)) return _inspectorAsset;

        _inspectorAssetPath = path;
        _inspectorAsset = null;
        try {
            _inspectorAsset = Path.GetExtension(path).ToLowerInvariant() switch {
                ".mat" => Assets.Load<Material>(path),
                ".shader" => Assets.Load<Shader>(path),
                ".fbx" or ".obj" => Assets.Load<Mesh>(path),
                ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" => Assets.Load<Texture>(path),
                _ => null,
            };
        } catch (Exception ex) {
            Log.log($"Could not inspect '{path}': {ex.Message}", LogType.warning);
            _inspectorAsset = null;
        }
        return _inspectorAsset;
    }

    /// <summary>
    /// A big lit-sphere thumbnail for the selected material or shader: it reuses the same
    /// offscreen renderer the Explorer thumbs do, at a larger display size. The first frame
    /// after a new selection has not been rendered yet, so it says so instead of flashing.
    /// </summary>
    private static void DrawSpherePreview (string path) {
        float size = 168f;
        uint texture = AssetSpherePreview.TextureFor(path);

        Vector2 cursor = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(size, size));
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector2 min = cursor;
        Vector2 max = cursor + new Vector2(size, size);

        if (texture != 0) {
            /// GL textures are bottom-up; flip V so the lit side stays on top.
            draw.AddImage((IntPtr)texture, min, max, new Vector2(0f, 1f), new Vector2(1f, 0f));
        } else {
            draw.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.FrameBg), 4f);
            string label = "Rendering preview...";
            Vector2 textSize = ImGui.CalcTextSize(label);
            draw.AddText(min + (new Vector2(size, size) - textSize)*0.5f,
                ImGui.GetColorU32(ImGuiCol.TextDisabled), label);
        }
        ImGui.GetWindowDrawList().AddRect(min, max, ImGui.GetColorU32(ImGuiCol.Border), 4f);
    }

    /// <summary>
    /// Atlas view for a .ttf asset: bakes the font exactly like the text renderer does and
    /// draws the resulting sheet — every glyph box, the packing order and the padding are
    /// visible, which is the useful preview for a font file.
    /// </summary>
    private static void DrawFontAtlas (string path) {
        Engine.Graphics.UI.FontAtlas atlas;
        try {
            atlas = Assets.LoadFont(path, 24f);
        } catch (Exception exception) {
            ImGui.TextDisabled($"Could not bake the font: {exception.Message}");
            return;
        }

        Vector2 cursor = ImGui.GetCursorScreenPos();
        float size = MathF.Min(ImGui.GetContentRegionAvail().X, 512f);
        ImGui.Dummy(new Vector2(size, size));
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector2 min = cursor;
        Vector2 max = cursor + new Vector2(size, size);

        /// The atlas stores white glyphs on transparent; a dark backing panel reads like the
        /// baked sheet. UVs are the texture's natural orientation — the old v-flip rendered
        /// the whole atlas upside down.
        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.05f, 0.055f, 0.065f, 1f)), 4f);
        draw.AddImage((IntPtr)atlas.TextureId, min, max);
        draw.AddRect(min, max, ImGui.GetColorU32(ImGuiCol.Border), 4f);

        ImGui.TextDisabled($"{atlas.AtlasWidth}×{atlas.AtlasHeight} px  •  {atlas.Chars.Count} glyphs at 24 px");
    }

    private static void DrawGameObject (GameObject selectedGO) {        bool temp_b = selectedGO.Enabled;
        if (ImGui.Checkbox("##" + nameof(selectedGO.Enabled), ref temp_b)) selectedGO.Enabled = temp_b;
        ImGui.SameLine();
        string name = selectedGO.Name;
        /// Assign only on an actual edit — the old code wrote the name back every frame,
        /// which was harmless, but the history entry has to capture one change per edit.
        if (ImGui.InputText(nameof(selectedGO.Name), ref name, 256) && name != selectedGO.Name) {
            string previousName = selectedGO.Name;
            selectedGO.Name = name;
            SceneManager.ActiveScene?.MarkDirty();
            EditorHistory.Record($"rename:{RuntimeHelpers.GetHashCode(selectedGO)}",
                () => { selectedGO.Name = previousName; SceneManager.ActiveScene?.MarkDirty(); },
                () => { selectedGO.Name = name; SceneManager.ActiveScene?.MarkDirty(); });
        }
        ImGui.Separator();

        EditorUI.DrawComponent(selectedGO.Transform); /// Transform's menu item is disabled

        /// removal is deferred until after the loop so the list isn't modified mid-iteration
        Component? toRemove = null;
        for (int c = 0; c < selectedGO.Components.Count; c++) {
            if (EditorUI.DrawComponent(selectedGO.Components[c])) toRemove = selectedGO.Components[c];
        }
        if (toRemove is not null) {
            int index = selectedGO.Components.IndexOf(toRemove);
            selectedGO.RemoveComponent(toRemove); /// adjust to your API
            EditorHistory.Record($"component-remove:{RuntimeHelpers.GetHashCode(selectedGO)}",
                () => ReattachComponent(selectedGO, toRemove, index),
                () => selectedGO.RemoveComponent(toRemove));
        }

        DrawAddComponentButton(selectedGO);
    }

    /// <summary>Re-adds a component removed for undo and restores its position in the list.</summary>
    private static void ReattachComponent (GameObject go, Component component, int index) {
        go.AddComponentInternal(component);
        int at = go.Components.IndexOf(component);
        if (at < 0) return;
        int target = Math.Clamp(index, 0, go.Components.Count - 1);
        if (at == target) return;

        go.Components.RemoveAt(at);
        go.Components.Insert(target, component);
    }

    public static void DrawAddComponentButton (GameObject go) {
        ImGui.Separator();
        if (ImGui.Button("Add Component", new Vector2(-1, 0))) {
            _componentFilter = "";
            ImGui.OpenPopup("##AddComponent");
        }

        EditorUI.PushPopupStyle();
        if (!ImGui.BeginPopup("##AddComponent")) {
            EditorUI.PopPopupStyle();
            return;
        }

        ImGui.SetNextItemWidth(220);
        ImGui.InputTextWithHint("##filter", "Search...", ref _componentFilter, 64);

        if (ImGui.BeginChild("##list", new Vector2(220, 240))) {
            /// Scripts live in the game project, so offer creating one from here too
            if (ImGui.Selectable("New Script...")) {
                ImGui.CloseCurrentPopup();
                ScriptCreator.Request();
            }
            ImGui.Separator();

            foreach (Type type in GetAddableComponents()) {
                if (_componentFilter.Length > 0 && !type.Name.Contains(_componentFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (ImGui.Selectable(type.Name)) {
                    Component added = go.AddComponent(type); /// adjust to your API
                    int index = go.Components.IndexOf(added);
                    SceneManager.ActiveScene?.MarkDirty();
                    EditorHistory.Record($"component-add:{RuntimeHelpers.GetHashCode(go)}",
                        () => go.RemoveComponent(added),
                        () => ReattachComponent(go, added, index));
                    ImGui.CloseCurrentPopup();
                }
            }
        }
        ImGui.EndChild();

        ImGui.EndPopup();
        EditorUI.PopPopupStyle();
    }

    /// every non-abstract Component subclass, cached
    private static List<Type> GetAddableComponents () {
        _addableComponents ??= AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(LoadTypes)
            .Where(t => t.IsClass && !t.IsAbstract && typeof(Component).IsAssignableFrom(t))
            .OrderBy(t => t.Name)
            .ToList();

        return _addableComponents;
    }

    private static IEnumerable<Type> LoadTypes (Assembly assembly) {
        try {
            return assembly.GetTypes();
        } catch (ReflectionTypeLoadException e) {
            return e.Types.Where(t => t is not null)!;
        }
    }

}
