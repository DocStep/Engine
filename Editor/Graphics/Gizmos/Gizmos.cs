using Silk.NET.OpenGL;
using Engine.Graphics;
using static Engine.AssetsEngine;
using static Engine.Graphics.Shader;
using Shader = Engine.Graphics.Shader;

namespace Editor.Graphics;


public static class Gizmos {
    static Gizmos () {
        //Renderer.Instance.de_GizmosDraw += DrawGizmos;
        GL = Renderer.GL;
        _gizmo_Selected = new GizmoSelected();

        /// Selection points into the active scene; a scene change destroys those objects,
        /// so the stale reference (and its gizmo) has to be dropped with the scene.
        SceneManager.de_SceneChanged += () => {
            _gizmo_Selected.UpdateSelected(null);
            /// Undo commands captured values/objects from the replaced scene.
            EditorHistory.Clear();
        };

        //_sh_DepthClear = new Graphics.Shader(Assets.LoadText("src/Shaders/DepthClear_Vertex.shader"),
        //Assets.LoadText("src/Shaders/DepthClear_Fragment.shader"), "DepthClear");

        _mat_GizmosGreen = new Material(_sh_Unlit) {
            Pass = RenderPass.Transparent,
            Face = RenderFace.Both,
            DepthWrite = false,
        };
        _mat_GizmosGreen.SetVector3(uColor, Constants.green);
        _mat_GizmosGreen.SetFloat(uAlpha, 0.5f);

        _mat_GizmosGreen_Instanced = new Material(_sh_Unlit_Instanced) {
            Pass = RenderPass.Transparent,
            Face = RenderFace.Both,
            DepthWrite = false,
        };
        _mat_GizmosGreen_Instanced.SetVector3(uColor, Constants.green);
        _mat_GizmosGreen_Instanced.SetFloat(uAlpha, 0.5f);

        _mat_GizmoWireframe = new Material(_sh_Unlit) {
            Pass = RenderPass.Transparent,
            Face = RenderFace.Both,
            DepthWrite = false,
        };
        _mat_GizmoWireframe.SetVector3(uColor, Constants.black);
        _mat_GizmoWireframe.SetFloat(uAlpha, 0.1f);

        _sh_GizmoGrid = new Shader("src/Shaders/Gizmos/Grid_Vertex.shader", 
            "src/Shaders/Gizmos/Grid_Fragment.shader", "Grid", isLit: false);
        _mat_GizmoGrid = new Material(_sh_GizmoGrid) {
            Pass = RenderPass.Transparent,
            Face = RenderFace.Both,
            DepthWrite = false,
        };
        _mat_GizmoGrid.SetVector3(uColor, Constants.lightGray);
        _mat_GizmoGrid.SetFloat(uAlpha, 0.5f);
        _mat_GizmoGrid.SetFloat(uRadius, 100f);
        _mat_GizmoGrid.SetFloat(uFade, 10f);

        _sh_GizmoAxisLine = new Shader("src/Shaders/Gizmos/AxisLine_Vertex.shader", 
            "src/Shaders/Gizmos/AxisLine_Fragment.shader", "AxisLine", isLit: false);
        _mat_GizmoAxisLine = new Material(_sh_GizmoAxisLine) {
            Pass = RenderPass.Transparent,
            Face = RenderFace.Both,
            DepthWrite = false,
        };
        _mat_GizmoAxisLine.SetFloat(uAlpha, 0.5f);
        _mat_GizmoAxisLine.SetFloat(uRadius, 100f);
        _mat_GizmoAxisLine.SetFloat(uFade, 10f);

        _sh_GizmoAxis = new Shader("src/Shaders/Gizmos/Axis_Vertex.shader", 
            "src/Shaders/Gizmos/Axis_Fragment.shader", "Axis", isLit: false);
        _mat_GizmoAxis = new Material(_sh_GizmoAxis) {
            Pass = RenderPass.Transparent,
            Face = RenderFace.Both,
            DepthWrite = false,
        };
        _mat_GizmoAxis.SetFloat(uAlpha, 0.5f);
        _mat_GizmoAxis.SetFloat(uRadius, 100f);
        _mat_GizmoAxis.SetFloat(uFade, 10f);

        _mat_GizmoSun = new Material(_sh_Unlit) {
            Pass = RenderPass.Transparent,
            Face = RenderFace.Both,
            DepthWrite = false,
        };
        _mat_GizmoSun.SetVector3(uColor, Constants.yellow);
        _mat_GizmoSun.SetFloat(uAlpha, 0.5f);

        _mesh_CubeWireframe = new Mesh(Cube.GenerateWireframe());
        _mesh_SphereWireframe = new Mesh(Sphere.GenerateWireframe());
        _mesh_CapsuleWireframe = new Mesh(Capsule.GenerateWireframe());

        _mesh_GridWireframe = new Mesh(Engine.Graphics.Plane.GenerateWireframe(size: Constants._gridScale,
            divisions: (int)(Constants._gridScale*Constants._gridDivisionScale)));
        _mesh_PlaneWireframe = new Mesh(Engine.Graphics.Plane.GenerateWireframe());

        _mesh_Line = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Line.obj"))!;
        _mesh_AxesWireframe = new Mesh(Axes.GenerateWireframe());
        _mesh_GizmoCircle = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Circle.obj"))!;
        _mesh_Arrow3D = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Arrow3D.fbx"))!;
        _mesh_Arrow3DHead = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Arrow3DHead.fbx"))!;
    }

