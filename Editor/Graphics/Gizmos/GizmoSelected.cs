using Silk.NET.OpenGL;
using Engine.Input;
using Engine.Graphics;
using static Engine.Graphics.Shader;
using Shader = Engine.Graphics.Shader;

namespace Editor.Graphics;


public class GizmoSelected : IDisposable {
    public GizmoSelected () {
        GL = Renderer.GL;
        RectDebugOutline = new UI.RectGizmo();
    }

    Gfx GL = null!;
    Shader shader = null!;

    public GameObject? go_selected = null;

    /// <summary>
    /// All selected objects, primary included. Gizmo drags apply to every entry;
    /// the primary object (<see cref="go_selected"/>) anchors the gizmo and the outline.
    /// </summary>
    public readonly List<GameObject> selection = new();

    private struct DragStart {
        public Transform transform;
        public Vector3 position;
        public Quaternion rotation;
        public Vector3 scale;
    }

    private readonly List<DragStart> dragStarts = new();
    //public MeshComponent? selectedMeshComp { get; private set; } = null;
    private UI.RectGizmo RectDebugOutline = null!;
    public SelectedGizmoMode selectedGizmoMode = SelectedGizmoMode.Position;
    public SelectedPositionGizmoMode selectedPositionMode;
    public SelectedRotationGizmoMode selectedRotationMode;
    public SelectedScaleGizmoMode selectedScaleMode;
    /// <summary>Where the handles sit: the primary pivot or the selection's bounds centre.</summary>
    public GizmoPivotMode pivotMode = GizmoPivotMode.Center;
    /// <summary>Handle position used by the draw pass; refreshed after drag handlers ran.</summary>
    private Vector3 gizmoPos;
    public bool isInteracting => selectedPositionMode != SelectedPositionGizmoMode.None
        || selectedPositionOverMode != SelectedPositionGizmoMode.None
        || selectedRotationMode != SelectedRotationGizmoMode.None
        || selectedRotationOverMode != SelectedRotationGizmoMode.None
        || selectedScaleMode != SelectedScaleGizmoMode.None
        || selectedScaleOverMode != SelectedScaleGizmoMode.None;

    private const float _squareSize = 0.04f;
    private const float _axisLength = 0.2f;
    private const float _arrowHeadSize = 0.03f;
    private const float _axisRadius = 0.02f;
    private const float _alpha = 0.8f;
    private const float _alphaPlanes = 0.5f;

    public Vector3 selectedDragPos;
    public Quaternion selectedDragRot;
    public Vector3 selectedDragMargin;
    public bool selectedGizmoWorldSpace = true;
    private bool isMouseBlocked = false;
    private bool skipSelectionClick;
    private Vector3 rotationDragAxis;
    private Vector3 rotationDragStartDirection;
    private Quaternion rotationDragStart;
    private Vector3 scaleDragAxis;
    private Vector3 scaleDragStart;
    private float rotationDragAngle;
    private float scaleDragStartPosition;
    /// <summary>Pointer position at press for the uniform-scale handle; it drags in screen space.</summary>
    private Vector2 scaleDragStartMouse;
    private int scaleDragComponent;

    /// Draw Gizmos
    public SelectedPositionGizmoMode selectedPositionOverMode;
    public SelectedRotationGizmoMode selectedRotationOverMode;
    public SelectedScaleGizmoMode selectedScaleOverMode;
    private Vector3 quadXYPos;
    private Vector3 quadXZLocal;
    private Vector3 quadXYLocal;
    private Vector3 quadYZLocal;
    private Vector3 quadXZPos;
    private Vector3 quadYZPos;
    private Matrix4x4 quadXYBasis;
    private Matrix4x4 quadXZBasis;
    private Matrix4x4 quadYZBasis;
    private Vector3 quadScale;

    private Vector3 gizmoRight;
    private Vector3 gizmoUp;
    private Vector3 gizmoForward;

    public const string NormalMatrix = "uNormalMatrix";


