# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this repo is

A C# game engine and its ImGui editor, built directly on Silk.NET (OpenGL 4.0 / GLFW / OpenAL), Newtonsoft.Json, BepuPhysics and AssimpNet. Target is `net10.0`; nullable and unsafe code are enabled. This is not MonoGame, Unity, or a wrapper framework.

The solution `Engine.slnx` contains two **libraries**:

- `Engine/Engine.csproj` — runtime: windowing, renderer, scene/component model, assets, serialization, physics, audio, input.
- `Editor/Editor.csproj` — optional editor layer (ImGui dockspace, hierarchy, inspector, explorer, scene view, gizmos, build tab).

Neither project is runnable. The runnable host is the sibling repo **`D:\_workspace\VS\EngineGame`** (the base test game and editor host), whose `EngineGame.csproj` references both projects and calls `GameLauncher.Run(...)`. `Editor/Editor.cs` has a commented-out `Main`; `Editor` is intentionally `OutputType=Library`.

Unused/stale: `Engine.MonoGame/` is a legacy MonoGame renderer not referenced by the solution; `ScratchInspect/` contains only build artifacts; `Engine/Tests/` is empty.

## Build and run

Run all commands from this directory (`D:\_workspace\VS\Engine`) with the game repo checked out next to it at `D:\_workspace\VS\EngineGame`.

```bash
# Build the engine + editor libraries (this is also the only compile check; there are no tests)
dotnet build Engine.slnx

# Build the game/editor host
dotnet build ../EngineGame/EngineGame/EngineGame.csproj

# Run the game (normal gameplay)
dotnet run --project ../EngineGame/EngineGame/EngineGame.csproj

# Run the editor (engine starts paused, ImGui UI shown)
dotnet run --project ../EngineGame/EngineGame/EngineGame.csproj -- -editor

# Editor with an allocated console window and a specific start scene
dotnet run --project ../EngineGame/EngineGame/EngineGame.csproj -- -editor -console -scene SceneMaterials
```

Launch flags are parsed in `Engine/EngineLaunchOptions.cs` and `Engine/Utils/ArgsUtils.cs`:

- `-editor` — editor mode; renderer becomes `RendererEditor`, `EditorUI` loads, engine starts in `Paused`.
- `-console` — calls Win32 `AllocConsole` so `Log.log` output is visible.
- `-scene <name|path>` — start scene; a bare name resolves under the project root's `Scenes/` or `src/Scenes/`.
- `-project <dir>` — override the project root used for asset/data resolution.
- `-engine_material_grid` — draw the renderer's white-sphere material test grid (off by default; it ignores scene materials).

Publishing is driven by the editor's **Build tab** (`Editor/Graphics/Tabs/GameBuilder.cs`), which runs `dotnet publish -c Release -r <rid> -p:GameBuild=true` into a staging folder and rearranges the output. `GAME_BUILD` removes the Editor project reference and sets `Packaged = true`; packaged builds load assemblies/native libs from `libs/` (`GameLauncher` handles the resolution).

## Architecture

### Startup and frame loop

- `GameLauncher.Run` (`Engine/GameLauncher.cs`) resolves the project root, editor/packaged mode and start scene, then constructs `Engine` (`Engine/Engine.cs`).
- `Engine.Init` initializes crash handling, logging, time, JSON, input data, and the Silk window. The Silk `Load` event calls `OnLoad`, which creates the renderer (`EditorRenderer` in editor mode, otherwise `Renderer`), then `Physics`, `ComponentsManager`, `SceneManager`, `AudioManager`, and finally loads the start scene.
- `Engine.OnUpdate` order: input → close/nav requests → pause toggle → `Time.Update`. When `Ready`: `Update()` (`ComponentsManager.Update` → `IUpdate` components, then `de_Update`, reflection action scripts, `de_UpdateAlways`, `de_AfterUpdate`), then fixed-step loops (`Physics.FixedUpdate`, `ComponentsManager.FixedUpdate`). When paused, only `de_UpdateAlways` runs. Then `de_Render` → `de_LateUpdate`.
- Renderer stages (see the comment and `Render()` in `Engine/Graphics/Renderer.cs`): camera matrices → shadow maps → post-process begin → skybox → opaque scene (instanced) → SSAO → transparent → post-process (tonemap/FXAA) → `de_DrawPostScene`/`de_DrawAfterPostProcess` → `de_DrawUI`.
- Subsystems hook into frame phases through `de_*` delegates (`Renderer.de_PreRender`, `de_DrawUI`, etc.) rather than calling each other directly. Prefer a delegate hook over modifying `Engine`/`Renderer` when adding a feature.

### Scene / component model

- `Scene` owns only root `GameObject`s; child objects are owned through `Transform.Children`. `SceneManager.ActiveScene` is the sole active scene; `Scene.Load` unloads all scenes first, so loading is destructive.
- Every `GameObject` has a `Transform`; other behavior is in `Component`s. `GameObject.AddComponent<T>()` registers with `ComponentsManager`, which discovers all concrete `Component` subclasses across loaded assemblies at startup — adding a new component class in the engine, editor or game assembly requires no registration list, but an unregistered type throws.
- Opt-in lifecycle interfaces: `IAwake`, `IStart`, `IUpdate`, `IFixedUpdate`, `IDrawRaw`, `IUpdateAtFreeze` (runs while paused; used by editor/UI). `Script` (`Engine/Scene/Components/Script.cs`) is the base class for serialized user scripts.
- `IActionScript` implementations (`IActionScript_Start/FixedUpdate/Update/Exit`) are constructed once per type by reflection and run globally each frame with no GameObject ownership (`Engine/lib/Reflection/ReflectionActionScripts.cs`). Game code uses both this and `Script` components.
- Destruction is deferred: `GameObject.Destroy()` enqueues; `GameObject.Flush()` (hooked to `de_UpdateAlways`) does `DestroyImmediate`. Never mutate `Scene.GameObjects` or `Transform.Children` while iterating — editor code in particular queues mutations and applies them after traversal.
- Managers are singletons from `Singleton<T>` (`CreateSingleton()` / `Instance`): `SceneManager`, `ComponentsManager`, `Physics`, `AssetsEngine`, `Renderer`, `AudioManager`, `EditorUI`. Use `X.Instance` after initialization.

