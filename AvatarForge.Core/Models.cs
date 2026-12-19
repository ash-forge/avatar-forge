using System.Text.Json;
using System.Text.Json.Serialization;

namespace AvatarForge.Core;

public static class AvatarJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed class HumanoidBoneDef
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int ParentIndex { get; set; } = -1;
    public float[] RestOffset { get; set; } = new float[3]; // Local offset relative to parent (meters, Y-up)
    public float[] WorldRestPos { get; set; } = new float[3];
    public bool IsRequired { get; set; } = true;
    public bool SpringPhysics { get; set; }
}

public sealed class AvatarRigAuditReport
{
    public string FileName { get; set; } = string.Empty;
    public string Format { get; set; } = "vrm-1.0";
    public int NodeCount { get; set; }
    public int JointCount { get; set; }
    public int VertexCount { get; set; }
    public int MorphTargetCount { get; set; }
    public bool HasVrmExtension { get; set; }
    public bool HasSpringBones { get; set; }
    public bool SkinWeightsNormalized { get; set; }
    public int PresentRequiredBones { get; set; }
    public int TotalRequiredBones { get; set; }
    public List<string> MissingRequiredBones { get; set; } = new();
    public List<string> DetectedExpressions { get; set; } = new();
    public double SymmetryDeviationMm { get; set; }
    public double ReadinessScore { get; set; }
    public string Grade { get; set; } = "A";
    public bool SanctuaryHavenReady { get; set; }
    public string? XWearItemType { get; set; } // "Base" (xavatar) | "Dress" (xwear)
    public int XWearResourceCount { get; set; }
    public int MaterialCount { get; set; }
    public int TextureCount { get; set; }
    public bool HasThumbnail { get; set; }
    public List<string> Findings { get; set; } = new();
}

public sealed class XWearConvertReport
{
    public string InputPath { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public string SourceFormat { get; set; } = string.Empty;
    public string TargetFormat { get; set; } = string.Empty;
    public int MeshCount { get; set; }
    public int VertexCount { get; set; }
    public int TriangleCount { get; set; }
    public int BoneCount { get; set; }
    public int BlendShapeCount { get; set; }
    public int EmbeddedTextures { get; set; }
    public AvatarRigAuditReport? OutputAudit { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public sealed class BvhMotionClip
{
    public string Name { get; set; } = "idle";
    public string Prompt { get; set; } = "calm breathing idle";
    public List<string> BoneNames { get; set; } = new();
    public int FrameCount { get; set; }
    public float FrameTimeSec { get; set; } = 1f / 30f;
    public int ChannelsPerFrame { get; set; }
    public List<float[]> Frames { get; set; } = new();
}

public sealed class VisemeFrame
{
    public float TimeSec { get; set; }
    public string DominantViseme { get; set; } = "sil";
    public float MouthOpen { get; set; }
    public float Blink { get; set; }
    public Dictionary<string, float> Weights { get; set; } = new();
}

public sealed class LipSyncTimeline
{
    public string Source { get; set; } = string.Empty;
    public int Fps { get; set; } = 30;
    public double DurationSec { get; set; }
    public List<VisemeFrame> Frames { get; set; } = new();
}

public sealed class AvatarAssetEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string Kind { get; set; } = "vrm"; // "vrm" | "glb" | "xavatar" | "xwear" | "bvh"
    public double ReadinessScore { get; set; }
    public bool SanctuaryHavenReady { get; set; }
    public int JointCount { get; set; }
    public int FrameCount { get; set; }
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AvatarTrainConfig
{
    public string RunName { get; set; } = "haven-avatar-motion-v1";
    public int Steps { get; set; } = 40;
    public float LearningRate { get; set; } = 0.015f;
    public int ClipFrames { get; set; } = 24;
    public int HiddenDim { get; set; } = 96;
    public int Seed { get; set; } = 42;
}

public sealed class AvatarTrainResult
{
    public string RunId { get; set; } = string.Empty;
    public string RunName { get; set; } = string.Empty;
    public string CheckpointPath { get; set; } = string.Empty;
    public int Steps { get; set; }
    public int ClipCount { get; set; }
    public int FrameCount { get; set; }
    public int PoseDim { get; set; }
    public double InitialLoss { get; set; }
    public double FinalLoss { get; set; }
    public double DurationSec { get; set; }
    public List<double> LossCurve { get; set; } = new();
}

public sealed class SkeletonPreviewFrame
{
    public float TimeSec { get; set; }
    // Flattened [x0,y0,z0, ...] for the 22 humanoid joints in world meters
    public float[] JointPositions { get; set; } = Array.Empty<float>();
    public string DominantViseme { get; set; } = "sil";
    public float MouthOpen { get; set; }
    public float Blink { get; set; }
}

public sealed class AvatarMotionAudition
{
    public string AuditionId { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public int OdeSteps { get; set; }
    public string BvhPath { get; set; } = string.Empty;
    public string TimelineJsonPath { get; set; } = string.Empty;
    public int FrameCount { get; set; }
    public int Fps { get; set; } = 30;
    public List<int[]> BoneEdges { get; set; } = new();
    public List<SkeletonPreviewFrame> PreviewFrames { get; set; } = new();
    public double ElapsedMs { get; set; }
}

public sealed class AvatarExportReport
{
    public string BundleName { get; set; } = string.Empty;
    public string SafeTensorsPath { get; set; } = string.Empty;
    public string SafeTensorsSha256 { get; set; } = string.Empty;
    public string GgufPath { get; set; } = string.Empty;
    public string GgufQuant { get; set; } = "Q8_0";
    public string GgufSha256 { get; set; } = string.Empty;
    public string? VrmPath { get; set; }
    public int TensorCount { get; set; }
    public bool VerifiedZeroNan { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public sealed class AvatarWorkspacePaths
{
    public string Root { get; }
    public string AvatarsDir => Path.Combine(Root, "avatars");
    public string MotionDir => Path.Combine(Root, "motions");
    public string CacheDir => Path.Combine(Root, "aflat_cache");
    public string CheckpointsDir => Path.Combine(Root, "checkpoints");
    public string AuditionsDir => Path.Combine(Root, "auditions");
    public string ExportsDir => Path.Combine(Root, "exports");
    public string KernelsDir => Path.Combine(Root, "kernels");
    public string ManifestFile => Path.Combine(Root, "manifest.json");

    public AvatarWorkspacePaths(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(AvatarsDir);
        Directory.CreateDirectory(MotionDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(CheckpointsDir);
        Directory.CreateDirectory(AuditionsDir);
        Directory.CreateDirectory(ExportsDir);
        Directory.CreateDirectory(KernelsDir);
    }

    public static string DefaultWorkspaceRoot()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "HavenSuite", "workspaces", "avatar-forge");
    }
}

public sealed class AvatarWorkspaceSummary
{
    public string Version { get; set; } = "0.1.0";
    public string WorkspacePath { get; set; } = string.Empty;
    public int AvatarCount { get; set; }
    public int MotionClipCount { get; set; }
    public int CachedAflatCount { get; set; }
    public int CheckpointCount { get; set; }
    public int ExportCount { get; set; }
}
