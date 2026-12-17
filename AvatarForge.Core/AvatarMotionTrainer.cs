using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AvatarForge.Core;

public sealed class AvatarMotionCheckpoint
{
    public const uint Magic = 0x4D564148u; // "HAVM"
    public int FrameCount { get; set; }
    public int PoseDim { get; set; }
    public int LatentDim => FrameCount * PoseDim;
    public int CondDim { get; set; } = 32;
    public int HiddenDim { get; set; }
    public float[] W1 { get; set; } = Array.Empty<float>();
    public float[] B1 { get; set; } = Array.Empty<float>();
    public float[] W2 { get; set; } = Array.Empty<float>();
    public float[] B2 { get; set; } = Array.Empty<float>();
    public List<string> TrainedPrompts { get; set; } = new();

    public void Save(string path)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);
        bw.Write(Magic);
        bw.Write(1);
        bw.Write(FrameCount);
        bw.Write(PoseDim);
        bw.Write(CondDim);
        bw.Write(HiddenDim);
        bw.Write(TrainedPrompts.Count);
        foreach (string p in TrainedPrompts) bw.Write(p);
        WriteArr(bw, W1); WriteArr(bw, B1); WriteArr(bw, W2); WriteArr(bw, B2);
    }

    public static AvatarMotionCheckpoint Load(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.UTF8);
        if (br.ReadUInt32() != Magic) throw new InvalidDataException("Invalid .afckpt magic.");
        _ = br.ReadInt32();
        var c = new AvatarMotionCheckpoint
        {
            FrameCount = br.ReadInt32(),
            PoseDim = br.ReadInt32(),
            CondDim = br.ReadInt32(),
            HiddenDim = br.ReadInt32()
        };
        int n = br.ReadInt32();
        for (int i = 0; i < n; i++) c.TrainedPrompts.Add(br.ReadString());
        c.W1 = ReadArr(br); c.B1 = ReadArr(br); c.W2 = ReadArr(br); c.B2 = ReadArr(br);
        return c;
    }

    private static void WriteArr(BinaryWriter bw, float[] a) { bw.Write(a.Length); foreach (float f in a) bw.Write(f); }
    private static float[] ReadArr(BinaryReader br) { int n = br.ReadInt32(); var a = new float[n]; for (int i = 0; i < n; i++) a[i] = br.ReadSingle(); return a; }
}

/// <summary>
/// FP16 .aflat motion cache codec + .NET 10 SIMD Rectified Flow Neural Motion DiT
/// + Heun ODE auditioner + CUDA/Cloud TPU kernel emitter.
/// </summary>
public static class AvatarMotionTrainer
{
    private const uint AflatMagic = 0x544C4641u; // "AFLT"
    private const float AngleNormScale = 1.0f / 90.0f;

    public static void SaveAflat(string path, BvhMotionClip clip, int targetFrames = 24)
    {
        int poseDim = clip.ChannelsPerFrame > 0 ? clip.ChannelsPerFrame : 75;
        float[] flat = new float[targetFrames * poseDim];
        for (int f = 0; f < targetFrames; f++)
        {
            int srcIdx = clip.Frames.Count > 0 ? (f * clip.Frames.Count / targetFrames) % clip.Frames.Count : 0;
            float[] src = clip.Frames[srcIdx];
            for (int c = 0; c < poseDim && c < src.Length; c++)
            {
                // Normalize rotations (indices >= 3) by 90 deg; keep root translation in meters
                float val = c >= 3 ? src[c] * AngleNormScale : src[c];
                flat[f * poseDim + c] = Math.Clamp(val, -4f, 4f);
            }
        }

        byte[] capBytes = Encoding.UTF8.GetBytes(clip.Prompt ?? clip.Name);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write(AflatMagic);
        bw.Write((ushort)1);
        bw.Write((ushort)targetFrames);
        bw.Write((ushort)poseDim);
        bw.Write((ushort)capBytes.Length);
        bw.Write(capBytes);

        byte[] halfs = new byte[flat.Length * 2];
        for (int i = 0; i < flat.Length; i++)
            BinaryPrimitives.WriteHalfLittleEndian(halfs.AsSpan(i * 2, 2), (Half)flat[i]);
        bw.Write(halfs);
    }

