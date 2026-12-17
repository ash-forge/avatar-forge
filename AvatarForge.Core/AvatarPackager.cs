using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AvatarForge.Core;

public static class AvatarPackager
{
    public static AvatarExportReport ExportHavenAvatarBundle(
        AvatarWorkspacePaths paths,
        AvatarMotionCheckpoint ckpt,
        string bundleName = "haven-avatar-motion",
        string ggufQuant = "Q8_0",
        string? existingVrmPath = null)
    {
        string safe = new(bundleName.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray());
        if (string.IsNullOrWhiteSpace(safe)) safe = "haven-avatar-motion";
        string quant = ggufQuant.Trim().ToUpperInvariant();
        if (quant is not ("Q8_0" or "F16" or "F32")) quant = "Q8_0";

        int inDim = ckpt.LatentDim + ckpt.CondDim + 1;
        var tensors = new List<(string Name, int[] Shape, float[] Data)>
        {
            ("avatar_motion_dit.in_proj.weight", new[] { ckpt.HiddenDim, inDim }, ckpt.W1),
            ("avatar_motion_dit.in_proj.bias", new[] { ckpt.HiddenDim }, ckpt.B1),
            ("avatar_motion_dit.out_proj.weight", new[] { ckpt.LatentDim, ckpt.HiddenDim }, ckpt.W2),
            ("avatar_motion_dit.out_proj.bias", new[] { ckpt.LatentDim }, ckpt.B2)
        };

        foreach (var (_, _, d) in tensors)
            for (int i = 0; i < d.Length; i++)
                if (float.IsNaN(d[i]) || float.IsInfinity(d[i]))
                    throw new InvalidDataException("Aborting export: NaN or Inf found in avatar checkpoint.");

        string stPath = Path.Combine(paths.ExportsDir, $"{safe}.safetensors");
        string ggufPath = Path.Combine(paths.ExportsDir, $"{safe}-{quant.ToLowerInvariant()}.gguf");
        string vrmPath = existingVrmPath ?? Path.Combine(paths.ExportsDir, $"{safe}.vrm");
        if (!File.Exists(vrmPath))
            AvatarRigEngine.WriteCanonicalVrmAvatar(vrmPath, safe);

        WriteSafeTensors(stPath, tensors, ckpt);
        WriteGgufV3(ggufPath, tensors, ckpt, quant);

        return new AvatarExportReport
        {
            BundleName = safe,
            SafeTensorsPath = stPath,
            SafeTensorsSha256 = Sha256(stPath),
            GgufPath = ggufPath,
            GgufQuant = quant,
            GgufSha256 = Sha256(ggufPath),
            VrmPath = vrmPath,
            TensorCount = tensors.Count,
            VerifiedZeroNan = true,
            Summary = $"Exported HavenAvatarBundle '{safe}' ({tensors.Count} tensors, GGUF v3 {quant} + SafeTensors + VRM 1.0 rig, 0 NaN / 0 Inf verified)."
        };
    }

