using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace AvatarForge.Core;

/// <summary>
/// Clean-room, zero-NuGet .NET 10 reader, auditor, converter, and packager for VRoid Studio
/// XWear (.xwear) clothing/accessory packages and XAvatar (.xavatar) base avatar packages
/// (XItemV2 ZIP containers with JSON hierarchies, HumanoidMap bone tables, PNG textures,
/// and little-endian binary MeshInfo payloads).
/// </summary>
public static class XWearCodec
{
    // Standard Unity HumanBodyBones enum (0..54) -> VRM 1.0 camelCase bone names
    private static readonly Dictionary<int, string> UnityHumanBoneIds = new()
    {
        [0] = "hips",
        [1] = "leftUpperLeg", [2] = "rightUpperLeg",
        [3] = "leftLowerLeg", [4] = "rightLowerLeg",
        [5] = "leftFoot", [6] = "rightFoot",
        [7] = "spine", [8] = "chest", [9] = "neck", [10] = "head",
        [11] = "leftShoulder", [12] = "rightShoulder",
        [13] = "leftUpperArm", [14] = "rightUpperArm",
        [15] = "leftLowerArm", [16] = "rightLowerArm",
        [17] = "leftHand", [18] = "rightHand",
        [19] = "leftToes", [20] = "rightToes",
        [21] = "leftEye", [22] = "rightEye", [23] = "jaw",
        [24] = "leftThumbProximal", [25] = "leftThumbIntermediate", [26] = "leftThumbDistal",
        [27] = "leftIndexProximal", [28] = "leftIndexIntermediate", [29] = "leftIndexDistal",
        [30] = "leftMiddleProximal", [31] = "leftMiddleIntermediate", [32] = "leftMiddleDistal",
        [33] = "leftRingProximal", [34] = "leftRingIntermediate", [35] = "leftRingDistal",
        [36] = "leftLittleProximal", [37] = "leftLittleIntermediate", [38] = "leftLittleDistal",
        [39] = "rightThumbProximal", [40] = "rightThumbIntermediate", [41] = "rightThumbDistal",
        [42] = "rightIndexProximal", [43] = "rightIndexIntermediate", [44] = "rightIndexDistal",
        [45] = "rightMiddleProximal", [46] = "rightMiddleIntermediate", [47] = "rightMiddleDistal",
        [48] = "rightRingProximal", [49] = "rightRingIntermediate", [50] = "rightRingDistal",
        [51] = "rightLittleProximal", [52] = "rightLittleIntermediate", [53] = "rightLittleDistal",
        [54] = "upperChest"
    };

