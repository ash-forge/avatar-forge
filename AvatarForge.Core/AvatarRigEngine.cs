using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace AvatarForge.Core;

/// <summary>
/// Clean-room VRM 1.0 / glTF 2.0 skinned humanoid rig generator, compliance auditor,
/// forward-kinematics evaluator, and Biovision (.bvh) motion capture codec.
/// </summary>
public static class AvatarRigEngine
{
    public static readonly string[] CoreRequiredBones =
    {
        "hips", "spine", "chest", "neck", "head",
        "leftUpperArm", "leftLowerArm", "leftHand",
        "rightUpperArm", "rightLowerArm", "rightHand",
        "leftUpperLeg", "leftLowerLeg", "leftFoot",
        "rightUpperLeg", "rightLowerLeg", "rightFoot"
    };

    public static List<HumanoidBoneDef> BuildStandardHumanoidSkeleton()
    {
        var specs = new (string Name, int Parent, float X, float Y, float Z, bool Req, bool Spring)[]
        {
            ("hips",           -1,  0.00f,  0.96f,  0.00f, true,  false), // 0
            ("spine",           0,  0.00f,  0.14f,  0.00f, true,  false), // 1
            ("chest",           1,  0.00f,  0.16f,  0.00f, true,  false), // 2
            ("upperChest",      2,  0.00f,  0.14f,  0.00f, false, false), // 3
            ("neck",            3,  0.00f,  0.11f,  0.00f, true,  false), // 4
            ("head",            4,  0.00f,  0.12f,  0.00f, true,  false), // 5
            ("leftShoulder",    3,  0.08f,  0.06f,  0.00f, false, false), // 6
            ("leftUpperArm",    6,  0.10f,  0.00f,  0.00f, true,  false), // 7
            ("leftLowerArm",    7,  0.26f, -0.02f,  0.00f, true,  false), // 8
            ("leftHand",        8,  0.24f, -0.01f,  0.00f, true,  false), // 9
            ("rightShoulder",   3, -0.08f,  0.06f,  0.00f, false, false), // 10
            ("rightUpperArm",  10, -0.10f,  0.00f,  0.00f, true,  false), // 11
            ("rightLowerArm",  11, -0.26f, -0.02f,  0.00f, true,  false), // 12
            ("rightHand",      12, -0.24f, -0.01f,  0.00f, true,  false), // 13
            ("leftUpperLeg",    0,  0.10f, -0.04f,  0.00f, true,  false), // 14
            ("leftLowerLeg",   14,  0.00f, -0.42f,  0.00f, true,  false), // 15
            ("leftFoot",       15,  0.00f, -0.42f,  0.00f, true,  false), // 16
            ("leftToes",       16,  0.00f, -0.06f,  0.11f, false, false), // 17
            ("rightUpperLeg",   0, -0.10f, -0.04f,  0.00f, true,  false), // 18
            ("rightLowerLeg",  18,  0.00f, -0.42f,  0.00f, true,  false), // 19
            ("rightFoot",      19,  0.00f, -0.42f,  0.00f, true,  false), // 20
            ("rightToes",      20,  0.00f, -0.06f,  0.11f, false, false), // 21
            ("hairTailRoot",    5,  0.00f,  0.02f, -0.12f, false, true),  // 22
            ("hairTailTip",    22,  0.00f, -0.24f, -0.05f, false, true)   // 23
        };

        var bones = new List<HumanoidBoneDef>(specs.Length);
        var world = new Vector3[specs.Length];
        for (int i = 0; i < specs.Length; i++)
        {
            var s = specs[i];
            Vector3 local = new(s.X, s.Y, s.Z);
            world[i] = s.Parent >= 0 ? world[s.Parent] + local : local;
            bones.Add(new HumanoidBoneDef
            {
                Index = i,
                Name = s.Name,
                ParentIndex = s.Parent,
                RestOffset = new[] { s.X, s.Y, s.Z },
                WorldRestPos = new[] { world[i].X, world[i].Y, world[i].Z },
                IsRequired = s.Req,
                SpringPhysics = s.Spring
            });
        }
        return bones;
    }

    public static List<int[]> GetSkeletonBoneEdges()
    {
        var bones = BuildStandardHumanoidSkeleton();
        var edges = new List<int[]>();
        foreach (var b in bones)
            if (b.ParentIndex >= 0) edges.Add(new[] { b.ParentIndex, b.Index });
        return edges;
    }

