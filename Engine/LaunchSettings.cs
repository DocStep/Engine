namespace Engine;


/// <summary>Settings the game passes to the engine at startup.</summary>
public sealed class LaunchSettings {

    /// <summary>Scene loaded when no -scene argument is given.</summary>
    public string? DefaultScene { get; init; }
    /// <summary>Run with the editor (ignored when Packaged).</summary>
    public bool UseEditor { get; init; }
    /// <summary>True for shipped builds: no editor, libraries loaded from "libs".</summary>
    public bool Packaged { get; init; }
    public Type? EditorRenderer { get; init; }
    public Action? OnEditorLoad { get; init; }

}