    static Gfx GL = null!;

    public readonly static Mesh _mesh_CubeWireframe = null!;
    public readonly static Mesh _mesh_SphereWireframe = null!;
    public readonly static Mesh _mesh_CapsuleWireframe = null!;

    public readonly static Mesh _mesh_Line = null!;
    public readonly static Mesh _mesh_GizmoCircle = null!;
    public readonly static Mesh _mesh_GridWireframe = null!;
    public readonly static Mesh _mesh_PlaneWireframe = null!;
    public readonly static Mesh _mesh_AxesWireframe = null!;
    public readonly static Mesh _mesh_Arrow3D = null!;
    public readonly static Mesh _mesh_Arrow3DHead = null!;

    public readonly static Shader _sh_GizmoGrid = null!;
    public readonly static Shader _sh_GizmoAxis = null!;
    public readonly static Shader _sh_GizmoAxisLine = null!;
    //public readonly static Graphics.Shader _sh_DepthClear = null!;

    public readonly static Material _mat_GizmoGrid = null!;
    public readonly static Material _mat_GizmoAxis = null!;
    public readonly static Material _mat_GizmoAxisLine = null!;
    public readonly static Material _mat_GizmosGreen = null!;
    public readonly static Material _mat_GizmosGreen_Instanced = null!;
    public readonly static Material _mat_GizmoWireframe = null!;
    public readonly static Material _mat_GizmoSun = null!;

    public readonly static GizmoSelected _gizmo_Selected = null!;

    /// Scene gizmo visibility, exposed in the Graphics tab. The master switch is
    /// Constants.drawGizmos (it also gates component/collider gizmos).
    public static bool drawSelected = true;
    /// <summary>
    /// Selection outline (the ring around selected meshes). It is a screen-space overlay, not a
    /// post-processing effect, so it keeps its own switch and stays independent of the PP effects
    /// menu and the post-processing master toggle.
    /// </summary>
    public static bool drawSelectionOutline = true;
    public static bool drawGrid = true;
    public static bool drawWorldAxes = true;
    public static bool drawSun = true;
    public static bool drawOrientationWidget = true;


