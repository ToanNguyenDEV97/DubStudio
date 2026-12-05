using System.Text.Json;
using DubStudio.Core.Models;

namespace DubStudio.Core.Services;

public class WorkspaceService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string AppDataRoot { get; }
    public string ModelsDir { get; }
    public string WorkspacesDir { get; }
    public string ConfigPath { get; }

    public WorkspaceService()
    {
        AppDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DubStudio");
        ModelsDir = Path.Combine(AppDataRoot, "Models");
        WorkspacesDir = Path.Combine(AppDataRoot, "Workspaces");
        ConfigPath = Path.Combine(AppDataRoot, "config.json");

        Directory.CreateDirectory(AppDataRoot);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(WorkspacesDir);
    }

    public AppConfig LoadConfig()
    {
        if (!File.Exists(ConfigPath))
            return new AppConfig();

        try
        {
            var json = File.ReadAllText(ConfigPath);
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
        }
        catch
        {
            return new AppConfig();
        }
    }

    public void SaveConfig(AppConfig config)
    {
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(ConfigPath, json);
    }

    public string CreateProjectWorkspace(out string projectId)
    {
        projectId = $"proj_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}";
        var dir = Path.Combine(WorkspacesDir, projectId);
        Directory.CreateDirectory(Path.Combine(dir, "audio"));
        Directory.CreateDirectory(Path.Combine(dir, "keyframes"));
        Directory.CreateDirectory(Path.Combine(dir, "tts_segments"));
        return dir;
    }

    public void SaveProject(ProjectData project)
    {
        var path = Path.Combine(project.WorkspaceDir, "project.json");
        var json = JsonSerializer.Serialize(project, JsonOptions);
        File.WriteAllText(path, json);
    }

    public ProjectData LoadProject(string workspaceDir)
    {
        var path = Path.Combine(workspaceDir, "project.json");
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<ProjectData>(json, JsonOptions)
               ?? throw new InvalidOperationException("Không đọc được project.json.");
    }
}