    public void Draw () {
        /// A scene change destroys the selected object before the deferred reset runs;
        /// never draw or drag a gizmo for a destroyed object.
        if (go_selected is { Destroyed: true }) UpdateSelected(null);
        for (int i = selection.Count - 1; i >= 0; i--)
            if (selection[i] is null or { Destroyed: true }) selection.RemoveAt(i);

        if (Renderer.Instance.Camera is null) return;
        if (go_selected is null) return;

        /// Snapshot every selected transform before the gizmo handlers run, so a drag can
        /// move/rotate/scale the whole selection and undo can restore it in one step.
        if (Inputs.RawPressedDown(Inputs.LMB)) CaptureDragStarts();

        shader = AssetsEngine._sh_Unlit;
        Transform tr_obj = go_selected.Transform;
        Matrix4x4.Invert(Renderer.Instance.m4x4_View, out Matrix4x4 invView);
        Vector3 camPos = invView.Translation;
        Vector3 _objPos = GizmoPosition();
        Quaternion _objRot = tr_obj.Rotation;
        /// View-space depth keeps the gizmo a constant size on screen. Euclidean
        /// distance also grows toward the screen edges at equal depth, which used to
        /// make the handle larger there than in the centre.
        float _dist = ViewDistance(_objPos);
        float half = 0.5f*_squareSize;

        if (Inputs.Actions[Inputs.GizmoLocal].pressedDown) {
            selectedGizmoWorldSpace = !selectedGizmoWorldSpace;
        }

        bool suppressSelectionClick = skipSelectionClick;
        skipSelectionClick = false;
        bool rayTrue = Renderer.Instance.Camera.GetRayMouse(out Ray ray);

        switch (selectedGizmoMode) {
            case SelectedGizmoMode.Position:
                if (selectedPositionMode == SelectedPositionGizmoMode.None) {
                    gizmoRight = selectedGizmoWorldSpace ? Vector3.UnitX : tr_obj.Right;
                    gizmoUp = selectedGizmoWorldSpace ? Vector3.UnitY : tr_obj.Up;
                    gizmoForward = selectedGizmoWorldSpace ? Vector3.UnitZ : tr_obj.Forward;
                }
                selectedPositionOverMode = SelectedPositionGizmoMode.None;

                Vector3 axisCapsuleXOffset = tr_obj.Position + gizmoRight*0.5f*_dist*_axisLength;
                Vector3 axisCapsuleYOffset = tr_obj.Position + gizmoUp*0.5f*_dist*_axisLength;
                Vector3 axisCapsuleZOffset = tr_obj.Position + gizmoForward*0.5f*_dist*_axisLength;

                /// Planes — always recomputed, independent of ray validity
                Vector3 toCam = camPos - _objPos;
                float signRight = Vector3.Dot(toCam, gizmoRight) < 0 ? -1 : 1;
                float signUp = Vector3.Dot(toCam, gizmoUp) < 0 ? -1 : 1;
                float signFront = Vector3.Dot(toCam, gizmoForward) < 0 ? -1 : 1;

                Vector3 quadXYOffset = signRight*gizmoRight*0.5f + signUp*gizmoUp*0.5f;
                Vector3 quadXZOffset = signRight*gizmoRight*0.5f + signFront*gizmoForward*0.5f;
                Vector3 quadYZOffset = signUp*gizmoUp*0.5f + signFront*gizmoForward*0.5f;

                quadXYLocal = quadXYOffset;
                quadXZLocal = quadXZOffset;
                quadYZLocal = quadYZOffset;

                /// Plane XY, Normal = forward
                quadXYBasis = BasisToWorld(gizmoRight, gizmoForward, gizmoUp);
                /// Plane XZ, Normal = up
                quadXZBasis = BasisToWorld(gizmoRight, gizmoUp, gizmoForward);
                /// Plane YZ, Normal = right
                quadYZBasis = BasisToWorld(gizmoUp, gizmoRight, gizmoForward);

                quadScale = _dist*_squareSize*Vector3.One;
                quadXYPos = _objPos + _dist*_squareSize*quadXYOffset;
                quadXZPos = _objPos + _dist*_squareSize*quadXZOffset;
                quadYZPos = _objPos + _dist*_squareSize*quadYZOffset;

                /// Ray-dependent picking/dragging only below this point
                if (suppressSelectionClick) break;
                if (!rayTrue) {
                    if (selectedPositionMode != SelectedPositionGizmoMode.None && !Inputs.RawPressed(Inputs.LMB)) {
                        selectedPositionMode = SelectedPositionGizmoMode.None;
                        if (isMouseBlocked) {
                            isMouseBlocked = false;
                            CameraEditor.Instance?.UnblockMouse(this);
                        }
                    }
                    break;
                }

                /// X
                Vector3? axisPickXPos = TryPickCapsule(gizmoRight, _axisLength, _axisRadius);
                if (axisPickXPos is not null) {
                    selectedPositionOverMode = SelectedPositionGizmoMode.X;
                    if (Inputs.RawPressedDown(Inputs.LMB)) {
                        selectedPositionMode = SelectedPositionGizmoMode.X;
                        selectedDragMargin = _objPos - axisPickXPos.Value;
                    }
                }
                /// Y
                Vector3? axisPickYPos = TryPickCapsule(gizmoUp, _axisLength, _axisRadius);
                if (axisPickYPos is not null) {
                    selectedPositionOverMode = SelectedPositionGizmoMode.Y;
                    if (Inputs.RawPressedDown(Inputs.LMB)) {
                        selectedPositionMode = SelectedPositionGizmoMode.Y;
                        selectedDragMargin = _objPos - axisPickYPos.Value;
                    }
                }
                /// Z
                Vector3? axisPickZPos = TryPickCapsule(gizmoForward, _axisLength, _axisRadius);
                if (axisPickZPos is not null) {
                    selectedPositionOverMode = SelectedPositionGizmoMode.Z;
                    if (Inputs.RawPressedDown(Inputs.LMB)) {
                        selectedPositionMode = SelectedPositionGizmoMode.Z;
                        selectedDragMargin = _objPos - axisPickZPos.Value;
                    }
                }

                /// XY
                Vector3? squarePickXYPos = TryPickQuad(quadXYOffset, gizmoForward, gizmoRight, gizmoUp);
                if (squarePickXYPos is not null) {
                    selectedPositionOverMode = SelectedPositionGizmoMode.XY;
                    if (Inputs.RawPressedDown(Inputs.LMB)) {
                        selectedPositionMode = SelectedPositionGizmoMode.XY;
                        selectedDragMargin = _objPos - squarePickXYPos.Value;
                    }
                }
                /// XZ
                Vector3? squarePickXZPos = TryPickQuad(quadXZOffset, gizmoUp, gizmoRight, gizmoForward);
                if (squarePickXZPos is not null) {
                    selectedPositionOverMode = SelectedPositionGizmoMode.XZ;
                    if (Inputs.RawPressedDown(Inputs.LMB)) {
                        selectedPositionMode = SelectedPositionGizmoMode.XZ;
                        selectedDragMargin = _objPos - squarePickXZPos!.Value;
                    }
                }
                /// YZ
                Vector3? squarePickYZPos = TryPickQuad(quadYZOffset, gizmoRight, gizmoUp, gizmoForward);
                if (squarePickYZPos is not null) {
                    selectedPositionOverMode = SelectedPositionGizmoMode.YZ;
                    if (Inputs.RawPressedDown(Inputs.LMB)) {
                        selectedPositionMode = SelectedPositionGizmoMode.YZ;
                        selectedDragMargin = _objPos - squarePickYZPos!.Value;
                    }
                }

                if (Inputs.RawPressedDown(Inputs.LMB)) {
                    if (selectedPositionMode != SelectedPositionGizmoMode.None)
                        isMouseBlocked |= true;
                    selectedDragPos = _objPos;
                    selectedDragRot = _objRot;
                }
                if (Inputs.RawPressed(Inputs.LMB)) {
                    /// Hold
                    if (selectedPositionMode != SelectedPositionGizmoMode.None) {
                        Vector3? pos = null;
                        switch (selectedPositionMode) {
                            case SelectedPositionGizmoMode.X:
                                pos = Raycast.ClosestPointRayToAxis(ray, selectedDragPos, gizmoRight);
                                break;
                            case SelectedPositionGizmoMode.Y:
                                pos = Raycast.ClosestPointRayToAxis(ray, selectedDragPos, gizmoUp);
                                break;
                            case SelectedPositionGizmoMode.Z:
                                pos = Raycast.ClosestPointRayToAxis(ray, selectedDragPos, gizmoForward);
                                break;
                            case SelectedPositionGizmoMode.XY:
                                pos = Raycast.IntersectPlane(ray, selectedDragPos, gizmoForward);
                                break;
                            case SelectedPositionGizmoMode.XZ:
                                pos = Raycast.IntersectPlane(ray, selectedDragPos, gizmoUp);
                                break;
                            case SelectedPositionGizmoMode.YZ:
                                pos = Raycast.IntersectPlane(ray, selectedDragPos, gizmoRight);
                                break;
                        }
                        if (pos is not null) {
                            Vector3 newPosition = pos.Value + selectedDragMargin;
                            if (IsControlHeld()) newPosition = Snap(newPosition, 0.5f);
                            /// Apply the same delta to every selected object.
                            Vector3 delta = newPosition - selectedDragPos;
                            for (int i = 0; i < dragStarts.Count; i++) {
                                DragStart start = dragStarts[i];
                                start.transform.Stop();
                                start.transform.Position = start.position + delta;
                                start.transform.Rotation = start.rotation;
                            }
                        }
                    }
                } else if (Inputs.RawPressedUp(Inputs.LMB)) {
                    /// Release — one undo step for the whole drag
                    selectedPositionMode = SelectedPositionGizmoMode.None;
                    if (isMouseBlocked) {
                        isMouseBlocked = false;
                        CameraEditor.Instance?.UnblockMouse(this);
                    }
                    RecordTransformUndo("pos");
                }

                break;
            case SelectedGizmoMode.Rotation:
                selectedPositionOverMode = SelectedPositionGizmoMode.None;
                UpdateGizmoRotation(rayTrue, ray, tr_obj, _objPos, _dist, suppressSelectionClick);
                break;
            case SelectedGizmoMode.Scale:
                selectedPositionOverMode = SelectedPositionGizmoMode.None;
                UpdateGizmoScale(rayTrue, ray, tr_obj, _objPos, _dist, suppressSelectionClick);
                break;
        }

        if (isMouseBlocked) {
            CameraEditor.Instance?.BlockMouse(this);
        } else {
            CameraEditor.Instance?.UnblockMouse(this);
        }

        Vector3? TryPickCapsule (Vector3 axisDir, float length, float radius) {
            Vector3 segStart = _objPos;
            Vector3 segDir = Vector3.Normalize(axisDir);
            float segLen = _dist*length;
            float capRadius = _dist*radius;

            Vector3 rDir = Vector3.Normalize(ray.Direction);
            Vector3 w0 = ray.Origin - segStart;

            float b = Vector3.Dot(rDir, segDir);
            float d = Vector3.Dot(rDir, w0);
            float e = Vector3.Dot(segDir, w0);
            float denom = 1f - b*b;

            float tRay, tSeg;
            if (MathF.Abs(denom) < 1e-6f) {
                tRay = 0f;
                tSeg = e;
            } else {
                tRay = (b*e - d)/denom;
                tSeg = (e - b*d)/denom;
            }

            tSeg = Math.Clamp(tSeg, 0f, segLen);
            tRay = MathF.Max(tRay, 0f);

            Vector3 pointOnRay = ray.Origin + tRay*rDir;
            Vector3 pointOnSeg = segStart + tSeg*segDir;

            if (Vector3.Distance(pointOnRay, pointOnSeg) <= capRadius) return pointOnSeg;
            return null;
        }
        Vector3? TryPickQuad (Vector3 offset, Vector3 normal, Vector3 axisA, Vector3 axisB) {
            Vector3 quadCenter = _objPos + _dist*offset*_squareSize;
            float halfExtent = _dist*half;
            Vector3? hit = Raycast.IntersectPlane(ray, quadCenter, normal);
            if (hit is null) return null;

            Vector3 local = hit.Value - quadCenter;
            float a = Vector3.Dot(local, axisA);
            float b = Vector3.Dot(local, axisB);

            if (MathF.Abs(a) <= halfExtent && MathF.Abs(b) <= halfExtent) return hit;
            else return null;
        }

        /// Draw
        GL.Viewport(0, 0, (uint)Renderer.Instance.Width, (uint)Renderer.Instance.Height);

        Renderer.GL.Disable(EnableCap.DepthTest);
        Renderer.GL.Disable(EnableCap.CullFace);

        shader.Use();
        shader.SetMatrix4x4(uView, Renderer.Instance.m4x4_View);
        shader.SetMatrix4x4(uProjection, Renderer.Instance.m4x4_Projection);
        shader.SetVector3(uViewPos, Renderer.Instance.Camera.CameraPos);

        /// Mesh selections are outlined by the post-process pass (RendererEditor.DrawSelectionMask);
        /// UI selections still need a screen-space rectangle here.
        DrawRectOutline();
        GL.Disable(EnableCap.DepthTest);
        GL.DepthMask(false);
        /// Re-read the handle position: a drag may have moved the selection this frame, and
        /// in Center mode the bounds middle moves with it.
        gizmoPos = GizmoPosition();
        try {
            switch (selectedGizmoMode) {
                case SelectedGizmoMode.Position:
                    DrawGizmoPosition();
                    break;
                case SelectedGizmoMode.Rotation:
                    DrawGizmoRotation(_objPos, _dist);
                    break;
                case SelectedGizmoMode.Scale:
                    DrawGizmoScale(_objPos, _dist);
                    break;
            }
        } finally {
            GL.DepthMask(true);
        }
    }