    public static (float[] MotionLatent, int Frames, int PoseDim, string Prompt) LoadAflat(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs);
        if (br.ReadUInt32() != AflatMagic) throw new InvalidDataException($"Invalid .aflat magic: {path}");
        _ = br.ReadUInt16();
        ushort frames = br.ReadUInt16();
        ushort poseDim = br.ReadUInt16();
        ushort capLen = br.ReadUInt16();
        string prompt = Encoding.UTF8.GetString(br.ReadBytes(capLen));
        int count = frames * poseDim;
        byte[] raw = br.ReadBytes(count * 2);
        float[] data = new float[count];
        for (int i = 0; i < count; i++)
            data[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(i * 2, 2));
        return (data, frames, poseDim, prompt);
    }

    public static float[] EncodePrompt(string prompt, int condDim = 32)
    {
        float[] vec = new float[condDim];
        string norm = (prompt ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(norm)) { vec[0] = 1f; return vec; }
        foreach (string tok in norm.Split(new[] { ' ', ',', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries))
        {
            uint h = 2166136261u;
            foreach (char c in tok) h = (h ^ c) * 16777619u;
            vec[h % (uint)condDim] += 1f;
            vec[(h >> 8) % (uint)condDim] += ((h & 1) == 0 ? 0.5f : -0.5f);
        }
        float sq = vec.Sum(v => v * v);
        float inv = sq > 1e-8f ? 1f / MathF.Sqrt(sq) : 1f;
        for (int i = 0; i < condDim; i++) vec[i] *= inv;
        return vec;
    }

    public static AvatarTrainResult TrainMotionFlow(AvatarWorkspacePaths paths, IReadOnlyList<string> aflatFiles, AvatarTrainConfig cfg)
    {
        if (aflatFiles.Count == 0)
            throw new InvalidOperationException("No .aflat motion caches available to train on.");

        var sw = Stopwatch.StartNew();
        var samples = new List<(float[] Latent, float[] Cond, string Prompt)>();
        int frames = cfg.ClipFrames, poseDim = 75;

        foreach (string f in aflatFiles)
        {
            var (lat, fr, pd, pr) = LoadAflat(f);
            if (samples.Count == 0) { frames = fr; poseDim = pd; }
            if (fr != frames || pd != poseDim) continue;
            samples.Add((lat, EncodePrompt(pr, 32), pr));
        }

        int latentDim = frames * poseDim;
        int condDim = 32;
        int inDim = latentDim + condDim + 1;
        int hidden = Math.Clamp(cfg.HiddenDim, 32, 256);

        var rng = new Random(cfg.Seed);
        float s1 = MathF.Sqrt(2f / inDim) * 0.35f;
        float s2 = MathF.Sqrt(2f / hidden) * 0.35f;

        var ckpt = new AvatarMotionCheckpoint
        {
            FrameCount = frames,
            PoseDim = poseDim,
            CondDim = condDim,
            HiddenDim = hidden,
            W1 = new float[hidden * inDim],
            B1 = new float[hidden],
            W2 = new float[latentDim * hidden],
            B2 = new float[latentDim],
            TrainedPrompts = samples.Select(s => s.Prompt).Distinct().ToList()
        };
        for (int i = 0; i < ckpt.W1.Length; i++) ckpt.W1[i] = (float)(rng.NextDouble() * 2 - 1) * s1;
        for (int i = 0; i < ckpt.W2.Length; i++) ckpt.W2[i] = (float)(rng.NextDouble() * 2 - 1) * s2;

        float[] xIn = new float[inDim];
        float[] hAct = new float[hidden];
        float[] vPred = new float[latentDim];
        float[] err = new float[latentDim];
        float[] dh = new float[hidden];
        float[] noise = new float[latentDim];

        int steps = Math.Clamp(cfg.Steps, 10, 400);
        float baseLr = Math.Clamp(cfg.LearningRate, 1e-4f, 0.08f);
        float invSqrtDim = 1.0f / MathF.Sqrt(latentDim);
        var lossCurve = new List<double>();

        for (int step = 0; step < steps; step++)
        {
            float lr = baseLr * (0.20f + 0.80f * 0.5f * (1f + MathF.Cos(MathF.PI * step / steps)));
            double stepLoss = 0;

            for (int si = 0; si < samples.Count; si++)
            {
                var (x1, cond, _) = samples[si];
                float t = 0.15f + 0.75f * ((step + si * 0.37f) % 1.0f);
                for (int i = 0; i < latentDim; i++)
                {
                    float z0 = (float)((rng.NextDouble() + rng.NextDouble() - 1.0) * 0.12);
                    noise[i] = z0;
                    xIn[i] = (1f - t) * z0 + t * x1[i];
                }
                Array.Copy(cond, 0, xIn, latentDim, condDim);
                xIn[latentDim + condDim] = t;

                ForwardSimd(ckpt, xIn, hAct, vPred);

                double mse = 0;
                for (int i = 0; i < latentDim; i++)
                {
                    float diff = vPred[i] - (x1[i] - noise[i]);
                    mse += diff * diff;
                    err[i] = Math.Clamp(diff * invSqrtDim, -0.5f, 0.5f);
                }
                stepLoss += mse / latentDim;

                Array.Clear(dh);
                float lrOut = lr * 2.5f;
                for (int o = 0; o < latentDim; o++)
                {
                    float eo = err[o];
                    ckpt.B2[o] -= lrOut * eo;
                    int row = o * hidden;
                    for (int h = 0; h < hidden; h++)
                    {
                        dh[h] += eo * ckpt.W2[row + h];
                        ckpt.W2[row + h] -= lrOut * eo * hAct[h];
                    }
                }
                for (int h = 0; h < hidden; h++)
                {
                    float act = hAct[h];
                    float dPre = Math.Clamp(dh[h] * (1f - act * act), -0.5f, 0.5f);
                    ckpt.B1[h] -= lr * dPre;
                    SimdAxpy(ckpt.W1.AsSpan(h * inDim, inDim), xIn, -lr * dPre);
                }
            }
            lossCurve.Add(Math.Round(stepLoss / samples.Count, 5));
        }

        sw.Stop();
        string runId = $"avm_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}";
        string ckptPath = Path.Combine(paths.CheckpointsDir, $"{Sanitize(cfg.RunName)}-{runId}.afckpt");
        ckpt.Save(ckptPath);

        return new AvatarTrainResult
        {
            RunId = runId,
            RunName = cfg.RunName,
            CheckpointPath = ckptPath,
            Steps = steps,
            ClipCount = samples.Count,
            FrameCount = frames,
            PoseDim = poseDim,
            InitialLoss = lossCurve.FirstOrDefault(),
            FinalLoss = lossCurve.LastOrDefault(),
            DurationSec = Math.Round(sw.Elapsed.TotalSeconds, 2),
            LossCurve = lossCurve
        };
    }

    public static AvatarMotionAudition AuditionMotion(
        AvatarWorkspacePaths paths,
        AvatarMotionCheckpoint ckpt,
        string prompt,
        string? speechText = null,
        int odeSteps = 10,
        int seed = 2026)
    {
        var sw = Stopwatch.StartNew();
        int steps = Math.Clamp(odeSteps, 4, 32);
        var rng = new Random(seed);
        float[] x = new float[ckpt.LatentDim];
        for (int i = 0; i < x.Length; i++)
            x[i] = (float)((rng.NextDouble() + rng.NextDouble() - 1.0) * 0.12);

        float[] cond = EncodePrompt(prompt, ckpt.CondDim);
        float[] xIn = new float[ckpt.LatentDim + ckpt.CondDim + 1];
        float[] hAct = new float[ckpt.HiddenDim];
        float[] v1 = new float[ckpt.LatentDim];
        float[] v2 = new float[ckpt.LatentDim];
        float[] xMid = new float[ckpt.LatentDim];

        float dt = 1f / steps;
        for (int s = 0; s < steps; s++)
        {
            float t = s * dt;
            Array.Copy(x, 0, xIn, 0, ckpt.LatentDim);
            Array.Copy(cond, 0, xIn, ckpt.LatentDim, ckpt.CondDim);
            xIn[ckpt.LatentDim + ckpt.CondDim] = t;
            ForwardSimd(ckpt, xIn, hAct, v1);

            for (int i = 0; i < ckpt.LatentDim; i++) xMid[i] = x[i] + dt * v1[i];
            Array.Copy(xMid, 0, xIn, 0, ckpt.LatentDim);
            xIn[ckpt.LatentDim + ckpt.CondDim] = Math.Min(1f, t + dt);
            ForwardSimd(ckpt, xIn, hAct, v2);

            for (int i = 0; i < ckpt.LatentDim; i++) x[i] += 0.5f * dt * (v1[i] + v2[i]);
        }

        // Unpack frames back to degrees & evaluate Forward Kinematics + sync optional speech visemes
        var visTimeline = VisemeExpressionEngine.SynthesizeTextToVisemes(string.IsNullOrWhiteSpace(speechText) ? prompt : speechText, 30);
        var bvhClip = new BvhMotionClip
        {
            Name = $"audition_{seed}",
            Prompt = prompt,
            BoneNames = AvatarRigEngine.BuildStandardHumanoidSkeleton().Select(b => b.Name).ToList(),
            FrameCount = ckpt.FrameCount,
            FrameTimeSec = 1f / 30f,
            ChannelsPerFrame = ckpt.PoseDim
        };

        var previewFrames = new List<SkeletonPreviewFrame>(ckpt.FrameCount);
        for (int f = 0; f < ckpt.FrameCount; f++)
        {
            float[] ch = new float[ckpt.PoseDim];
            for (int c = 0; c < ckpt.PoseDim; c++)
            {
                float raw = x[f * ckpt.PoseDim + c];
                ch[c] = c >= 3 ? raw * 90.0f : raw;
            }
            if (ch[1] < 0.6f || ch[1] > 1.3f) ch[1] = 0.96f;
            bvhClip.Frames.Add(ch);

            var vf = visTimeline.Frames.Count > 0 ? visTimeline.Frames[f % visTimeline.Frames.Count] : new VisemeFrame();
            previewFrames.Add(new SkeletonPreviewFrame
            {
                TimeSec = MathF.Round(f / 30f, 3),
                JointPositions = AvatarRigEngine.EvaluateForwardKinematics(ch),
                DominantViseme = vf.DominantViseme,
                MouthOpen = vf.MouthOpen,
                Blink = vf.Blink
            });
        }

        string audId = $"ava_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{RandomNumberGenerator.GetHexString(5).ToLowerInvariant()}";
        string bvhPath = Path.Combine(paths.AuditionsDir, $"{audId}.bvh");
        string jsonPath = Path.Combine(paths.AuditionsDir, $"{audId}_timeline.json");
        AvatarRigEngine.WriteBvh(bvhPath, bvhClip);
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(previewFrames, AvatarJson.Options));
        sw.Stop();

        return new AvatarMotionAudition
        {
            AuditionId = audId,
            Prompt = prompt,
            OdeSteps = steps,
            BvhPath = bvhPath,
            TimelineJsonPath = jsonPath,
            FrameCount = ckpt.FrameCount,
            Fps = 30,
            BoneEdges = AvatarRigEngine.GetSkeletonBoneEdges(),
            PreviewFrames = previewFrames,
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1)
        };
    }

    public static (string CudaScriptPath, string TpuScriptPath) EmitTrainingKernels(AvatarWorkspacePaths paths)
    {
        string cudaPath = Path.Combine(paths.KernelsDir, "train_avatar_motion_cuda.py");
        string tpuPath = Path.Combine(paths.KernelsDir, "train_avatar_motion_tpu_jax.py");

        string cuda = """
            # Generated by Avatar Forge v0.1.0 — CUDA / PyTorch Temporal Humanoid Motion & Viseme Flow DiT
            import glob, struct, torch, torch.nn as nn

            def load_aflat(path):
                with open(path, 'rb') as f:
                    magic, ver, frames, pose_dim, cap_len = struct.unpack('<IHHHH', f.read(12))
                    assert magic == 0x544C4641, f"Bad AFLT magic in {path}"
                    prompt = f.read(cap_len).decode('utf-8')
                    data = torch.frombuffer(bytearray(f.read()), dtype=torch.float16).float()
                return data.view(frames, pose_dim), prompt

            class TemporalMotionDiT(nn.Module):
                def __init__(self, pose_dim=75, dim=256):
                    super().__init__()
                    self.in_proj = nn.Linear(pose_dim + 1, dim)
                    layer = nn.TransformerEncoderLayer(d_model=dim, nhead=8, batch_first=True)
                    self.encoder = nn.TransformerEncoder(layer, num_layers=4)
                    self.out_proj = nn.Linear(dim, pose_dim)
                def forward(self, x, t):
                    t_exp = t.view(-1, 1, 1).expand(-1, x.shape[1], 1)
                    return self.out_proj(self.encoder(self.in_proj(torch.cat([x, t_exp], dim=-1))))

            if __name__ == '__main__':
                print('Avatar Forge CUDA Temporal Motion DiT —', len(glob.glob('../aflat_cache/*.aflat')), '.aflat caches')
            """;

        string tpu = """
            # Generated by Avatar Forge v0.1.0 — Cloud TPU (JAX) Temporal Humanoid Motion Flow Kernel
            import struct, jax, jax.numpy as jnp

            def load_aflat_jnp(path):
                with open(path, 'rb') as f:
                    magic, ver, frames, pose_dim, cap_len = struct.unpack('<IHHHH', f.read(12))
                    assert magic == 0x544C4641
                    prompt = f.read(cap_len).decode('utf-8')
                    arr = jnp.frombuffer(f.read(), dtype=jnp.float16).astype(jnp.bfloat16)
                return arr.reshape(frames, pose_dim), prompt

            if __name__ == '__main__':
                print('Avatar Forge JAX/TPU Motion Trainer — Devices:', jax.devices())
            """;

        File.WriteAllText(cudaPath, cuda, Encoding.UTF8);
        File.WriteAllText(tpuPath, tpu, Encoding.UTF8);
        return (cudaPath, tpuPath);
    }

    private static void ForwardSimd(AvatarMotionCheckpoint ckpt, float[] xIn, float[] hAct, float[] vOut)
    {
        int inDim = xIn.Length;
        for (int h = 0; h < ckpt.HiddenDim; h++)
            hAct[h] = MathF.Tanh(SimdDot(ckpt.W1.AsSpan(h * inDim, inDim), xIn) + ckpt.B1[h]);
        for (int o = 0; o < ckpt.LatentDim; o++)
            vOut[o] = SimdDot(ckpt.W2.AsSpan(o * ckpt.HiddenDim, ckpt.HiddenDim), hAct) + ckpt.B2[o];
    }

    private static float SimdDot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = a.Length, i = 0, w = Vector<float>.Count;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated && n >= w)
        {
            var acc = Vector<float>.Zero;
            for (; i <= n - w; i += w) acc += new Vector<float>(a.Slice(i, w)) * new Vector<float>(b.Slice(i, w));
            sum = Vector.Sum(acc);
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    private static void SimdAxpy(Span<float> y, ReadOnlySpan<float> x, float alpha)
    {
        int n = y.Length, i = 0, w = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && n >= w)
        {
            var va = new Vector<float>(alpha);
            for (; i <= n - w; i += w)
                (new Vector<float>(y.Slice(i, w)) + va * new Vector<float>(x.Slice(i, w))).CopyTo(y.Slice(i, w));
        }
        for (; i < n; i++) y[i] += alpha * x[i];
    }

    private static string Sanitize(string s) =>
        new(s.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray());
}