    public static void Draw () {
        if (Renderer.Instance.Camera is null) {
            Log.log($"No {nameof(Camera)} found");
            return;
        }
        if (!Constants.drawGizmos) return;

        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        //Renderer.Instance.de_GizmosDraw?.Invoke();

        GLDebug.DrawAll();

        if (drawSelected) _gizmo_Selected.Draw();
        if (drawGrid) GizmoGrid();
        if (drawWorldAxes) GizmoAxes();
        if (drawSun) GizmoSun();

        /// UI Layer — separate camera/viewport
        if (drawOrientationWidget) DrawGizmoAxesWidget();
    }
    public static void SetUniforms (Shader shader, bool depthTest = true, bool depthWrite = true) {
        if (Renderer.Instance.Camera is null) return;

        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        GL.Disable(EnableCap.CullFace);

        if (depthTest) GL.Enable(EnableCap.DepthTest);
        else GL.Disable(EnableCap.DepthTest);

        /// The ray-traced path leaves non-default depth state behind; without pinning the
        /// function here the grid/axes would pass "always" and draw on top of the scene.
        GL.DepthFunc(DepthFunction.Lequal);

        GL.DepthMask(depthWrite);

        Renderer.Instance.SetSceneUniformsUnlit(shader, Renderer.Instance.Camera.CameraPos);
    }

    private static void GizmoGrid () {
        if (Renderer.Instance.Camera is null) return;

        Vector3 pos = Renderer.Instance.Camera.CameraPos;

        Mesh mesh = _mesh_GridWireframe;
        Material material = _mat_GizmoGrid;
        Shader shader = material.shader;
        shader.Use();
        // The grid is a transparent overlay; it must not replace scene depth or
        // subsequent gizmo axes will be clipped/fragmented by the grid plane.
        SetUniforms(shader, depthTest: true, depthWrite: false);
        material.Apply();

        Matrix4x4 model = Matrix4x4.CreateTranslation(new Vector3(pos.X - pos.X%(1f/Constants._gridDivisionScale),
            0, pos.Z - pos.Z%(1f/Constants._gridDivisionScale)));
        shader.SetMatrix4x4(uModel, model);

        shader.SetVector3(uCameraPos, pos);
        mesh.Draw(PrimitiveType.Lines);
    }

    //static void GizmoGridPre () => GL.DepthRange(0.0001, 1);
    //static void GizmoGridPost () => GL.DepthRange(0, 1);

    private static void GizmoAxes () {
        if (Renderer.Instance.Camera is null) return;

        Vector3 pos = Renderer.Instance.Camera.CameraPos;
        float halfPi = MathF.PI/2f;

        Mesh mesh = _mesh_Line;
        Material material = _mat_GizmoAxisLine;
        Shader shader = material.shader;
        shader.Use();
        SetUniforms(shader, depthTest: true, depthWrite: false);
        material.Apply();

        GL.DepthRange(0, 0.99999f);
        shader.SetVector3(uCameraPos, pos);

        /// X Red
        Matrix4x4 model = Matrix4x4.CreateScale(Constants._gridScale*Vector3.One)*Matrix4x4.CreateRotationY(halfPi);
        shader.SetMatrix4x4(uModel, model);
        mesh.Draw(PrimitiveType.Lines);

        /// Y Green
        model = Matrix4x4.CreateScale(Constants._gridScale*Vector3.One)*Matrix4x4.CreateRotationX(-halfPi);
        shader.SetMatrix4x4(uModel, model);
        mesh.Draw(PrimitiveType.Lines);

        /// Z Blue
        model = Matrix4x4.CreateScale(Constants._gridScale*Vector3.One);
        shader.SetMatrix4x4(uModel, model);
        mesh.Draw(PrimitiveType.Lines);

        GL.DepthRange(0, 1);
    }
    private static void DrawGizmoAxesWidget () {
        Camera? camera = Renderer.Instance.Camera;
        if (camera is null) return;

        const int gizmoSize = 90;
        const int gizmoMargin = 16;

        int windowWidth = Windows.Window.Size.X;
        int windowHeight = Windows.Window.Size.Y;

        int gizmoX = windowWidth - gizmoSize - gizmoMargin;
        int gizmoY = windowHeight - gizmoSize - gizmoMargin;

        Matrix4x4 rotation = camera.GetRotationMatrix();
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, rotation);
        Vector3 up = Vector3.Transform(Vector3.UnitY, rotation);
        Vector3 gizmoCamPos = -forward*5f;
        Matrix4x4 gizmoView = Matrix4x4.CreateLookAtLeftHanded(gizmoCamPos, Vector3.Zero, up);
        float aspect = Windows.Window.Size.X/(float)Windows.Window.Size.Y;
        Matrix4x4 gizmoProjection = Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(
            camera.FOV/180*MathF.PI, aspect, camera.Near, camera.Far);


