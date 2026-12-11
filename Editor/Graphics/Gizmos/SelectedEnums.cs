namespace Engine.Graphics;


public enum SelectedGizmoMode {
    None,
    Position,
    Rotation,
    Scale,
}

public enum SelectedPositionGizmoMode {
    None,
    X,
    Y,
    Z,
    XY,
    XZ,
    YZ,
}
public enum SelectedRotationGizmoMode {
    None,
    X,
    Y,
    Z,
}
public enum SelectedScaleGizmoMode {
    None,
    All,
    X,
    Y,
    Z,
}

/// <summary>
/// Unity-style tool handle anchoring: Pivot puts the gizmo on the primary object's origin,
/// Center on the middle of the selection's combined mesh bounds. Z toggles it; F then frames
/// whichever point is active.
/// </summary>
public enum GizmoPivotMode {
    Pivot,
    Center,
}
