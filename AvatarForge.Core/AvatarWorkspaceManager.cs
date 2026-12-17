using System.Security.Cryptography;
using System.Text.Json;

namespace AvatarForge.Core;

public sealed class AvatarWorkspaceManager
{
    private readonly object _sync = new();
    public AvatarWorkspacePaths Paths { get; }
    private readonly List<AvatarAssetEntry> _assets = new();

    public AvatarWorkspaceManager(string workspaceRoot)
    {
        Paths = new AvatarWorkspacePaths(workspaceRoot);
        LoadManifest();
    }

    private void LoadManifest()
    {
        lock (_sync)
        {
            _assets.Clear();
            if (File.Exists(Paths.ManifestFile))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<List<AvatarAssetEntry>>(File.ReadAllText(Paths.ManifestFile), AvatarJson.Options);
                    if (loaded != null) _assets.AddRange(loaded);
                }
                catch { }
            }
        }
    }

    private void SaveManifestLocked() => File.WriteAllText(Paths.ManifestFile, JsonSerializer.Serialize(_assets, AvatarJson.Options));

    public List<AvatarAssetEntry> GetAssets() { lock (_sync) { return _assets.OrderByDescending(a => a.AddedAtUtc).ToList(); } }

    public AvatarWorkspaceSummary GetSummary()
    {
        lock (_sync)
        {
            return new AvatarWorkspaceSummary
            {
                Version = "0.1.0",
                WorkspacePath = Paths.Root,
                AvatarCount = _assets.Count(a => a.Kind is "vrm" or "glb"),
                MotionClipCount = _assets.Count(a => a.Kind == "bvh"),
                CachedAflatCount = Directory.GetFiles(Paths.CacheDir, "*.aflat").Length,
                CheckpointCount = Directory.GetFiles(Paths.CheckpointsDir, "*.afckpt").Length,
                ExportCount = Directory.GetFiles(Paths.ExportsDir, "*.gguf").Length
            };
        }
    }

    public (AvatarAssetEntry Asset, AvatarRigAuditReport Audit) CreateCanonicalStarterAvatar(string name = "Haven_Companion_VRM")
    {
        string safe = new(name.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());
        string vrmPath = Path.Combine(Paths.AvatarsDir, $"{safe}.vrm");
        var audit = AvatarRigEngine.WriteCanonicalVrmAvatar(vrmPath, safe);

        var entry = new AvatarAssetEntry
        {
            Id = $"av_{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}",
            Name = safe,
            FilePath = vrmPath,
            Kind = "vrm",
            ReadinessScore = audit.ReadinessScore,
            SanctuaryHavenReady = audit.SanctuaryHavenReady,
            JointCount = audit.JointCount,
            AddedAtUtc = DateTime.UtcNow
        };
        lock (_sync)
        {
            _assets.RemoveAll(a => a.FilePath.Equals(vrmPath, StringComparison.OrdinalIgnoreCase));
            _assets.Add(entry);
            SaveManifestLocked();
        }
        return (entry, audit);
    }

    public (AvatarAssetEntry Asset, AvatarRigAuditReport Audit) ImportAndAuditAvatar(string path)
    {
        string full = Path.GetFullPath(path);
        var audit = AvatarRigEngine.AuditVrmOrGlb(full);
        string ext = Path.GetExtension(full).TrimStart('.').ToLowerInvariant();
        var entry = new AvatarAssetEntry
        {
            Id = $"av_{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}",
            Name = Path.GetFileNameWithoutExtension(full),
            FilePath = full,
            Kind = ext == "vrm" ? "vrm" : "glb",
            ReadinessScore = audit.ReadinessScore,
            SanctuaryHavenReady = audit.SanctuaryHavenReady,
            JointCount = audit.JointCount,
            AddedAtUtc = DateTime.UtcNow
        };
        lock (_sync) { _assets.Add(entry); SaveManifestLocked(); }
        return (entry, audit);
    }

    public int SeedStarterKit()
    {
        int added = 0;
        string starterVrm = Path.Combine(Paths.AvatarsDir, "Haven_Companion_VRM.vrm");
        if (!File.Exists(starterVrm))
        {
            CreateCanonicalStarterAvatar("Haven_Companion_VRM");
            added++;
        }

        var clips = AvatarRigEngine.GenerateStarterMotionClips(24);
        foreach (var clip in clips)
        {
            string bvhPath = Path.Combine(Paths.MotionDir, $"{clip.Name}.bvh");
            AvatarRigEngine.WriteBvh(bvhPath, clip);
            string aflatPath = Path.Combine(Paths.CacheDir, $"{clip.Name}.aflat");
            AvatarMotionTrainer.SaveAflat(aflatPath, clip, 24);

            lock (_sync)
            {
                if (!_assets.Any(a => a.FilePath.Equals(bvhPath, StringComparison.OrdinalIgnoreCase)))
                {
                    _assets.Add(new AvatarAssetEntry
                    {
                        Id = $"mocap_{clip.Name}",
                        Name = clip.Name,
                        FilePath = bvhPath,
                        Kind = "bvh",
                        ReadinessScore = 100.0,
                        SanctuaryHavenReady = true,
                        JointCount = clip.BoneNames.Count,
                        FrameCount = clip.FrameCount,
                        AddedAtUtc = DateTime.UtcNow
                    });
                    added++;
                }
                SaveManifestLocked();
            }
        }
        return added;
    }

    public string? GetLatestCheckpointPath() =>
        Directory.GetFiles(Paths.CheckpointsDir, "*.afckpt")
            .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
            .FirstOrDefault();

    public string? GetLatestVrmPath() =>
        Directory.GetFiles(Paths.AvatarsDir, "*.vrm")
            .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
            .FirstOrDefault();
}