    private void DrawGizmoPosition () {
        if (go_selected is null) return;

        Transform tr_obj = go_selected.Transform;
        Vector3 _objPos = gizmoPos;
        float _dist = ViewDistance(_objPos);
        bool isColorSelected;

        GL.Disable(EnableCap.CullFace);
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);

        shader.Use();
        shader.SetMatrix4x4(uView, Renderer.Instance.m4x4_View);
        shader.SetMatrix4x4(uProjection, Renderer.Instance.m4x4_Projection);

        /// Quads are anchored at the transform's *current* position, not the position
        /// cached when the gizmo handlers ran: a moving (animated) object is teleported
        /// by an active drag after that snapshot, and the old cached positions made the
        /// plane handles lag behind the axis arrows, which read the live transform.
        float quadExtent = _dist*_squareSize;
        drawQuad(_objPos + quadExtent*quadXYLocal, quadXYBasis, selectedPositionOverMode == SelectedPositionGizmoMode.XY ? Constants.blueLight : Constants.blue);
        drawQuad(_objPos + quadExtent*quadXZLocal, quadXZBasis, selectedPositionOverMode == SelectedPositionGizmoMode.XZ ? Constants.greenLight : Constants.green);
        drawQuad(_objPos + quadExtent*quadYZLocal, quadYZBasis, selectedPositionOverMode == SelectedPositionGizmoMode.YZ ? Constants.redLight : Constants.red);