### Serialization (scenes and prefabs)

Scenes/prefabs do **not** use Newtonsoft's object graph serialization. `Engine/lib/Prefab.cs` writes a flat format:

```json
{ "Roots": [0, 3], "Objects": [ { "$id": 0, "Type": "GameObject", ... }, ... ] }
```

Objects reference each other with `$ref`, so hierarchy, components and asset references stay index-based. `Scene.Save/Load` and `Prefab.Save/Load` are the entry points. The `Json` class is for settings and other ordinary JSON files.

Rules for fields on components/scripts:

- Public **fields** serialize automatically. `[JsonIgnore]` excludes a field. Private fields do not serialize.
- Public **properties** serialize only when marked `[JsonProperty]`.
- Inspector attributes (`[Hide]`, `[Readonly]`, `[Range]`, `[ChangeStep]`, `[WrapRotation]`, `[WrapFloat]`, `[DrawColor]`, `[InspectorName]`, `[Order]`, `[Separator]`, `[Raw]`, `[Ref]`) affect presentation only; they do not control serialization.
- `Transform`/`GameObject` references and assets are special-cased into `$ref`s. Asset fields normally store their `"src/..."` path string; assets without a `Path` are inlined as extra `Objects` entries.
- Loading is three-pass: instantiate everything, fill all fields (firing `IOnLoaded`), then add to scene and register components (`OnAdd` fires immediately, `Awake`/`Start` on the next update). Do not rely on constructor-time scene/component access.
- `Scene.Save` is a no-op when `!IsDirty` (except chunk sidecars). Editing code calls `Scene.MarkDirty()` / `MarkDirtyIfEditing()`.

### Assets and paths

- `Dirs` (`Engine/lib/Dirs.cs`) defines the layout. `Dirs.AssetsPath` is `<ProjectRoot>/src` (falling back to `<exe>/src`); `Dirs.Data` is `<ProjectRoot>/Data`; `Dirs.Scenes` prefers `<ProjectRoot>/Scenes`, then `Game/Scenes`, then `src/Scenes`.
- Project root is detected by walking up from the working directory/exe for `Game.csproj`, or a folder containing both `src/` and `Data/`; `-project` overrides. In the EngineGame setup the game repo root is the project root, so the game's `src/` wins over the engine's default copy.
- `Assets.Load<T>` (`Engine/lib/Assets.cs`) caches by `Type + path`, ref-counts, and supports Mesh (`fbx/obj`), Material, Shader, Texture, HdrTexture, ShaderRaw, FontRaw, AudioClip, Scene, GameObject. Asset paths are project-relative `src/...`.
- `AssetsEngine`'s static constructor creates default shaders/materials/meshes and registers them under `builtin:Name`; it also writes some shader/material files to `src/` on construction. `Asset.Path` is the identity used by serialized scenes.
- Persistent/non-asset files (settings, `EditorLastScene.txt`, terrain packs) belong under `Dirs.Data`, not `src`.

### Editor

- `EditorUI` (`Editor/Graphics/EditorUI.cs`) owns the ImGui controller and draws into the engine's framebuffer; `RendererEditor` renders the scene view and gizmos. `CameraEditor` is the editor camera and is not a scene GameObject.
- Tabs auto-register: any concrete `IEditorTab` class (in `Editor/Graphics/Tabs/`) is discovered by reflection in `EditorTabs.RegisterTabs`; visibility is persisted in `EditorTabs.ini` next to the executable. There is no hard-coded tab list. Add a new tab by adding a class with a `Name`, `isActive` and `Draw()`.
- The Inspector is mostly reflective (`EditorUI.DrawComponent`), driven by the attributes above. Selection is stored in `Gizmos._gizmo_Selected`; scene picking uses `Raycast.RaycastSceneMesh`.
- Publishing logic lives entirely in `GameBuilder` (no UI code) so it can also be called from a CLI or tests; `BuildTab` is just the UI around it.

## Conventions

- `Engine` has `ImplicitUsings` disabled; `Editor` and the game enable it. `Editor` and `EngineGame` define `global using System.Numerics`; engine files import namespaces explicitly.
- Folder `Engine/Inputs` uses `namespace Engine.Input` (singular). UI code is `Engine.Graphics.UI`.
- `Engine` and `Editor` both use namespaced `Engine`, `Engine.Graphics`, `Editor.Graphics`, etc.; game code uses `Game`.
- Logging goes through `Log.log(...)` (`LogType`); `CrashHandler.Init` writes crash details. Errors in action scripts are caught and logged per script.
- Build output warnings are expected (nullable and unreachable-code warnings in `AudioManager`, `Inputs`, `LOD`); do not treat them as new failures.
