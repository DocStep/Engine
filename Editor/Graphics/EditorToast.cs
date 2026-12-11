using ImGuiNET;

namespace Editor.Graphics;

/// <summary>
/// Non-intrusive corner notifications: small dark toasts in the bottom-right of the editor
/// that fade out after a few seconds. Used for problems that must not interrupt the user with
/// a modal — an asset that cannot be used where it was dropped, a shader that failed to
/// compile, a file that could not be saved.
/// </summary>
public static class EditorToast {

    private readonly record struct Entry (string Text, double ExpiresAt, Vector4 Color);

    private const double defaultSeconds = 5.0;
    private const double fadeSeconds = 0.5;
    private const int maxEntries = 4;

    private static readonly List<Entry> entries = new();

    private static readonly Vector4 WarningColor = new(1f, 0.72f, 0.32f, 1f);
    private static readonly Vector4 ErrorColor = new(1f, 0.45f, 0.40f, 1f);
    private static readonly Vector4 InfoColor = new(0.75f, 0.82f, 0.92f, 1f);

    public static void Show (string message) => Show(message, WarningColor);
    public static void ShowWarning (string message) => Show(message, WarningColor);
    public static void ShowError (string message) => Show(message, ErrorColor);
    public static void ShowInfo (string message) => Show(message, InfoColor);

    public static void Show (string message, Vector4 color, double seconds = defaultSeconds) {
        if (string.IsNullOrWhiteSpace(message)) return;

        /// Repeating the same message refreshes it instead of stacking duplicates.
        entries.RemoveAll(entry => string.Equals(entry.Text, message, StringComparison.Ordinal));
        entries.Add(new Entry(message, Time.unscaledTime + seconds, color));
        if (maxEntries < entries.Count) entries.RemoveAt(0);
    }

    public static void Draw () {
        double now = Time.unscaledTime;
        entries.RemoveAll(entry => now >= entry.ExpiresAt);
        if (entries.Count == 0) return;

        ImGuiViewportPtr viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.WorkPos + viewport.WorkSize - new Vector2(12f, 12f),
            ImGuiCond.Always, new Vector2(1f, 1f));
        ImGui.SetNextWindowViewport(viewport.ID);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.Zero);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.10f, 0.11f, 0.13f, 0.94f));
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.28f, 0.30f, 0.33f, 0.9f));

        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoDocking;

        if (ImGui.Begin("##EditorToast", flags)) {
            ImGui.PushTextWrapPos(ImGui.GetFontSize()*22f);
            for (int i = 0; i < entries.Count; i++) {
                Entry entry = entries[i];
                /// The last half second fades the toast out instead of popping it away.
                float alpha = (float)Math.Clamp((entry.ExpiresAt - now)/fadeSeconds, 0.0, 1.0);
                Vector4 text = new(entry.Color.X, entry.Color.Y, entry.Color.Z, entry.Color.W*alpha);
                ImGui.TextColored(text, entry.Text);
            }
            ImGui.PopTextWrapPos();
        }

        ImGui.End();
        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar(4);
    }
}