        void drawQuad (Vector3 pos, Matrix4x4 basis, Vector3 color) {
            Matrix4x4 m4x4_selected = Matrix4x4.CreateScale(quadExtent)*basis*Matrix4x4.CreateTranslation(pos);
            shader.SetMatrix4x4(uModel, m4x4_selected);
            shader.SetVector3(uColor, color);
            shader.SetFloat(uAlpha, _alphaPlanes);
            AssetsEngine._mesh_PlaneQuad.Draw();
        }

        /// Axes
        Vector3 pos3 = gizmoPos;
        float axisLen = _dist*_axisLength;
        float headSize = _dist*_arrowHeadSize;

        drawAxis(gizmoRight, 0, selectedPositionMode == SelectedPositionGizmoMode.X || selectedPositionOverMode == SelectedPositionGizmoMode.X);
        drawAxis(gizmoUp, 1, selectedPositionMode == SelectedPositionGizmoMode.Y || selectedPositionOverMode == SelectedPositionGizmoMode.Y);
        drawAxis(gizmoForward, 2, selectedPositionMode == SelectedPositionGizmoMode.Z || selectedPositionOverMode == SelectedPositionGizmoMode.Z);

        void drawAxis (Vector3 axis, int axisIndex, bool highlighted) {
            // The line mesh is authored along Z, while Cone.fbx is authored with
            // its tip along +Y. Keep independent source-axis rotations so changing
            // the head mesh never changes the axis line orientation.
            Matrix4x4 lineRot = Matrix4x4.CreateFromQuaternion(RotationFromTo(Vector3.UnitZ, axis));
            Matrix4x4 headRot = Matrix4x4.CreateFromQuaternion(RotationFromTo(Vector3.UnitY, axis));
            shader.SetVector3(uColor, AxisColor(axisIndex, highlighted));
            shader.SetFloat(uAlpha, _alpha);

            /// Line: _mesh_Line spans -1..1 along Z, so scale Z by half length and shift by half length
            Matrix4x4 lineModel = Matrix4x4.CreateScale(headSize*0.12f, headSize*0.12f, axisLen)
                *lineRot*Matrix4x4.CreateTranslation(pos3 + axis*axisLen*0.5f);
            shader.SetMatrix4x4(uModel, lineModel);
            Gizmos._mesh_Line.Draw(PrimitiveType.Lines);

            /// Head at the line end
            Matrix4x4 headModel = Matrix4x4.CreateScale(headSize)
                *headRot*Matrix4x4.CreateTranslation(pos3 + axis*axisLen);
            shader.SetMatrix4x4(uModel, headModel);
            AssetsEngine._mesh_Cone.Draw();
        }
    }

    private void UpdateGizmoRotation (bool rayTrue, Ray ray, Transform transform, Vector3 position, float distance, bool suppressClick) {
        selectedRotationOverMode = SelectedRotationGizmoMode.None;
        if (suppressClick) return;

        float ringRadius = distance*_axisLength;
        float hitTolerance = distance*_axisRadius;
        if (selectedRotationMode == SelectedRotationGizmoMode.None && rayTrue) {
            for (int axisIndex = 0; axisIndex < 3; axisIndex++) {
                Vector3 axis = GetGizmoAxis(axisIndex, transform);
                Vector3? hit = Raycast.IntersectPlane(ray, position, axis);
                if (hit is null) continue;

                Vector3 direction = hit.Value - position;
                if (hitTolerance < MathF.Abs(direction.Length() - ringRadius)) continue;

                SelectedRotationGizmoMode mode = (SelectedRotationGizmoMode)(axisIndex + 1);
                selectedRotationOverMode = mode;
                if (!Inputs.RawPressedDown(Inputs.LMB)) continue;

                selectedRotationMode = mode;
                rotationDragAxis = axis;
                rotationDragStartDirection = Vector3.Normalize(direction);
                rotationDragStart = transform.Rotation;
                rotationDragAngle = 0f;
                isMouseBlocked = true;
                CameraEditor.Instance?.BlockMouse(this);
                break;
            }
        }

        if (selectedRotationMode == SelectedRotationGizmoMode.None) return;
        if (!Inputs.RawPressed(Inputs.LMB)) {
            selectedRotationMode = SelectedRotationGizmoMode.None;
            isMouseBlocked = false;
            CameraEditor.Instance?.UnblockMouse(this);
            /// One undo step for the whole drag.
            RecordTransformUndo("rot");
            return;
        }
        if (!rayTrue) return;

        Vector3? dragHit = Raycast.IntersectPlane(ray, position, rotationDragAxis);
        if (dragHit is null) return;
        Vector3 currentDirection = dragHit.Value - position;
        if (currentDirection.LengthSquared() < 1e-8f) return;
        currentDirection = Vector3.Normalize(currentDirection);

        float frameAngle = MathF.Atan2(
            Vector3.Dot(rotationDragAxis, Vector3.Cross(rotationDragStartDirection, currentDirection)),
            Vector3.Dot(rotationDragStartDirection, currentDirection));
        rotationDragAngle += frameAngle;
        rotationDragStartDirection = currentDirection;

        float appliedAngle = IsControlHeld()
            ? MathF.Round(rotationDragAngle/Mathf.Deg2Rad/15f)*15f*Mathf.Deg2Rad
            : rotationDragAngle;
        Quaternion delta = Quaternion.CreateFromAxisAngle(rotationDragAxis, appliedAngle);
        if (dragStarts.Count == 0) {
            transform.Rotation = Quaternion.Normalize(delta*rotationDragStart);
            return;
        }
        /// Rotate the whole selection by the same delta, each around its own pivot.
        for (int i = 0; i < dragStarts.Count; i++) {
            DragStart start = dragStarts[i];
            start.transform.Rotation = Quaternion.Normalize(delta*start.rotation);
        }
    }

    private void UpdateGizmoScale (bool rayTrue, Ray ray, Transform transform, Vector3 position, float distance, bool suppressClick) {
        selectedScaleOverMode = SelectedScaleGizmoMode.None;
        if (suppressClick) return;

        float length = distance*_axisLength*1.7f;
        float radius = distance*_axisRadius*1.4f;
        float centerRadius = distance*_axisRadius*0.8f;

        /// The centre cube sits where all three axis lines meet, so it is tested first:
        /// otherwise a click on it would start whichever axis happens to pass underneath.
        if (selectedScaleMode == SelectedScaleGizmoMode.None && rayTrue
            && Raycast.IntersectSphere(ray.Origin, ray.Direction, position, centerRadius) is not null) {
            selectedScaleOverMode = SelectedScaleGizmoMode.All;
            if (Inputs.RawPressedDown(Inputs.LMB)) {
                selectedScaleMode = SelectedScaleGizmoMode.All;
                scaleDragStart = transform.LocalScale;
                scaleDragStartMouse = Inputs.MousePos_Window;
                isMouseBlocked = true;
                CameraEditor.Instance?.BlockMouse(this);
            }
        }

        if (selectedScaleMode == SelectedScaleGizmoMode.None && selectedScaleOverMode == SelectedScaleGizmoMode.None && rayTrue) {
            for (int axisIndex = 0; axisIndex < 3; axisIndex++) {
                Vector3 axis = GetGizmoAxis(axisIndex, transform);
                if (TryPickAxis(ray, position, axis, length, radius) is null) continue;

                selectedScaleOverMode = (SelectedScaleGizmoMode)(axisIndex + 2);
                if (!Inputs.RawPressedDown(Inputs.LMB)) continue;

                selectedScaleMode = selectedScaleOverMode;
                scaleDragAxis = axis;
                scaleDragComponent = axisIndex;
                scaleDragStart = transform.LocalScale;
                Vector3? startPoint = Raycast.ClosestPointRayToAxis(ray, position, axis);
                scaleDragStartPosition = startPoint is null ? 0f : Vector3.Dot(startPoint.Value - position, axis);
                isMouseBlocked = true;
                CameraEditor.Instance?.BlockMouse(this);
                break;
            }
        }

        if (selectedScaleMode == SelectedScaleGizmoMode.None) return;
        if (!Inputs.RawPressed(Inputs.LMB)) {
            selectedScaleMode = SelectedScaleGizmoMode.None;
            isMouseBlocked = false;
            CameraEditor.Instance?.UnblockMouse(this);
            /// One undo step for the whole drag.
            RecordTransformUndo("scale");
            return;
        }

        /// Uniform scale reads the pointer in screen space — the axis-free handle has no
        /// line to project onto. 100 pixels of upward drag doubles the size.
        if (selectedScaleMode == SelectedScaleGizmoMode.All) {
            float uniformFactor = 1f + (scaleDragStartMouse.Y - Inputs.MousePos_Window.Y)*0.01f;
            uniformFactor = MathF.Max(0.001f, uniformFactor);
            if (IsControlHeld()) uniformFactor = MathF.Max(0.1f, MathF.Round(uniformFactor/0.1f)*0.1f);
            if (dragStarts.Count == 0) {
                transform.LocalScale = scaleDragStart*uniformFactor;
                return;
            }
            for (int i = 0; i < dragStarts.Count; i++) {
                DragStart start = dragStarts[i];
                start.transform.LocalScale = start.scale*uniformFactor;
            }
            return;
        }

        if (!rayTrue) return;

        Vector3? currentPoint = Raycast.ClosestPointRayToAxis(ray, position, scaleDragAxis);
        if (currentPoint is null) return;
        float currentPosition = Vector3.Dot(currentPoint.Value - position, scaleDragAxis);
        Vector3 scale = scaleDragStart;
        float value = GetComponent(scale, scaleDragComponent) + currentPosition - scaleDragStartPosition;
        if (IsControlHeld()) value = MathF.Round(value/0.1f)*0.1f;
        if (MathF.Abs(value) < 0.001f) value = MathF.CopySign(0.001f, value == 0f ? 1f : value);
        if (dragStarts.Count == 0) {
            transform.LocalScale = SetComponent(scale, scaleDragComponent, value);
            return;
        }
        /// Scale the whole selection by the same factor.
        float startComponent = GetComponent(scaleDragStart, scaleDragComponent);
        bool hasStart = MathF.Abs(startComponent) >= 1e-5f;
        float factor = hasStart ? value/startComponent : 1f;
        for (int i = 0; i < dragStarts.Count; i++) {
            DragStart start = dragStarts[i];
            float component = hasStart
                ? GetComponent(start.scale, scaleDragComponent)*factor
                : value;
            start.transform.LocalScale = SetComponent(start.scale, scaleDragComponent, component);
        }
    }

    private void DrawGizmoRotation (Vector3 position, float distance) {
        shader.Use();
        shader.SetMatrix4x4(uView, Renderer.Instance.m4x4_View);
        shader.SetMatrix4x4(uProjection, Renderer.Instance.m4x4_Projection);
        shader.SetFloat(uAlpha, 1f);

        Matrix4x4 basis = GetGizmoBasis();
        float radius = distance*_axisLength*2;
        for (int axisIndex = 0; axisIndex < 3; axisIndex++) {
            SelectedRotationGizmoMode mode = (SelectedRotationGizmoMode)(axisIndex + 1);
            /// Circle mesh normal is +Y. Rotate that normal onto the target axis.
            Matrix4x4 planeRotation = axisIndex switch {
                0 => Matrix4x4.CreateRotationZ(-MathF.PI*0.5f), /// Y -> X
                1 => Matrix4x4.Identity,                         /// Y -> Y
                _ => Matrix4x4.CreateRotationX(MathF.PI*0.5f),   /// Y -> Z
            };
            Matrix4x4 model = Matrix4x4.CreateScale(radius)*planeRotation*basis*Matrix4x4.CreateTranslation(position);
            shader.SetMatrix4x4(uModel, model);
            shader.SetVector3(uColor, AxisColor(axisIndex, selectedRotationMode == mode || selectedRotationOverMode == mode));
            shader.SetFloat(uAlpha, _alpha);
            Gizmos._mesh_GizmoCircle.Draw(PrimitiveType.Lines);
        }
    }

    private void DrawGizmoScale (Vector3 position, float distance) {
        shader.Use();
        shader.SetMatrix4x4(uView, Renderer.Instance.m4x4_View);
        shader.SetMatrix4x4(uProjection, Renderer.Instance.m4x4_Projection);
        shader.SetFloat(uAlpha, 1f);

        Matrix4x4 basis = GetGizmoBasis();
        float length = distance*_axisLength;
        float handleSize = distance*_axisRadius;
        for (int axisIndex = 0; axisIndex < 3; axisIndex++) {
            SelectedScaleGizmoMode mode = (SelectedScaleGizmoMode)(axisIndex + 2);
            Vector3 axis = GetGizmoAxis(axisIndex, go_selected!.Transform);
            Vector3 color = AxisColor(axisIndex, selectedScaleMode == mode || selectedScaleOverMode == mode);

            Matrix4x4 axisRotation = Matrix4x4.CreateFromQuaternion(RotationFromTo(Vector3.UnitZ, axis));
            Matrix4x4 lineModel = Matrix4x4.CreateScale(handleSize*0.12f, handleSize*0.12f, length)
                *axisRotation*Matrix4x4.CreateTranslation(position + axis*length*0.5f);
            shader.SetMatrix4x4(uModel, lineModel);
            shader.SetVector3(uColor, color);
            shader.SetFloat(uAlpha, _alpha);
            Gizmos._mesh_Line.Draw(PrimitiveType.Lines);

            Matrix4x4 handleModel = Matrix4x4.CreateScale(handleSize)*basis*Matrix4x4.CreateTranslation(position + axis*length);
            shader.SetMatrix4x4(uModel, handleModel);
            AssetsEngine._mesh_Cube.Draw();
        }

        /// Uniform scale: a small cube on the pivot that grows every axis at once.
        shader.SetMatrix4x4(uModel, Matrix4x4.CreateScale(handleSize*0.9f)*basis
            *Matrix4x4.CreateTranslation(position));
        bool centerHighlighted = selectedScaleMode == SelectedScaleGizmoMode.All
            || selectedScaleOverMode == SelectedScaleGizmoMode.All;
        shader.SetVector3(uColor, centerHighlighted ? Constants.yellow : Constants.lightGray);
        shader.SetFloat(uAlpha, _alpha);
        AssetsEngine._mesh_Cube.Draw();
    }

    private Vector3 GetGizmoAxis (int axisIndex, Transform transform) {
        if (selectedGizmoWorldSpace) return axisIndex switch {
            0 => Vector3.UnitX,
            1 => Vector3.UnitY,
            _ => Vector3.UnitZ,
        };
        return axisIndex switch {
            0 => transform.Right,
            1 => transform.Up,
            _ => transform.Forward,
        };
    }

    private Matrix4x4 GetGizmoBasis () => BasisToWorld(
        selectedGizmoWorldSpace ? Vector3.UnitX : go_selected!.Transform.Right,
        selectedGizmoWorldSpace ? Vector3.UnitY : go_selected!.Transform.Up,
        selectedGizmoWorldSpace ? Vector3.UnitZ : go_selected!.Transform.Forward);

    private static Vector3 AxisColor (int axis, bool highlighted) => (axis, highlighted) switch {
        (0, true) => Constants.redLight,
        (1, true) => Constants.greenLight,
        (2, true) => Constants.blueLight,
        (0, false) => Constants.red,
        (1, false) => Constants.green,
        _ => Constants.blue,
    };

    private static Vector3? TryPickAxis (Ray ray, Vector3 origin, Vector3 axis, float length, float radius) {
        Vector3? pointOnAxis = Raycast.ClosestPointRayToAxis(ray, origin, axis);
        if (pointOnAxis is null) return null;
        float alongAxis = Vector3.Dot(pointOnAxis.Value - origin, axis);
        if (alongAxis < 0f || length < alongAxis) return null;

        Vector3 rayDirection = Vector3.Normalize(ray.Direction);
        float alongRay = MathF.Max(0f, Vector3.Dot(pointOnAxis.Value - ray.Origin, rayDirection));
        Vector3 pointOnRay = ray.Origin + alongRay*rayDirection;
        return Vector3.Distance(pointOnRay, pointOnAxis.Value) <= radius ? pointOnAxis : null;
    }

    private static Quaternion RotationFromTo (Vector3 from, Vector3 to) {
        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);
        float dot = Vector3.Dot(from, to);
        if (dot < -0.999999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        Vector3 cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross, 1f + dot));
    }

    private static bool IsControlHeld () => WindowInput.GetKey(Keys.LeftControl) || WindowInput.GetKey(Keys.RightControl);
    private static Vector3 Snap (Vector3 value, float step) => new Vector3(
        MathF.Round(value.X/step)*step,
        MathF.Round(value.Y/step)*step,
        MathF.Round(value.Z/step)*step);
    private static float GetComponent (Vector3 value, int axis) => axis switch {
        0 => value.X,
        1 => value.Y,
        _ => value.Z,
    };
    private static Vector3 SetComponent (Vector3 value, int axis, float component) => axis switch {
        0 => new Vector3(component, value.Y, value.Z),
        1 => new Vector3(value.X, component, value.Z),
        _ => new Vector3(value.X, value.Y, component),
    };

    /// <summary>
    /// Camera-space depth of a world point (+Z = in front in this left-handed setup).
    /// Scaling by depth instead of euclidean camera distance keeps the gizmo the same
    /// size everywhere on screen; the old distance-based scale made it grow at the edges.
    /// </summary>
    private static float ViewDistance (Vector3 position) {
        float depth = Vector3.Transform(position, Renderer.Instance.m4x4_View).Z;
        return MathF.Max(MathF.Abs(depth), 0.05f);
    }

    /// <summary>Screen-space rectangle for UI selections; meshes are outlined in post.</summary>
    private void DrawRectOutline () {
        if (Renderer.Instance.Camera is null) return;
        if (go_selected is null) return;
        if (go_selected.GetComponent<MeshComponent>() is not null) return;

        Engine.Graphics.UI.RectTransform? rect = go_selected.GetComponent<Engine.Graphics.UI.RectTransform>();
        if (rect is not null)
            RectDebugOutline.Draw(rect, Renderer.Instance.Width, Renderer.Instance.Height);
    }


    public static Matrix4x4 BasisToWorld (Vector3 localX, Vector3 localY, Vector3 localZ) {
        return new Matrix4x4(
            localX.X, localX.Y, localX.Z, 0,
            localY.X, localY.Y, localY.Z, 0,
            localZ.X, localZ.Y, localZ.Z, 0,
            0, 0, 0, 1
        );
    }


    /// <summary>
    /// Handle anchor: the primary object's pivot, or (Center mode) the middle of the
    /// selection's combined mesh bounds. Objects without a mesh fall back to their pivot.
    /// </summary>
    public Vector3 GizmoPosition () {
        if (pivotMode == GizmoPivotMode.Pivot || go_selected is null or { Destroyed: true })
            return go_selected?.Transform.Position ?? Vector3.Zero;
        return TryGetSelectionCenter(out Vector3 center) ? center : go_selected.Transform.Position;
    }

    /// <summary>Z: switch between Unity's Pivot and Center handle modes.</summary>
    public void TogglePivotMode () {
        pivotMode = pivotMode == GizmoPivotMode.Pivot ? GizmoPivotMode.Center : GizmoPivotMode.Pivot;
        EditorToast.ShowInfo($"Gizmo: {pivotMode} (F focuses this point)");
    }

    /// <summary>World-space middle of the selection's mesh bounds (pivots for non-meshes).</summary>
    public bool TryGetSelectionCenter (out Vector3 center) {
        Vector3 boundsMin = new(float.MaxValue);
        Vector3 boundsMax = new(float.MinValue);
        bool any = false;

        void Extend (GameObject go) {
            if (go is null or { Destroyed: true }) return;
            MeshComponent? meshComp = go.GetComponent<MeshComponent>();
            if (meshComp?.Mesh is not null) {
                AABB bounds = meshComp.Mesh.LocalAABB.Transformed(go.Transform.GetWorldMatrix());
                boundsMin = Vector3.Min(boundsMin, bounds.Min);
                boundsMax = Vector3.Max(boundsMax, bounds.Max);
            } else {
                boundsMin = Vector3.Min(boundsMin, go.Transform.Position);
                boundsMax = Vector3.Max(boundsMax, go.Transform.Position);
            }
            any = true;
        }

        foreach (GameObject go in selection) Extend(go);
        if (selection.Count == 0) Extend(go_selected);
        center = any ? (boundsMin + boundsMax)*0.5f : Vector3.Zero;
        return any;
    }

    public void SetGizmoMode (SelectedGizmoMode mode) {
        if (selectedGizmoMode == mode) return;
        selectedPositionMode = SelectedPositionGizmoMode.None;
        selectedPositionOverMode = SelectedPositionGizmoMode.None;
        selectedRotationMode = SelectedRotationGizmoMode.None;
        selectedRotationOverMode = SelectedRotationGizmoMode.None;
        selectedScaleMode = SelectedScaleGizmoMode.None;
        selectedScaleOverMode = SelectedScaleGizmoMode.None;
        if (isMouseBlocked) CameraEditor.Instance?.UnblockMouse(this);
        isMouseBlocked = false;
        selectedGizmoMode = mode;
    }

    private void CaptureDragStarts () {
        dragStarts.Clear();
        if (go_selected is null) return;

        if (selection.Count == 0) selection.Add(go_selected);
        foreach (GameObject go in selection) {
            if (go is null or { Destroyed: true }) continue;
            Transform tr = go.Transform;
            dragStarts.Add(new DragStart {
                transform = tr,
                position = tr.Position,
                rotation = tr.Rotation,
                scale = tr.LocalScale,
            });
        }
    }

    /// <summary>Records one undo command for the whole gizmo drag (all selected transforms).</summary>
    private void RecordTransformUndo (string kind) {
        if (dragStarts.Count == 0) return;

        List<DragStart> starts = new(dragStarts.Count);
        List<DragStart> ends = new(dragStarts.Count);
        bool changed = false;
        foreach (DragStart start in dragStarts) {
            DragStart end = new() {
                transform = start.transform,
                position = start.transform.Position,
                rotation = start.transform.Rotation,
                scale = start.transform.LocalScale,
            };
            starts.Add(start);
            ends.Add(end);
            if (start.position != end.position || start.rotation != end.rotation || start.scale != end.scale)
                changed = true;
        }
        if (!changed) return;

        EditorHistory.Record($"gizmo:{go_selected?.Id ?? 0}:{kind}",
            () => ApplyTransformStates(starts),
            () => ApplyTransformStates(ends));
    }

    private static void ApplyTransformStates (List<DragStart> states) {
        foreach (DragStart state in states) {
            if (state.transform.gameObject is { Destroyed: true }) continue;
            state.transform.Position = state.position;
            state.transform.Rotation = state.rotation;
            state.transform.LocalScale = state.scale;
        }
        SceneManager.ActiveScene?.MarkDirty();
    }

    /// <summary>Replaces the selection with <paramref name="go"/> (null clears it).</summary>
    public void UpdateSelected (GameObject? go, bool fromSceneClick = false) {
        /// Selecting a scene object takes the Inspector off an asset file.
        EditorUI.selectedAssetPath = null;
        skipSelectionClick = fromSceneClick && Inputs.RawPressedDown(Inputs.LMB);
        selection.Clear();
        if (go is not null) {
            MeshComponent? meshComp = go.GetComponent<MeshComponent>();
            if (meshComp is not null) go = meshComp.gameObject;
            selection.Add(go);
        }
        ApplyPrimary(go);
        if (fromSceneClick && go is not null) HierarchyTab.Reveal(go);
    }

    /// <summary>Rectangle selection: replaces the selection with every object the drag covered.</summary>
    public void SetSelection (List<GameObject> objects) {
        EditorUI.selectedAssetPath = null;
        selection.Clear();

        GameObject? primary = null;
        foreach (GameObject go in objects) {
            if (go is null or { Destroyed: true }) continue;
            GameObject target = go.GetComponent<MeshComponent>()?.gameObject ?? go;
            if (selection.Contains(target)) continue;
            selection.Add(target);
            primary = target;
        }
        ApplyPrimary(primary);
    }

    /// <summary>Ctrl-click selection: adds or removes <paramref name="go"/>.</summary>
    public void ToggleSelected (GameObject go) {
        EditorUI.selectedAssetPath = null;
        MeshComponent? meshComp = go.GetComponent<MeshComponent>();
        if (meshComp is not null) go = meshComp.gameObject;

        for (int i = 0; i < selection.Count; i++) {
            if (selection[i] != go) continue;

            selection.RemoveAt(i);
            if (go_selected != go) return;
            ApplyPrimary(selection.Count > 0 ? selection[^1] : null);
            return;
        }

        if (selection.Count == 0) {
            selection.Add(go);
            ApplyPrimary(go);
            return;
        }
        selection.Add(go);
        ApplyPrimary(go);
    }

    public bool IsSelected (GameObject go) {
        for (int i = 0; i < selection.Count; i++)
            if (selection[i] == go) return true;
        return false;
    }

    /// <summary>Sets the gizmo anchor object.</summary>
    private void ApplyPrimary (GameObject? go) => go_selected = go;


    public void Dispose () {
    }

}
