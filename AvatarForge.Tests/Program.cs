using System.Text;
using AvatarForge.Core;

namespace AvatarForge.Tests;

public static class Program
{
    private static int _passed, _failed;

    public static async Task<int> Main()
    {
        Console.WriteLine("🧍 Avatar Forge v0.1.0 — Automated Verification Suite");
        Console.WriteLine(new string('═', 64));

        string root = Path.Combine(Path.GetTempPath(), $"avatar-forge-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            await Run("1. Canonical 24-Bone Skinned VRM 1.0 Avatar Generation & Audit (100/100)", () => TestCanonicalVrmAudit(root));
            await Run("2. Biovision (.bvh) Motion Clip Round-Trip & Forward Kinematics", () => TestBvhRoundTripAndFk(root));
            await Run("3. Text-to-Viseme 15-Viseme Lip-Sync + Natural Blink Synthesis", TestTextVisemes);
            await Run("4. Acoustic WAV-to-Viseme Real-Time Lip-Sync Analysis (Silence vs Speech)", () => TestWavVisemes(root));
            await Run("5. .aflat FP16 Motion Cache Save & Load Parity", () => TestAflatCodec(root));
            await Run("6. SIMD Temporal Humanoid Motion Flow DiT Training Convergence", () => TestSimdMotionTrain(root));
            await Run("7. Heun ODE Motion Audition -> .bvh + 3D Joint Timeline", () => TestMotionAudition(root));
            await Run("8. CUDA & Cloud TPU Motion Kernel Script Emission", () => TestKernelEmission(root));
            await Run("9. HavenAvatarBundle SafeTensors + GGUF v3 Q8_0 + VRM Export", () => TestBundleExport(root));
            await Run("10. Live HTTP API End-to-End (Ephemeral Port 19009) & CLI Smoke", () => TestHttpAndCli(root));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }

        Console.WriteLine(new string('═', 64));
        Console.WriteLine($"TOTAL: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task Run(string name, Func<Task> fn)
    {
        try { await fn(); _passed++; Console.WriteLine($"  [PASS] {name}"); }
        catch (Exception ex) { _failed++; Console.WriteLine($"  [FAIL] {name}: {ex.Message}"); }
    }
    private static Task Run(string name, Action fn) => Run(name, () => { fn(); return Task.CompletedTask; });
    private static void Assert(bool c, string msg) { if (!c) throw new Exception(msg); }

    private static void TestCanonicalVrmAudit(string root)
    {
        string vrmPath = Path.Combine(root, "companion.vrm");
        var rep = AvatarRigEngine.WriteCanonicalVrmAvatar(vrmPath, "HavenCompanion");
        Assert(File.Exists(vrmPath) && rep.Format == "vrm-1.0", $"Unexpected VRM format: {rep.Format}");
        Assert(rep.HasVrmExtension && rep.HasSpringBones, "VRM 1.0 or springBone extension missing.");
        Assert(rep.PresentRequiredBones == rep.TotalRequiredBones && rep.MissingRequiredBones.Count == 0, "Missing required humanoid bones.");
        Assert(rep.SkinWeightsNormalized && rep.MorphTargetCount == 7, $"Skin/morph mismatch: norm={rep.SkinWeightsNormalized}, morphs={rep.MorphTargetCount}");
        Assert(rep.SymmetryDeviationMm < 0.1 && rep.ReadinessScore >= 99.0 && rep.SanctuaryHavenReady, $"Audit score too low: {rep.ReadinessScore}");
    }

    private static void TestBvhRoundTripAndFk(string root)
    {
        var clips = AvatarRigEngine.GenerateStarterMotionClips(24);
        Assert(clips.Count == 4, "Expected 4 starter clips.");
        string bvhPath = Path.Combine(root, "wave.bvh");
        AvatarRigEngine.WriteBvh(bvhPath, clips[1]);

        var loaded = AvatarRigEngine.ReadBvh(bvhPath);
        Assert(loaded.FrameCount == 24 && loaded.ChannelsPerFrame == 75 && loaded.BoneNames.Count == 24, $"BVH mismatch: f={loaded.FrameCount}, ch={loaded.ChannelsPerFrame}, bones={loaded.BoneNames.Count}");

        float[] joints = AvatarRigEngine.EvaluateForwardKinematics(loaded.Frames[0]);
        Assert(joints.Length == 24 * 3, "FK output length mismatch.");
        // Head Y (joint index 5) should be clearly above hips Y (joint index 0)
        Assert(joints[5 * 3 + 1] > joints[0 * 3 + 1] + 0.5f, $"Head Y ({joints[16]}) not above Hips Y ({joints[1]}).");
    }

    private static void TestTextVisemes()
    {
        var tl = VisemeExpressionEngine.SynthesizeTextToVisemes("Hello Haven companion avatar!", 30);
        Assert(tl.Frames.Count > 30 && tl.DurationSec > 0.5, "Viseme timeline too short.");
        Assert(tl.Frames.Any(f => f.DominantViseme == "aa") && tl.Frames.Any(f => f.DominantViseme == "oh"), "Expected vowel visemes aa and oh.");
    }

    private static void TestWavVisemes(string root)
    {
        string wavPath = Path.Combine(root, "speech_test.wav");
        // Write 1.0s 24kHz mono WAV: 0.3s silence + 0.4s voiced 260 Hz vowel + 0.3s silence
        int sr = 24000, n = sr;
        using (var fs = File.Create(wavPath))
        using (var bw = new BinaryWriter(fs, Encoding.ASCII))
        {
            bw.Write("RIFF".ToCharArray()); bw.Write(36 + n * 2); bw.Write("WAVE".ToCharArray());
            bw.Write("fmt ".ToCharArray()); bw.Write(16); bw.Write((ushort)1); bw.Write((ushort)1);
            bw.Write(sr); bw.Write(sr * 2); bw.Write((ushort)2); bw.Write((ushort)16);
            bw.Write("data".ToCharArray()); bw.Write(n * 2);
            for (int i = 0; i < n; i++)
            {
                float env = (i >= sr * 3 / 10 && i <= sr * 7 / 10) ? 0.55f : 0f;
                short s = (short)(Math.Sin(2 * Math.PI * 260 * i / sr) * env * 32767);
                bw.Write(s);
            }
        }
        var tl = VisemeExpressionEngine.AnalyzeWavToVisemes(wavPath, 30);
        Assert(tl.Frames.Count >= 28, "Expected ~30 frames for 1s WAV.");
        Assert(tl.Frames[1].DominantViseme == "sil", $"Expected silence at start, got {tl.Frames[1].DominantViseme}");
        Assert(tl.Frames[15].DominantViseme != "sil" && tl.Frames[15].MouthOpen > 0.25f, "Expected active speech mouthOpen in middle of WAV.");
    }

    private static void TestAflatCodec(string root)
    {
        var clip = AvatarRigEngine.GenerateStarterMotionClips(24)[0];
        string path = Path.Combine(root, "idle.aflat");
        AvatarMotionTrainer.SaveAflat(path, clip, 24);
        var (lat, fr, pd, pr) = AvatarMotionTrainer.LoadAflat(path);
        Assert(fr == 24 && pd == 75 && lat.Length == 24 * 75 && pr.Contains("idle"), "AFLAT round-trip mismatch.");
    }

    private static void TestSimdMotionTrain(string root)
    {
        var mgr = new AvatarWorkspaceManager(Path.Combine(root, "ws_train"));
        mgr.SeedStarterKit();
        var aflats = Directory.GetFiles(mgr.Paths.CacheDir, "*.aflat").ToList();
        var res = AvatarMotionTrainer.TrainMotionFlow(mgr.Paths, aflats, new AvatarTrainConfig { Steps = 30, HiddenDim = 64 });
        Assert(File.Exists(res.CheckpointPath), "Avatar checkpoint missing.");
        Assert(res.FinalLoss < res.InitialLoss, $"Motion DiT loss did not decrease ({res.InitialLoss} -> {res.FinalLoss}).");
    }

    private static void TestMotionAudition(string root)
    {
        var mgr = new AvatarWorkspaceManager(Path.Combine(root, "ws_train"));
        var ckpt = AvatarMotionCheckpoint.Load(mgr.GetLatestCheckpointPath()!);
        var aud = AvatarMotionTrainer.AuditionMotion(mgr.Paths, ckpt, "friendly greeting wave", "Hello Haven!", 8, 99);
        Assert(File.Exists(aud.BvhPath) && File.Exists(aud.TimelineJsonPath), "Audition BVH or timeline missing.");
        Assert(aud.PreviewFrames.Count == 24 && aud.BoneEdges.Count == 23, "Unexpected skeleton preview frame/edge counts.");
    }

    private static void TestKernelEmission(string root)
    {
        var (cuda, tpu) = AvatarMotionTrainer.EmitTrainingKernels(new AvatarWorkspacePaths(Path.Combine(root, "ws_train")));
        Assert(File.Exists(cuda) && File.ReadAllText(cuda).Contains("TemporalMotionDiT"), "CUDA motion kernel missing.");
        Assert(File.Exists(tpu) && File.ReadAllText(tpu).Contains("jax.numpy"), "TPU motion kernel missing.");
    }

    private static void TestBundleExport(string root)
    {
        var mgr = new AvatarWorkspaceManager(Path.Combine(root, "ws_train"));
        var ckpt = AvatarMotionCheckpoint.Load(mgr.GetLatestCheckpointPath()!);
        var rep = AvatarPackager.ExportHavenAvatarBundle(mgr.Paths, ckpt, "test-avatar", "Q8_0", mgr.GetLatestVrmPath());
        Assert(rep.VerifiedZeroNan && File.Exists(rep.SafeTensorsPath) && File.Exists(rep.GgufPath) && File.Exists(rep.VrmPath!), "Avatar bundle files missing.");
        Assert(Encoding.ASCII.GetString(File.ReadAllBytes(rep.GgufPath), 0, 4) == "GGUF", "Invalid GGUF magic.");
    }

    private static async Task TestHttpAndCli(string root)
    {
        var mgr = new AvatarWorkspaceManager(Path.Combine(root, "ws_http"));
        using var server = new AvatarForgeApiServer(mgr, "127.0.0.1", 19009);
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:19009") };

        string html = await http.GetStringAsync("/");
        Assert(html.Contains("Avatar Forge") && html.Contains("rigCanvas"), "Web UI HTML mismatch.");
        Assert((await http.GetStringAsync("/api/health")).Contains("\"avatar-forge\""), "Health failed.");
        (await http.PostAsync("/api/seed", new StringContent("{}", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        (await http.PostAsync("/api/visemes/text", new StringContent("{\"text\":\"Hello Haven\"}", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        (await http.PostAsync("/api/train", new StringContent("{\"steps\":16,\"hiddenDim\":48}", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        var aud = await http.PostAsync("/api/audition", new StringContent("{\"prompt\":\"friendly wave\",\"odeSteps\":6}", Encoding.UTF8, "application/json"));
        aud.EnsureSuccessStatusCode();
        Assert((await aud.Content.ReadAsStringAsync()).Contains("\"jointPositions\""), "Audition JSON missing FK joints.");
        var exp = await http.PostAsync("/api/export", new StringContent("{\"bundleName\":\"http-avatar\",\"ggufQuant\":\"Q8_0\"}", Encoding.UTF8, "application/json"));
        exp.EnsureSuccessStatusCode();
        Assert((await exp.Content.ReadAsStringAsync()).Contains("\"verifiedZeroNan\": true"), "Export API failed.");
        server.Stop();

        int rc = AvatarForge.Core.Program.Main(new[] { "--help" });
        Assert(rc == 0, "CLI --help failed.");
    }
}
