using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace AvatarForge.Core;

public sealed class AvatarForgeApiServer : IDisposable
{
    public const int DefaultPort = 19000;

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly AvatarWorkspaceManager _mgr;
    private readonly string _host;
    private readonly int _port;

    public string BaseUrl => $"http://{_host}:{_port}";
    public AvatarWorkspaceManager Manager => _mgr;

    public AvatarForgeApiServer(AvatarWorkspaceManager mgr, string host = "127.0.0.1", int port = DefaultPort)
    {
        _mgr = mgr;
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _port = port;
        _listener.Prefixes.Add($"http://{_host}:{_port}/");
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }

    public void Dispose() { Stop(); _cts.Dispose(); }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(ctx), ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["Access-Control-Allow-Origin"] = "*";
        res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
        if (req.HttpMethod == "OPTIONS") { res.StatusCode = 204; res.Close(); return; }

        string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        try
        {
            if (req.HttpMethod == "GET" && path == "/") { await WriteHtmlAsync(res, LoadWebUi()); return; }
            if (req.HttpMethod == "GET" && path == "/api/health")
            {
                var s = _mgr.GetSummary();
                await WriteJsonAsync(res, new
                {
                    status = "ok",
                    service = "avatar-forge",
                    version = "0.2.1",
                    supportedFormats = new[] { "vrm", "glb", "xwear", "xavatar", "bvh" },
                    workspace = s.WorkspacePath,
                    avatars = s.AvatarCount,
                    motionClips = s.MotionClipCount,
                    checkpoints = s.CheckpointCount
                });
                return;
            }
            if (req.HttpMethod == "GET" && path == "/api/workspace") { await WriteJsonAsync(res, _mgr.GetSummary()); return; }
            if (req.HttpMethod == "GET" && path == "/api/assets") { await WriteJsonAsync(res, new { assets = _mgr.GetAssets() }); return; }
            if (req.HttpMethod == "POST" && path == "/api/seed")
            {
                int added = _mgr.SeedStarterKit();
                await WriteJsonAsync(res, new { added, assets = _mgr.GetAssets() });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/rig/create")
            {
                var body = await ReadJsonAsync<RigCreateReq>(req) ?? new RigCreateReq();
                var (asset, audit) = _mgr.CreateCanonicalStarterAvatar(body.Name ?? "Haven_Companion_VRM");
                await WriteJsonAsync(res, new { asset, audit });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/rig/audit")
            {
                var body = await ReadJsonAsync<PathReq>(req) ?? throw new ArgumentException("Invalid audit payload.");
                if (string.IsNullOrWhiteSpace(body.Path)) throw new ArgumentException("path is required.");
                var (asset, audit) = _mgr.ImportAndAuditAvatar(body.Path);
                await WriteJsonAsync(res, new { asset, audit });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/rig/convert")
            {
                var body = await ReadJsonAsync<ConvertReq>(req) ?? throw new ArgumentException("Invalid convert payload.");
                if (string.IsNullOrWhiteSpace(body.Path)) throw new ArgumentException("path is required.");
                var (asset, report) = _mgr.ConvertAvatarFormat(body.Path, body.TargetFormat ?? "vrm", body.OutputPath);
                await WriteJsonAsync(res, new { asset, report });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/visemes/text")
            {
                var body = await ReadJsonAsync<VisemeTextReq>(req) ?? new VisemeTextReq();
                var timeline = VisemeExpressionEngine.SynthesizeTextToVisemes(body.Text ?? "Hello Haven, ready to render!", body.Fps ?? 30);
                await WriteJsonAsync(res, new { timeline });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/visemes/wav")
            {
                var body = await ReadJsonAsync<PathReq>(req) ?? throw new ArgumentException("Invalid wav payload.");
                if (string.IsNullOrWhiteSpace(body.Path)) throw new ArgumentException("path is required.");
                var timeline = VisemeExpressionEngine.AnalyzeWavToVisemes(body.Path, 30);
                await WriteJsonAsync(res, new { timeline });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/train")
            {
                var cfg = await ReadJsonAsync<AvatarTrainConfig>(req) ?? new AvatarTrainConfig();
                var aflats = Directory.GetFiles(_mgr.Paths.CacheDir, "*.aflat").ToList();
                if (aflats.Count == 0) { _mgr.SeedStarterKit(); aflats = Directory.GetFiles(_mgr.Paths.CacheDir, "*.aflat").ToList(); }
                var result = AvatarMotionTrainer.TrainMotionFlow(_mgr.Paths, aflats, cfg);
                await WriteJsonAsync(res, new { result });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/kernels/emit")
            {
                var (cuda, tpu) = AvatarMotionTrainer.EmitTrainingKernels(_mgr.Paths);
                await WriteJsonAsync(res, new { cudaScriptPath = cuda, tpuScriptPath = tpu });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/audition")
            {
                var body = await ReadJsonAsync<AuditionReq>(req) ?? new AuditionReq();
                string? ckptPath = body.CheckpointPath ?? _mgr.GetLatestCheckpointPath();
                if (string.IsNullOrWhiteSpace(ckptPath) || !File.Exists(ckptPath))
                    throw new InvalidOperationException("No trained .afckpt checkpoint found. Run Train first.");
                var aud = AvatarMotionTrainer.AuditionMotion(_mgr.Paths, AvatarMotionCheckpoint.Load(ckptPath), body.Prompt ?? "friendly greeting right hand wave", body.SpeechText, body.OdeSteps ?? 10, body.Seed ?? 2026);
                await WriteJsonAsync(res, new { audition = aud });
                return;
            }
            if (req.HttpMethod == "POST" && path == "/api/export")
            {
                var body = await ReadJsonAsync<ExportReq>(req) ?? new ExportReq();
                string? ckptPath = body.CheckpointPath ?? _mgr.GetLatestCheckpointPath();
                if (string.IsNullOrWhiteSpace(ckptPath) || !File.Exists(ckptPath))
                    throw new InvalidOperationException("No trained .afckpt checkpoint found. Run Train first.");
                var rep = AvatarPackager.ExportHavenAvatarBundle(_mgr.Paths, AvatarMotionCheckpoint.Load(ckptPath), body.BundleName ?? "haven-avatar-motion", body.GgufQuant ?? "Q8_0", _mgr.GetLatestVrmPath());
                await WriteJsonAsync(res, new { export = rep });
                return;
            }

            await WriteJsonAsync(res, new { error = $"Not found: {req.HttpMethod} {path}" }, 404);
        }
        catch (FileNotFoundException ex) { await WriteJsonAsync(res, new { error = ex.Message }, 404); }
        catch (ArgumentException ex) { await WriteJsonAsync(res, new { error = ex.Message }, 400); }
        catch (InvalidOperationException ex) { await WriteJsonAsync(res, new { error = ex.Message }, 400); }
        catch (Exception ex) { await WriteJsonAsync(res, new { error = ex.Message }, 500); }
    }

    private static string LoadWebUi()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("AvatarForge.Core.WebUi.index.html");
        if (s == null) return "<html><body><h1>Avatar Forge Web UI missing</h1></body></html>";
        using var sr = new StreamReader(s, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerRequest req)
    {
        using var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        string raw = await sr.ReadToEndAsync();
        return string.IsNullOrWhiteSpace(raw) ? default : JsonSerializer.Deserialize<T>(raw, AvatarJson.Options);
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse res, string html)
    {
        byte[] b = Encoding.UTF8.GetBytes(html);
        res.StatusCode = 200; res.ContentType = "text/html; charset=utf-8"; res.ContentLength64 = b.Length;
        await res.OutputStream.WriteAsync(b); res.Close();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, object payload, int code = 200)
    {
        byte[] b = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, AvatarJson.Options));
        res.StatusCode = code; res.ContentType = "application/json; charset=utf-8"; res.ContentLength64 = b.Length;
        await res.OutputStream.WriteAsync(b); res.Close();
    }

    private sealed class RigCreateReq { public string? Name { get; set; } }
    private sealed class PathReq { public string? Path { get; set; } }
    private sealed class ConvertReq { public string? Path { get; set; } public string? TargetFormat { get; set; } public string? OutputPath { get; set; } }
    private sealed class VisemeTextReq { public string? Text { get; set; } public int? Fps { get; set; } }
    private sealed class AuditionReq { public string? CheckpointPath { get; set; } public string? Prompt { get; set; } public string? SpeechText { get; set; } public int? OdeSteps { get; set; } public int? Seed { get; set; } }
    private sealed class ExportReq { public string? CheckpointPath { get; set; } public string? BundleName { get; set; } public string? GgufQuant { get; set; } }
}
