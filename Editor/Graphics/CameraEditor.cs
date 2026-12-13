using System.Globalization;
using ImGuiNET;
using Engine;
using Engine.Graphics;
using Engine.Input;
using static Engine.Input.Inputs;

namespace Editor.Graphics;


public sealed class CameraEditor : Camera {
    public CameraEditor () : base() {
        Instance = this;
        SetTransformDefault();
        ApplyCameraOverride();

        Engine.Engine.Instance.de_UpdateAlways += Update;
    }

    /// <summary>
    /// Unattended visual tests frame the scene with ENGINE_CAM="x,y,z;tx,ty,tz".
    /// Ignored when unset or malformed, so normal editor use is unaffected.
    /// </summary>
    private void ApplyCameraOverride () {
        string? value = Environment.GetEnvironmentVariable("ENGINE_CAM");
        if (string.IsNullOrWhiteSpace(value)) return;

        string[] parts = value.Split(';');
        if (parts.Length < 2) return;
        if (!TryParseVector(parts[0], out Vector3 pos) || !TryParseVector(parts[1], out Vector3 target)) return;

        _cameraPos = pos;
        _cameraOrbitCenterPos = target;
        SetTransformDefault();
        Log.log($"editor camera override {pos:F2} -> {target:F2}");
    }

    private static bool TryParseVector (string text, out Vector3 vector) {
        vector = Vector3.Zero;
        string[] values = text.Split(',');
        if (values.Length < 3) return false;
        if (!float.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)) return false;
        if (!float.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)) return false;
        if (!float.TryParse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)) return false;
        vector = new Vector3(x, y, z);
        return true;
    }

    [Hide] new public GameObject gameObject {
        get => _gameObject;
        set => _gameObject = value;
    }
    [Hide] public static CameraEditor? Instance = null;

    [Hide] private float yaw;
    [Hide] private float pitch;

    [Hide] private Vector3 _cameraPos = new Vector3(-2, 3, -10);
    [Hide] private Vector3 _cameraOrbitCenterPos = Vector3.Zero;

    [Hide] public Vector3 cameraPos = Vector3.Zero;
    [Hide] public override Vector3 CameraPos => cameraPos;

    [Hide] public Vector3 _forward => Vector3.Transform(Vector3.UnitZ, GetRotationMatrix());
    [Hide] Vector3 forward;
    [Hide] Vector3 position;
    [Hide] Vector3 worldUp;


    /// Values
    [Hide] private const float _sensetivity = 0.1f;
    [Hide] private const float _sensetivityMultiplier = 0.01f;

    [Hide] private const float _cameraSpeed = 10f;
    [Hide] private const float _cameraSpeedShift = 30f;

    [Hide] private const float _focusGlideSpeed = 10f;
    [Hide] private const float _clickDragThresholdPixels = 5f;
    [Hide] private const float _snapThreshold = 0.001f;

    [Hide] private const float _moveStartSpeedFactor = 1f;
    [Hide] private const float _moveRampUpTime = 2f;
    [Hide] private const float _moveOvershootSpeedFactor = 5f;
    [Hide] private const float _moveMaxHoldTime = 10f;

    [Hide] private const float _zoomSpeed = 0.1f;

    /// <summary>Pitch limit for the editor camera, just short of straight up/down — see the
    /// rotation handler: at exactly ±90° the LookAt basis is singular.</summary>
    [Hide] private const float maxPitch = MathF.PI*0.5f - 0.002f;

    [Hide] private const float _focusTargetDistanceMin = 0f;
    [Hide] private const float _focusTargetDistanceMax = 100f;
    //private float _focusTargetDistance;

    [Hide] private const float dragSpeed = 0.001f;

    [Hide] internal Vector3 cameraOrbitCenterPos = Vector3.Zero;

    [Hide] private float cameraDragStartX;
    [Hide] private float cameraDragStartY;
    [Hide] private bool isCameraDragging;

    /// <summary>Screen-space rectangle selection: LMB press starts a drag, release commits it.</summary>
    [Hide] private Vector2? _selectRectStart;
    [Hide] private Vector2? _selectRectEnd;
    [Hide] private bool _selectRectDragging;

    /// <summary>Ctrl+G follow: the camera keeps its offset to the selected object and
    /// rides it as it moves/animated.</summary>
    [Hide] private bool isFollowing;
    [Hide] private Vector3 followLastPos;
    public bool IsFollowing => isFollowing;

    public void ToggleFollowSelected () {
        if (Gizmos._gizmo_Selected.go_selected is null or { Destroyed: true }) {
            isFollowing = false;
            return;
        }
        isFollowing = !isFollowing;
        if (isFollowing) followLastPos = Gizmos._gizmo_Selected.go_selected.Transform.Position;
    }

    private void FollowSelected () {
        if (!isFollowing) return;
        GameObject? go = Gizmos._gizmo_Selected.go_selected;
        if (go is null or { Destroyed: true }) {
            isFollowing = false;
            return;
        }
        Vector3 pos = go.Transform.Position;
        Vector3 delta = pos - followLastPos;
        followLastPos = pos;
        if (delta.LengthSquared() < 1e-12f) return;

        cameraPos += delta;
        cameraOrbitCenterPos += delta;
        position = CameraPos;
        isFocusing = false;
    }

    [Hide] private bool isFocusing;
    [Hide] private Vector3 focusTargetCameraPos;
    [Hide] private Vector3 focusTargetOrbitCenterPos;

    [Hide] private float moveHoldTime;

    [Hide] private List<object> mouseBlockingObjects = new List<object>();
    [Hide] public bool mouseBlocked => 0 < mouseBlockingObjects.Count;

    public void BlockMouse (object obj) {
        if (!mouseBlockingObjects.Contains(obj))
            mouseBlockingObjects.Add(obj);
    }
    public void UnblockMouse (object obj) {
        if (mouseBlockingObjects.Contains(obj)) 
            mouseBlockingObjects.Remove(obj);
    }


    private void SetTransformDefault () {
        cameraPos = _cameraPos;
        cameraOrbitCenterPos = _cameraOrbitCenterPos;

        NewTransform();
    }
    private void SetTransformMaterialPreview () {
        cameraPos = _cameraPos;
        cameraOrbitCenterPos = new Vector3(0f, 0f, -8f);

        NewTransform();
    }
    private void NewTransform () {
        position = CameraPos;

        Vector3 dir = Vector3.Normalize(cameraOrbitCenterPos - CameraPos);
        yaw = -MathF.Atan2(dir.X, dir.Z);
        pitch = Math.Clamp(MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)), -maxPitch, maxPitch);
        //Matrix4x4 cameraRot = Utils.Matrix4x4FromYawPitchRoll(yaw, pitch, 0f);
        Matrix4x4 cameraRot = GetRotationMatrix();
        forward = Vector3.Transform(Vector3.UnitZ, cameraRot);
        UpdateWorldUp();

        isFocusing = false;
        moveHoldTime = 0f;
    }
    private void UpdateWorldUp () {
        worldUp = MathF.Cos(pitch) < 0 ? -Vector3.UnitY : Vector3.UnitY;
    }


    public void Update () {
        if (SceneManager.ActiveScene is null) return;

        /// While the game view owns input, the editor camera must not rotate, fly or
        /// re-show the pointer — its idle branch calls MouseShow, which would release the
        /// game's mouse lock whenever the scene view happened to be hovered. With the
        /// editor focused the viewport stays navigable during play, like Unity's Scene
        /// view; a drag then locks the pointer itself (LockPointer) without handing the
        /// game its input back.
        if (Engine.Engine.Instance.EngineState == EngineStates.Ready && EditorUI.isGameFocused) return;

        FollowSelected();

        float baseSpeed = RawPressed(Shift) ? _cameraSpeedShift : _cameraSpeed;
        Vector3 cameraPosDelta = Vector3.Zero;
        Matrix4x4 cameraRot = GetRotationMatrix();
        position = CameraPos;
        Engine.Graphics.UI.TextRenderer.AddText($"CameraEditor.position: {position:F2}");

        /// A camera gesture started over the scene keeps control of the pointer even when
        /// it passes over a floating panel — a raw-mode cursor that stopped being updated
        /// used to stay hidden and wedged at the panel's edge. Once no button is held, the
        /// pointer is handed back so the panel becomes clickable again.
        bool cameraGesture = RawPressed(RMB)
            || (RawPressed(Alt) && RawPressed(LMB))
            || RawPressed(CameraDrag);

        /// A rectangle selection still has to commit when the button is released over a
        /// panel or outside the window.
        if (_selectRectStart is not null && RawPressedUp(LMB)) FinishSelectionDrag();

        if (!EditorUI.Instance.isSceneUIHovered && !cameraGesture && !mouseBlocked) {
            focusing();
            if (!Inputs.isMouseVisible) Inputs.MouseShow();
            return;
        }
        if (!EditorUI.Instance.isSceneUIHovered) {
            focusing();
            return;
        }


        float dx = WindowInput.MouseDelta.X;
        float dy = WindowInput.MouseDelta.Y;
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, cameraRot);
        Vector3 right = Vector3.Transform(Vector3.UnitX, cameraRot);
        Vector3 up = Vector3.Transform(Vector3.UnitY, cameraRot);
        float posDeltaL = MathF.Max(0, (cameraOrbitCenterPos - CameraPos).Length());

        if ((RawPressed(LMB) && RawPressed(Alt) || RawPressed(RMB)) && !mouseBlocked) {
            float flipSign = 1f;
            yaw += -dx*_sensetivityMultiplier*_sensetivity*flipSign;
            pitch += -dy*_sensetivityMultiplier*_sensetivity;
            /// Never reach ±90°: there the view direction is parallel to the world up
            /// vector, so LookAt's basis collapses to NaN and every object in the view
            /// disappears or renders as garbage for a frame. WrapAngle also let the
            /// camera keep rotating past vertical while worldUp was only recomputed on
            /// move, so the view flipped upside down mid-orbit; clamping removes both
            /// degenerate states.
            pitch = Math.Clamp(pitch, -maxPitch, maxPitch);

            isFocusing = false;
        }
        

        if (RawPressed(Alt) && RawPressed(LMB) && !mouseBlocked) {
            /// Orbit Rotation
            cameraRot = Mathf.Matrix4x4FromYawPitchRoll(yaw, pitch, 0f);

            float orbitDistance = (CameraPos - cameraOrbitCenterPos).Length();
            if (orbitDistance < 0.01f) orbitDistance = 5f;

            Vector3 offset = Vector3.Transform(Vector3.UnitZ * orbitDistance, cameraRot);
            position = cameraOrbitCenterPos - offset; /// was +offset
            forward = Vector3.Normalize(cameraOrbitCenterPos - position); /// unchanged, now correctly = +offset/|offset| = Transform(UnitZ, rotation) direction
            cameraPos = position;

            LockPointer();
        } else if (RawPressed(RMB) && !mouseBlocked) {
            /// Center Rotation
            cameraRot = Mathf.Matrix4x4FromYawPitchRoll(yaw, pitch, 0f);
            forward = Vector3.Transform(Vector3.UnitZ, cameraRot); /// was -UnitZ
            position = CameraPos;

            float orbitDistance = (cameraOrbitCenterPos - CameraPos).Length();
            if (orbitDistance < 0.01f) orbitDistance = 5f;
            cameraOrbitCenterPos = position + forward * orbitDistance;

            LockPointer();
        } else if (RawPressedDown(CameraDrag) && !mouseBlocked) {
            /// Middle Mouse: drag to pan, clean click (no drag) to focus
            cameraDragStartX = Inputs.MousePos_Window.X;
            cameraDragStartY = Inputs.MousePos_Window.Y;
            isCameraDragging = false;
        } else if (RawPressed(CameraDrag) && !mouseBlocked) {
            float totalDx = Inputs.MousePos_Window.X - cameraDragStartX;
            float totalDy = Inputs.MousePos_Window.Y - cameraDragStartY;
            if (_clickDragThresholdPixels*_clickDragThresholdPixels < totalDx*totalDx + totalDy*totalDy) {
                isCameraDragging = true;
                isFocusing = false;
            }

            cameraPosDelta = posDeltaL*dragSpeed*(-right*dx + up*dy);
            cameraPos += cameraPosDelta;
            cameraOrbitCenterPos += cameraPosDelta;
            position = CameraPos;

            LockPointer();
        } else if (RawPressedUp(CameraDrag) && !mouseBlocked) {
            if (!isCameraDragging) {
                TryFocusOnPoint(Inputs.MousePos_Window.X, Inputs.MousePos_Window.Y, Windows.Window.Size.X, Windows.Window.Size.Y);
            }
        } else {
            forward = Vector3.Transform(Vector3.UnitZ, cameraRot); /// was -UnitZ
            position = CameraPos;

            Inputs.MouseShow();
        }


        /// F frames the selection at whichever anchor the gizmo uses (Z switches Pivot/Center),
        /// so the camera and the handles always agree on the same point — like Unity.
        /// Both stay off while Ctrl/Alt is held (Ctrl+Z must stay Undo, not toggle the anchor)
        /// and while a text field has keyboard focus (typing a Z into a field must not move
        /// the camera; Ctrl+Z inside the field is the widget's own undo).
        bool shortcutModifier = EditorShortcuts.SuppressSceneInput || ImGui.GetIO().WantTextInput;
        if (!shortcutModifier && RawPressedDown(Inputs.CameraFocus) && Gizmos._gizmo_Selected.go_selected is not null)
            FocusAtPoint(Gizmos._gizmo_Selected.GizmoPosition());

        /// Z toggles the tool handle anchor: Pivot (the object origin) or Center (the middle
        /// of the selected meshes' bounds). F then focuses that same point.
        if (!shortcutModifier && RawPressedDown(Inputs.CameraFocusSelection)) Gizmos._gizmo_Selected.TogglePivotMode();

        /// A camera gesture takes over from an in-progress rectangle instead of committing it.
        if (_selectRectStart is not null && (RawPressed(RMB) || RawPressed(Alt)))
            ResetSelectionDrag();

        /// Zoom
        if (WindowInput.WheelDelta != 0) {
            cameraPos += posDeltaL*_zoomSpeed*WindowInput.WheelDelta*forward;
            isFocusing = false;
        }

        if (RawPressedDown(Reset)) SetTransformDefault();
        if (RawPressedDown(CameraFocusMaterial)) SetTransformMaterialPreview();

        /// Select / rectangle select. Selection commits on release: a press-and-drag paints a
        /// screen rectangle and selects everything it touches, while a plain click still picks
        /// the object under the pointer like before.
        if (!EditorUI.Instance.isUIClick) {
            if (RawPressedDown(LMB) && !RawPressed(Alt) && !RawPressed(RMB)
                && !Gizmos._gizmo_Selected.isInteracting) {
                _selectRectStart = Inputs.MousePos;
                _selectRectEnd = _selectRectStart;
                _selectRectDragging = false;
            } else if (_selectRectStart is not null && RawPressed(LMB)) {
                _selectRectEnd = Inputs.MousePos;
                if (!_selectRectDragging) {
                    Vector2 drag = _selectRectEnd.Value - _selectRectStart.Value;
                    if (_clickDragThresholdPixels*_clickDragThresholdPixels < drag.LengthSquared())
                        _selectRectDragging = true;
                }
            } else if (_selectRectStart is not null && RawPressedUp(LMB)) {
                FinishSelectionDrag();
            }
        }

        /// Smoothly glide toward the focus target
        focusing();
        
        /// Move. Ctrl chords belong to editor shortcuts (Ctrl+S saves, Ctrl+Z undoes);
        /// WASD must not also fly the camera while a modifier is held. This runs during
        /// play too: the viewport stays navigable (keys and mouse) like Unity's Scene
        /// view, and once the Game view owns input this whole update is skipped above,
        /// so the game reads WASD and the camera does not.
        if (!RawPressed(Inputs.Ctrl)) {
            if (RawPressed(MoveForward)) cameraPosDelta += forward;
            if (RawPressed(MoveBack)) cameraPosDelta += -forward;
            if (RawPressed(MoveRight)) cameraPosDelta += right;
            if (RawPressed(MoveLeft)) cameraPosDelta += -right;
            if (RawPressed(MoveUp)) cameraPosDelta += up;
            if (RawPressed(MoveDown)) cameraPosDelta += -up;
            move();
        }

        void focusing () {
            if (isFocusing) {
                Vector3 camDelta = focusTargetCameraPos - CameraPos;
                Vector3 orbitDelta = focusTargetOrbitCenterPos - cameraOrbitCenterPos;

                float _t = MathF.Min(1f, _focusGlideSpeed*(float)Time.unscaledDeltaTime);
                cameraPos += camDelta*_t;
                cameraOrbitCenterPos += orbitDelta*_t;

                if (camDelta.LengthSquared() < _snapThreshold*_snapThreshold && orbitDelta.LengthSquared() < _snapThreshold*_snapThreshold) {
                    cameraPos = focusTargetCameraPos;
                    cameraOrbitCenterPos = focusTargetOrbitCenterPos;
                    isFocusing = false;
                }
            }
        }
        void move () {
            if (0.0001f < cameraPosDelta.LengthSquared()) {
                Vector3 moveDirection = Vector3.Normalize(cameraPosDelta);

                bool continuousMovement = moveDirection != Vector3.Zero;
                moveHoldTime = continuousMovement ? moveHoldTime + (float)Time.unscaledDeltaTime : 0f;

                float rampT = Mathf.Clamp(moveHoldTime / _moveRampUpTime, 0f, 1f);
                float speedFactor = Mathf.Lerp(_moveStartSpeedFactor, 1f, rampT);

                if (_moveRampUpTime < moveHoldTime) {
                    float overshootT = Mathf.Clamp(
                        (moveHoldTime - _moveRampUpTime)/(_moveMaxHoldTime - _moveRampUpTime), 0f, 1f);
                    speedFactor = Mathf.Lerp(1f, _moveOvershootSpeedFactor, overshootT);
                }

                cameraPosDelta = moveDirection*baseSpeed*speedFactor*(float)Time.unscaledDeltaTime;
                isFocusing = false;
            } else {
                moveHoldTime = 0f;
            }

            cameraPos += cameraPosDelta;
            cameraOrbitCenterPos += cameraPosDelta;
            UpdateWorldUp();
        }
    }


    /// <summary>
    /// Reserves the pointer for a drag (raw mode), so it does not leave the window while
    /// orbiting or panning. Gameplay stays blocked for the duration through
    /// <see cref="EditorUI.isGameFocused"/>, not through pointer visibility, so the game
    /// does not take the drag for its own input.
    /// </summary>
    private static void LockPointer () => Inputs.MouseHide();


    public override Matrix4x4 GetRotationMatrix () {
        return Mathf.Matrix4x4FromYawPitchRoll(yaw, pitch, 0f);
    }
    public override Matrix4x4 GetViewMatrix () {
        return Matrix4x4.CreateLookAtLeftHanded(position, position + _forward, worldUp);
    }

    private void TryFocusOnPoint (float mouseX, float mouseY, int viewportWidth, int viewportHeight) {
        if (SceneManager.ActiveScene is null) return;

        float? bestT = null;
        if (!GetRayMouse(out Ray ray)) return;

        Raycast.RaycastSceneMesh(SceneManager.ActiveScene, ray, out MeshComponent? hitMesh, out Vector3 hitPos, out Vector3 hitNormal);
        if (hitMesh is not null) {
            bestT = Vector3.Distance(CameraPos, hitPos);
        }

        /// Fallback: ground plane at Y = 0
        if (!bestT.HasValue) {
            float? planeT = Raycast.IntersectPlane(
                ray.Origin, ray.Direction, Vector3.Zero, Vector3.UnitY);
            if (planeT.HasValue) bestT = planeT;
        }
        if (!bestT.HasValue) return;

        Vector3 hitPoint = ray.Origin + ray.Direction * bestT.Value;

        FocusAtPoint(hitPoint);
    }

    public void FocusAtPoint (Vector3 pos) {
        float dist = Vector3.Distance(CameraPos, cameraOrbitCenterPos);
        dist = MathF.Max(_focusTargetDistanceMin, dist);
        dist = MathF.Min(dist, _focusTargetDistanceMax);
        focusTargetOrbitCenterPos = pos;
        focusTargetCameraPos = pos - _forward*dist;
        isFocusing = true;
    }

    /// <summary>Commits the pending press as either a plain pick (no drag) or a rectangle selection.</summary>
    private void FinishSelectionDrag () {
        Vector2 start = _selectRectStart ?? Vector2.Zero;
        Vector2 end = _selectRectEnd ?? Inputs.MousePos;
        bool wasDragging = _selectRectDragging;
        ResetSelectionDrag();

        Scene? scene = SceneManager.ActiveScene;
        if (scene is null) return;

        if (wasDragging) {
            ApplyRectSelection(scene, start, end);
            /// Any selection made in the scene scrolls the Hierarchy to the primary object.
            if (Gizmos._gizmo_Selected.go_selected is GameObject primary) HierarchyTab.Reveal(primary);
            return;
        }

        if (!GetRayMouse(out Ray ray)) return;
        Raycast.RaycastSceneMesh(scene, ray, out MeshComponent? hitMeshComp, out _, out _);
        if (hitMeshComp is not null) {
            if (RawPressed(Inputs.Ctrl)) {
                Gizmos._gizmo_Selected.ToggleSelected(hitMeshComp.gameObject);
                if (Gizmos._gizmo_Selected.IsSelected(hitMeshComp.gameObject))
                    HierarchyTab.Reveal(hitMeshComp.gameObject);
            } else {
                Gizmos._gizmo_Selected.UpdateSelected(hitMeshComp.gameObject, fromSceneClick: true);
            }
        } else if (!RawPressed(Inputs.Ctrl)) {
            Gizmos._gizmo_Selected.UpdateSelected(null);
        }
    }

    private void ResetSelectionDrag () {
        _selectRectStart = null;
        _selectRectEnd = null;
        _selectRectDragging = false;
    }

    /// <summary>Selects every scene mesh whose projected bounds touch the drag rectangle.</summary>
    private static void ApplyRectSelection (Scene scene, Vector2 start, Vector2 end) {
        Vector2 min = Vector2.Min(start, end);
        Vector2 max = Vector2.Max(start, end);
        if ((max - min).LengthSquared() < _clickDragThresholdPixels*_clickDragThresholdPixels) return;

        Vector2 rectMin = EditorUI.Instance._sceneRectMin;
        Vector2 size = EditorUI.Instance.SceneAvail;
        Matrix4x4 viewProj = RendererEditor.Instance.m4x4_View * RendererEditor.Instance.m4x4_Projection;

        List<GameObject> hits = new();
        foreach (GameObject go in scene.GameObjects) {
            if (go is null or { Destroyed: true }) continue;
            MeshComponent? meshComp = go.GetComponent<MeshComponent>();
            if (meshComp?.Mesh is null) continue;

            AABB bounds = meshComp.Mesh.LocalAABB.Transformed(go.Transform.GetWorldMatrix());
            if (BoundsIntersectRect(bounds, viewProj, rectMin, size, min, max)) hits.Add(go);
        }

        Gizmos._gizmo_Selected.SetSelection(hits);
    }

    /// <summary>Projects an AABB and tests the screen footprint against the drag rectangle.</summary>
    private static bool BoundsIntersectRect (AABB bounds, Matrix4x4 viewProj, Vector2 rectMin,
        Vector2 size, Vector2 min, Vector2 max) {
        Vector2 projectedMin = new(float.MaxValue);
        Vector2 projectedMax = new(float.MinValue);
        bool any = false;

        for (int i = 0; i < 8; i++) {
            Vector3 corner = new(
                (i & 1) == 0 ? bounds.Min.X : bounds.Max.X,
                (i & 2) == 0 ? bounds.Min.Y : bounds.Max.Y,
                (i & 4) == 0 ? bounds.Min.Z : bounds.Max.Z);
            if (!TryProjectToScene(corner, viewProj, rectMin, size, out Vector2 projected)) continue;

            projectedMin = Vector2.Min(projectedMin, projected);
            projectedMax = Vector2.Max(projectedMax, projected);
            any = true;
        }

        if (!any) return false;
        return min.X <= projectedMax.X && max.X >= projectedMin.X
            && min.Y <= projectedMax.Y && max.Y >= projectedMin.Y;
    }

    private static bool TryProjectToScene (Vector3 world, Matrix4x4 viewProj, Vector2 rectMin,
        Vector2 size, out Vector2 screen) {
        Vector4 clip = Vector4.Transform(new Vector4(world, 1f), viewProj);
        if (clip.W <= 1e-5f) {
            screen = default;
            return false;
        }

        Vector2 ndc = new Vector2(clip.X/clip.W, clip.Y/clip.W);
        screen = new Vector2(
            rectMin.X + (ndc.X*0.5f + 0.5f)*MathF.Max(size.X, 1f),
            rectMin.Y + (0.5f - ndc.Y*0.5f)*MathF.Max(size.Y, 1f));
        return true;
    }

    /// <summary>Draws the in-progress rectangle; the Scene tab calls this inside an ImGui frame.</summary>
    public void DrawSelectionRect () {
        if (_selectRectStart is not Vector2 start || _selectRectEnd is not Vector2 end || !_selectRectDragging) return;

        /// The band is stored in scene-image pixels (mouse minus the panel origin), but the
        /// draw list works in window coordinates — without the origin it appeared shifted
        /// up-left by the Scene panel's own position.
        start += EditorUI.Instance._sceneRectMin;
        end += EditorUI.Instance._sceneRectMin;
        Vector2 min = Vector2.Min(start, end);
        Vector2 max = Vector2.Max(start, end);
        ImDrawListPtr drawList = ImGui.GetForegroundDrawList();
        drawList.PushClipRect(EditorUI.Instance._sceneRectMin, EditorUI.Instance._sceneRectMax, false);

        Vector4 accent = EditorUIStyle.AccentColor;
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.15f)));
        drawList.AddRect(min, max, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.9f)), 0, ImDrawFlags.None, 1.5f);

        drawList.PopClipRect();
    }


    public override bool GetRayMouse (out Ray ray) {
        //EditorUI.Instance.InputUpdate();
        if (!Inputs.isMouseOver) {
            ray = default;
            return false;
        }

        Vector2 sceneSize = EditorUI.Instance.SceneAvail;
        ray = Raycast.ScreenPointToRay(Inputs.MousePos.X, Inputs.MousePos.Y, (int)sceneSize.X, (int)sceneSize.Y, 
            RendererEditor.Instance.m4x4_View, RendererEditor.Instance.m4x4_Projection);

        //Engine.Graphics.UI.TextRenderer.AddText($"MousePos_Scene: {Inputs.MousePos_Scene.X}, {Inputs.MousePos_Scene.Y}");
        //Engine.Graphics.UI.TextRenderer.AddText($"SceneSize: {sceneSize.X}, {sceneSize.Y}");

        return true;
    }

    /*private void LookAtOrbitCenter () {
        Vector3 offset = cameraOrbitCenterPos - cameraPos;
        float dist = offset.Length();
        if (dist < 0.0001f) return;

        Vector3 forward = offset / dist;

        pitch = MathF.Asin(Utils.Clamp(forward.Y, -1f, 1f));
        float cosPitch = MathF.Cos(pitch);
        yaw = -MathF.Atan2(forward.X / cosPitch, forward.Z / cosPitch);

        cameraRot = Utils.CreateFromYawPitchRoll(yaw, pitch, 0f);
    }*/

}