    private static void WriteSafeTensors(string path, List<(string Name, int[] Shape, float[] Data)> tensors, AvatarMotionCheckpoint ckpt)
    {
        var hdr = new Dictionary<string, object>
        {
            ["__metadata__"] = new Dictionary<string, string>
            {
                ["format"] = "HavenAvatarBundle",
                ["producer"] = "Ash Forge — Avatar Forge v0.1.0",
                ["frames"] = ckpt.FrameCount.ToString(),
                ["pose_dim"] = ckpt.PoseDim.ToString(),
                ["viseme_spec"] = "VRM1.0_Oculus15"
            }
        };
        long off = 0;
        foreach (var (name, shape, data) in tensors)
        {
            long len = (long)data.Length * 4;
            hdr[name] = new Dictionary<string, object> { ["dtype"] = "F32", ["shape"] = shape, ["data_offsets"] = new[] { off, off + len } };
            off += len;
        }
        byte[] hb = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(hdr));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write((ulong)hb.Length);
        bw.Write(hb);
        foreach (var (_, _, data) in tensors)
        {
            byte[] buf = new byte[data.Length * 4];
            Buffer.BlockCopy(data, 0, buf, 0, buf.Length);
            bw.Write(buf);
        }
    }

    private static void WriteGgufV3(string path, List<(string Name, int[] Shape, float[] Data)> tensors, AvatarMotionCheckpoint ckpt, string quant)
    {
        const long align = 32;
        var payloads = new List<(uint Type, byte[] Bytes, ulong Offset)>();
        ulong cur = 0;
        foreach (var (_, _, data) in tensors)
        {
            uint t; byte[] b;
            if (quant == "Q8_0" && data.Length % 32 == 0) { t = 8; b = QuantQ8_0(data); }
            else if (quant == "F16") { t = 1; b = EncodeF16(data); }
            else { t = 0; b = new byte[data.Length * 4]; Buffer.BlockCopy(data, 0, b, 0, b.Length); }
            payloads.Add((t, b, cur));
            cur = (ulong)AlignUp((long)cur + b.Length, align);
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);
        bw.Write(0x46554747u); // "GGUF"
        bw.Write(3u);
        bw.Write((ulong)tensors.Count);
        bw.Write(4UL);
        WriteKvStr(bw, "general.architecture", "haven_avatar_motion_dit");
        WriteKvStr(bw, "general.name", "HavenAvatarBundle");
        WriteKvU32(bw, "general.alignment", (uint)align);
        WriteKvU32(bw, "haven.avatar.pose_dim", (uint)ckpt.PoseDim);

        for (int i = 0; i < tensors.Count; i++)
        {
            WriteStr(bw, tensors[i].Name);
            bw.Write((uint)tensors[i].Shape.Length);
            for (int d = tensors[i].Shape.Length - 1; d >= 0; d--) bw.Write((ulong)tensors[i].Shape[d]);
            bw.Write(payloads[i].Type);
            bw.Write(payloads[i].Offset);
        }

        long targetStart = AlignUp(fs.Position, align);
        if (targetStart > fs.Position) bw.Write(new byte[targetStart - fs.Position]);
        long dataStart = fs.Position;

        foreach (var p in payloads)
        {
            long pos = dataStart + (long)p.Offset;
            if (fs.Position < pos) bw.Write(new byte[pos - fs.Position]);
            bw.Write(p.Bytes);
        }
    }

    private static byte[] QuantQ8_0(float[] data)
    {
        int blocks = data.Length / 32;
        byte[] o = new byte[blocks * 34];
        for (int b = 0; b < blocks; b++)
        {
            float amax = 0;
            for (int i = 0; i < 32; i++) amax = MathF.Max(amax, MathF.Abs(data[b * 32 + i]));
            float s = amax > 1e-8f ? amax / 127f : 1e-6f;
            BinaryPrimitives.WriteHalfLittleEndian(o.AsSpan(b * 34, 2), (Half)s);
            for (int i = 0; i < 32; i++)
                o[b * 34 + 2 + i] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(data[b * 32 + i] / s), -127, 127));
        }
        return o;
    }

    private static byte[] EncodeF16(float[] d)
    {
        byte[] o = new byte[d.Length * 2];
        for (int i = 0; i < d.Length; i++) BinaryPrimitives.WriteHalfLittleEndian(o.AsSpan(i * 2, 2), (Half)d[i]);
        return o;
    }

    private static void WriteStr(BinaryWriter bw, string s) { byte[] b = Encoding.UTF8.GetBytes(s); bw.Write((ulong)b.Length); bw.Write(b); }
    private static void WriteKvStr(BinaryWriter bw, string k, string v) { WriteStr(bw, k); bw.Write(8u); WriteStr(bw, v); }
    private static void WriteKvU32(BinaryWriter bw, string k, uint v) { WriteStr(bw, k); bw.Write(4u); bw.Write(v); }
    private static long AlignUp(long v, long a) => (v % a == 0) ? v : v + (a - (v % a));
    private static string Sha256(string p) { using var fs = File.OpenRead(p); return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant(); }
}