        GL.Viewport(gizmoX, gizmoY, (uint)gizmoSize, (uint)gizmoSize);
        GL.Clear(ClearBufferMask.DepthBufferBit);

        GL.Disable(EnableCap.DepthTest);

        GL.Enable(EnableCap.ScissorTest);
        GL.Scissor(gizmoX, gizmoY, (uint)gizmoSize, (uint)gizmoSize);
        GL.Disable(EnableCap.ScissorTest);

        _sh_GizmoAxis.Use();
        _sh_GizmoAxis.SetMatrix4x4(uView, gizmoView);
        _sh_GizmoAxis.SetMatrix4x4(uProjection, gizmoProjection);
        _sh_GizmoAxis.SetMatrix4x4(uModel, Matrix4x4.CreateScale(0.002f));

        _mesh_AxesWireframe.Draw(PrimitiveType.Lines);

        GL.Enable(EnableCap.DepthTest);
        GL.Viewport(Windows.Window.Size);
    }
    /*private static Material mat_GizmoCameraOrbitCenter = new Material() { Color = new Vector3(0.5f, 0.5f, 0.5f), Alpha = 0.2f, };
    private static void GizmoCameraOrbitCenter () {
        if (CameraEditor.Instance is null) return;

        float dist = (CameraEditor.Instance.cameraOrbitCenterPos - Camera.Instance.cameraPos).Length();

        Renderer.Instance.AddRenderInfo(new RenderInfo() {
            pos = CameraEditor.Instance.cameraOrbitCenterPos,
            scale = Vector3.One*cameraOrbitCenterRadius*dist*0.01f,
            mesh = _mesh_Sphere,
            shader = _sh_Unlit,
            pass = RenderPass.Gizmo,
            depthWrite = false,
            material = mat_GizmoCameraOrbitCenter,
        });
    }*/

    private static void GizmoSun () {
        for (int s = 0; s < Lighting.SunLights.Count; s++) {
            SunLight sun = Lighting.SunLights[s];

            Mesh mesh = _mesh_Arrow3D;
            Material material = _mat_GizmoSun;
            Shader shader = material.shader;
            shader.Use();
            SetUniforms(shader, depthTest: true, depthWrite: true);
            material.Apply();

            Matrix4x4 model = Mathf.QuaternionToMatrix(sun.Rotation)*Matrix4x4.CreateTranslation(sun.Position);
            shader.SetMatrix4x4(uModel, model);
            shader.SetVector3(uColor, sun.Color);
            mesh.Draw(PrimitiveType.Triangles);
        }
    }


    internal static void Dispose () {
        _mesh_CubeWireframe.Dispose();
        _mesh_SphereWireframe.Dispose();
        _mesh_CapsuleWireframe.Dispose();

        _mesh_GridWireframe.Dispose();
        _mesh_PlaneWireframe.Dispose();
        _mesh_AxesWireframe.Dispose();

        _mesh_GizmoCircle.Dispose();
        _mesh_Arrow3D.Dispose();

        _sh_GizmoGrid.Dispose();
        _sh_GizmoAxis.Dispose();
    }

}
