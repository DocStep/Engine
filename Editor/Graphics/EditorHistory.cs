using Engine;

namespace Editor.Graphics;


/// <summary>
/// Undo/redo stack for editor edits. Commands are plain <see cref="Action"/> pairs captured
/// at the edit site, so nothing has to be serialized: inspector fields, gizmo drags and
/// similar mutations all record the value before and after the change.
///
/// Consecutive edits of the same target/member are coalesced for half a second, which turns
/// a slider drag or a typed word into one undo step instead of one per frame/keystroke.
/// </summary>
public static class EditorHistory {

    private sealed class Command {
        public readonly string Key;
        public readonly Action Undo;
        public Action Redo;

        public Command (string key, Action undo, Action redo) {
            Key = key;
            Undo = undo;
            Redo = redo;
        }
    }

    private const double coalesceSeconds = 0.5d;

    private static readonly List<Command> undoStack = new();
    private static readonly List<Command> redoStack = new();
    private static string? lastKey;
    private static double lastRecordTime = double.NegativeInfinity;

    public static bool CanUndo => 0 < undoStack.Count;
    public static bool CanRedo => 0 < redoStack.Count;
    public static int UndoCount => undoStack.Count;
    public static int RedoCount => redoStack.Count;

    /// <summary>
    /// Records one edit. <paramref name="undo"/> restores the previous state and
    /// <paramref name="redo"/> re-applies the new one. Edits with the same
    /// <paramref name="key"/> in quick succession collapse into the first command.
    /// </summary>
    public static void Record (string key, Action undo, Action redo) {
        double now = Time.unscaledTime;
        redoStack.Clear();

        if (undoStack.Count > 0
            && string.Equals(undoStack[^1].Key, key, StringComparison.Ordinal)
            && now - lastRecordTime <= coalesceSeconds) {
            /// Keep the original "before" state and the latest "after" state.
            undoStack[^1].Redo = redo;
            lastRecordTime = now;
            return;
        }

        undoStack.Add(new Command(key, undo, redo));
        lastKey = key;
        lastRecordTime = now;
    }

    /// <summary>Ends the coalescing window, so the next edit always starts a new command.</summary>
    public static void BreakCoalescing () => lastRecordTime = double.NegativeInfinity;

    public static void Undo () {
        if (undoStack.Count == 0) return;

        Command command = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        try {
            command.Undo();
        } finally {
            redoStack.Add(command);
            BreakCoalescing();
        }
    }

    public static void Redo () {
        if (redoStack.Count == 0) return;

        Command command = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        try {
            command.Redo();
        } finally {
            undoStack.Add(command);
            BreakCoalescing();
        }
    }

    /// <summary>Drops the history, e.g. when the active scene is replaced.</summary>
    public static void Clear () {
        undoStack.Clear();
        redoStack.Clear();
        BreakCoalescing();
    }
}
