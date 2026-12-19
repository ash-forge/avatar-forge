using System.Text;
using AvatarForge.Core;

namespace AvatarForge.Tests;

public static class Program
{
    private static int _passed, _failed;

    public static async Task<int> Main()
    {
        Console.WriteLine("🧍 Avatar Forge v0.2.0 — Automated Verification Suite");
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
            await Run("11. VRoid .xavatar (XItemV2 Base) Round-Trip VRM -> XAvatar -> VRM", () => TestXAvatarRoundTrip(root));
            await Run("12. VRoid .xwear (Dress Wearable) Binary Mesh, PNG Texture & VRM Export", () => TestXWearDressPackage(root));
            await Run("13. Live HTTP /api/rig/convert & CLI convert (.xwear <-> .vrm)", () => TestXWearHttpAndCli(root));
            await Run("14. Real Pixiv XWearPackager Layout (Body/XItem.json/XItem.json, AccessoryRoot, MToon PBR)", () => TestRealPixivAccessoryLayout(root));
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

    private static void TestXAvatarRoundTrip(string root)
    {
        string vrmIn = Path.Combine(root, "base_in.vrm");
        AvatarRigEngine.WriteCanonicalVrmAvatar(vrmIn, "HavenBase");

        string xavatarPath = Path.Combine(root, "HavenBase.xavatar");
        var toX = XWearCodec.ConvertVrmToXWear(vrmIn, xavatarPath, asBaseAvatar: true);
        Assert(File.Exists(xavatarPath) && XWearCodec.IsXWearContainer(xavatarPath), "Failed to create .xavatar package.");
        Assert(toX.OutputAudit != null && toX.OutputAudit.Format == "xavatar-v2", $"Unexpected xavatar format: {toX.OutputAudit?.Format}");
        Assert(toX.OutputAudit!.XWearItemType == "Base" && toX.OutputAudit.PresentRequiredBones == toX.OutputAudit.TotalRequiredBones,
            $"Missing bones in xavatar: {toX.OutputAudit.PresentRequiredBones}/{toX.OutputAudit.TotalRequiredBones}");
        Assert(toX.OutputAudit.SkinWeightsNormalized && toX.OutputAudit.MorphTargetCount == 7 && toX.OutputAudit.SanctuaryHavenReady,
            $"XAvatar audit failed: score={toX.OutputAudit.ReadinessScore}, morphs={toX.OutputAudit.MorphTargetCount}");

        string vrmBack = Path.Combine(root, "HavenBase_back.vrm");
        var toVrm = XWearCodec.ConvertXWearToVrm(xavatarPath, vrmBack);
        Assert(File.Exists(vrmBack) && toVrm.OutputAudit != null, "Converted .vrm missing.");
        Assert(toVrm.VertexCount == toX.VertexCount && toVrm.TriangleCount == toX.TriangleCount && toVrm.BlendShapeCount == 7,
            $"Geometry/morph mismatch on round-trip: v={toVrm.VertexCount}/{toX.VertexCount}, t={toVrm.TriangleCount}/{toX.TriangleCount}, m={toVrm.BlendShapeCount}");
        Assert(toVrm.OutputAudit!.Format == "vrm-1.0" && toVrm.OutputAudit.SanctuaryHavenReady && toVrm.OutputAudit.ReadinessScore >= 95.0,
            $"Round-trip VRM audit score too low: {toVrm.OutputAudit.ReadinessScore}");
    }

    private static void TestXWearDressPackage(string root)
    {
        // Construct a realistic Dress (.xwear) outfit ZIP with partial bone map (jacket: spine/chest/arms),
        // binary MeshInfo quad+tri geometry, PNG texture, Thumbnail.png, and VRCPhysBone physics component.
        string xwearPath = Path.Combine(root, "cyber_jacket.xwear");
        string resGuid = Guid.NewGuid().ToString("D");
        string meshGuid = Guid.NewGuid().ToString("D");
        string texGuid = Guid.NewGuid().ToString("D");
        string gSpine = Guid.NewGuid().ToString("D");
        string gChest = Guid.NewGuid().ToString("D");
        string gLArm = Guid.NewGuid().ToString("D");
        string gRArm = Guid.NewGuid().ToString("D");
        string gMeshObj = Guid.NewGuid().ToString("D");

        var mesh = new XWearCodec.ParsedMeshInfo
        {
            MeshGuid = meshGuid,
            Name = "CyberJacket_Body",
            Version = 1,
            Vertices = new[]
            {
                new System.Numerics.Vector3(-0.20f, 1.10f, 0.12f),
                new System.Numerics.Vector3( 0.20f, 1.10f, 0.12f),
                new System.Numerics.Vector3( 0.22f, 1.45f, 0.10f),
                new System.Numerics.Vector3(-0.22f, 1.45f, 0.10f)
            },
            Normals = new[]
            {
                System.Numerics.Vector3.UnitZ, System.Numerics.Vector3.UnitZ,
                System.Numerics.Vector3.UnitZ, System.Numerics.Vector3.UnitZ
            },
            Uvs = new[]
            {
                new[] { new System.Numerics.Vector2(0, 0), new System.Numerics.Vector2(1, 0), new System.Numerics.Vector2(1, 1), new System.Numerics.Vector2(0, 1) },
                Array.Empty<System.Numerics.Vector2>(), Array.Empty<System.Numerics.Vector2>(), Array.Empty<System.Numerics.Vector2>()
            },
            BoneWeights = new[]
            {
                (0.7f, 0.3f, 0f, 0f, 0, 1, 0, 0),
                (0.7f, 0.3f, 0f, 0f, 0, 1, 0, 0),
                (0.5f, 0.5f, 0f, 0f, 1, 3, 0, 0),
                (0.5f, 0.5f, 0f, 0f, 1, 2, 0, 0)
            },
            BindPosesColMajor = Enumerable.Range(0, 4).Select(_ => new float[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 }).ToArray()
        };
        mesh.SubMeshes.Add((2, new[] { 0, 1, 2, 3 })); // Unity Quads -> triangulates to 2 triangles

        // Minimal valid 1x1 PNG header bytes
        byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };

        using (var zip = System.IO.Compression.ZipFile.Open(xwearPath, System.IO.Compression.ZipArchiveMode.Create, Encoding.UTF8))
        {
            void AddText(string name, string txt)
            {
                using var s = zip.CreateEntry(name).Open();
                var b = Encoding.UTF8.GetBytes(txt);
                s.Write(b, 0, b.Length);
            }
            void AddBytes(string name, byte[] b)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(b, 0, b.Length);
            }

            AddBytes("Thumbnail.png", fakePng);
            AddBytes($"Textures/{texGuid}.png", fakePng);
            AddBytes($"Mesh/{meshGuid}", XWearCodec.WriteMeshInfoBinary(mesh));
            AddText("Body/XItem.json", System.Text.Json.JsonSerializer.Serialize(new
            {
                XItemVersion = 2,
                XResourceMaterials = new[] { new { Guid = Guid.NewGuid().ToString("D"), Name = "JacketMat" } },
                XResourceTextures = new[] { new { Guid = texGuid } },
                XResourceInfoList = new[] { new { Guid = resGuid, Type = 1 } }
            }));
            AddText($"Body/XResources/{resGuid}", System.Text.Json.JsonSerializer.Serialize(new
            {
                Name = "CyberJacket",
                Guid = resGuid,
                RootGameObject = new
                {
                    Guid = gSpine, Name = "J_Bip_C_Spine",
                    Transform = new { Position = new { x = 0, y = 1.1f, z = 0 }, LocalPosition = new { x = 0, y = 1.1f, z = 0 }, LocalRotation = new { x = 0, y = 0, z = 0, w = 1 }, LocalScale = new { x = 1, y = 1, z = 1 } },
                    Children = new object[]
                    {
                        new { Guid = gChest, Name = "J_Bip_C_Chest", Transform = new { Position = new { x = 0, y = 1.3f, z = 0 }, LocalPosition = new { x = 0, y = 0.2f, z = 0 }, LocalRotation = new { x = 0, y = 0, z = 0, w = 1 }, LocalScale = new { x = 1, y = 1, z = 1 } }, Children = new object[]
                        {
                            new { Guid = gLArm, Name = "J_Bip_L_UpperArm", Transform = new { Position = new { x = 0.18f, y = 1.4f, z = 0 }, LocalPosition = new { x = 0.18f, y = 0.1f, z = 0 }, LocalRotation = new { x = 0, y = 0, z = 0, w = 1 }, LocalScale = new { x = 1, y = 1, z = 1 } }, Children = Array.Empty<object>() },
                            new { Guid = gRArm, Name = "J_Bip_R_UpperArm", Transform = new { Position = new { x = -0.18f, y = 1.4f, z = 0 }, LocalPosition = new { x = -0.18f, y = 0.1f, z = 0 }, LocalRotation = new { x = 0, y = 0, z = 0, w = 1 }, LocalScale = new { x = 1, y = 1, z = 1 } }, Children = Array.Empty<object>() }
                        } }
                    }
                },
                XResourceHumanoidMap = new
                {
                    HumanoidBones = new[]
                    {
                        new { HumanBodyBones = 7, BoneGuid = gSpine },
                        new { HumanBodyBones = 8, BoneGuid = gChest },
                        new { HumanBodyBones = 13, BoneGuid = gLArm },
                        new { HumanBodyBones = 14, BoneGuid = gRArm }
                    }
                },
                Components = new object[]
                {
                    new
                    {
                        ComponentType = "SkinnedMeshRenderer",
                        MeshGuid = meshGuid,
                        GameObjectGuid = gMeshObj,
                        RootBoneGuid = gSpine,
                        Bones = new[]
                        {
                            new { Index = 0, BoneGuid = gSpine },
                            new { Index = 1, BoneGuid = gChest },
                            new { Index = 2, BoneGuid = gLArm },
                            new { Index = 3, BoneGuid = gRArm }
                        }
                    },
                    new { ComponentType = "VRCPhysBone", GameObjectGuid = gChest }
                }
            }));
        }