    private static readonly Dictionary<string, int> VrmBoneToUnityId =
        UnityHumanBoneIds.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);

    public sealed class ParsedMeshInfo
    {
        public string MeshGuid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int Version { get; set; } = 1;
        public Vector3[] Vertices { get; set; } = Array.Empty<Vector3>();
        public Vector3[] Normals { get; set; } = Array.Empty<Vector3>();
        public Vector4[] Tangents { get; set; } = Array.Empty<Vector4>();
        public Vector4[] Colors { get; set; } = Array.Empty<Vector4>();
        public Vector2[][] Uvs { get; set; } = new Vector2[4][];
        public (float W0, float W1, float W2, float W3, int B0, int B1, int B2, int B3)[] BoneWeights { get; set; } = Array.Empty<(float, float, float, float, int, int, int, int)>();
        public float[][] BindPosesColMajor { get; set; } = Array.Empty<float[]>();
        public List<(int Topology, int[] Indices)> SubMeshes { get; set; } = new();
        public List<(string Name, float Weight, Vector3[] DeltaPos)> BlendShapes { get; set; } = new();
    }

    public sealed class ParsedNode
    {
        public string Guid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public Vector3 Position { get; set; }
        public Vector3 LocalPosition { get; set; }
        public Quaternion LocalRotation { get; set; } = Quaternion.Identity;
        public Vector3 LocalScale { get; set; } = Vector3.One;
        public List<ParsedNode> Children { get; set; } = new();
    }

    public sealed class ParsedMeshBinding
    {
        public string MeshGuid { get; set; } = string.Empty;
        public string GameObjectGuid { get; set; } = string.Empty;
        public string RootBoneGuid { get; set; } = string.Empty;
        public List<(int Index, string BoneGuid)> Bones { get; set; } = new();
        public List<string> MaterialGuids { get; set; } = new();
        public bool IsSkinned { get; set; }
    }

    public sealed class ParsedMaterial
    {
        public string Guid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ShaderName { get; set; } = string.Empty;
        public string? MainTexGuid { get; set; }
        public string? BumpMapGuid { get; set; }
        public string? EmissionMapGuid { get; set; }
        public float[] BaseColorFactor { get; set; } = new[] { 1f, 1f, 1f, 1f };
        public bool DoubleSided { get; set; }
    }

    public sealed class ParsedResource
    {
        public string Guid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ResourceType { get; set; } = "Dress"; // "Base" | "Dress"
        public string? AccessoryAttachBone { get; set; }
        public string? AccessoryRootGuid { get; set; }
        public ParsedNode? Root { get; set; }
        public Dictionary<string, string> HumanoidBoneToGuid { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> GuidToHumanoidBone { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ParsedMeshBinding> MeshBindings { get; set; } = new();
        public bool HasPhysicsComponent { get; set; }
    }

    public sealed class ParsedXWearPackage
    {
        public string FilePath { get; set; } = string.Empty;
        public int XItemVersion { get; set; } = 2;
        public string PrimaryItemType { get; set; } = "Dress"; // "Base" (.xavatar) | "Dress" (.xwear)
        public string? LicenseItemName { get; set; }
        public string? LicenseAuthor { get; set; }
        public int MaterialCount { get; set; }
        public int TextureCount { get; set; }
        public bool HasThumbnail { get; set; }
        public List<ParsedMaterial> Materials { get; set; } = new();
        public List<ParsedResource> Resources { get; set; } = new();
        public Dictionary<string, ParsedMeshInfo> Meshes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, byte[]> TexturesPng { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[]? EmbeddedGlbBytes { get; set; }
        public string? EmbeddedGlbName { get; set; }
    }

    public static bool IsXWearExtension(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".xwear" or ".xavatar" or ".xwer";
    }

    public static bool IsZipMagic(string path)
    {
        if (!File.Exists(path)) return false;
        using var fs = File.OpenRead(path);
        if (fs.Length < 4) return false;
        Span<byte> hdr = stackalloc byte[4];
        int n = fs.Read(hdr);
        return n == 4 && hdr[0] == 0x50 && hdr[1] == 0x4B && hdr[2] == 0x03 && hdr[3] == 0x04;
    }

    public static bool IsXWearContainer(string path) => IsXWearExtension(path) || (IsZipMagic(path) && HasXWearEntries(path));

    private static bool HasXWearEntries(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return zip.Entries.Any(e =>
                NormalizeZipPath(e.FullName).EndsWith("xitem.json", StringComparison.OrdinalIgnoreCase) ||
                NormalizeZipPath(e.FullName).StartsWith("body/xresources/", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    // ──────────────────────── Archive Reader & Binary MeshInfo Decoder ────────────────────────

    public static ParsedXWearPackage ReadPackage(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"XWear/XAvatar file not found: {path}");
        if (!IsZipMagic(path))
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a valid ZIP-based .xwear/.xavatar container (missing PK header).");

        var pkg = new ParsedXWearPackage
        {
            FilePath = Path.GetFullPath(path),
            PrimaryItemType = Path.GetExtension(path).Equals(".xavatar", StringComparison.OrdinalIgnoreCase) ? "Base" : "Dress"
        };

        using var zip = ZipFile.OpenRead(path);
        var byNorm = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            string norm = NormalizeZipPath(entry.FullName);
            if (!string.IsNullOrEmpty(norm) && !norm.EndsWith('/'))
                byNorm[norm] = entry;
        }

        pkg.HasThumbnail = byNorm.Keys.Any(k => k.Equals("thumbnail.png", StringComparison.OrdinalIgnoreCase) || k.EndsWith("/thumbnail.png", StringComparison.OrdinalIgnoreCase));

        // Load textures
        foreach (var (norm, entry) in byNorm)
        {
            if ((norm.StartsWith("textures/", StringComparison.OrdinalIgnoreCase) || norm.Contains("/textures/", StringComparison.OrdinalIgnoreCase))
                && norm.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                string key = Path.GetFileNameWithoutExtension(norm);
                pkg.TexturesPng[key] = ReadZipBytes(entry);
            }
        }
        pkg.TextureCount = pkg.TexturesPng.Count;

        // Locate Body/XItem.json/XItem.json (real Pixiv XWearPackager path), Body/XItem.json, or XItem.json
        ZipArchiveEntry? xitemEntry = FindEntry(byNorm, "body/xitem.json/xitem.json")
                                   ?? FindEntry(byNorm, "body/xitem.json")
                                   ?? FindEntry(byNorm, "xitem.json")
                                   ?? byNorm.FirstOrDefault(kv => kv.Key.EndsWith("/xitem.json", StringComparison.OrdinalIgnoreCase)).Value;
        if (xitemEntry == null)
        {
            // Graceful fallback for community ZIP packages embedding a .vrm or .glb directly
            var embedded = byNorm.FirstOrDefault(kv =>
                kv.Key.EndsWith(".vrm", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.EndsWith(".glb", StringComparison.OrdinalIgnoreCase));
            if (embedded.Value != null)
            {
                pkg.EmbeddedGlbName = Path.GetFileName(embedded.Key);
                pkg.EmbeddedGlbBytes = ReadZipBytes(embedded.Value);
                return pkg;
            }
            throw new InvalidDataException("Missing Body/XItem.json/XItem.json (and no embedded .vrm/.glb found) inside archive.");
        }

        var resourceTypeByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resourceGuids = new List<string>();

        using (var doc = JsonDocument.Parse(ReadZipBytes(xitemEntry)))
        {
            var root = doc.RootElement;
            if (TryProp(root, "XItemVersion", out var verEl) && verEl.ValueKind == JsonValueKind.Number)
                pkg.XItemVersion = verEl.GetInt32();
            if (TryProp(root, "XResourceMaterials", out var matEl) && matEl.ValueKind == JsonValueKind.Array)
            {
                pkg.MaterialCount = matEl.GetArrayLength();
                foreach (var mEl in matEl.EnumerateArray())
                    pkg.Materials.Add(ParseMaterialJson(mEl));
            }
            if (TryProp(root, "XResourceTextures", out var texEl) && texEl.ValueKind == JsonValueKind.Array)
                pkg.TextureCount = Math.Max(pkg.TextureCount, texEl.GetArrayLength());

            if (TryProp(root, "XResourceInfoList", out var infoList) && infoList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in infoList.EnumerateArray())
                {
                    string guid = TryProp(item, "Guid", out var gEl) ? (gEl.GetString() ?? "") : "";
                    string rType = ParseResourceType(item);
                    if (!string.IsNullOrWhiteSpace(guid))
                    {
                        resourceGuids.Add(guid);
                        resourceTypeByGuid[guid] = rType;
                    }
                    if (TryProp(item, "License", out var licEl) && licEl.ValueKind == JsonValueKind.Object)
                    {
                        if (TryProp(licEl, "contents", out var contentsEl) && contentsEl.ValueKind == JsonValueKind.Array && contentsEl.GetArrayLength() > 0)
                        {
                            var firstLic = contentsEl[0];
                            if (TryProp(firstLic, "itemName", out var inEl) && !string.IsNullOrWhiteSpace(inEl.GetString()))
                                pkg.LicenseItemName ??= inEl.GetString();
                            if (TryProp(firstLic, "author", out var auEl) && !string.IsNullOrWhiteSpace(auEl.GetString()))
                                pkg.LicenseAuthor ??= auEl.GetString();
                        }
                        else
                        {
                            if (TryProp(licEl, "Author", out var auEl) && !string.IsNullOrWhiteSpace(auEl.GetString()))
                                pkg.LicenseAuthor ??= auEl.GetString();
                        }
                    }
                }
            }
        }

        if (resourceTypeByGuid.Values.Any(t => t.Equals("Base", StringComparison.OrdinalIgnoreCase)))
            pkg.PrimaryItemType = "Base";
        else if (resourceTypeByGuid.Count > 0)
            pkg.PrimaryItemType = "Dress";

        // Discover any XResources entries even if XResourceInfoList was sparse
        foreach (var norm in byNorm.Keys)
        {
            if (norm.StartsWith("body/xresources/", StringComparison.OrdinalIgnoreCase))
            {
                string fileKey = Path.GetFileName(norm);
                string baseGuid = fileKey.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? fileKey[..^5] : fileKey;
                if (!resourceGuids.Any(g => g.Equals(baseGuid, StringComparison.OrdinalIgnoreCase)))
                    resourceGuids.Add(baseGuid);
            }
        }

        foreach (string guid in resourceGuids)
        {
            var resEntry = FindEntry(byNorm, $"body/xresources/{guid}")
                        ?? FindEntry(byNorm, $"body/xresources/{guid}.json");
            if (resEntry == null) continue;
            var parsedRes = ParseXResourceJson(ReadZipBytes(resEntry), guid, resourceTypeByGuid.GetValueOrDefault(guid, pkg.PrimaryItemType));
            pkg.Resources.Add(parsedRes);
        }

        // Parse binary Mesh/<guid> payloads
        var meshGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in pkg.Resources)
            foreach (var mb in r.MeshBindings)
                if (!string.IsNullOrWhiteSpace(mb.MeshGuid))
                    meshGuids.Add(mb.MeshGuid);

        foreach (var (norm, entry) in byNorm)
        {
            if (norm.StartsWith("mesh/", StringComparison.OrdinalIgnoreCase))
            {
                string mg = Path.GetFileName(norm);
                meshGuids.Add(mg);
            }
        }

        foreach (string mg in meshGuids)
        {
            var me = FindEntry(byNorm, $"mesh/{mg}");
            if (me == null) continue;
            byte[] raw = ReadZipBytes(me);
            if (raw.Length < 12) continue;
            try
            {
                var mesh = ParseMeshInfoBinary(raw, mg);
                pkg.Meshes[mg] = mesh;
            }
            catch { /* Ignore corrupted auxiliary mesh blobs; auditor flags missing meshes */ }
        }

        return pkg;
    }

    public static ParsedMeshInfo ParseMeshInfoBinary(byte[] data, string meshGuid)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);

        var m = new ParsedMeshInfo
        {
            MeshGuid = meshGuid,
            Version = br.ReadInt32(),
            Name = br.ReadString()
        };
        int headerVertexCount = br.ReadInt32();

        m.Vertices = ReadVec3Array(br);
        m.Normals = ReadVec3Array(br);
        m.Tangents = ReadVec4Array(br);
        m.Colors = ReadVec4Array(br);

        for (int ch = 0; ch < 4; ch++)
            m.Uvs[ch] = ReadVec2Array(br);

        int bwCount = br.ReadInt32();
        if (bwCount < 0 || bwCount > 5_000_000) throw new InvalidDataException($"Invalid BoneWeight count: {bwCount}");
        m.BoneWeights = new (float, float, float, float, int, int, int, int)[bwCount];
        for (int i = 0; i < bwCount; i++)
        {
            float w0 = br.ReadSingle(), w1 = br.ReadSingle(), w2 = br.ReadSingle(), w3 = br.ReadSingle();
            int b0 = br.ReadInt32(), b1 = br.ReadInt32(), b2 = br.ReadInt32(), b3 = br.ReadInt32();
            m.BoneWeights[i] = (w0, w1, w2, w3, b0, b1, b2, b3);
        }

        int bpCount = br.ReadInt32();
        if (bpCount < 0 || bpCount > 100_000) throw new InvalidDataException($"Invalid BindPose count: {bpCount}");
        m.BindPosesColMajor = new float[bpCount][];
        for (int i = 0; i < bpCount; i++)
        {
            float[] mat = new float[16];
            for (int k = 0; k < 16; k++) mat[k] = br.ReadSingle();
            m.BindPosesColMajor[i] = mat;
        }

        int subCount = br.ReadInt32();
        if (subCount < 0 || subCount > 100_000) throw new InvalidDataException($"Invalid SubMesh count: {subCount}");
        for (int s = 0; s < subCount; s++)
        {
            int topo = br.ReadInt32();
            int idxCount = br.ReadInt32();
            if (idxCount < 0 || idxCount > 20_000_000) throw new InvalidDataException($"Invalid SubMesh index count: {idxCount}");
            int[] idx = new int[idxCount];
            for (int k = 0; k < idxCount; k++) idx[k] = br.ReadInt32();
            m.SubMeshes.Add((topo, idx));
        }

        if (ms.Position + 4 <= ms.Length)
        {
            int bsCount = br.ReadInt32();
            if (bsCount >= 0 && bsCount <= 10_000)
            {
                int vCnt = headerVertexCount > 0 ? headerVertexCount : m.Vertices.Length;
                for (int b = 0; b < bsCount && ms.Position < ms.Length; b++)
                {
                    string bsName = br.ReadString();
                    int frameCount = br.ReadInt32();
                    Vector3[]? finalDeltaPos = null;
                    float finalWeight = 100f;
                    for (int f = 0; f < frameCount; f++)
                    {
                        float w = br.ReadSingle();
                        var dp = new Vector3[vCnt];
                        for (int v = 0; v < vCnt; v++)
                        {
                            dp[v] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            // Skip deltaNormal (3 floats) + deltaTangent (3 floats)
                            br.ReadSingle(); br.ReadSingle(); br.ReadSingle();
                            br.ReadSingle(); br.ReadSingle(); br.ReadSingle();
                        }
                        finalDeltaPos = dp;
                        finalWeight = w;
                    }
                    if (finalDeltaPos != null)
                        m.BlendShapes.Add((bsName, finalWeight, finalDeltaPos));
                }
            }
        }

        return m;
    }

    public static byte[] WriteMeshInfoBinary(ParsedMeshInfo m)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(m.Version > 0 ? m.Version : 1);
        bw.Write(m.Name ?? "Mesh");
        bw.Write(m.Vertices.Length);

        WriteVec3Array(bw, m.Vertices);
        WriteVec3Array(bw, m.Normals);
        WriteVec4Array(bw, m.Tangents);
        WriteVec4Array(bw, m.Colors);

        for (int ch = 0; ch < 4; ch++)
            WriteVec2Array(bw, (ch < m.Uvs.Length && m.Uvs[ch] != null) ? m.Uvs[ch] : Array.Empty<Vector2>());

        bw.Write(m.BoneWeights.Length);
        foreach (var w in m.BoneWeights)
        {
            bw.Write(w.W0); bw.Write(w.W1); bw.Write(w.W2); bw.Write(w.W3);
            bw.Write(w.B0); bw.Write(w.B1); bw.Write(w.B2); bw.Write(w.B3);
        }

        bw.Write(m.BindPosesColMajor.Length);
        foreach (var mat in m.BindPosesColMajor)
            for (int k = 0; k < 16; k++) bw.Write(k < mat.Length ? mat[k] : (k % 5 == 0 ? 1f : 0f));

        bw.Write(m.SubMeshes.Count);
        foreach (var (topo, indices) in m.SubMeshes)
        {
            bw.Write(topo);
            bw.Write(indices.Length);
            foreach (int i in indices) bw.Write(i);
        }

        bw.Write(m.BlendShapes.Count);
        foreach (var (bsName, weight, deltaPos) in m.BlendShapes)
        {
            bw.Write(bsName);
            bw.Write(1); // 1 frame
            bw.Write(weight > 0 ? weight : 100f);
            for (int v = 0; v < m.Vertices.Length; v++)
            {
                Vector3 dv = v < deltaPos.Length ? deltaPos[v] : Vector3.Zero;
                bw.Write(dv.X); bw.Write(dv.Y); bw.Write(dv.Z);
                bw.Write(0f); bw.Write(0f); bw.Write(0f); // deltaNormal
                bw.Write(0f); bw.Write(0f); bw.Write(0f); // deltaTangent
            }
        }

        bw.Write(0); // CurrentBlendShapeWeights count
        bw.Flush();
        return ms.ToArray();
    }

    // ──────────────────────── Compliance Auditor (.xwear / .xavatar) ────────────────────────

    public static AvatarRigAuditReport AuditXWearPackage(string path)
    {
        var report = new AvatarRigAuditReport
        {
            FileName = Path.GetFileName(path),
            TotalRequiredBones = AvatarRigEngine.CoreRequiredBones.Length
        };

        ParsedXWearPackage pkg;
        try
        {
            pkg = ReadPackage(path);
        }
        catch (Exception ex)
        {
            report.Format = IsXWearExtension(path) ? "xwear-v2" : "unknown";
            report.Grade = "FAIL";
            report.Findings.Add(ex.Message);
            return report;
        }

        // Community ZIP wrapping a direct .vrm/.glb
        if (pkg.EmbeddedGlbBytes != null)
        {
            string tmp = Path.Combine(Path.GetTempPath(), $"af-xwear-{Guid.NewGuid():N}-{pkg.EmbeddedGlbName}");
            try
            {
                File.WriteAllBytes(tmp, pkg.EmbeddedGlbBytes);
                var inner = AvatarRigEngine.AuditVrmOrGlb(tmp);
                inner.FileName = Path.GetFileName(path);
                inner.Format = Path.GetExtension(path).Equals(".xavatar", StringComparison.OrdinalIgnoreCase) ? "xavatar-glb" : "xwear-glb";
                inner.Findings.Insert(0, $"Unpacked embedded '{pkg.EmbeddedGlbName}' from ZIP container.");
                return inner;
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        bool isBase = pkg.PrimaryItemType.Equals("Base", StringComparison.OrdinalIgnoreCase);
        report.Format = isBase ? $"xavatar-v{pkg.XItemVersion}" : $"xwear-v{pkg.XItemVersion}";
        report.XWearItemType = isBase ? "Base" : "Dress";
        report.XWearResourceCount = pkg.Resources.Count;
        report.MaterialCount = pkg.MaterialCount;
        report.TextureCount = pkg.TextureCount;
        report.HasThumbnail = pkg.HasThumbnail;
        report.HasVrmExtension = false;

        var allNodes = new Dictionary<string, ParsedNode>(StringComparer.OrdinalIgnoreCase);
        var mappedBones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var boneWorldPos = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        int maxSkinJoints = 0;

        var accessoryAttachments = new List<string>();
        foreach (var res in pkg.Resources)
        {
            if (res.Root != null)
            {
                CollectNodes(res.Root, allNodes);
                foreach (var kv in res.HumanoidBoneToGuid)
                {
                    mappedBones.Add(kv.Key);
                    if (allNodes.TryGetValue(kv.Value, out var node))
                        boneWorldPos[kv.Key] = node.Position;
                }
                if (!string.IsNullOrWhiteSpace(res.AccessoryAttachBone))
                {
                    mappedBones.Add(res.AccessoryAttachBone);
                    accessoryAttachments.Add(res.AccessoryAttachBone);
                }
                foreach (var n in allNodes.Values)
                {
                    string norm = NormalizeBoneName(n.Name);
                    if (VrmBoneToUnityId.ContainsKey(norm))
                    {
                        mappedBones.Add(norm);
                        boneWorldPos.TryAdd(norm, n.Position);
                    }
                }
            }
            if (res.HasPhysicsComponent) report.HasSpringBones = true;
            foreach (var mb in res.MeshBindings)
                maxSkinJoints = Math.Max(maxSkinJoints, mb.Bones.Count);
        }

        report.NodeCount = allNodes.Count;
        report.JointCount = Math.Max(maxSkinJoints, mappedBones.Count);

        foreach (string req in AvatarRigEngine.CoreRequiredBones)
        {
            if (mappedBones.Contains(req)) report.PresentRequiredBones++;
            else report.MissingRequiredBones.Add(req);
        }

        // Inspect all parsed binary MeshInfo payloads
        int totalVerts = 0;
        int totalMorphs = 0;
        bool hasSkinnedWeights = false;
        bool weightsNormalized = true;
        var expressions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mesh in pkg.Meshes.Values)
        {
            totalVerts += mesh.Vertices.Length;
            totalMorphs += mesh.BlendShapes.Count;
            foreach (var bs in mesh.BlendShapes)
            {
                string? vrmExpr = MapBlendShapeToVrmExpression(bs.Name);
                if (vrmExpr != null) expressions.Add(vrmExpr);
            }
            if (mesh.BoneWeights.Length > 0)
            {
                hasSkinnedWeights = true;
                int checkN = Math.Min(512, mesh.BoneWeights.Length);
                for (int i = 0; i < checkN; i++)
                {
                    var bw = mesh.BoneWeights[i];
                    float sum = bw.W0 + bw.W1 + bw.W2 + bw.W3;
                    if (sum > 0.001f && MathF.Abs(sum - 1.0f) > 0.03f)
                    {
                        weightsNormalized = false;
                        break;
                    }
                }
            }
        }

        report.VertexCount = totalVerts;
        report.MorphTargetCount = totalMorphs;
        report.DetectedExpressions = expressions.OrderBy(e => e).ToList();
        report.SkinWeightsNormalized = hasSkinnedWeights ? weightsNormalized : (pkg.Meshes.Count > 0 && !isBase);

        // L/R symmetry check when arm/leg bones are present
        double symErr = 0;
        int symPairs = 0;
        foreach (var (l, r) in new[] { ("leftUpperArm", "rightUpperArm"), ("leftUpperLeg", "rightUpperLeg") })
        {
            if (boneWorldPos.TryGetValue(l, out var vl) && boneWorldPos.TryGetValue(r, out var vr))
            {
                symErr += Math.Abs(vl.X + vr.X) + Math.Abs(vl.Y - vr.Y) + Math.Abs(vl.Z - vr.Z);
                symPairs++;
            }
        }
        report.SymmetryDeviationMm = symPairs > 0 ? Math.Round((symErr / symPairs) * 1000.0, 2) : 0.0;

        double score = 100.0;
        string itemMeta = !string.IsNullOrWhiteSpace(pkg.LicenseItemName)
            ? $" \"{pkg.LicenseItemName}\"" + (!string.IsNullOrWhiteSpace(pkg.LicenseAuthor) ? $" by {pkg.LicenseAuthor}" : "")
            : "";
        report.Findings.Add($"Valid VRoid XItem v{pkg.XItemVersion}{itemMeta} ({(isBase ? "Base Avatar / .xavatar" : "Wearable Outfit / .xwear")}) with {pkg.Resources.Count} resource(s), {pkg.Meshes.Count} binary mesh(es), {pkg.MaterialCount} material(s), {pkg.TextureCount} texture(s).");
        if (accessoryAttachments.Count > 0)
            report.Findings.Add($"Accessory root anchored to Unity Humanoid bone(s): {string.Join(", ", accessoryAttachments.Distinct(StringComparer.OrdinalIgnoreCase))}.");

        if (pkg.Meshes.Count == 0 || totalVerts == 0)
        {
            score -= 40;
            report.Findings.Add("No valid binary Mesh/<guid> geometry found inside package.");
        }
        else
        {
            report.Findings.Add($"Decoded {totalVerts:N0} vertices across {pkg.Meshes.Count} binary MeshInfo payload(s).");
        }

        if (isBase)
        {
            if (report.MissingRequiredBones.Count > 0)
            {
                score -= Math.Min(45.0, report.MissingRequiredBones.Count * 5.0);
                report.Findings.Add($"Missing {report.MissingRequiredBones.Count} core humanoid bones: {string.Join(", ", report.MissingRequiredBones.Take(5))}");
            }
            else
            {
                report.Findings.Add($"All {AvatarRigEngine.CoreRequiredBones.Length} core VRM/Unity humanoid bones verified in XResourceHumanoidMap.");
            }
            if (!hasSkinnedWeights || !weightsNormalized)
            {
                score -= 20;
                report.Findings.Add("Skin BoneWeights missing or unnormalized.");
            }
            else
            {
                report.Findings.Add($"Normalized 4-bone skinning verified across {report.JointCount} joints.");
            }
            if (totalMorphs >= 5)
                report.Findings.Add($"{totalMorphs} blendshapes detected ({report.DetectedExpressions.Count} mapped to VRM expressions).");
            else
            {
                score -= 12;
                report.Findings.Add("Fewer than 5 facial blendshapes detected (lip-sync limited).");
            }
        }
        else
        {
            // Dress (.xwear) clothing/accessory legitimately binds only its target attachment bones
            if (mappedBones.Count == 0 && !hasSkinnedWeights)
            {
                score -= 25;
                report.Findings.Add("No HumanoidMap attachment bones or SkinnedMeshRenderer bindings detected for wearable.");
            }
            else
            {
                report.Findings.Add($"Wearable bone map verified: {mappedBones.Count} attachment bone(s) mapped for auto-fitting & VRM conversion.");
            }
            if (hasSkinnedWeights && !weightsNormalized)
            {
                score -= 18;
                report.Findings.Add("One or more wearable vertices have unnormalized BoneWeights.");
            }
            else if (hasSkinnedWeights)
            {
                report.Findings.Add("Normalized 4-bone wearable skin weights verified.");
            }
        }

        if (report.HasSpringBones)
            report.Findings.Add("SpringBone / PhysBone secondary cloth/hair physics components detected.");
        if (pkg.HasThumbnail)
            report.Findings.Add("Embedded VRoid Thumbnail.png preview present.");

        report.ReadinessScore = Math.Round(Math.Clamp(score, 0, 100), 1);
        report.Grade = report.ReadinessScore switch { >= 95 => "A+", >= 88 => "A", >= 78 => "B", >= 60 => "C", _ => "FAIL" };
        report.SanctuaryHavenReady = isBase
            ? (report.MissingRequiredBones.Count == 0 && report.SkinWeightsNormalized && report.ReadinessScore >= 80)
            : (pkg.Meshes.Count > 0 && totalVerts > 0 && report.ReadinessScore >= 78);
        return report;
    }

    // ──────────────────────── Converter: .xwear / .xavatar -> VRM 1.0 (.vrm / .glb) ────────────────────────

    public static XWearConvertReport ConvertXWearToVrm(string inputPath, string outputVrmPath)
    {
        var pkg = ReadPackage(inputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputVrmPath))!);

        if (pkg.EmbeddedGlbBytes != null)
        {
            File.WriteAllBytes(outputVrmPath, pkg.EmbeddedGlbBytes);
            var embAudit = AvatarRigEngine.AuditVrmOrGlb(outputVrmPath);
            return new XWearConvertReport
            {
                InputPath = Path.GetFullPath(inputPath),
                OutputPath = Path.GetFullPath(outputVrmPath),
                SourceFormat = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant(),
                TargetFormat = "vrm-1.0",
                MeshCount = 1,
                VertexCount = embAudit.VertexCount,
                BoneCount = embAudit.JointCount,
                BlendShapeCount = embAudit.MorphTargetCount,
                OutputAudit = embAudit,
                Summary = $"Extracted embedded VRM/GLB from '{Path.GetFileName(inputPath)}' -> '{Path.GetFileName(outputVrmPath)}' (Score {embAudit.ReadinessScore}/100)."
            };
        }

        // Flatten hierarchy nodes across resources, converting Unity left-handed -> glTF right-handed Y-up
        var guidToNodeIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var gltfNodes = new List<Dictionary<string, object>>();
        var rootNodeIndices = new List<int>();
        var humanBones = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        int AddTree(ParsedNode n)
        {
            int idx = gltfNodes.Count;
            var nd = new Dictionary<string, object>
            {
                ["name"] = string.IsNullOrWhiteSpace(n.Name) ? $"Node_{idx}" : n.Name
            };
            Vector3 t = new(-n.LocalPosition.X, n.LocalPosition.Y, n.LocalPosition.Z);
            if (t.LengthSquared() > 1e-10f)
                nd["translation"] = new[] { t.X, t.Y, t.Z };

            Quaternion q = new(-n.LocalRotation.X, n.LocalRotation.Y, n.LocalRotation.Z, -n.LocalRotation.W);
            if (q.LengthSquared() < 1e-6f) q = Quaternion.Identity;
            else q = Quaternion.Normalize(q);
            if (MathF.Abs(q.X) > 1e-6f || MathF.Abs(q.Y) > 1e-6f || MathF.Abs(q.Z) > 1e-6f || MathF.Abs(MathF.Abs(q.W) - 1f) > 1e-6f)
                nd["rotation"] = new[] { q.X, q.Y, q.Z, q.W };

            float sx = n.LocalScale.X > 1e-5f ? n.LocalScale.X : 1f;
            float sy = n.LocalScale.Y > 1e-5f ? n.LocalScale.Y : 1f;
            float sz = n.LocalScale.Z > 1e-5f ? n.LocalScale.Z : 1f;
            if (MathF.Abs(sx - 1f) > 1e-5f || MathF.Abs(sy - 1f) > 1e-5f || MathF.Abs(sz - 1f) > 1e-5f)
                nd["scale"] = new[] { sx, sy, sz };

            gltfNodes.Add(nd);
            if (!string.IsNullOrWhiteSpace(n.Guid)) guidToNodeIdx[n.Guid] = idx;

            if (n.Children.Count > 0)
            {
                var childIds = new List<int>(n.Children.Count);
                foreach (var ch in n.Children) childIds.Add(AddTree(ch));
                nd["children"] = childIds;
            }
            return idx;
        }

        foreach (var res in pkg.Resources)
        {
            int rootIdx = -1;
            if (res.Root != null)
            {
                rootIdx = AddTree(res.Root);
                rootNodeIndices.Add(rootIdx);
            }

            foreach (var (boneName, boneGuid) in res.HumanoidBoneToGuid)
            {
                if (guidToNodeIdx.TryGetValue(boneGuid, out int nodeIdx))
                    humanBones[boneName] = new { node = nodeIdx };
            }

            if (!string.IsNullOrWhiteSpace(res.AccessoryAttachBone) && !humanBones.ContainsKey(res.AccessoryAttachBone))
            {
                int anchorIdx = -1;
                if (!string.IsNullOrWhiteSpace(res.AccessoryRootGuid) && guidToNodeIdx.TryGetValue(res.AccessoryRootGuid, out int arIdx))
                    anchorIdx = arIdx;
                else if (res.MeshBindings.Count > 0 && guidToNodeIdx.TryGetValue(res.MeshBindings[0].RootBoneGuid, out int rbIdx))
                    anchorIdx = rbIdx;
                else if (rootIdx >= 0)
                    anchorIdx = rootIdx;
                if (anchorIdx >= 0)
                    humanBones[res.AccessoryAttachBone] = new { node = anchorIdx };
            }
        }

        // Fallback bone matching by node name if HumanoidMap omitted any standard bones
        for (int i = 0; i < gltfNodes.Count; i++)
        {
            string nm = NormalizeBoneName(gltfNodes[i]["name"].ToString() ?? "");
            if (VrmBoneToUnityId.ContainsKey(nm) && !humanBones.ContainsKey(nm))
                humanBones[nm] = new { node = i };
        }

        // Assemble binary glTF buffer chunks for meshes, skins, blendshapes & optional primary PNG texture
        using var binMs = new MemoryStream();
        var bufferViews = new List<object>();
        var accessors = new List<object>();
        var meshes = new List<object>();
        var skins = new List<object>();
        var exprPresets = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        int AlignBin()
        {
            int pad = (int)((4 - (binMs.Length % 4)) % 4);
            for (int p = 0; p < pad; p++) binMs.WriteByte(0);
            return (int)binMs.Position;
        }

        int AddBufferView(byte[] payload, int? target = null)
        {
            int off = AlignBin();
            binMs.Write(payload, 0, payload.Length);
            int idx = bufferViews.Count;
            if (target.HasValue)
                bufferViews.Add(new { buffer = 0, byteOffset = off, byteLength = payload.Length, target = target.Value });
            else
                bufferViews.Add(new { buffer = 0, byteOffset = off, byteLength = payload.Length });
            return idx;
        }

        // Embed real material textures (_MainTex albedo, _BumpMap normal, _EmissionMap emissive) from XResourceMaterials
        var images = new List<object>();
        var textures = new List<object>();
        var materials = new List<object>();
        var texGuidToIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int embeddedTexCount = 0;

        int? TryEmbedTexture(string? texGuid)
        {
            if (string.IsNullOrWhiteSpace(texGuid)) return null;
            if (texGuidToIdx.TryGetValue(texGuid, out int existing)) return existing;
            if (!pkg.TexturesPng.TryGetValue(texGuid, out var pngBytes) || pngBytes.Length < 8) return null;
            int bvTex = AddBufferView(pngBytes);
            int imgIdx = images.Count;
            images.Add(new { mimeType = "image/png", bufferView = bvTex, name = texGuid });
            int texIdx = textures.Count;
            textures.Add(new { source = imgIdx });
            texGuidToIdx[texGuid] = texIdx;
            embeddedTexCount++;
            return texIdx;
        }

        var primaryMat = pkg.Materials.FirstOrDefault();
        int? mainTexIdx = TryEmbedTexture(primaryMat?.MainTexGuid);
        if (!mainTexIdx.HasValue && pkg.TexturesPng.Count > 0)
            mainTexIdx = TryEmbedTexture(pkg.TexturesPng.Keys.First());
        int? bumpTexIdx = TryEmbedTexture(primaryMat?.BumpMapGuid);
        int? emissiveTexIdx = TryEmbedTexture(primaryMat?.EmissionMapGuid);

        var pbr = new Dictionary<string, object>
        {
            ["baseColorFactor"] = primaryMat?.BaseColorFactor ?? (mainTexIdx.HasValue ? new[] { 1f, 1f, 1f, 1f } : new[] { 0.82f, 0.78f, 0.96f, 1.0f }),
            ["metallicFactor"] = 0.05f,
            ["roughnessFactor"] = 0.82f
        };
        if (mainTexIdx.HasValue) pbr["baseColorTexture"] = new { index = mainTexIdx.Value };

        var gltfMat = new Dictionary<string, object>
        {
            ["name"] = string.IsNullOrWhiteSpace(primaryMat?.Name) ? "XWearBaseMaterial" : primaryMat.Name,
            ["pbrMetallicRoughness"] = pbr
        };
        if (primaryMat?.DoubleSided == true) gltfMat["doubleSided"] = true;
        if (bumpTexIdx.HasValue) gltfMat["normalTexture"] = new { index = bumpTexIdx.Value };
        if (emissiveTexIdx.HasValue)
        {
            gltfMat["emissiveTexture"] = new { index = emissiveTexIdx.Value };
            gltfMat["emissiveFactor"] = new[] { 1f, 1f, 1f };
        }
        materials.Add(gltfMat);

        // Collect mesh bindings (fallback to standalone parsed meshes if bindings list was empty)
        var allBindings = new List<ParsedMeshBinding>();
        foreach (var r in pkg.Resources) allBindings.AddRange(r.MeshBindings);
        if (allBindings.Count == 0)
        {
            foreach (var mg in pkg.Meshes.Keys)
                allBindings.Add(new ParsedMeshBinding { MeshGuid = mg, IsSkinned = pkg.Meshes[mg].BoneWeights.Length > 0 });
        }

        int totalVerts = 0, totalTris = 0, totalMorphs = 0;

        foreach (var binding in allBindings)
        {
            if (!pkg.Meshes.TryGetValue(binding.MeshGuid, out var m) || m.Vertices.Length == 0)
                continue;

            int vCount = m.Vertices.Length;
            totalVerts += vCount;

            // Positions (Unity X -> glTF -X)
            byte[] posBuf = new byte[vCount * 12];
            Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);
            for (int i = 0; i < vCount; i++)
            {
                Vector3 v = new(-m.Vertices[i].X, m.Vertices[i].Y, m.Vertices[i].Z);
                mn = Vector3.Min(mn, v); mx = Vector3.Max(mx, v);
                BinaryPrimitives.WriteSingleLittleEndian(posBuf.AsSpan(i * 12, 4), v.X);
                BinaryPrimitives.WriteSingleLittleEndian(posBuf.AsSpan(i * 12 + 4, 4), v.Y);
                BinaryPrimitives.WriteSingleLittleEndian(posBuf.AsSpan(i * 12 + 8, 4), v.Z);
            }
            int bvPos = AddBufferView(posBuf, 34962);
            int accPos = accessors.Count;
            accessors.Add(new { bufferView = bvPos, componentType = 5126, count = vCount, type = "VEC3", min = new[] { mn.X, mn.Y, mn.Z }, max = new[] { mx.X, mx.Y, mx.Z } });

            var attrs = new Dictionary<string, object> { ["POSITION"] = accPos };

            // Normals
            if (m.Normals.Length == vCount)
            {
                byte[] nBuf = new byte[vCount * 12];
                for (int i = 0; i < vCount; i++)
                {
                    Vector3 n = new(-m.Normals[i].X, m.Normals[i].Y, m.Normals[i].Z);
                    if (n.LengthSquared() > 1e-8f) n = Vector3.Normalize(n);
                    else n = Vector3.UnitY;
                    BinaryPrimitives.WriteSingleLittleEndian(nBuf.AsSpan(i * 12, 4), n.X);
                    BinaryPrimitives.WriteSingleLittleEndian(nBuf.AsSpan(i * 12 + 4, 4), n.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(nBuf.AsSpan(i * 12 + 8, 4), n.Z);
                }
                int bvN = AddBufferView(nBuf, 34962);
                int accN = accessors.Count;
                accessors.Add(new { bufferView = bvN, componentType = 5126, count = vCount, type = "VEC3" });
                attrs["NORMAL"] = accN;
            }

            // Primary UV0 (flip V: glTF top-left vs Unity bottom-left)
            if (m.Uvs.Length > 0 && m.Uvs[0] != null && m.Uvs[0].Length == vCount)
            {
                byte[] uvBuf = new byte[vCount * 8];
                for (int i = 0; i < vCount; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(uvBuf.AsSpan(i * 8, 4), m.Uvs[0][i].X);
                    BinaryPrimitives.WriteSingleLittleEndian(uvBuf.AsSpan(i * 8 + 4, 4), 1f - m.Uvs[0][i].Y);
                }
                int bvUv = AddBufferView(uvBuf, 34962);
                int accUv = accessors.Count;
                accessors.Add(new { bufferView = bvUv, componentType = 5126, count = vCount, type = "VEC2" });
                attrs["TEXCOORD_0"] = accUv;
            }

            // Skinning (JOINTS_0 + WEIGHTS_0 + Skin inverseBindMatrices)
            int? skinIndex = null;
            if (m.BoneWeights.Length == vCount && (binding.Bones.Count > 0 || gltfNodes.Count > 0))
            {
                var jointList = new List<int>();
                if (binding.Bones.Count > 0)
                {
                    foreach (var (_, bGuid) in binding.Bones.OrderBy(b => b.Index))
                        jointList.Add(guidToNodeIdx.TryGetValue(bGuid, out int ni) ? ni : 0);
                }
                else
                {
                    int needed = Math.Max(1, m.BindPosesColMajor.Length);
                    for (int k = 0; k < needed; k++) jointList.Add(Math.Min(k, Math.Max(0, gltfNodes.Count - 1)));
                }

                int maxJ = Math.Max(1, jointList.Count);
                byte[] jBuf = new byte[vCount * 8];
                byte[] wBuf = new byte[vCount * 16];
                for (int i = 0; i < vCount; i++)
                {
                    var bw = m.BoneWeights[i];
                    ushort b0 = (ushort)Math.Clamp(bw.B0, 0, maxJ - 1);
                    ushort b1 = (ushort)Math.Clamp(bw.B1, 0, maxJ - 1);
                    ushort b2 = (ushort)Math.Clamp(bw.B2, 0, maxJ - 1);
                    ushort b3 = (ushort)Math.Clamp(bw.B3, 0, maxJ - 1);
                    float s = bw.W0 + bw.W1 + bw.W2 + bw.W3;
                    float w0, w1, w2, w3;
                    if (s > 1e-6f) { w0 = bw.W0 / s; w1 = bw.W1 / s; w2 = bw.W2 / s; w3 = bw.W3 / s; }
                    else { w0 = 1f; w1 = w2 = w3 = 0f; }

                    BinaryPrimitives.WriteUInt16LittleEndian(jBuf.AsSpan(i * 8, 2), b0);
                    BinaryPrimitives.WriteUInt16LittleEndian(jBuf.AsSpan(i * 8 + 2, 2), b1);
                    BinaryPrimitives.WriteUInt16LittleEndian(jBuf.AsSpan(i * 8 + 4, 2), b2);
                    BinaryPrimitives.WriteUInt16LittleEndian(jBuf.AsSpan(i * 8 + 6, 2), b3);

                    BinaryPrimitives.WriteSingleLittleEndian(wBuf.AsSpan(i * 16, 4), w0);
                    BinaryPrimitives.WriteSingleLittleEndian(wBuf.AsSpan(i * 16 + 4, 4), w1);
                    BinaryPrimitives.WriteSingleLittleEndian(wBuf.AsSpan(i * 16 + 8, 4), w2);
                    BinaryPrimitives.WriteSingleLittleEndian(wBuf.AsSpan(i * 16 + 12, 4), w3);
                }

                int bvJ = AddBufferView(jBuf, 34962);
                int accJ = accessors.Count;
                accessors.Add(new { bufferView = bvJ, componentType = 5123, count = vCount, type = "VEC4" });
                attrs["JOINTS_0"] = accJ;

                int bvW = AddBufferView(wBuf, 34962);
                int accW = accessors.Count;
                accessors.Add(new { bufferView = bvW, componentType = 5126, count = vCount, type = "VEC4" });
                attrs["WEIGHTS_0"] = accW;

                // Inverse bind matrices: conjugate Unity LH column-major matrix by S = diag(-1,1,1,1)
                byte[] ibmBuf = new byte[jointList.Count * 64];
                for (int j = 0; j < jointList.Count; j++)
                {
                    float[] src = j < m.BindPosesColMajor.Length && m.BindPosesColMajor[j].Length == 16
                        ? m.BindPosesColMajor[j]
                        : new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
                    float[] dst = ConvertColumnMajorLHtoRH(src);
                    for (int k = 0; k < 16; k++)
                        BinaryPrimitives.WriteSingleLittleEndian(ibmBuf.AsSpan(j * 64 + k * 4, 4), dst[k]);
                }
                int bvIbm = AddBufferView(ibmBuf);
                int accIbm = accessors.Count;
                accessors.Add(new { bufferView = bvIbm, componentType = 5126, count = jointList.Count, type = "MAT4" });

                skinIndex = skins.Count;
                int skelNode = guidToNodeIdx.TryGetValue(binding.RootBoneGuid, out int rn) ? rn : jointList[0];
                skins.Add(new
                {
                    name = $"{m.Name}_Skin",
                    inverseBindMatrices = accIbm,
                    skeleton = skelNode,
                    joints = jointList.ToArray()
                });
            }

            // Blendshapes -> glTF morph targets
            var targets = new List<object>();
            var targetNames = new List<string>();
            int meshNodeIdx = gltfNodes.Count; // node we'll emit right below

            for (int bsIdx = 0; bsIdx < m.BlendShapes.Count; bsIdx++)
            {
                var bs = m.BlendShapes[bsIdx];
                byte[] dBuf = new byte[vCount * 12];
                Vector3 dmn = new(float.MaxValue), dmx = new(float.MinValue);
                for (int i = 0; i < vCount; i++)
                {
                    Vector3 dv = i < bs.DeltaPos.Length ? new Vector3(-bs.DeltaPos[i].X, bs.DeltaPos[i].Y, bs.DeltaPos[i].Z) : Vector3.Zero;
                    dmn = Vector3.Min(dmn, dv); dmx = Vector3.Max(dmx, dv);
                    BinaryPrimitives.WriteSingleLittleEndian(dBuf.AsSpan(i * 12, 4), dv.X);
                    BinaryPrimitives.WriteSingleLittleEndian(dBuf.AsSpan(i * 12 + 4, 4), dv.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(dBuf.AsSpan(i * 12 + 8, 4), dv.Z);
                }
                int bvD = AddBufferView(dBuf, 34962);
                int accD = accessors.Count;
                accessors.Add(new { bufferView = bvD, componentType = 5126, count = vCount, type = "VEC3", min = new[] { dmn.X, dmn.Y, dmn.Z }, max = new[] { dmx.X, dmx.Y, dmx.Z } });
                targets.Add(new { POSITION = accD });
                targetNames.Add(bs.Name);
                totalMorphs++;

                string? vrmExpr = MapBlendShapeToVrmExpression(bs.Name);
                if (vrmExpr != null && !exprPresets.ContainsKey(vrmExpr))
                {
                    exprPresets[vrmExpr] = new
                    {
                        morphTargetBinds = new[] { new { node = meshNodeIdx, index = bsIdx, weight = 1.0 } },
                        isBinary = false
                    };
                }
            }

            // SubMesh indices (flip triangle winding LH -> RH; triangulate quads if topology == 2)
            var primitives = new List<object>();
            foreach (var (topo, rawIdx) in m.SubMeshes)
            {
                var triList = new List<uint>();
                if (topo == 2) // Unity MeshTopology.Quads
                {
                    for (int q = 0; q + 3 < rawIdx.Length; q += 4)
                    {
                        uint a = (uint)Math.Clamp(rawIdx[q], 0, vCount - 1);
                        uint b = (uint)Math.Clamp(rawIdx[q + 1], 0, vCount - 1);
                        uint c = (uint)Math.Clamp(rawIdx[q + 2], 0, vCount - 1);
                        uint d = (uint)Math.Clamp(rawIdx[q + 3], 0, vCount - 1);
                        triList.Add(a); triList.Add(c); triList.Add(b);
                        triList.Add(a); triList.Add(d); triList.Add(c);
                    }
                }
                else
                {
                    for (int t = 0; t + 2 < rawIdx.Length; t += 3)
                    {
                        uint a = (uint)Math.Clamp(rawIdx[t], 0, vCount - 1);
                        uint b = (uint)Math.Clamp(rawIdx[t + 1], 0, vCount - 1);
                        uint c = (uint)Math.Clamp(rawIdx[t + 2], 0, vCount - 1);
                        triList.Add(a); triList.Add(c); triList.Add(b);
                    }
                }
                if (triList.Count == 0) continue;
                totalTris += triList.Count / 3;

                byte[] idxBuf = new byte[triList.Count * 4];
                for (int k = 0; k < triList.Count; k++)
                    BinaryPrimitives.WriteUInt32LittleEndian(idxBuf.AsSpan(k * 4, 4), triList[k]);
                int bvIdx = AddBufferView(idxBuf, 34963);
                int accIdx = accessors.Count;
                accessors.Add(new { bufferView = bvIdx, componentType = 5125, count = triList.Count, type = "SCALAR" });

                var prim = new Dictionary<string, object>
                {
                    ["attributes"] = attrs,
                    ["indices"] = accIdx,
                    ["material"] = 0
                };
                if (targets.Count > 0) prim["targets"] = targets;
                primitives.Add(prim);
            }

            if (primitives.Count == 0) continue;

            int meshIdx = meshes.Count;
            var meshObj = new Dictionary<string, object>
            {
                ["name"] = string.IsNullOrWhiteSpace(m.Name) ? $"XWearMesh_{meshIdx}" : m.Name,
                ["primitives"] = primitives
            };
            if (targets.Count > 0)
            {
                meshObj["weights"] = new float[targets.Count];
                meshObj["extras"] = new { targetNames };
            }
            meshes.Add(meshObj);

            var meshNode = new Dictionary<string, object>
            {
                ["name"] = meshObj["name"],
                ["mesh"] = meshIdx
            };
            if (skinIndex.HasValue) meshNode["skin"] = skinIndex.Value;
            gltfNodes.Add(meshNode);
            rootNodeIndices.Add(meshNodeIdx);
        }

        if (meshes.Count == 0)
            throw new InvalidDataException("No convertible triangle meshes found inside XWear/XAvatar package.");

        int rawBinLen = (int)binMs.Length;
        AlignBin();
        byte[] binBytes = binMs.ToArray();

        string modelName = !string.IsNullOrWhiteSpace(pkg.LicenseItemName)
            ? pkg.LicenseItemName
            : Path.GetFileNameWithoutExtension(outputVrmPath);
        string[] authors = !string.IsNullOrWhiteSpace(pkg.LicenseAuthor)
            ? new[] { pkg.LicenseAuthor, "Converted by Ash Forge — Avatar Forge" }
            : new[] { "Converted by Ash Forge — Avatar Forge" };
        var gltfRoot = new Dictionary<string, object>
        {
            ["asset"] = new { version = "2.0", generator = "Ash Forge — Avatar Forge XWear->VRM 1.0 Converter", extras = new { xwearItemType = pkg.PrimaryItemType } },
            ["extensionsUsed"] = new[] { "VRMC_vrm" },
            ["scene"] = 0,
            ["scenes"] = new[] { new { nodes = rootNodeIndices.ToArray() } },
            ["nodes"] = gltfNodes,
            ["materials"] = materials,
            ["meshes"] = meshes,
            ["buffers"] = new[] { new { byteLength = rawBinLen } },
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors,
            ["extensions"] = new
            {
                VRMC_vrm = new
                {
                    specVersion = "1.0",
                    meta = new
                    {
                        name = modelName,
                        version = "1.0.0",
                        authors,
                        licenseUrl = "https://vrm.dev/licenses/1.0/"
                    },
                    humanoid = new { humanBones },
                    expressions = new { preset = exprPresets }
                }
            }
        };
        if (skins.Count > 0) gltfRoot["skins"] = skins;
        if (images.Count > 0) gltfRoot["images"] = images;
        if (textures.Count > 0) gltfRoot["textures"] = textures;

        byte[] jsonRaw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gltfRoot));
        int jsonPad = (jsonRaw.Length + 3) & ~3;
        byte[] jsonChunk = new byte[jsonPad];
        Array.Copy(jsonRaw, jsonChunk, jsonRaw.Length);
        for (int p = jsonRaw.Length; p < jsonPad; p++) jsonChunk[p] = 0x20;

        uint totalLen = (uint)(12 + 8 + jsonPad + 8 + binBytes.Length);
        using (var fs = new FileStream(outputVrmPath, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(0x46546C67u); // "glTF"
            bw.Write(2u);
            bw.Write(totalLen);
            bw.Write((uint)jsonPad);
            bw.Write(0x4E4F534Au); // "JSON"
            bw.Write(jsonChunk);
            bw.Write((uint)binBytes.Length);
            bw.Write(0x004E4942u); // "BIN\0"
            bw.Write(binBytes);
        }

        var outAudit = AvatarRigEngine.AuditVrmOrGlb(outputVrmPath);
        string auditTag = pkg.PrimaryItemType.Equals("Base", StringComparison.OrdinalIgnoreCase)
            ? $"VRM audit {outAudit.ReadinessScore}/100 {outAudit.Grade}"
            : $"Wearable VRM/GLB {outAudit.ReadinessScore}/100 {outAudit.Grade}";
        return new XWearConvertReport
        {
            InputPath = Path.GetFullPath(inputPath),
            OutputPath = Path.GetFullPath(outputVrmPath),
            SourceFormat = pkg.PrimaryItemType.Equals("Base", StringComparison.OrdinalIgnoreCase) ? "xavatar-v2" : "xwear-v2",
            TargetFormat = "vrm-1.0",
            MeshCount = meshes.Count,
            VertexCount = totalVerts,
            TriangleCount = totalTris,
            BoneCount = humanBones.Count,
            BlendShapeCount = totalMorphs,
            EmbeddedTextures = embeddedTexCount,
            OutputAudit = outAudit,
            Summary = $"Converted {Path.GetFileName(inputPath)} ({pkg.PrimaryItemType}) -> {Path.GetFileName(outputVrmPath)} ({meshes.Count} mesh(es), {totalVerts:N0} verts, {totalTris:N0} tris, {humanBones.Count} anchor bone(s), {totalMorphs} blendshape(s), {embeddedTexCount} texture(s); {auditTag})."
        };
    }

    // ──────────────────────── Packager: VRM/GLB or Canonical -> .xwear / .xavatar (XItemV2) ────────────────────────

    /// <summary>
    /// Converts a .vrm or .glb avatar into a clean-room VRoid XItemV2 .xavatar (Base) or .xwear (Dress) package.
    /// </summary>
    public static XWearConvertReport ConvertVrmToXWear(string inputVrmPath, string outputXWearPath, bool asBaseAvatar = false)
    {
        if (!File.Exists(inputVrmPath))
            throw new FileNotFoundException($"VRM/GLB file not found: {inputVrmPath}");

        bool isBase = asBaseAvatar || Path.GetExtension(outputXWearPath).Equals(".xavatar", StringComparison.OrdinalIgnoreCase);
        byte[] bytes = File.ReadAllBytes(inputVrmPath);
        if (bytes.Length < 28 || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)) != 0x46546C67u)
            throw new InvalidDataException("Input file is not a valid binary glTF/VRM file.");

        int pos = 12;
        string? jsonStr = null;
        byte[]? bin = null;
        while (pos + 8 <= bytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos, 4));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            pos += 8;
            if (pos + len > bytes.Length) break;
            if (type == 0x4E4F534Au) jsonStr = Encoding.UTF8.GetString(bytes, pos, (int)len);
            else if (type == 0x004E4942u) bin = bytes.AsSpan(pos, (int)len).ToArray();
            pos += (int)len;
        }
        if (jsonStr == null || bin == null)
            throw new InvalidDataException("Incomplete glTF/VRM binary chunks.");

        using var doc = JsonDocument.Parse(jsonStr);
        var root = doc.RootElement;

        var nodesEl = root.GetProperty("nodes");
        int nodeCount = nodesEl.GetArrayLength();
        string[] nodeGuids = Enumerable.Range(0, nodeCount).Select(_ => Guid.NewGuid().ToString("D")).ToArray();

        // Build parent lookup & transforms
        var childToParent = new Dictionary<int, int>();
        var childrenOf = new Dictionary<int, List<int>>();
        var nodeNames = new string[nodeCount];
        var localPos = new Vector3[nodeCount];
        var localRot = new Quaternion[nodeCount];
        var localScale = new Vector3[nodeCount];

        for (int i = 0; i < nodeCount; i++)
        {
            var n = nodesEl[i];
            nodeNames[i] = n.TryGetProperty("name", out var nm) ? (nm.GetString() ?? $"Node_{i}") : $"Node_{i}";
            if (n.TryGetProperty("translation", out var tr) && tr.GetArrayLength() == 3)
                localPos[i] = new Vector3(-tr[0].GetSingle(), tr[1].GetSingle(), tr[2].GetSingle()); // RH -> Unity LH
            if (n.TryGetProperty("rotation", out var rt) && rt.GetArrayLength() == 4)
                localRot[i] = new Quaternion(-rt[0].GetSingle(), rt[1].GetSingle(), rt[2].GetSingle(), -rt[3].GetSingle());
            else
                localRot[i] = Quaternion.Identity;
            if (n.TryGetProperty("scale", out var sc) && sc.GetArrayLength() == 3)
                localScale[i] = new Vector3(sc[0].GetSingle(), sc[1].GetSingle(), sc[2].GetSingle());
            else
                localScale[i] = Vector3.One;

            if (n.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            {
                var list = new List<int>();
                foreach (var c in ch.EnumerateArray())
                {
                    int ci = c.GetInt32();
                    list.Add(ci);
                    childToParent[ci] = i;
                }
                childrenOf[i] = list;
            }
        }

        // Compute approximate world positions for XResourceTransform.Position
        var worldPos = new Vector3[nodeCount];
        void ComputeWorld(int idx, Vector3 parentW)
        {
            worldPos[idx] = parentW + localPos[idx];
            if (childrenOf.TryGetValue(idx, out var kids))
                foreach (int k in kids) ComputeWorld(k, worldPos[idx]);
        }
        var rootIds = Enumerable.Range(0, nodeCount).Where(i => !childToParent.ContainsKey(i)).ToList();
        foreach (int r in rootIds) ComputeWorld(r, Vector3.Zero);

        object BuildGoJson(int idx)
        {
            var kids = childrenOf.TryGetValue(idx, out var ch) ? ch.Select(BuildGoJson).ToList() : new List<object>();
            return new
            {
                Guid = nodeGuids[idx],
                Name = nodeNames[idx],
                Tag = "Untagged",
                Layer = 0,
                ActiveSelf = true,
                Transform = new
                {
                    Name = nodeNames[idx],
                    Position = new { x = worldPos[idx].X, y = worldPos[idx].Y, z = worldPos[idx].Z },
                    Rotation = new { x = localRot[idx].X, y = localRot[idx].Y, z = localRot[idx].Z, w = localRot[idx].W },
                    Scale = new { x = localScale[idx].X, y = localScale[idx].Y, z = localScale[idx].Z },
                    LocalPosition = new { x = localPos[idx].X, y = localPos[idx].Y, z = localPos[idx].Z },
                    LocalRotation = new { x = localRot[idx].X, y = localRot[idx].Y, z = localRot[idx].Z, w = localRot[idx].W },
                    LocalScale = new { x = localScale[idx].X, y = localScale[idx].Y, z = localScale[idx].Z },
                    Index = idx
                },
                Children = kids
            };
        }

        string rootGuid = Guid.NewGuid().ToString("D");
        string resGuid = Guid.NewGuid().ToString("D");
        string modelName = Path.GetFileNameWithoutExtension(outputXWearPath);

        var rootGo = new
        {
            Guid = rootGuid,
            Name = modelName,
            Tag = "Untagged",
            Layer = 0,
            ActiveSelf = true,
            Transform = new
            {
                Name = modelName,
                Position = new { x = 0f, y = 0f, z = 0f },
                Rotation = new { x = 0f, y = 0f, z = 0f, w = 1f },
                Scale = new { x = 1f, y = 1f, z = 1f },
                LocalPosition = new { x = 0f, y = 0f, z = 0f },
                LocalRotation = new { x = 0f, y = 0f, z = 0f, w = 1f },
                LocalScale = new { x = 1f, y = 1f, z = 1f },
                Index = 0
            },
            Children = rootIds.Select(BuildGoJson).ToList()
        };

        // Extract HumanoidMap bone bindings
        var humanoidBones = new List<object>();
        var mappedUnityIds = new HashSet<int>();
        if (root.TryGetProperty("extensions", out var extEl) && extEl.TryGetProperty("VRMC_vrm", out var vrm1) &&
            vrm1.TryGetProperty("humanoid", out var hum) && hum.TryGetProperty("humanBones", out var hb))
        {
            foreach (var prop in hb.EnumerateObject())
            {
                if (VrmBoneToUnityId.TryGetValue(prop.Name, out int unityId) &&
                    prop.Value.TryGetProperty("node", out var nEl))
                {
                    int ni = nEl.GetInt32();
                    if (ni >= 0 && ni < nodeCount && mappedUnityIds.Add(unityId))
                        humanoidBones.Add(new { HumanBodyBones = unityId, BoneGuid = nodeGuids[ni] });
                }
            }
        }
        // Fallback by node names
        for (int i = 0; i < nodeCount; i++)
        {
            string norm = NormalizeBoneName(nodeNames[i]);
            if (VrmBoneToUnityId.TryGetValue(norm, out int unityId) && mappedUnityIds.Add(unityId))
                humanoidBones.Add(new { HumanBodyBones = unityId, BoneGuid = nodeGuids[i] });
        }

        // Convert glTF meshes -> binary Mesh/<guid> payloads
        var accessorsEl = root.GetProperty("accessors");
        var bvsEl = root.GetProperty("bufferViews");
        var meshesEl = root.GetProperty("meshes");
        var skinsEl = root.TryGetProperty("skins", out var sk) ? sk : default;

        var components = new List<object>();
        var meshEntries = new Dictionary<string, byte[]>();
        int totalVerts = 0, totalTris = 0, totalMorphs = 0;

        for (int ni = 0; ni < nodeCount; ni++)
        {
            var n = nodesEl[ni];
            if (!n.TryGetProperty("mesh", out var meshRef)) continue;
            int mi = meshRef.GetInt32();
            var meshJson = meshesEl[mi];
            string mName = meshJson.TryGetProperty("name", out var mn) ? (mn.GetString() ?? $"Mesh_{mi}") : $"Mesh_{mi}";
            var prim = meshJson.GetProperty("primitives")[0];
            var attrs = prim.GetProperty("attributes");

            var verts = ReadGltfVec3(bin, accessorsEl, bvsEl, attrs.GetProperty("POSITION").GetInt32(), flipX: true);
            var norms = attrs.TryGetProperty("NORMAL", out var nIdx)
                ? ReadGltfVec3(bin, accessorsEl, bvsEl, nIdx.GetInt32(), flipX: true)
                : Enumerable.Repeat(Vector3.UnitY, verts.Length).ToArray();
            var uv0 = attrs.TryGetProperty("TEXCOORD_0", out var uvIdx)
                ? ReadGltfVec2(bin, accessorsEl, bvsEl, uvIdx.GetInt32(), flipV: true)
                : Array.Empty<Vector2>();

            int[] tris = prim.TryGetProperty("indices", out var idxAcc)
                ? ReadGltfIndicesFlipWinding(bin, accessorsEl, bvsEl, idxAcc.GetInt32())
                : Array.Empty<int>();

            totalVerts += verts.Length;
            totalTris += tris.Length / 3;

            var pm = new ParsedMeshInfo
            {
                MeshGuid = Guid.NewGuid().ToString("D"),
                Name = mName,
                Version = 1,
                Vertices = verts,
                Normals = norms,
                Tangents = Array.Empty<Vector4>(),
                Colors = Array.Empty<Vector4>(),
                Uvs = new[] { uv0, Array.Empty<Vector2>(), Array.Empty<Vector2>(), Array.Empty<Vector2>() }
            };
            pm.SubMeshes.Add((0, tris));

            // Skin weights + bind poses
            var boneList = new List<object>();
            string rootBoneGuid = "";
            if (n.TryGetProperty("skin", out var skinRef) && skinsEl.ValueKind == JsonValueKind.Array)
            {
                var skin = skinsEl[skinRef.GetInt32()];
                var jArr = skin.GetProperty("joints");
                for (int j = 0; j < jArr.GetArrayLength(); j++)
                {
                    int jNode = jArr[j].GetInt32();
                    if (jNode >= 0 && jNode < nodeCount)
                        boneList.Add(new { Index = j, BoneGuid = nodeGuids[jNode] });
                }
                if (skin.TryGetProperty("skeleton", out var skelEl))
                {
                    int sn = skelEl.GetInt32();
                    if (sn >= 0 && sn < nodeCount) rootBoneGuid = nodeGuids[sn];
                }
                if (skin.TryGetProperty("inverseBindMatrices", out var ibmAcc))
                {
                    var mats = ReadGltfMat4(bin, accessorsEl, bvsEl, ibmAcc.GetInt32());
                    pm.BindPosesColMajor = mats.Select(ConvertColumnMajorLHtoRH).ToArray();
                }
                if (attrs.TryGetProperty("JOINTS_0", out var jAcc) && attrs.TryGetProperty("WEIGHTS_0", out var wAcc))
                {
                    var j4 = ReadGltfJoints4(bin, accessorsEl, bvsEl, jAcc.GetInt32());
                    var w4 = ReadGltfVec4(bin, accessorsEl, bvsEl, wAcc.GetInt32());
                    int cnt = Math.Min(j4.Length, w4.Length);
                    pm.BoneWeights = new (float, float, float, float, int, int, int, int)[cnt];
                    for (int i = 0; i < cnt; i++)
                        pm.BoneWeights[i] = (w4[i].X, w4[i].Y, w4[i].Z, w4[i].W, j4[i].B0, j4[i].B1, j4[i].B2, j4[i].B3);
                }
            }

            // Morph targets -> BlendShapes
            string[] targetNames = Array.Empty<string>();
            if (meshJson.TryGetProperty("extras", out var ex) && ex.TryGetProperty("targetNames", out var tnEl) && tnEl.ValueKind == JsonValueKind.Array)
                targetNames = tnEl.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
            if (prim.TryGetProperty("targets", out var targs) && targs.ValueKind == JsonValueKind.Array)
            {
                for (int t = 0; t < targs.GetArrayLength(); t++)
                {
                    if (targs[t].TryGetProperty("POSITION", out var dpAcc))
                    {
                        var dp = ReadGltfVec3(bin, accessorsEl, bvsEl, dpAcc.GetInt32(), flipX: true);
                        string tName = (t < targetNames.Length && !string.IsNullOrWhiteSpace(targetNames[t])) ? targetNames[t] : $"Morph_{t}";
                        pm.BlendShapes.Add((tName, 100f, dp));
                        totalMorphs++;
                    }
                }
            }

            meshEntries[pm.MeshGuid] = WriteMeshInfoBinary(pm);
            components.Add(new
            {
                ComponentType = pm.BoneWeights.Length > 0 ? "SkinnedMeshRenderer" : "MeshFilter",
                MeshGuid = pm.MeshGuid,
                GameObjectGuid = nodeGuids[ni],
                RootBoneGuid = rootBoneGuid,
                Bones = boneList,
                Mesh = new { Name = pm.Name, Guid = pm.MeshGuid, VertexCount = pm.Vertices.Length, BoneCount = boneList.Count, IndexFormat = 1 },
                RefMaterialGuids = Array.Empty<string>()
            });
        }

        // Extract embedded PNG images from glTF if any
        var texEntries = new Dictionary<string, byte[]>();
        var texRecords = new List<object>();
        if (root.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
        {
            foreach (var im in imgs.EnumerateArray())
            {
                if (im.TryGetProperty("bufferView", out var bvRef))
                {
                    var bv = bvsEl[bvRef.GetInt32()];
                    int bo = bv.TryGetProperty("byteOffset", out var boE) ? boE.GetInt32() : 0;
                    int bl = bv.GetProperty("byteLength").GetInt32();
                    if (bo + bl <= bin.Length)
                    {
                        byte[] imgBytes = bin.AsSpan(bo, bl).ToArray();
                        if (imgBytes.Length > 8 && imgBytes[0] == 0x89 && imgBytes[1] == 0x50) // PNG
                        {
                            string tGuid = Guid.NewGuid().ToString("D");
                            texEntries[tGuid] = imgBytes;
                            texRecords.Add(new { Guid = tGuid, Name = im.TryGetProperty("name", out var nE) ? (nE.GetString() ?? tGuid) : tGuid });
                        }
                    }
                }
            }
        }

        var xitem = new
        {
            XItemVersion = 2,
            XResourceMaterials = Array.Empty<object>(),
            XResourceTextures = texRecords,
            XResourceInfoList = new[]
            {
                new
                {
                    Guid = resGuid,
                    Type = isBase ? 0 : 1, // 0 = Base (.xavatar), 1 = Dress (.xwear)
                    License = new
                    {
                        Author = "Ash Forge — Avatar Forge",
                        LicenseType = "Custom",
                        CreatedBy = "Avatar Forge"
                    }
                }
            }
        };

        var xres = new
        {
            Name = modelName,
            Guid = resGuid,
            RootGameObject = rootGo,
            Components = components,
            XResourceHumanoidMap = new { HumanoidBones = humanoidBones },
            MaterialGuids = Array.Empty<string>(),
            TextureGuids = texEntries.Keys.ToArray()
        };

        var meta = new
        {
            Name = modelName,
            Type = isBase ? "XAvatar" : "XWear",
            Version = 2,
            Producer = "Ash Forge — Avatar Forge"
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputXWearPath))!);
        if (File.Exists(outputXWearPath)) File.Delete(outputXWearPath);

        using (var zip = ZipFile.Open(outputXWearPath, ZipArchiveMode.Create, Encoding.UTF8))
        {
            WriteZipJson(zip, "Meta.json", meta);
            WriteZipJson(zip, "Body/XItem.json/XItem.json", xitem);
            WriteZipJson(zip, $"Body/XResources/{resGuid}", xres);
            foreach (var (mg, mBytes) in meshEntries)
                WriteZipBytes(zip, $"Mesh/{mg}", mBytes);
            foreach (var (tg, tBytes) in texEntries)
                WriteZipBytes(zip, $"Textures/{tg}.png", tBytes);
        }

        var audit = AuditXWearPackage(outputXWearPath);
        return new XWearConvertReport
        {
            InputPath = Path.GetFullPath(inputVrmPath),
            OutputPath = Path.GetFullPath(outputXWearPath),
            SourceFormat = "vrm-1.0",
            TargetFormat = isBase ? "xavatar-v2" : "xwear-v2",
            MeshCount = meshEntries.Count,
            VertexCount = totalVerts,
            TriangleCount = totalTris,
            BoneCount = humanoidBones.Count,
            BlendShapeCount = totalMorphs,
            EmbeddedTextures = texEntries.Count,
            OutputAudit = audit,
            Summary = $"Packaged {Path.GetFileName(inputVrmPath)} -> {Path.GetFileName(outputXWearPath)} ({(isBase ? "XAvatar Base" : "XWear Dress")}, {meshEntries.Count} mesh(es), {totalVerts:N0} verts, {humanoidBones.Count} mapped bones; audit {audit.ReadinessScore}/100 {audit.Grade})."
        };
    }

    // ──────────────────────── Internal Helpers ────────────────────────

    private static ParsedResource ParseXResourceJson(byte[] bytes, string fallbackGuid, string resType)
    {
        var res = new ParsedResource { Guid = fallbackGuid, ResourceType = resType };
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;

        if (TryProp(root, "Name", out var nEl)) res.Name = nEl.GetString() ?? "";
        if (TryProp(root, "Guid", out var gEl) && !string.IsNullOrWhiteSpace(gEl.GetString())) res.Guid = gEl.GetString()!;
        if (TryProp(root, "RootGameObject", out var rgo) && rgo.ValueKind == JsonValueKind.Object)
            res.Root = ParseNode(rgo);

        if (TryProp(root, "XResourceHumanoidMap", out var hmap) && hmap.ValueKind == JsonValueKind.Object &&
            TryProp(hmap, "HumanoidBones", out var hbArr) && hbArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in hbArr.EnumerateArray())
            {
                string guid = TryProp(b, "BoneGuid", out var bg) ? (bg.GetString() ?? "") : "";
                string? boneName = null;
                if (TryProp(b, "HumanBodyBones", out var hbb))
                {
                    if (hbb.ValueKind == JsonValueKind.Number && UnityHumanBoneIds.TryGetValue(hbb.GetInt32(), out var mapped))
                        boneName = mapped;
                    else if (hbb.ValueKind == JsonValueKind.String)
                        boneName = NormalizeBoneName(hbb.GetString() ?? "");
                }
                if (!string.IsNullOrWhiteSpace(boneName) && !string.IsNullOrWhiteSpace(guid))
                {
                    res.HumanoidBoneToGuid[boneName] = guid;
                    res.GuidToHumanoidBone[guid] = boneName;
                }
            }
        }

        if (TryProp(root, "Components", out var comps) && comps.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in comps.EnumerateArray())
            {
                string typeText = "";
                if (TryProp(c, "$type", out var dt)) typeText += dt.GetString() ?? "";
                if (TryProp(c, "ComponentType", out var ct)) typeText += " " + ct.ToString();

                if (typeText.Contains("SpringBone", StringComparison.OrdinalIgnoreCase) ||
                    typeText.Contains("PhysBone", StringComparison.OrdinalIgnoreCase))
                    res.HasPhysicsComponent = true;

                // XResourceAccessoryRoot (hats, glasses, props anchored to a Unity HumanBodyBones parent)
                if (typeText.Contains("AccessoryRoot", StringComparison.OrdinalIgnoreCase) || TryProp(c, "DefaultParent", out _))
                {
                    if (TryProp(c, "DefaultParent", out var dpEl))
                    {
                        string? attachBone = null;
                        if (dpEl.ValueKind == JsonValueKind.Number && UnityHumanBoneIds.TryGetValue(dpEl.GetInt32(), out var mapped))
                            attachBone = mapped;
                        else if (dpEl.ValueKind == JsonValueKind.String)
                            attachBone = NormalizeBoneName(dpEl.GetString() ?? "");
                        if (!string.IsNullOrWhiteSpace(attachBone))
                        {
                            res.AccessoryAttachBone = attachBone;
                            if (TryProp(c, "GameObjectGuid", out var ag) && ag.ValueKind == JsonValueKind.String)
                                res.AccessoryRootGuid = ag.GetString();
                        }
                    }
                }

                // Mesh GUID may be top-level MeshGuid OR nested inside Mesh.Guid (real Pixiv XWearPackager format)
                string mg = "";
                if (TryProp(c, "MeshGuid", out var mgEl) && mgEl.ValueKind == JsonValueKind.String)
                    mg = mgEl.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(mg) && TryProp(c, "Mesh", out var meshObj) && meshObj.ValueKind == JsonValueKind.Object &&
                    TryProp(meshObj, "Guid", out var innerMg) && innerMg.ValueKind == JsonValueKind.String)
                    mg = innerMg.GetString() ?? "";

                if (!string.IsNullOrWhiteSpace(mg))
                {
                    var mb = new ParsedMeshBinding
                    {
                        MeshGuid = mg,
                        GameObjectGuid = TryProp(c, "GameObjectGuid", out var gog) ? (gog.GetString() ?? "") : "",
                        RootBoneGuid = TryProp(c, "RootBoneGuid", out var rbg) ? (rbg.GetString() ?? "") : "",
                        IsSkinned = typeText.Contains("Skinned", StringComparison.OrdinalIgnoreCase) || TryProp(c, "Bones", out _)
                    };
                    if (TryProp(c, "Bones", out var bArr) && bArr.ValueKind == JsonValueKind.Array)
                    {
                        int fallbackIdx = 0;
                        foreach (var be in bArr.EnumerateArray())
                        {
                            int bi = TryProp(be, "Index", out var biE) && biE.ValueKind == JsonValueKind.Number ? biE.GetInt32() : fallbackIdx;
                            string bGuid = TryProp(be, "BoneGuid", out var bgE) ? (bgE.GetString() ?? "") : "";
                            if (!string.IsNullOrWhiteSpace(bGuid)) mb.Bones.Add((bi, bGuid));
                            fallbackIdx++;
                        }
                    }
                    if (TryProp(c, "RefMaterialGuids", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                        foreach (var me in mArr.EnumerateArray())
                            if (me.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(me.GetString()))
                                mb.MaterialGuids.Add(me.GetString()!);
                    res.MeshBindings.Add(mb);
                }
            }
        }

        return res;
    }

    private static ParsedMaterial ParseMaterialJson(JsonElement el)
    {
        var m = new ParsedMaterial
        {
            Guid = TryProp(el, "Guid", out var g) ? (g.GetString() ?? "") : "",
            Name = TryProp(el, "Name", out var nm) ? (nm.GetString() ?? "") : "",
            ShaderName = TryProp(el, "ShaderName", out var sh) ? (sh.GetString() ?? "") : ""
        };
        if (TryProp(el, "ShaderProperties", out var props) && props.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in props.EnumerateArray())
            {
                string pname = TryProp(p, "PropertyName", out var pn) ? (pn.GetString() ?? "") : "";
                if (TryProp(p, "TextureGuid", out var tg) && tg.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tg.GetString()))
                {
                    if (pname.Equals("_MainTex", StringComparison.OrdinalIgnoreCase) || pname.Equals("_BaseMap", StringComparison.OrdinalIgnoreCase))
                        m.MainTexGuid ??= tg.GetString();
                    else if (pname.Equals("_BumpMap", StringComparison.OrdinalIgnoreCase))
                        m.BumpMapGuid ??= tg.GetString();
                    else if (pname.Equals("_EmissionMap", StringComparison.OrdinalIgnoreCase))
                        m.EmissionMapGuid ??= tg.GetString();
                }
                else if (pname.Equals("_DoubleSided", StringComparison.OrdinalIgnoreCase) && TryProp(p, "Value", out var dv) && dv.ValueKind == JsonValueKind.Number)
                {
                    m.DoubleSided = dv.GetSingle() >= 0.5f;
                }
                else if ((pname.Equals("_Color", StringComparison.OrdinalIgnoreCase) || pname.Equals("_BaseColor", StringComparison.OrdinalIgnoreCase)) &&
                         TryProp(p, "Color", out var col) && col.ValueKind == JsonValueKind.Object)
                {
                    float r = TryProp(col, "r", out var re) && re.ValueKind == JsonValueKind.Number ? re.GetSingle() : 1f;
                    float gr = TryProp(col, "g", out var ge) && ge.ValueKind == JsonValueKind.Number ? ge.GetSingle() : 1f;
                    float b = TryProp(col, "b", out var be) && be.ValueKind == JsonValueKind.Number ? be.GetSingle() : 1f;
                    float a = TryProp(col, "a", out var ae) && ae.ValueKind == JsonValueKind.Number ? ae.GetSingle() : 1f;
                    m.BaseColorFactor = new[] { r, gr, b, a };
                }
            }
        }
        return m;
    }

    private static ParsedNode ParseNode(JsonElement el)
    {
        var n = new ParsedNode
        {
            Guid = TryProp(el, "Guid", out var g) ? (g.GetString() ?? "") : "",
            Name = TryProp(el, "Name", out var nm) ? (nm.GetString() ?? "") : ""
        };
        if (TryProp(el, "Transform", out var tr) && tr.ValueKind == JsonValueKind.Object)
        {
            if (TryProp(tr, "Position", out var wp)) n.Position = ReadJsonVec3(wp);
            if (TryProp(tr, "LocalPosition", out var lp)) n.LocalPosition = ReadJsonVec3(lp);
            if (TryProp(tr, "LocalRotation", out var lr)) n.LocalRotation = ReadJsonQuat(lr);
            if (TryProp(tr, "LocalScale", out var ls)) n.LocalScale = ReadJsonVec3(ls, Vector3.One);
        }
        if (TryProp(el, "Children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            foreach (var c in ch.EnumerateArray())
                if (c.ValueKind == JsonValueKind.Object) n.Children.Add(ParseNode(c));
        return n;
    }

    private static void CollectNodes(ParsedNode n, Dictionary<string, ParsedNode> map)
    {
        string key = !string.IsNullOrWhiteSpace(n.Guid) ? n.Guid : $"auto_{map.Count}";
        map[key] = n;
        foreach (var ch in n.Children) CollectNodes(ch, map);
    }

    private static string ParseResourceType(JsonElement item)
    {
        if (!TryProp(item, "Type", out var tEl)) return "Dress";
        if (tEl.ValueKind == JsonValueKind.Number) return tEl.GetInt32() == 0 ? "Base" : "Dress";
        if (tEl.ValueKind == JsonValueKind.String)
            return (tEl.GetString() ?? "").Equals("Base", StringComparison.OrdinalIgnoreCase) ? "Base" : "Dress";
        return "Dress";
    }

    private static string NormalizeBoneName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.StartsWith("J_Bip_", StringComparison.OrdinalIgnoreCase))
        {
            // Common VRoid Studio bone naming convention (J_Bip_C_Hips, J_Bip_L_UpperArm, etc.)
            string tail = s[6..];
            if (tail.StartsWith("C_", StringComparison.OrdinalIgnoreCase)) s = tail[2..];
            else if (tail.StartsWith("L_", StringComparison.OrdinalIgnoreCase)) s = "left" + tail[2..];
            else if (tail.StartsWith("R_", StringComparison.OrdinalIgnoreCase)) s = "right" + tail[2..];
        }
        s = s.Replace("_", "").Replace(" ", "");
        if (s.Length == 0) return "";
        return char.ToLowerInvariant(s[0]) + s[1..];
    }

    private static string? MapBlendShapeToVrmExpression(string name)
    {
        string l = name.Trim().ToLowerInvariant();
        if (l is "aa" or "a" or "vrc.v_aa" or "fcl_mth_a") return "aa";
        if (l is "ih" or "i" or "vrc.v_ih" or "fcl_mth_i") return "ih";
        if (l is "ou" or "u" or "vrc.v_ou" or "fcl_mth_u") return "ou";
        if (l is "ee" or "e" or "vrc.v_e" or "fcl_mth_e") return "ee";
        if (l is "oh" or "o" or "vrc.v_oh" or "fcl_mth_o") return "oh";
        if (l is "blink" or "fcl_eye_close" || l.Contains("blink")) return "blink";
        if (l is "happy" or "joy" or "fcl_all_joy" or "fcl_all_fun") return "happy";
        if (l is "angry" or "fcl_all_angry") return "angry";
        if (l is "sad" or "sorrow" or "fcl_all_sorrow") return "sad";
        if (l is "surprised" or "fcl_all_surprised") return "surprised";
        return null;
    }

    // Conjugates a column-major 4x4 matrix by S = diag(-1, 1, 1, 1): flips signs of elements where (row==0) XOR (col==0)
    private static float[] ConvertColumnMajorLHtoRH(float[] m)
    {
        float[] r = new float[16];
        for (int col = 0; col < 4; col++)
        {
            for (int row = 0; row < 4; row++)
            {
                int idx = col * 4 + row;
                bool flip = (row == 0) ^ (col == 0);
                r[idx] = flip ? -m[idx] : m[idx];
            }
        }
        return r;
    }

    private static bool TryProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var p in obj.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        }
        value = default;
        return false;
    }

    private static Vector3 ReadJsonVec3(JsonElement el, Vector3? fallback = null)
    {
        if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3)
            return new Vector3(el[0].GetSingle(), el[1].GetSingle(), el[2].GetSingle());
        if (el.ValueKind == JsonValueKind.Object)
        {
            float x = TryProp(el, "x", out var xe) && xe.ValueKind == JsonValueKind.Number ? xe.GetSingle() : (fallback?.X ?? 0f);
            float y = TryProp(el, "y", out var ye) && ye.ValueKind == JsonValueKind.Number ? ye.GetSingle() : (fallback?.Y ?? 0f);
            float z = TryProp(el, "z", out var ze) && ze.ValueKind == JsonValueKind.Number ? ze.GetSingle() : (fallback?.Z ?? 0f);
            return new Vector3(x, y, z);
        }
        return fallback ?? Vector3.Zero;
    }

    private static Quaternion ReadJsonQuat(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 4)
            return new Quaternion(el[0].GetSingle(), el[1].GetSingle(), el[2].GetSingle(), el[3].GetSingle());
        if (el.ValueKind == JsonValueKind.Object)
        {
            float x = TryProp(el, "x", out var xe) && xe.ValueKind == JsonValueKind.Number ? xe.GetSingle() : 0f;
            float y = TryProp(el, "y", out var ye) && ye.ValueKind == JsonValueKind.Number ? ye.GetSingle() : 0f;
            float z = TryProp(el, "z", out var ze) && ze.ValueKind == JsonValueKind.Number ? ze.GetSingle() : 0f;
            float w = TryProp(el, "w", out var we) && we.ValueKind == JsonValueKind.Number ? we.GetSingle() : 1f;
            return new Quaternion(x, y, z, w);
        }
        return Quaternion.Identity;
    }

    private static string NormalizeZipPath(string p) => p.Replace('\\', '/').TrimStart('/');
    private static ZipArchiveEntry? FindEntry(Dictionary<string, ZipArchiveEntry> map, string normPath) =>
        map.TryGetValue(NormalizeZipPath(normPath), out var e) ? e : null;

    private static byte[] ReadZipBytes(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void WriteZipJson(ZipArchive zip, string entryName, object obj) =>
        WriteZipBytes(zip, entryName, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true })));

    private static void WriteZipBytes(ZipArchive zip, string entryName, byte[] data)
    {
        var e = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var s = e.Open();
        s.Write(data, 0, data.Length);
    }

    private static Vector2[] ReadVec2Array(BinaryReader br)
    {
        int n = br.ReadInt32();
        if (n < 0 || n > 5_000_000) throw new InvalidDataException($"Invalid Vector2 array length: {n}");
        var a = new Vector2[n];
        for (int i = 0; i < n; i++) a[i] = new Vector2(br.ReadSingle(), br.ReadSingle());
        return a;
    }
    private static Vector3[] ReadVec3Array(BinaryReader br)
    {
        int n = br.ReadInt32();
        if (n < 0 || n > 5_000_000) throw new InvalidDataException($"Invalid Vector3 array length: {n}");
        var a = new Vector3[n];
        for (int i = 0; i < n; i++) a[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        return a;
    }
    private static Vector4[] ReadVec4Array(BinaryReader br)
    {
        int n = br.ReadInt32();
        if (n < 0 || n > 5_000_000) throw new InvalidDataException($"Invalid Vector4 array length: {n}");
        var a = new Vector4[n];
        for (int i = 0; i < n; i++) a[i] = new Vector4(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        return a;
    }

    private static void WriteVec2Array(BinaryWriter bw, Vector2[] a)
    {
        bw.Write(a.Length);
        foreach (var v in a) { bw.Write(v.X); bw.Write(v.Y); }
    }
    private static void WriteVec3Array(BinaryWriter bw, Vector3[] a)
    {
        bw.Write(a.Length);
        foreach (var v in a) { bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z); }
    }
    private static void WriteVec4Array(BinaryWriter bw, Vector4[] a)
    {
        bw.Write(a.Length);
        foreach (var v in a) { bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z); bw.Write(v.W); }
    }

    // glTF binary accessor readers for VRM -> XWear/XAvatar packaging
    private static (int Offset, int Count, int CompType, int Stride) GetAccessorSpan(JsonElement accs, JsonElement bvs, int accIdx, int defaultElemBytes)
    {
        var acc = accs[accIdx];
        var bv = bvs[acc.GetProperty("bufferView").GetInt32()];
        int bo = (bv.TryGetProperty("byteOffset", out var bvo) ? bvo.GetInt32() : 0)
               + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
        int cnt = acc.GetProperty("count").GetInt32();
        int ct = acc.GetProperty("componentType").GetInt32();
        int stride = bv.TryGetProperty("byteStride", out var st) ? st.GetInt32() : defaultElemBytes;
        return (bo, cnt, ct, stride);
    }

    private static Vector2[] ReadGltfVec2(byte[] bin, JsonElement accs, JsonElement bvs, int accIdx, bool flipV)
    {
        var (bo, cnt, _, stride) = GetAccessorSpan(accs, bvs, accIdx, 8);
        var a = new Vector2[cnt];
        for (int i = 0; i < cnt && bo + i * stride + 8 <= bin.Length; i++)
        {
            int o = bo + i * stride;
            float u = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o, 4));
            float v = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 4, 4));
            a[i] = new Vector2(u, flipV ? 1f - v : v);
        }
        return a;
    }

    private static Vector3[] ReadGltfVec3(byte[] bin, JsonElement accs, JsonElement bvs, int accIdx, bool flipX)
    {
        var (bo, cnt, _, stride) = GetAccessorSpan(accs, bvs, accIdx, 12);
        var a = new Vector3[cnt];
        for (int i = 0; i < cnt && bo + i * stride + 12 <= bin.Length; i++)
        {
            int o = bo + i * stride;
            float x = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o, 4));
            float y = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 4, 4));
            float z = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 8, 4));
            a[i] = new Vector3(flipX ? -x : x, y, z);
        }
        return a;
    }

    private static Vector4[] ReadGltfVec4(byte[] bin, JsonElement accs, JsonElement bvs, int accIdx)
    {
        var (bo, cnt, _, stride) = GetAccessorSpan(accs, bvs, accIdx, 16);
        var a = new Vector4[cnt];
        for (int i = 0; i < cnt && bo + i * stride + 16 <= bin.Length; i++)
        {
            int o = bo + i * stride;
            a[i] = new Vector4(
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 8, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 12, 4)));
        }
        return a;
    }

    private static (int B0, int B1, int B2, int B3)[] ReadGltfJoints4(byte[] bin, JsonElement accs, JsonElement bvs, int accIdx)
    {
        var (bo, cnt, ct, _) = GetAccessorSpan(accs, bvs, accIdx, 8);
        int elem = ct == 5121 ? 4 : 8; // UNSIGNED_BYTE vs UNSIGNED_SHORT
        var a = new (int, int, int, int)[cnt];
        for (int i = 0; i < cnt && bo + i * elem + elem <= bin.Length; i++)
        {
            int o = bo + i * elem;
            if (ct == 5121) a[i] = (bin[o], bin[o + 1], bin[o + 2], bin[o + 3]);
            else a[i] = (
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(o, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(o + 2, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(o + 4, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(o + 6, 2)));
        }
        return a;
    }

    private static int[] ReadGltfIndicesFlipWinding(byte[] bin, JsonElement accs, JsonElement bvs, int accIdx)
    {
        var (bo, cnt, ct, _) = GetAccessorSpan(accs, bvs, accIdx, 4);
        int elem = ct == 5123 ? 2 : (ct == 5121 ? 1 : 4);
        int[] a = new int[cnt];
        for (int i = 0; i < cnt && bo + i * elem + elem <= bin.Length; i++)
        {
            int o = bo + i * elem;
            a[i] = ct == 5123 ? BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(o, 2))
                 : ct == 5121 ? bin[o]
                 : (int)BinaryPrimitives.ReadUInt32LittleEndian(bin.AsSpan(o, 4));
        }
        for (int t = 0; t + 2 < a.Length; t += 3)
            (a[t + 1], a[t + 2]) = (a[t + 2], a[t + 1]);
        return a;
    }

    private static float[][] ReadGltfMat4(byte[] bin, JsonElement accs, JsonElement bvs, int accIdx)
    {
        var (bo, cnt, _, stride) = GetAccessorSpan(accs, bvs, accIdx, 64);
        var mats = new float[cnt][];
        for (int i = 0; i < cnt && bo + i * stride + 64 <= bin.Length; i++)
        {
            int o = bo + i * stride;
            float[] m = new float[16];
            for (int k = 0; k < 16; k++)
                m[k] = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + k * 4, 4));
            mats[i] = m;
        }
        return mats;
    }
}
