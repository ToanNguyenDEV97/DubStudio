using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DubStudio.Engines.Providers;

public record OllamaStatus(
    bool IsInstalled,
    bool IsServerRunning,
    string? ExePath,
    List<string> InstalledModels);

public static class OllamaLocalManager
{
    public const string DefaultHost = "http://127.0.0.1:11434";
    private const string InstallerUrl = "https://ollama.com/download/OllamaSetup.exe";

    private static readonly HttpClient QuickHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly HttpClient TransferHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly object ProcessLock = new();
    private static Process? _managedServerProcess;

    static OllamaLocalManager()
    {
        TransferHttp.DefaultRequestHeaders.UserAgent.ParseAdd("DubStudio/1.0");
    }

    /// <summary>
    /// Tự tìm ollama.exe tại các vị trí cài đặt chuẩn trên Windows (không phụ thuộc PATH của PowerShell).
    /// </summary>
    public static string? FindOllamaExe()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ollama", "ollama.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local", "Programs", "Ollama", "ollama.exe")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        // Quét thêm trong biến môi trường PATH hiện hành
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), "ollama.exe");
                if (File.Exists(full))
                    return full;
            }
            catch { }
        }

        return null;
    }

    public static bool IsInstalled => FindOllamaExe() != null;

    public static async Task<bool> IsServerRunningAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await QuickHttp.GetAsync($"{DefaultHost}/api/tags", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<List<string>> GetInstalledModelsAsync(CancellationToken ct = default)
    {
        var result = new List<string>();
        try
        {
            using var resp = await QuickHttp.GetAsync($"{DefaultHost}/api/tags", ct);
            if (!resp.IsSuccessStatusCode) return result;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out var n))
                    {
                        var name = n.GetString();
                        if (!string.IsNullOrWhiteSpace(name))
                            result.Add(name);
                    }
                }
            }
        }
        catch { }

        return result;
    }

    public static async Task<OllamaStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var exe = FindOllamaExe();
        bool running = await IsServerRunningAsync(ct);
        var models = running ? await GetInstalledModelsAsync(ct) : new List<string>();
        return new OllamaStatus(exe != null || running, running, exe, models);
    }

    /// <summary>
    /// Đảm bảo máy chủ Ollama đang lắng nghe ở cổng 11434; nếu chưa chạy thì tự khởi động ẩn.
    /// </summary>
    public static async Task EnsureServerRunningAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (await IsServerRunningAsync(ct))
            return;

        var exe = FindOllamaExe();
        if (exe == null)
            throw new FileNotFoundException(
                "Máy chưa cài Ollama. Hãy vào Cài đặt AI → tab Mô hình AI → bấm 'Cài Ollama (1 chạm)'.");

        progress?.Report("Đang khởi động dịch vụ Ollama chạy nền...");

        lock (ProcessLock)
        {
            if (_managedServerProcess == null || _managedServerProcess.HasExited)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "serve",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                _managedServerProcess = Process.Start(psi);
            }
        }

        for (int i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsServerRunningAsync(ct))
                return;
            await Task.Delay(500, ct);
        }

        throw new TimeoutException("Không thể khởi động máy chủ Ollama sau 15 giây (cổng 11434 không phản hồi).");
    }

    /// <summary>
    /// Tải và cài đặt ngầm OllamaSetup.exe vào %LocalAppData%\Programs\Ollama (không cần quyền Admin).
    /// </summary>
    public static async Task InstallOllamaAsync(
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "DubStudio_OllamaSetup");
        Directory.CreateDirectory(tempDir);
        var installerPath = Path.Combine(tempDir, "OllamaSetup.exe");
        var partPath = installerPath + ".part";

        try
        {
            progress?.Report((1, "Đang kết nối tải bộ cài chính thức OllamaSetup.exe..."));
            using (var resp = await TransferHttp.GetAsync(InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? -1;
                long downloaded = 0;

                await using var net = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = File.Create(partPath);

                var buf = new byte[131072];
                int read;
                var lastReport = DateTime.UtcNow;

                while ((read = await net.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), ct);
                    downloaded += read;

                    var now = DateTime.UtcNow;
                    if ((now - lastReport).TotalMilliseconds >= 150)
                    {
                        lastReport = now;
                        double dlRatio = total > 0 ? Math.Clamp((double)downloaded / total, 0, 1) : 0;
                        double uiPct = 1 + dlRatio * 74; // 1% -> 75%
                        string msg = total > 0
                            ? $"Đang tải OllamaSetup.exe · {dlRatio * 100:0.0}% ({downloaded / 1048576.0:0.0} / {total / 1048576.0:0.0} MB)"
                            : $"Đang tải OllamaSetup.exe · {downloaded / 1048576.0:0.0} MB";
                        progress?.Report((uiPct, msg));
                    }
                }
            }

            File.Move(partPath, installerPath, overwrite: true);
            progress?.Report((78, "Đang cài đặt ngầm Ollama vào máy (chờ 15–30 giây)..."));

            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/VERYSILENT /NORESTART /SUPPRESSMSGBOXES",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Không khởi chạy được trình cài đặt OllamaSetup.exe.");

            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0 && FindOllamaExe() == null)
                throw new InvalidOperationException($"Trình cài đặt Ollama thoát với mã lỗi {proc.ExitCode}.");

            progress?.Report((92, "Đang khởi chạy dịch vụ Ollama..."));
            await EnsureServerRunningAsync(null, ct);
            progress?.Report((100, "Đã cài đặt và khởi chạy Ollama thành công!"));
        }
        finally
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            try { if (File.Exists(installerPath)) File.Delete(installerPath); } catch { }
        }
    }

    /// <summary>
    /// Tải model trực tiếp qua API /api/pull của Ollama và báo phần trăm thực tế lên ProgressBar.
    /// </summary>
    public static async Task PullModelAsync(
        string modelName,
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            throw new ArgumentException("Tên model không được để trống.");

        await EnsureServerRunningAsync(
            new Progress<string>(m => progress?.Report((2, m))),
            ct);

        progress?.Report((3, $"Đang kết nối tải model {modelName}..."));

        var payload = JsonSerializer.Serialize(new { name = modelName.Trim(), stream = true });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{DefaultHost}/api/pull")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using var resp = await TransferHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Ollama từ chối tải {modelName} (HTTP {(int)resp.StatusCode}): {errBody}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var errProp))
                throw new InvalidOperationException($"Lỗi tải model {modelName}: {errProp.GetString()}");

            string status = root.TryGetProperty("status", out var stProp) ? stProp.GetString() ?? "" : "";
            long total = root.TryGetProperty("total", out var totProp) && totProp.TryGetInt64(out var t) ? t : 0;
            long completed = root.TryGetProperty("completed", out var cmpProp) && cmpProp.TryGetInt64(out var c) ? c : 0;

            if (total > 0)
            {
                double pct = Math.Clamp(completed * 100.0 / total, 0, 99.5);
                progress?.Report((pct, $"Đang tải {modelName} · {pct:0.0}% ({completed / 1048576.0:0.0} / {total / 1048576.0:0.0} MB)"));
            }
            else if (!string.IsNullOrWhiteSpace(status))
            {
                double pct = status.Contains("success", StringComparison.OrdinalIgnoreCase) ? 100 : 98;
                progress?.Report((pct, $"{modelName}: {status}"));
            }
        }

        progress?.Report((100, $"Đã tải xong model {modelName} và sẵn sàng dịch offline!"));
    }

    public static async Task DeleteModelAsync(string modelName, CancellationToken ct = default)
    {
        await EnsureServerRunningAsync(null, ct);
        var payload = JsonSerializer.Serialize(new { name = modelName.Trim() });
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"{DefaultHost}/api/delete")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var resp = await QuickHttp.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Chỉ tắt tiến trình ollama serve do chính DubStudio khởi chạy khi đóng ứng dụng.
    /// </summary>
    public static void Shutdown()
    {
        lock (ProcessLock)
        {
            try
            {
                if (_managedServerProcess != null && !_managedServerProcess.HasExited)
                    _managedServerProcess.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                _managedServerProcess?.Dispose();
                _managedServerProcess = null;
            }
        }
    }
}