using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ImGuiNET;

namespace Editor.Graphics;


/// <summary>Editor tab for publishing the game. UI only; the work is done by <see cref="GameBuilder"/>.</summary>
public class BuildTab : IEditorTab {

    private const int MaxOutputLines = 500;

    private readonly GameBuilder _builder = new();
    private readonly ConcurrentQueue<string> _pendingOutput = new();
    private readonly List<string> _outputLines = new();
    private string _projectPath = GameBuilder.FindProjectFile();
    private string _outputPath = string.Empty;
    private string _runtimeIdentifier = RuntimeInformation.RuntimeIdentifier;
    private string _startScene = "SceneMaterials";
    private bool _frameworkDependent = true;
    private BuildType _buildType = BuildType.Grouped;
    private string? _settingsWarning;
    private volatile bool _showBuildLogs;
    private volatile string _status = "Ready";
    private volatile bool _isPublishing;

    public string Name { get; set; } = "Build";
    public bool isActive { get; set; } = true;


    public BuildTab () {
        _builder.StatusChanged += status => _status = status;
        _builder.OutputReceived += line => {
            if (_showBuildLogs)
                _pendingOutput.Enqueue(line);
        };

        if (!string.IsNullOrEmpty(_projectPath))
            _outputPath = Path.Combine(Path.GetDirectoryName(_projectPath)!, "Build");

        try {
            _outputPath = GameBuilder.LoadOutputPath(_projectPath) ?? _outputPath;
            _startScene = GameBuilder.LoadStartScene(_projectPath) ?? _startScene;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _settingsWarning = $"Could not load the last build settings: {ex.Message}";
        }
    }


    public void Draw () {
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);
        EditorUI.DrawTabContext(this);

        ImGui.BeginDisabled(_isPublishing);
        ImGui.InputText("Game project (.csproj)", ref _projectPath, 1024);
        ImGui.InputText("Output directory", ref _outputPath, 1024);
        ImGui.InputText("Runtime identifier", ref _runtimeIdentifier, 128);
        ImGui.InputText("Start scene", ref _startScene, 512);
        ImGui.Checkbox("Framework-dependent (.NET runtime required)", ref _frameworkDependent);
        int buildTypeIndex = (int)_buildType;
        string[] buildTypeNames = { "None", "Grouped", "Single file" };
        if (ImGui.Combo("Build type", ref buildTypeIndex, buildTypeNames, buildTypeNames.Length))
            _buildType = (BuildType)buildTypeIndex;
        if (ImGui.Button("Publish Game"))
            StartPublish();
        ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button("Open Build Folder"))
            OpenBuildFolder();
        ImGui.SameLine();
        ImGui.BeginDisabled(_isPublishing);
        if (ImGui.Button("Run (trace)"))
            StartTraceRun();
        ImGui.EndDisabled();
        ImGui.SameLine();
        bool showLogs = _showBuildLogs;
        if (ImGui.Checkbox("Show build logs", ref showLogs))
            _showBuildLogs = showLogs;

        if (_settingsWarning is not null)
            ImGui.TextWrapped(_settingsWarning);
        ImGui.TextWrapped($"Status: {_status}");

        while (_pendingOutput.TryDequeue(out string? line)) {
            _outputLines.Add(line);
            if (_outputLines.Count > MaxOutputLines)
                _outputLines.RemoveAt(0);
        }

        if (_showBuildLogs) {
            ImGui.BeginChild("##BuildOutput", new Vector2(0, 0));
            foreach (string line in _outputLines)
                ImGui.TextWrapped(line);
            ImGui.EndChild();
        } else {
            _outputLines.Clear();
        }

        ImGui.End();
    }


    private void StartPublish () {
        if (!GameBuilder.TryCreateRequest(_projectPath, _outputPath, _runtimeIdentifier, _buildType,
                _startScene, _frameworkDependent, out BuildRequest? request, out string error)) {
            _status = error;
            return;
        }

        while (_pendingOutput.TryDequeue(out _)) { }
        _outputLines.Clear();
        _settingsWarning = null;
        RememberOutputPath(request.ProjectPath, request.OutputPath);
        RememberStartScene(request.ProjectPath, request.StartScene);

        _isPublishing = true;
        _status = "Starting publish...";
        _ = RunPublishAsync(request);
    }


    private async Task RunPublishAsync (BuildRequest request) {
        try {
            BuildResult result = await _builder.PublishAsync(request);
            _status = result.Message;
        } catch (Exception ex) {
            // Last line of defence: this task is fire-and-forget, so an escaped exception would vanish silently.
            _status = $"Publish crashed: {ex.Message}";
        } finally {
            _isPublishing = false;
        }
    }


    private void StartTraceRun () {
        if (string.IsNullOrWhiteSpace(_projectPath) || string.IsNullOrWhiteSpace(_outputPath)) {
            _status = "Set the project and output directory first.";
            return;
        }

        _isPublishing = true;
        _status = "Running the game for 5s...";
        _ = RunTraceAsync(_projectPath, _outputPath);
    }


    private async Task RunTraceAsync (string projectPath, string outputPath) {
        try {
            BuildResult result = await GameBuilder.RunWithTraceAsync(projectPath, outputPath);
            _status = result.Message;
        } catch (Exception ex) {
            _status = $"Run crashed: {ex.Message}";
        } finally {
            _isPublishing = false;
        }
    }


    private void OpenBuildFolder () {
        BuildResult result = GameBuilder.OpenOutputFolder(_outputPath);
        _status = result.Message;
        if (result.Success)
            RememberOutputPath(_projectPath, Path.GetFullPath(_outputPath));
    }


    private void RememberOutputPath (string projectPath, string outputPath) {
        try {
            GameBuilder.SaveOutputPath(projectPath, outputPath);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _settingsWarning = $"Could not remember the build path: {ex.Message}";
        }
    }


    private void RememberStartScene (string projectPath, string startScene) {
        try {
            GameBuilder.SaveStartScene(projectPath, startScene);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _settingsWarning = $"Could not remember the start scene: {ex.Message}";
        }
    }

}