        // Audit via AvatarRigEngine auto-dispatch
        var rep = AvatarRigEngine.AuditVrmOrGlb(xwearPath);
        Assert(rep.Format == "xwear-v2" && rep.XWearItemType == "Dress", $"Expected xwear-v2 Dress, got {rep.Format}/{rep.XWearItemType}");
        Assert(rep.VertexCount == 4 && rep.TextureCount >= 1 && rep.MaterialCount == 1 && rep.HasThumbnail && rep.HasSpringBones,
            $"Wearable metadata mismatch: v={rep.VertexCount}, tex={rep.TextureCount}, mat={rep.MaterialCount}, thumb={rep.HasThumbnail}, spring={rep.HasSpringBones}");
        Assert(rep.SkinWeightsNormalized && rep.SanctuaryHavenReady && rep.ReadinessScore >= 95.0,
            $"Wearable audit failed: score={rep.ReadinessScore} ({rep.Grade})");

        // Convert .xwear Dress -> .vrm (quads triangulated to 2 tris, PNG texture embedded)
        string outVrm = Path.Combine(root, "cyber_jacket.vrm");
        var conv = XWearCodec.ConvertXWearToVrm(xwearPath, outVrm);
        Assert(File.Exists(outVrm) && conv.VertexCount == 4 && conv.TriangleCount == 2 && conv.EmbeddedTextures == 1 && conv.BoneCount == 4,
            $"Wearable convert mismatch: v={conv.VertexCount}, t={conv.TriangleCount}, tex={conv.EmbeddedTextures}, bones={conv.BoneCount}");
    }

    private static async Task TestXWearHttpAndCli(string root)
    {
        string ws = Path.Combine(root, "ws_xwear");
        var mgr = new AvatarWorkspaceManager(ws);
        var (vrmAsset, _) = mgr.CreateCanonicalStarterAvatar("FriendAvatar");

        using var server = new AvatarForgeApiServer(mgr, "127.0.0.1", 19010);
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:19010") };

        string health = await http.GetStringAsync("/api/health");
        Assert(health.Contains("\"xwear\"") && health.Contains("\"xavatar\""), "Health missing xwear/xavatar formats.");

        // HTTP convert .vrm -> .xwear
        string payload1 = System.Text.Json.JsonSerializer.Serialize(new { path = vrmAsset.FilePath, targetFormat = "xwear" });
        var r1 = await http.PostAsync("/api/rig/convert", new StringContent(payload1, Encoding.UTF8, "application/json"));
        r1.EnsureSuccessStatusCode();
        string body1 = await r1.Content.ReadAsStringAsync();
        Assert(body1.Contains("xwear-v2"), $"Expected xwear-v2 in convert response: {body1}");

        string xwearOut = Path.Combine(mgr.Paths.AvatarsDir, "FriendAvatar.xwear");
        Assert(File.Exists(xwearOut), "HTTP convert did not write .xwear output.");

        // HTTP audit .xwear
        string payload2 = System.Text.Json.JsonSerializer.Serialize(new { path = xwearOut });
        var r2 = await http.PostAsync("/api/rig/audit", new StringContent(payload2, Encoding.UTF8, "application/json"));
        r2.EnsureSuccessStatusCode();
        Assert((await r2.Content.ReadAsStringAsync()).Contains("\"xwear-v2\""), "HTTP audit failed on .xwear.");
        server.Stop();

        // CLI audit-rig & convert smoke
        int rc1 = AvatarForge.Core.Program.Main(new[] { "audit-rig", "--file", xwearOut, "--workspace", ws });
        Assert(rc1 == 0, "CLI audit-rig on .xwear failed.");
        string cliVrm = Path.Combine(root, "cli_out.vrm");
        int rc2 = AvatarForge.Core.Program.Main(new[] { "convert", "--file", xwearOut, "--to", "vrm", "--out", cliVrm, "--workspace", ws });
        Assert(rc2 == 0 && File.Exists(cliVrm), "CLI convert .xwear -> .vrm failed.");
    }

    private static void TestRealPixivAccessoryLayout(string root)
    {
        // Mirrors real Pixiv XWearPackager v0.3.x layout: Body/XItem.json/XItem.json, XResourceAccessoryRoot (DefaultParent=10 Head),
        // nested Mesh.Guid, and VRM10/MToon10 ShaderProperties (_MainTex, _BumpMap, _EmissionMap, _DoubleSided).
        string xwearPath = Path.Combine(root, "real_hat.xwear");
        string resGuid = Guid.NewGuid().ToString("D");
        string meshGuid = Guid.NewGuid().ToString("D");
        string mainTex = Guid.NewGuid().ToString("D");
        string bumpTex = Guid.NewGuid().ToString("D");
        string emiTex = Guid.NewGuid().ToString("D");
        string gRoot = Guid.NewGuid().ToString("D");
        string gHead = Guid.NewGuid().ToString("D");

        var mesh = new XWearCodec.ParsedMeshInfo
        {
            MeshGuid = meshGuid,
            Name = "NoelHat",
            Version = 0,
            Vertices = new[]
            {
                new System.Numerics.Vector3(0f, 1.5f, 0f),
                new System.Numerics.Vector3(0.15f, 1.4f, 0.1f),
                new System.Numerics.Vector3(-0.15f, 1.4f, 0.1f)
            },
            Normals = new[] { System.Numerics.Vector3.UnitY, System.Numerics.Vector3.UnitY, System.Numerics.Vector3.UnitY },
            Uvs = new[]
            {
                new[] { new System.Numerics.Vector2(0.5f, 1f), new System.Numerics.Vector2(1f, 0f), new System.Numerics.Vector2(0f, 0f) },
                Array.Empty<System.Numerics.Vector2>(), Array.Empty<System.Numerics.Vector2>(), Array.Empty<System.Numerics.Vector2>()
            },
            BoneWeights = new[] { (1f, 0f, 0f, 0f, 0, 0, 0, 0), (1f, 0f, 0f, 0f, 0, 0, 0, 0), (1f, 0f, 0f, 0f, 0, 0, 0, 0) },
            BindPosesColMajor = new[] { new float[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 } }
        };
        mesh.SubMeshes.Add((0, new[] { 0, 1, 2 }));
        mesh.BlendShapes.Add(("Hat_Tilt", 100f, new[] { new System.Numerics.Vector3(0.02f, 0, 0), System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero }));

        byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        using (var zip = System.IO.Compression.ZipFile.Open(xwearPath, System.IO.Compression.ZipArchiveMode.Create, Encoding.UTF8))
        {
            void AddText(string name, string txt) { using var s = zip.CreateEntry(name).Open(); var b = Encoding.UTF8.GetBytes(txt); s.Write(b, 0, b.Length); }
            void AddBytes(string name, byte[] b) { using var s = zip.CreateEntry(name).Open(); s.Write(b, 0, b.Length); }

            AddBytes("Thumbnail.png", png);
            AddBytes($"Textures/{mainTex}.png", png);
            AddBytes($"Textures/{bumpTex}.png", png);
            AddBytes($"Textures/{emiTex}.png", png);
            AddBytes($"Mesh/{meshGuid}", XWearCodec.WriteMeshInfoBinary(mesh));
            AddText("Body/XItem.json/XItem.json", System.Text.Json.JsonSerializer.Serialize(new
            {
                XItemVersion = 2,
                XResourceMaterials = new[]
                {
                    new
                    {
                        Name = "Mat_NoelHat",
                        Guid = Guid.NewGuid().ToString("D"),
                        ShaderName = "VRM10/MToon10",
                        ShaderProperties = new object[]
                        {
                            new { PropertyName = "_DoubleSided", Value = 1.0f },
                            new { PropertyName = "_MainTex", TextureGuid = mainTex },
                            new { PropertyName = "_BumpMap", TextureGuid = bumpTex },
                            new { PropertyName = "_EmissionMap", TextureGuid = emiTex }
                        }
                    }
                },
                XResourceTextures = new[] { new { Guid = mainTex }, new { Guid = bumpTex }, new { Guid = emiTex } },
                XResourceInfoList = new[]
                {
                    new
                    {
                        Guid = resGuid,
                        Type = 1,
                        License = new { contents = new[] { new { itemName = "Starlight Hat", author = "G2G" } } }
                    }
                }
            }));
            AddText($"Body/XResources/{resGuid}", System.Text.Json.JsonSerializer.Serialize(new
            {
                Name = "NoelHat",
                Guid = resGuid,
                XResourceHumanoidMap = (object?)null,
                RootGameObject = new
                {
                    Guid = gRoot, Name = "NoelHatRoot",
                    Transform = new { Position = new { x = 0, y = 0, z = 0 }, LocalPosition = new { x = 0, y = 0, z = 0 }, LocalRotation = new { x = 0, y = 0, z = 0, w = 0 }, LocalScale = new { x = 1, y = 1, z = 1 } },
                    Children = new[]
                    {
                        new { Guid = gHead, Name = "HeadAnchor", Transform = new { Position = new { x = 0, y = 1.4f, z = 0 }, LocalPosition = new { x = 0, y = 1.4f, z = 0 }, LocalRotation = new { x = 0, y = 0, z = 0, w = 0 }, LocalScale = new { x = 1, y = 1, z = 1 } }, Children = Array.Empty<object>() }
                    }
                },
                Components = new object[]
                {
                    new { ComponentType = 11, GameObjectGuid = gRoot, DefaultParent = 10 },
                    new
                    {
                        ComponentType = 1,
                        Mesh = new { Name = "NoelHat", Guid = meshGuid, VertexCount = 3, BoneCount = 1 },
                        RootBoneGuid = gHead,
                        Bones = new[] { new { Index = 0, BoneGuid = gHead } }
                    }
                }
            }));
        }

        var audit = AvatarRigEngine.AuditAvatar(xwearPath);
        Assert(audit.Format == "xwear-v2" && audit.XWearItemType == "Dress" && audit.SanctuaryHavenReady && audit.ReadinessScore >= 95.0,
            $"Real Pixiv accessory audit failed: {audit.ReadinessScore} ({audit.Grade})");
        Assert(audit.Findings.Any(f => f.Contains("Starlight Hat")) && audit.Findings.Any(f => f.Contains("head")),
            "Missing license item name or head accessory anchor finding.");

        string outVrm = Path.Combine(root, "real_hat.vrm");
        var conv = XWearCodec.ConvertXWearToVrm(xwearPath, outVrm);
        Assert(File.Exists(outVrm) && conv.EmbeddedTextures == 3 && conv.VertexCount == 3 && conv.TriangleCount == 1 && conv.BlendShapeCount == 1 && conv.BoneCount == 1,
            $"Real Pixiv accessory convert mismatch: tex={conv.EmbeddedTextures}, v={conv.VertexCount}, t={conv.TriangleCount}, bs={conv.BlendShapeCount}, bones={conv.BoneCount}");
    }
}
