using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DubStudio.Engines.Providers;

public record VieNeuInstallStatus(
    bool IsInstalled,
    bool IsRunning,
    long TotalBytes,
    string ActiveProfile,
    string RootDir);

public static class VieNeuSidecarManager
{
    private const string UvWindowsZipUrl =
        "https://github.com/astral-sh/uv/releases/latest/download/uv-x86_64-pc-windows-msvc.zip";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };
    private static readonly SemaphoreSlim LifecycleLock = new(1, 1);

    private static Process? _serverProcess;
    private static string _runningProfile = string.Empty;
    private static int _runningPort = 18765;

    static VieNeuSidecarManager()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("DubStudio/1.0");
    }

    public static string GetRootDir(string appDataRoot) => Path.Combine(appDataRoot, "vieneu");
    public static string GetUvExePath(string appDataRoot) => Path.Combine(GetRootDir(appDataRoot), "bin", "uv.exe");
    public static string GetVenvDir(string appDataRoot) => Path.Combine(GetRootDir(appDataRoot), ".venv");
    public static string GetPythonExePath(string appDataRoot) => Path.Combine(GetVenvDir(appDataRoot), "Scripts", "python.exe");
    public static string GetScriptPath(string appDataRoot) => Path.Combine(GetRootDir(appDataRoot), "sidecar_server.py");
    public static string GetHfCacheDir(string appDataRoot) => Path.Combine(GetRootDir(appDataRoot), "hf_cache");
    public static string GetBaseUrl(int port) => $"http://127.0.0.1:{port}";

    public static (string Mode, string Precision) ParseProfile(string? profile) =>
        (profile ?? "v3turbo-fp32").Trim().ToLowerInvariant() switch
        {
            "v3turbo-int8" => ("v3turbo", "int8"),
            "v3nano" => ("v3nano", "fp32"),
            _ => ("v3turbo", "fp32")
        };

    public static VieNeuInstallStatus GetStatus(string appDataRoot)
    {
        var root = GetRootDir(appDataRoot);
        var py = GetPythonExePath(appDataRoot);
        var marker = Path.Combine(root, ".installed_ok");

        bool installed = File.Exists(py) && File.Exists(marker);
        bool running = _serverProcess is { HasExited: false };

        long bytes = 0;
        if (Directory.Exists(root))
        {
            try
            {
                bytes = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length);
            }
            catch { }
        }

        return new VieNeuInstallStatus(installed, running, bytes, _runningProfile, root);
    }

    /// <summary>
    /// Cài đặt tự động 1 chạm: tải uv portable -> tạo Python 3.11 riêng -> cài gói vieneu (torch-free ONNX) -> tải trước model.
    /// </summary>
    public static async Task InstallAsync(
        string appDataRoot,
        string profile = "v3turbo-fp32",
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        Shutdown();

        var root = GetRootDir(appDataRoot);
        var binDir = Path.Combine(root, "bin");
        var pyStoreDir = Path.Combine(root, "python");
        var hfCacheDir = GetHfCacheDir(appDataRoot);

        Directory.CreateDirectory(root);
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(pyStoreDir);
        Directory.CreateDirectory(hfCacheDir);

        // 1. Tải uv.exe portable (không cần Python có sẵn trên Windows)
        var uvExe = GetUvExePath(appDataRoot);
        if (!File.Exists(uvExe))
        {
            progress?.Report((5, "Đang tải công cụ quản lý môi trường uv portable (~15 MB)..."));
            var zipPath = Path.Combine(binDir, "uv.zip");
            await DownloadFileAsync(UvWindowsZipUrl, zipPath, p =>
                progress?.Report((5 + p * 0.15, $"Đang tải uv portable... {p:0}%")), ct);

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var entry = archive.Entries.FirstOrDefault(e =>
                    e.Name.Equals("uv.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("Không tìm thấy uv.exe trong gói tải về.");
                entry.ExtractToFile(uvExe, overwrite: true);
            }
            File.Delete(zipPath);
        }

        var envVars = BuildIsolatedEnv(root, pyStoreDir, hfCacheDir);

        // 2. Tạo môi trường ảo Python 3.11 cô lập
        var venvDir = GetVenvDir(appDataRoot);
        var pythonExe = GetPythonExePath(appDataRoot);
        if (!File.Exists(pythonExe))
        {
            progress?.Report((25, "Đang thiết lập Python 3.11 độc lập (chỉ tải 1 lần duy nhất)..."));
            await RunCommandAsync(uvExe, new[] { "venv", "--python", "3.11", venvDir }, root, envVars,
                line => progress?.Report((35, $"Thiết lập Python: {TrimLog(line)}")), ct);
        }

        // 3. Cài đặt gói vieneu bản CPU/ONNX (không kéo PyTorch nặng máy)
        progress?.Report((45, "Đang cài đặt thư viện VieNeu-TTS v3 (ONNX Runtime, không cần PyTorch)..."));
        await RunCommandAsync(uvExe, new[] { "pip", "install", "--python", pythonExe, "--upgrade", "vieneu" },
            root, envVars,
            line => progress?.Report((62, $"Cài đặt VieNeu: {TrimLog(line)}")), ct);

        // 4. Ghi script sidecar HTTP server
        WriteSidecarScript(GetScriptPath(appDataRoot));

        // 5. Khởi tạo trước model để tải sẵn trọng số từ Hugging Face ngay lúc cài đặt
        var (mode, precision) = ParseProfile(profile);
        progress?.Report((75, $"Đang tải trọng số mô hình VieNeu ({mode} / {precision}) từ Hugging Face..."));
        string initArgs = mode == "v3turbo"
            ? $"mode='{mode}', precision='{precision}'"
            : $"mode='{mode}'";
        string warmupCode =
            $"from vieneu import Vieneu; " +
            $"tts = Vieneu({initArgs}); " +
            $"print('VOICES_READY:', len(tts.list_preset_voices()))";

        await RunCommandAsync(pythonExe, new[] { "-c", warmupCode }, root, envVars,
            line => progress?.Report((88, $"Tải model: {TrimLog(line)}")), ct);

        await File.WriteAllTextAsync(Path.Combine(root, ".installed_ok"), $"{DateTime.Now:O}|{profile}", ct);
        progress?.Report((100, "Cài đặt VieNeu-TTS v3 hoàn tất — sẵn sàng tạo giọng offline!"));
    }

    public static void Uninstall(string appDataRoot)
    {
        Shutdown();
        var root = GetRootDir(appDataRoot);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    /// <summary>
    /// Đảm bảo tiến trình sidecar HTTP đang chạy đúng profile & port, tự khởi động nếu chưa mở.
    /// </summary>
    public static async Task<string> EnsureRunningAsync(
        string appDataRoot,
        string profile,
        int port,
        CancellationToken ct = default)
    {
        await LifecycleLock.WaitAsync(ct);
        try
        {
            var normalizedProfile = string.IsNullOrWhiteSpace(profile) ? "v3turbo-fp32" : profile.Trim().ToLowerInvariant();
            int safePort = port is >= 1024 and <= 65000 ? port : 18765;

            if (_serverProcess is { HasExited: false } &&
                _runningProfile == normalizedProfile &&
                _runningPort == safePort &&
                await CheckHealthAsync(safePort, ct))
            {
                return GetBaseUrl(safePort);
            }

            ShutdownInternal();

            var pythonExe = GetPythonExePath(appDataRoot);
            if (!File.Exists(pythonExe))
                throw new InvalidOperationException(
                    "Chưa cài đặt VieNeu-TTS v3. Hãy mở Cài đặt AI → tab Mô hình và bấm 'Cài đặt VieNeu-TTS v3'.");

            var scriptPath = GetScriptPath(appDataRoot);
            WriteSidecarScript(scriptPath);

            var root = GetRootDir(appDataRoot);
            var (mode, precision) = ParseProfile(normalizedProfile);

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(safePort.ToString());
            psi.ArgumentList.Add("--mode");
            psi.ArgumentList.Add(mode);
            psi.ArgumentList.Add("--precision");
            psi.ArgumentList.Add(precision);

            foreach (var kv in BuildIsolatedEnv(root, Path.Combine(root, "python"), GetHfCacheDir(appDataRoot)))
                psi.Environment[kv.Key] = kv.Value;

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var errorTail = new StringBuilder();
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data) && errorTail.Length < 2000)
                    errorTail.AppendLine(e.Data);
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _serverProcess = proc;
            _runningProfile = normalizedProfile;
            _runningPort = safePort;

            // Chờ model nạp vào RAM (tối đa 90 giây cho lần nạp đầu hoặc tải thiếu file)
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                    throw new InvalidOperationException(
                        $"VieNeu-TTS Sidecar dừng đột ngột (code {proc.ExitCode}):\n{errorTail}");

                if (await CheckHealthAsync(safePort, ct))
                    return GetBaseUrl(safePort);

                await Task.Delay(350, ct);
            }

            ShutdownInternal();
            throw new TimeoutException($"VieNeu-TTS Sidecar không phản hồi sau 90 giây.\n{errorTail}");
        }
        finally
        {
            LifecycleLock.Release();
        }
    }

    public static void Shutdown()
    {
        LifecycleLock.Wait();
        try { ShutdownInternal(); }
        finally { LifecycleLock.Release(); }
    }

    private static void ShutdownInternal()
    {
        try
        {
            if (_serverProcess is { HasExited: false })
                _serverProcess.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            _serverProcess?.Dispose();
            _serverProcess = null;
            _runningProfile = string.Empty;
        }
    }

    private static async Task<bool> CheckHealthAsync(int port, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var resp = await Http.GetAsync($"{GetBaseUrl(port)}/health", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, string> BuildIsolatedEnv(string root, string pyStoreDir, string hfCacheDir) => new()
    {
        ["UV_PYTHON_INSTALL_DIR"] = pyStoreDir,
        ["UV_CACHE_DIR"] = Path.Combine(root, "uv_cache"),
        ["HF_HOME"] = hfCacheDir,
        ["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1",
        ["PYTHONUTF8"] = "1",
        ["PYTHONIOENCODING"] = "utf-8"
    };

    private static async Task DownloadFileAsync(string url, string dest, Action<double> onPct, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? -1;

        await using var net = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = File.Create(dest);
        var buf = new byte[65536];
        long readTotal = 0;
        int read;
        while ((read = await net.ReadAsync(buf, ct)) > 0)
        {
            await fs.WriteAsync(buf.AsMemory(0, read), ct);
            readTotal += read;
            if (total > 0) onPct(Math.Clamp(readTotal * 100.0 / total, 0, 100));
        }
    }

    private static async Task RunCommandAsync(
        string exe,
        string[] args,
        string workingDir,
        Dictionary<string, string> envVars,
        Action<string>? onLine,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var kv in envVars) psi.Environment[kv.Key] = kv.Value;

        using var proc = new Process { StartInfo = psi };
        var stderr = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) onLine?.Invoke(e.Data); };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                if (stderr.Length < 4000) stderr.AppendLine(e.Data);
                onLine?.Invoke(e.Data);
            }
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Lỗi chạy lệnh '{Path.GetFileName(exe)}' (code {proc.ExitCode}):\n{stderr}");
    }

    private static string TrimLog(string line)
    {
        var s = line.Trim();
        return s.Length > 72 ? s[..72] + "..." : s;
    }

    /// <summary>
    /// Ghi script Python sidecar không cần thêm thư viện ngoài ngoài gói vieneu (dùng http.server tích hợp sẵn).
    /// Hỗ trợ GET /health, GET /v1/voices và POST /v1/audio/speech chuẩn OpenAI.
    /// </summary>
    private static void WriteSidecarScript(string scriptPath)
    {
        const string pyCode = """
import argparse
import json
import os
import tempfile
import threading
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from vieneu import Vieneu

parser = argparse.ArgumentParser()
parser.add_argument("--port", type=int, default=18765)
parser.add_argument("--mode", default="v3turbo")
parser.add_argument("--precision", default="fp32")
args = parser.parse_args()

kwargs = {"mode": args.mode}
if args.mode == "v3turbo":
    kwargs["precision"] = args.precision

tts = Vieneu(**kwargs)
infer_lock = threading.Lock()

class Handler(BaseHTTPRequestHandler):
    def log_message(self, format, *a):
        pass

    def _send_json(self, code, payload):
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path == "/health":
            self._send_json(200, {"status": "ok", "mode": args.mode, "precision": args.precision})
            return

        if self.path == "/v1/voices":
            try:
                voices = [{"label": lbl, "id": vid} for lbl, vid in tts.list_preset_voices()]
                self._send_json(200, {"voices": voices})
            except Exception as ex:
                self._send_json(500, {"error": str(ex)})
            return

        self._send_json(404, {"error": "not_found"})

    def do_POST(self):
        if self.path != "/v1/audio/speech":
            self._send_json(404, {"error": "not_found"})
            return

        try:
            length = int(self.headers.get("Content-Length", "0"))
            body = json.loads(self.rfile.read(length).decode("utf-8"))
            text = (body.get("input") or "").strip()
            voice = (body.get("voice") or "").strip()
            ref_audio = (body.get("ref_audio") or "").strip()
            ref_text = (body.get("ref_text") or "").strip()

            if not text:
                self._send_json(400, {"error": "empty_input"})
                return

            with infer_lock:
                if ref_audio and os.path.exists(ref_audio):
                    call_args = {"ref_audio": ref_audio, "denoise": True}
                    if ref_text:
                        call_args["ref_text"] = ref_text
                    audio = tts.infer(text, **call_args)
                else:
                    audio = tts.infer(text, voice=voice or "Phạm Tuyên")

                fd, tmp_wav = tempfile.mkstemp(suffix=".wav")
                os.close(fd)
                try:
                    tts.save(audio, tmp_wav)
                    with open(tmp_wav, "rb") as f:
                        wav_bytes = f.read()
                finally:
                    if os.path.exists(tmp_wav):
                        os.remove(tmp_wav)

            self.send_response(200)
            self.send_header("Content-Type", "audio/wav")
            self.send_header("Content-Length", str(len(wav_bytes)))
            self.end_headers()
            self.wfile.write(wav_bytes)
        except Exception as ex:
            traceback.print_exc()
            self._send_json(500, {"error": str(ex)})

server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
print(f"VIENEU_READY:{args.port}", flush=True)
server.serve_forever()
""";
        File.WriteAllText(scriptPath, pyCode, new UTF8Encoding(false));
    }
}