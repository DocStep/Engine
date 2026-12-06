using Engine.Audio;
using ImGuiNET;

namespace Editor.Graphics;


public class AudioTab : IEditorTab {

    public string Name { get; set; } = "Audio";
    public bool isActive { get; set; } = true;


    public void Draw () {
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        AudioManager? manager = AudioManager.Instance;
        if (manager is null) {
            ImGui.TextDisabled("Audio system is not running.");
            if (ImGui.Button("Initialize Audio")) manager = AudioManager.EnsureCreated();
        }

        if (manager is not null) DrawManager(manager);

        ImGui.Separator();
        DrawListener();

        ImGui.End();
    }

    private static void DrawManager (AudioManager manager) {
        if (EditorUI.DrawLabel("Master Volume", manager.MasterVolume, [new Engine.Range(0f, 1f)]) is float master)
            manager.MasterVolume = master;

        if (EditorUI.DrawLabel("Mute When Unfocused", manager.MuteWhenUnfocused) is bool mute)
            manager.MuteWhenUnfocused = mute;

        if (EditorUI.DrawLabel("Unfocused Volume", manager.UnfocusedVolume, [new Engine.Range(0f, 1f)]) is float unfocused)
            manager.UnfocusedVolume = unfocused;

        if (EditorUI.DrawLabel("Paused", manager.IsPaused) is bool paused)
            manager.SetPaused(paused);

        EditorUI.DrawLabel("Listener Position", manager.ListenerPosition, [new Readonly()]);
    }

    private static void DrawListener () {
        AudioListener? listener = AudioListener.Active;
        if (listener is null) {
            ImGui.TextDisabled("No active AudioListener in the scene.");
            return;
        }

        ImGui.TextUnformatted($"Active Listener: {listener.gameObject.Name}");
    }

}