    /// <summary>
    /// Generates a spec-compliant VRM 1.0 / glTF 2.0 binary (.vrm / .glb) rigged humanoid character
    /// with 24 bones, normalized JOINTS_0/WEIGHTS_0 skinning, inverse bind matrices, 7 facial morph targets,
    /// VRMC_vrm 1.0 humanoid/expression metadata, and VRMC_springBone hair physics descriptors.
    /// </summary>
    public static AvatarRigAuditReport WriteCanonicalVrmAvatar(string outputPath, string avatarName = "Haven_Companion_Rig", float heightScale = 1.0f)
    {
        var bones = BuildStandardHumanoidSkeleton();
        foreach (var b in bones)
        {
            for (int k = 0; k < 3; k++)
            {
                b.RestOffset[k] *= heightScale;
                b.WorldRestPos[k] *= heightScale;
            }
        }

        // Build articulated low-poly capsule-limb humanoid mesh bound to the 24 joints
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var joints = new List<(ushort J0, ushort J1, ushort J2, ushort J3)>();
        var weights = new List<Vector4>();
        var indices = new List<uint>();

        void AddLimbBox(Vector3 p0, Vector3 p1, float radius, ushort boneIdx)
        {
            Vector3 mid = (p0 + p1) * 0.5f;
            Vector3 dir = p1 - p0;
            float len = MathF.Max(0.06f, dir.Length());
            Vector3 up = len > 1e-5f ? dir / len : Vector3.UnitY;
            Vector3 right = Vector3.Cross(up, MathF.Abs(up.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitZ);
            right = Vector3.Normalize(right) * radius;
            Vector3 fwd = Vector3.Normalize(Vector3.Cross(right, up)) * radius;
            Vector3 halfUp = up * (len * 0.5f);

            int baseV = positions.Count;
            Vector3[] corners =
            {
                mid - halfUp - right - fwd, mid - halfUp + right - fwd, mid - halfUp + right + fwd, mid - halfUp - right + fwd,
                mid + halfUp - right - fwd, mid + halfUp + right - fwd, mid + halfUp + right + fwd, mid + halfUp - right + fwd
            };
            foreach (var c in corners)
            {
                positions.Add(c);
                normals.Add(Vector3.Normalize(c - mid));
                joints.Add((boneIdx, 0, 0, 0));
                weights.Add(new Vector4(1f, 0f, 0f, 0f));
            }
            int[] f = { 0,2,1, 0,3,2, 4,5,6, 4,6,7, 0,1,5, 0,5,4, 2,3,7, 2,7,6, 1,2,6, 1,6,5, 3,0,4, 3,4,7 };
            for (int k = 0; k < f.Length; k++) indices.Add((uint)(baseV + f[k]));
        }

        // Add head & limb volumes along parent->child segments
        for (int i = 1; i < bones.Count; i++)
        {
            var b = bones[i];
            var p = bones[b.ParentIndex];
            Vector3 v0 = new(p.WorldRestPos[0], p.WorldRestPos[1], p.WorldRestPos[2]);
            Vector3 v1 = new(b.WorldRestPos[0], b.WorldRestPos[1], b.WorldRestPos[2]);
            float r = b.Name.Contains("head") ? 0.11f * heightScale
                    : b.Name.Contains("chest") || b.Name.Contains("spine") ? 0.14f * heightScale
                    : b.Name.Contains("Leg") ? 0.065f * heightScale
                    : b.Name.Contains("hair") ? 0.04f * heightScale
                    : 0.048f * heightScale;
            AddLimbBox(v0, v1, r, (ushort)b.Index);
        }

        // Add dedicated head sphere crown for expressive morph target deltas
        int headVertStart = positions.Count;
        var headPos = new Vector3(bones[5].WorldRestPos[0], bones[5].WorldRestPos[1] + 0.07f * heightScale, bones[5].WorldRestPos[2]);
        AddLimbBox(headPos - new Vector3(0, 0.09f * heightScale, 0), headPos + new Vector3(0, 0.09f * heightScale, 0), 0.10f * heightScale, 5);
        int headVertEnd = positions.Count;

        int vCount = positions.Count;
        int iCount = indices.Count;

        // Build 7 facial morph targets (5 core VRM vowels aa/ih/ou/ee/oh + joy + blink)
        string[] targetNames = { "aa", "ih", "ou", "ee", "oh", "happy", "blink" };
        var morphDeltas = new List<Vector3[]>(targetNames.Length);
        for (int t = 0; t < targetNames.Length; t++)
        {
            var d = new Vector3[vCount];
            for (int v = headVertStart; v < headVertEnd; v++)
            {
                if (positions[v].Y < headPos.Y && positions[v].Z >= headPos.Z)
                {
                    d[v] = t switch
                    {
                        0 => new Vector3(0, -0.025f * heightScale, 0.008f),  // aa (jaw open)
                        1 => new Vector3(0.012f, -0.008f, 0.005f),            // ih (wide)
                        2 => new Vector3(-0.010f, -0.012f, 0.018f),           // ou (pursed)
                        3 => new Vector3(0.016f, -0.014f, 0.006f),            // ee
                        4 => new Vector3(-0.006f, -0.020f, 0.014f),           // oh
                        5 => new Vector3(0.014f, 0.010f, 0.008f),             // happy smile
                        _ => new Vector3(0, -0.012f, 0.002f)                  // blink
                    };
                }
            }
            morphDeltas.Add(d);
        }

        // Pack binary buffer: POS, NORM, JOINTS_0 (u16x4), WEIGHTS_0 (f32x4), INDICES (u32), IBM (24x16 f32), 7x Morph POS
        int posBytes = vCount * 12;
        int normBytes = vCount * 12;
        int jointBytes = vCount * 8;
        int weightBytes = vCount * 16;
        int idxBytes = iCount * 4;
        int ibmBytes = bones.Count * 64;
        int morphBytesEach = vCount * 12;
        int totalBinRaw = posBytes + normBytes + jointBytes + weightBytes + idxBytes + ibmBytes + targetNames.Length * morphBytesEach;
        int totalBinPad = (totalBinRaw + 3) & ~3;
        byte[] bin = new byte[totalBinPad];

        Vector3 minV = new(float.MaxValue), maxV = new(float.MinValue);
        int off = 0;
        for (int i = 0; i < vCount; i++)
        {
            var v = positions[i];
            minV = Vector3.Min(minV, v); maxV = Vector3.Max(maxV, v);
            WriteF32(bin, ref off, v.X); WriteF32(bin, ref off, v.Y); WriteF32(bin, ref off, v.Z);
        }
        for (int i = 0; i < vCount; i++)
        {
            var n = normals[i];
            WriteF32(bin, ref off, n.X); WriteF32(bin, ref off, n.Y); WriteF32(bin, ref off, n.Z);
        }
        for (int i = 0; i < vCount; i++)
        {
            var j = joints[i];
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(off, 2), j.J0); off += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(off, 2), j.J1); off += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(off, 2), j.J2); off += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(off, 2), j.J3); off += 2;
        }
        for (int i = 0; i < vCount; i++)
        {
            var w = weights[i];
            WriteF32(bin, ref off, w.X); WriteF32(bin, ref off, w.Y); WriteF32(bin, ref off, w.Z); WriteF32(bin, ref off, w.W);
        }
        for (int i = 0; i < iCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(off, 4), indices[i]); off += 4;
        }
        // Inverse Bind Matrices (column-major translation = -worldRestPos)
        for (int b = 0; b < bones.Count; b++)
        {
            float[] m =
            {
                1, 0, 0, 0,
                0, 1, 0, 0,
                0, 0, 1, 0,
                -bones[b].WorldRestPos[0], -bones[b].WorldRestPos[1], -bones[b].WorldRestPos[2], 1
            };
            foreach (float val in m) WriteF32(bin, ref off, val);
        }

        var morphMinMax = new List<(float[] Min, float[] Max)>();
        for (int t = 0; t < targetNames.Length; t++)
        {
            Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);
            foreach (var dv in morphDeltas[t])
            {
                mn = Vector3.Min(mn, dv); mx = Vector3.Max(mx, dv);
                WriteF32(bin, ref off, dv.X); WriteF32(bin, ref off, dv.Y); WriteF32(bin, ref off, dv.Z);
            }
            morphMinMax.Add((new[] { mn.X, mn.Y, mn.Z }, new[] { mx.X, mx.Y, mx.Z }));
        }

        // Build glTF nodes: 0..23 = skeleton bones, 24 = AvatarMeshNode
        var childrenMap = new Dictionary<int, List<int>>();
        foreach (var b in bones)
        {
            if (b.ParentIndex >= 0)
            {
                if (!childrenMap.TryGetValue(b.ParentIndex, out var list)) childrenMap[b.ParentIndex] = list = new();
                list.Add(b.Index);
            }
        }
        var nodes = new List<object>();
        foreach (var b in bones)
        {
            var nodeDict = new Dictionary<string, object>
            {
                ["name"] = b.Name,
                ["translation"] = b.RestOffset
            };
            if (childrenMap.TryGetValue(b.Index, out var ch)) nodeDict["children"] = ch;
            nodes.Add(nodeDict);
        }
        int meshNodeIdx = bones.Count;
        nodes.Add(new Dictionary<string, object>
        {
            ["name"] = avatarName,
            ["mesh"] = 0,
            ["skin"] = 0
        });

        var bufferViews = new List<object>
        {
            new { buffer = 0, byteOffset = 0, byteLength = posBytes, target = 34962 },
            new { buffer = 0, byteOffset = posBytes, byteLength = normBytes, target = 34962 },
            new { buffer = 0, byteOffset = posBytes + normBytes, byteLength = jointBytes, target = 34962 },
            new { buffer = 0, byteOffset = posBytes + normBytes + jointBytes, byteLength = weightBytes, target = 34962 },
            new { buffer = 0, byteOffset = posBytes + normBytes + jointBytes + weightBytes, byteLength = idxBytes, target = 34963 },
            new { buffer = 0, byteOffset = posBytes + normBytes + jointBytes + weightBytes + idxBytes, byteLength = ibmBytes }
        };
        var accessors = new List<object>
        {
            new { bufferView = 0, componentType = 5126, count = vCount, type = "VEC3", min = new[] { minV.X, minV.Y, minV.Z }, max = new[] { maxV.X, maxV.Y, maxV.Z } },
            new { bufferView = 1, componentType = 5126, count = vCount, type = "VEC3" },
            new { bufferView = 2, componentType = 5123, count = vCount, type = "VEC4" },
            new { bufferView = 3, componentType = 5126, count = vCount, type = "VEC4" },
            new { bufferView = 4, componentType = 5125, count = iCount, type = "SCALAR" },
            new { bufferView = 5, componentType = 5126, count = bones.Count, type = "MAT4" }
        };

        var targets = new List<object>();
        int morphBaseOff = posBytes + normBytes + jointBytes + weightBytes + idxBytes + ibmBytes;
        for (int t = 0; t < targetNames.Length; t++)
        {
            int bvIdx = bufferViews.Count;
            int accIdx = accessors.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = morphBaseOff + t * morphBytesEach, byteLength = morphBytesEach, target = 34962 });
            accessors.Add(new { bufferView = bvIdx, componentType = 5126, count = vCount, type = "VEC3", min = morphMinMax[t].Min, max = morphMinMax[t].Max });
            targets.Add(new { POSITION = accIdx });
        }

        // VRM 1.0 humanBones map + preset expressions + springBone hair chain
        var humanBones = new Dictionary<string, object>();
        for (int i = 0; i < 22; i++) humanBones[bones[i].Name] = new { node = i };

        var exprPresets = new Dictionary<string, object>();
        for (int t = 0; t < targetNames.Length; t++)
        {
            exprPresets[targetNames[t]] = new
            {
                morphTargetBinds = new[] { new { node = meshNodeIdx, index = t, weight = 1.0 } },
                isBinary = false
            };
        }

        var gltf = new
        {
            asset = new { version = "2.0", generator = "Ash Forge — Avatar Forge v0.1.0" },
            extensionsUsed = new[] { "VRMC_vrm", "VRMC_springBone" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0, meshNodeIdx } } },
            nodes,
            skins = new[]
            {
                new
                {
                    name = "HumanoidSkin",
                    inverseBindMatrices = 5,
                    skeleton = 0,
                    joints = Enumerable.Range(0, bones.Count).ToArray()
                }
            },
            materials = new[]
            {
                new
                {
                    name = "HavenAvatarMat",
                    pbrMetallicRoughness = new { baseColorFactor = new[] { 0.68f, 0.36f, 0.96f, 1.0f }, metallicFactor = 0.15f, roughnessFactor = 0.55f }
                }
            },
            meshes = new[]
            {
                new
                {
                    name = avatarName,
                    weights = new float[targetNames.Length],
                    extras = new { targetNames },
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new { POSITION = 0, NORMAL = 1, JOINTS_0 = 2, WEIGHTS_0 = 3 },
                            indices = 4,
                            material = 0,
                            targets
                        }
                    }
                }
            },
            buffers = new[] { new { byteLength = totalBinRaw } },
            bufferViews,
            accessors,
            extensions = new
            {
                VRMC_vrm = new
                {
                    specVersion = "1.0",
                    meta = new
                    {
                        name = avatarName,
                        version = "0.1.0",
                        authors = new[] { "Ash Forge — Avatar Forge" },
                        licenseUrl = "https://vrm.dev/licenses/1.0/"
                    },
                    humanoid = new { humanBones },
                    expressions = new { preset = exprPresets }
                },
                VRMC_springBone = new
                {
                    specVersion = "1.0",
                    springs = new[]
                    {
                        new
                        {
                            name = "HairTailSpring",
                            joints = new[]
                            {
                                new { node = 22, stiffness = 1.0, gravityPower = 0.4, dragForce = 0.4 },
                                new { node = 23, stiffness = 0.8, gravityPower = 0.5, dragForce = 0.4 }
                            }
                        }
                    }
                }
            }
        };

        byte[] jsonRaw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gltf));
        int jsonPad = (jsonRaw.Length + 3) & ~3;
        byte[] jsonChunk = new byte[jsonPad];
        Array.Copy(jsonRaw, jsonChunk, jsonRaw.Length);
        for (int p = jsonRaw.Length; p < jsonPad; p++) jsonChunk[p] = 0x20;

        uint totalLen = (uint)(12 + 8 + jsonPad + 8 + totalBinPad);
        using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(0x46546C67u); // "glTF"
            bw.Write(2u);
            bw.Write(totalLen);
            bw.Write((uint)jsonPad);
            bw.Write(0x4E4F534Au); // "JSON"
            bw.Write(jsonChunk);
            bw.Write((uint)totalBinPad);
            bw.Write(0x004E4942u); // "BIN\0"
            bw.Write(bin);
        }

        return AuditVrmOrGlb(outputPath);
    }

    /// <summary>
    /// Audits any supported avatar or wearable container (.vrm, .glb, .xavatar, .xwear, .xwer).
    /// </summary>
    public static AvatarRigAuditReport AuditAvatar(string path) => AuditVrmOrGlb(path);

    public static AvatarRigAuditReport AuditVrmOrGlb(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Avatar file not found: {path}");

        if (XWearCodec.IsXWearContainer(path))
            return XWearCodec.AuditXWearPackage(path);

        byte[] bytes = File.ReadAllBytes(path);
        var report = new AvatarRigAuditReport
        {
            FileName = Path.GetFileName(path),
            TotalRequiredBones = CoreRequiredBones.Length
        };

        if (bytes.Length < 28 || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)) != 0x46546C67u)
        {
            report.Grade = "FAIL";
            report.Findings.Add("Invalid glTF/VRM binary magic header.");
            return report;
        }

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

        if (jsonStr == null)
        {
            report.Grade = "FAIL";
            report.Findings.Add("Missing glTF JSON chunk.");
            return report;
        }

        using var doc = JsonDocument.Parse(jsonStr);
        var root = doc.RootElement;

        var nodeNames = new List<string>();
        var nodePos = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
        {
            report.NodeCount = nodesEl.GetArrayLength();
            foreach (var n in nodesEl.EnumerateArray())
            {
                string nm = n.TryGetProperty("name", out var nmEl) ? (nmEl.GetString() ?? "") : "";
                nodeNames.Add(nm);
                if (n.TryGetProperty("translation", out var tr) && tr.GetArrayLength() == 3)
                    nodePos[nm] = new Vector3(tr[0].GetSingle(), tr[1].GetSingle(), tr[2].GetSingle());
            }
        }

        if (root.TryGetProperty("skins", out var skinsEl) && skinsEl.ValueKind == JsonValueKind.Array && skinsEl.GetArrayLength() > 0)
        {
            if (skinsEl[0].TryGetProperty("joints", out var jEl))
                report.JointCount = jEl.GetArrayLength();
        }

        var foundBones = new HashSet<string>(nodeNames, StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("extensions", out var extEl))
        {
            if (extEl.TryGetProperty("VRMC_vrm", out var vrm1))
            {
                report.HasVrmExtension = true;
                report.Format = "vrm-1.0";
                if (vrm1.TryGetProperty("humanoid", out var hum) && hum.TryGetProperty("humanBones", out var hb))
                    foreach (var p in hb.EnumerateObject()) foundBones.Add(p.Name);
                if (vrm1.TryGetProperty("expressions", out var expr) && expr.TryGetProperty("preset", out var presets))
                    foreach (var p in presets.EnumerateObject()) report.DetectedExpressions.Add(p.Name);
            }
            else if (extEl.TryGetProperty("VRM", out var vrm0))
            {
                report.HasVrmExtension = true;
                report.Format = "vrm-0.x";
                if (vrm0.TryGetProperty("humanoid", out var hum) && hum.TryGetProperty("humanBones", out var hb) && hb.ValueKind == JsonValueKind.Array)
                    foreach (var b in hb.EnumerateArray())
                        if (b.TryGetProperty("bone", out var bn)) foundBones.Add(bn.GetString() ?? "");
            }
            if (extEl.TryGetProperty("VRMC_springBone", out _))
                report.HasSpringBones = true;
        }
        else
        {
            report.Format = "gltf-2.0";
        }

        foreach (string req in CoreRequiredBones)
        {
            if (foundBones.Contains(req)) report.PresentRequiredBones++;
            else report.MissingRequiredBones.Add(req);
        }

        // Check morph targets & normalized skin WEIGHTS_0
        bool weightsOk = true;
        if (root.TryGetProperty("meshes", out var meshes) && meshes.GetArrayLength() > 0 &&
            root.TryGetProperty("accessors", out var accs) && root.TryGetProperty("bufferViews", out var bvs))
        {
            var prim = meshes[0].GetProperty("primitives")[0];
            if (prim.TryGetProperty("targets", out var targs))
                report.MorphTargetCount = targs.GetArrayLength();

            var attrs = prim.GetProperty("attributes");
            if (attrs.TryGetProperty("POSITION", out var posIdx))
                report.VertexCount = accs[posIdx.GetInt32()].GetProperty("count").GetInt32();

            if (bin != null && attrs.TryGetProperty("WEIGHTS_0", out var wIdx))
            {
                var wAcc = accs[wIdx.GetInt32()];
                var wBv = bvs[wAcc.GetProperty("bufferView").GetInt32()];
                int cnt = Math.Min(512, wAcc.GetProperty("count").GetInt32());
                int bo = wBv.TryGetProperty("byteOffset", out var boEl) ? boEl.GetInt32() : 0;
                for (int i = 0; i < cnt && bo + (i + 1) * 16 <= bin.Length; i++)
                {
                    int o = bo + i * 16;
                    float sum = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o, 4))
                              + BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 4, 4))
                              + BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 8, 4))
                              + BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(o + 12, 4));
                    if (MathF.Abs(sum - 1.0f) > 0.02f) { weightsOk = false; break; }
                }
            }
        }
        report.SkinWeightsNormalized = weightsOk && report.JointCount > 0;

        // Check L/R mirror symmetry on upper arms & upper legs
        double symErr = 0;
        int symPairs = 0;
        foreach (var (l, r) in new[] { ("leftUpperArm", "rightUpperArm"), ("leftUpperLeg", "rightUpperLeg") })
        {
            if (nodePos.TryGetValue(l, out var vl) && nodePos.TryGetValue(r, out var vr))
            {
                symErr += Math.Abs(vl.X + vr.X) + Math.Abs(vl.Y - vr.Y) + Math.Abs(vl.Z - vr.Z);
                symPairs++;
            }
        }
        report.SymmetryDeviationMm = symPairs > 0 ? Math.Round((symErr / symPairs) * 1000.0, 2) : 0.0;

        bool isWearableVrm = root.TryGetProperty("asset", out var assetEl)
            && assetEl.TryGetProperty("extras", out var assetEx)
            && assetEx.TryGetProperty("xwearItemType", out var xit)
            && string.Equals(xit.GetString(), "Dress", StringComparison.OrdinalIgnoreCase);

        if (isWearableVrm)
            report.XWearItemType = "Dress";

        double score = 100.0;
        if (isWearableVrm)
        {
            report.Findings.Add($"Converted XWear wearable/accessory asset ({report.PresentRequiredBones} humanoid anchor bone(s), {report.JointCount} skin joint(s), {report.VertexCount:N0} vertices).");
            if (!report.SkinWeightsNormalized && report.JointCount > 0) { score -= 20; report.Findings.Add("Skin weights missing or unnormalized."); }
            else if (report.JointCount > 0) report.Findings.Add($"Normalized skin weights verified across {report.JointCount} joints.");
            if (report.MorphTargetCount > 0) report.Findings.Add($"{report.MorphTargetCount} wearable blendshape(s) preserved.");
            report.ReadinessScore = Math.Round(Math.Clamp(score, 0, 100), 1);
            report.Grade = report.ReadinessScore switch { >= 95 => "A+", >= 88 => "A", >= 78 => "B", >= 60 => "C", _ => "FAIL" };
            report.SanctuaryHavenReady = report.VertexCount > 0 && report.ReadinessScore >= 80;
            return report;
        }

        if (report.MissingRequiredBones.Count > 0)
        {
            score -= Math.Min(45.0, report.MissingRequiredBones.Count * 5.0);
            report.Findings.Add($"Missing {report.MissingRequiredBones.Count} core humanoid bones: {string.Join(", ", report.MissingRequiredBones.Take(5))}");
        }
        else report.Findings.Add($"All {CoreRequiredBones.Length} core VRM humanoid bones verified.");

        if (!report.HasVrmExtension) { score -= 12; report.Findings.Add("Standard glTF 2.0 (no VRMC_vrm metadata extension)."); }
        else report.Findings.Add($"Valid {report.Format.ToUpperInvariant()} humanoid metadata detected.");

        if (!report.SkinWeightsNormalized) { score -= 20; report.Findings.Add("Skin weights missing or unnormalized."); }
        else report.Findings.Add($"Normalized skin weights verified across {report.JointCount} joints.");

        if (report.MorphTargetCount >= 5) report.Findings.Add($"{report.MorphTargetCount} facial morph targets / visemes detected.");
        else { score -= 15; report.Findings.Add("Fewer than 5 speech viseme morph targets (lip-sync limited)."); }

        if (report.HasSpringBones) report.Findings.Add("VRMC_springBone secondary hair/cloth physics chain present.");

        report.ReadinessScore = Math.Round(Math.Clamp(score, 0, 100), 1);
        report.Grade = report.ReadinessScore switch { >= 95 => "A+", >= 88 => "A", >= 78 => "B", >= 60 => "C", _ => "FAIL" };
        report.SanctuaryHavenReady = report.MissingRequiredBones.Count == 0 && report.SkinWeightsNormalized && report.ReadinessScore >= 80;
        return report;
    }

    // ──────────────────────── Biovision (.bvh) Motion Codec & Forward Kinematics ────────────────────────

    public static void WriteBvh(string path, BvhMotionClip clip)
    {
        var bones = BuildStandardHumanoidSkeleton();
        var sb = new StringBuilder();
        sb.AppendLine("HIERARCHY");

        void EmitBone(int idx, int depth)
        {
            var b = bones[idx];
            string indent = new(' ', depth * 2);
            sb.AppendLine(depth == 0 ? $"ROOT {b.Name}" : $"{indent}JOINT {b.Name}");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine(FormattableString.Invariant($"{indent}  OFFSET {b.RestOffset[0]:F4} {b.RestOffset[1]:F4} {b.RestOffset[2]:F4}"));
            sb.AppendLine(depth == 0
                ? $"{indent}  CHANNELS 6 Xposition Yposition Zposition Zrotation Xrotation Yrotation"
                : $"{indent}  CHANNELS 3 Zrotation Xrotation Yrotation");

            var kids = bones.Where(k => k.ParentIndex == idx).ToList();
            if (kids.Count == 0)
            {
                sb.AppendLine($"{indent}  End Site");
                sb.AppendLine($"{indent}  {{");
                sb.AppendLine($"{indent}    OFFSET 0.0000 0.0500 0.0000");
                sb.AppendLine($"{indent}  }}");
            }
            else
            {
                foreach (var k in kids) EmitBone(k.Index, depth + 1);
            }
            sb.AppendLine($"{indent}}}");
        }

        EmitBone(0, 0);
        sb.AppendLine("MOTION");
        sb.AppendLine($"Frames: {clip.Frames.Count}");
        sb.AppendLine(FormattableString.Invariant($"Frame Time: {clip.FrameTimeSec:F6}"));
        foreach (var frame in clip.Frames)
            sb.AppendLine(string.Join(" ", frame.Select(v => v.ToString("F3", CultureInfo.InvariantCulture))));

        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    public static BvhMotionClip ReadBvh(string path)
    {
        var clip = new BvhMotionClip { Name = Path.GetFileNameWithoutExtension(path) };
        string[] lines = File.ReadAllLines(path);
        bool inMotion = false;
        foreach (string raw in lines)
        {
            string l = raw.Trim();
            if (l.Length == 0) continue;
            if (l.StartsWith("ROOT ", StringComparison.OrdinalIgnoreCase) || l.StartsWith("JOINT ", StringComparison.OrdinalIgnoreCase))
            {
                clip.BoneNames.Add(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
            }
            else if (l.Equals("MOTION", StringComparison.OrdinalIgnoreCase))
            {
                inMotion = true;
            }
            else if (inMotion)
            {
                if (l.StartsWith("Frames:", StringComparison.OrdinalIgnoreCase))
                    clip.FrameCount = int.Parse(l["Frames:".Length..].Trim(), CultureInfo.InvariantCulture);
                else if (l.StartsWith("Frame Time:", StringComparison.OrdinalIgnoreCase))
                    clip.FrameTimeSec = float.Parse(l["Frame Time:".Length..].Trim(), CultureInfo.InvariantCulture);
                else
                {
                    float[] vals = l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                    if (vals.Length > 0)
                    {
                        clip.ChannelsPerFrame = vals.Length;
                        clip.Frames.Add(vals);
                    }
                }
            }
        }
        clip.FrameCount = clip.Frames.Count;
        return clip;
    }

    /// <summary>
    /// Generates 4 clean 30fps humanoid BVH motion starter clips (idle breathing, friendly wave,
    /// attentive head nod, and celebration cheer) over the 24-bone VRM skeleton (75 channels/frame).
    /// </summary>
    public static List<BvhMotionClip> GenerateStarterMotionClips(int frameCount = 24)
    {
        var bones = BuildStandardHumanoidSkeleton();
        int channels = 6 + (bones.Count - 1) * 3; // 75 channels per frame

        BvhMotionClip MakeClip(string name, string prompt, Action<float[], float> fill)
        {
            var clip = new BvhMotionClip
            {
                Name = name,
                Prompt = prompt,
                BoneNames = bones.Select(b => b.Name).ToList(),
                FrameCount = frameCount,
                FrameTimeSec = 1f / 30f,
                ChannelsPerFrame = channels
            };
            for (int f = 0; f < frameCount; f++)
            {
                float phase = 2f * MathF.PI * f / frameCount;
                float[] ch = new float[channels];
                ch[1] = 0.96f; // root hips Y
                fill(ch, phase);
                clip.Frames.Add(ch);
            }
            return clip;
        }

        int RotOff(int boneIdx) => 6 + (boneIdx - 1) * 3; // [Zrot, Xrot, Yrot] in degrees

        return new List<BvhMotionClip>
        {
            MakeClip("idle_breathing", "calm natural idle breathing subtle sway", (ch, p) =>
            {
                ch[1] = 0.96f + 0.012f * MathF.Sin(p);
                ch[RotOff(2) + 1] = 2.5f * MathF.Sin(p);       // chest pitch breathing
                ch[RotOff(5) + 2] = 4.0f * MathF.Sin(p * 0.5f);// subtle head gaze
                ch[RotOff(7)] = -68f + 3f * MathF.Sin(p);      // relaxed arms down
                ch[RotOff(11)] = 68f - 3f * MathF.Sin(p);
            }),
            MakeClip("friendly_wave", "friendly greeting right hand wave happy smile", (ch, p) =>
            {
                ch[RotOff(7)] = -66f;
                ch[RotOff(11)] = -42f + 10f * MathF.Sin(p);    // raise right upper arm
                ch[RotOff(12)] = -35f + 22f * MathF.Sin(p * 2f);// wave forearm side-to-side
                ch[RotOff(5)] = 5f * MathF.Sin(p);             // friendly head tilt
            }),
            MakeClip("nod_listening", "attentive listening head nod agreement", (ch, p) =>
            {
                ch[RotOff(7)] = -68f;
                ch[RotOff(11)] = 68f;
                ch[RotOff(4) + 1] = 8f * MathF.Sin(p * 2f);    // neck nod
                ch[RotOff(5) + 1] = 14f * MathF.Sin(p * 2f);   // head nod
            }),
            MakeClip("celebration_cheer", "excited celebration arms raised cheer joy", (ch, p) =>
            {
                ch[1] = 0.96f + 0.045f * MathF.Abs(MathF.Sin(p));
                ch[RotOff(7)] = 48f + 14f * MathF.Sin(p * 2f);
                ch[RotOff(11)] = -48f - 14f * MathF.Sin(p * 2f);
                ch[RotOff(8)] = 18f * MathF.Sin(p * 2f);
                ch[RotOff(12)] = -18f * MathF.Sin(p * 2f);
            })
        };
    }

    /// <summary>
    /// Evaluates Forward Kinematics for a single 75-channel BVH frame, returning world-space
    /// 3D positions for all 24 humanoid bones for live 3D rig previewing.
    /// </summary>
    public static float[] EvaluateForwardKinematics(float[] frameChannels)
    {
        var bones = BuildStandardHumanoidSkeleton();
        var worldPos = new Vector3[bones.Count];
        var worldRot = new Quaternion[bones.Count];
        const float deg2Rad = MathF.PI / 180f;

        for (int i = 0; i < bones.Count; i++)
        {
            var b = bones[i];
            float rz = 0, rx = 0, ry = 0;
            if (i == 0 && frameChannels.Length >= 6)
            {
                rz = frameChannels[3] * deg2Rad;
                rx = frameChannels[4] * deg2Rad;
                ry = frameChannels[5] * deg2Rad;
                worldPos[0] = new Vector3(frameChannels[0], frameChannels[1], frameChannels[2]);
                worldRot[0] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rz)
                            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, rx)
                            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, ry);
            }
            else
            {
                int off = 6 + (i - 1) * 3;
                if (off + 2 < frameChannels.Length)
                {
                    rz = frameChannels[off] * deg2Rad;
                    rx = frameChannels[off + 1] * deg2Rad;
                    ry = frameChannels[off + 2] * deg2Rad;
                }
                Quaternion localRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rz)
                                    * Quaternion.CreateFromAxisAngle(Vector3.UnitX, rx)
                                    * Quaternion.CreateFromAxisAngle(Vector3.UnitY, ry);
                int p = Math.Max(0, b.ParentIndex);
                Vector3 offset = new(b.RestOffset[0], b.RestOffset[1], b.RestOffset[2]);
                worldPos[i] = worldPos[p] + Vector3.Transform(offset, worldRot[p]);
                worldRot[i] = worldRot[p] * localRot;
            }
        }

        float[] flat = new float[bones.Count * 3];
        for (int i = 0; i < bones.Count; i++)
        {
            flat[i * 3] = MathF.Round(worldPos[i].X, 4);
            flat[i * 3 + 1] = MathF.Round(worldPos[i].Y, 4);
            flat[i * 3 + 2] = MathF.Round(worldPos[i].Z, 4);
        }
        return flat;
    }

    private static void WriteF32(byte[] buf, ref int off, float v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off, 4), v);
        off += 4;
    }
}
