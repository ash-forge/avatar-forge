namespace AvatarForge.Core;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        string ws = GetArg(args, "--workspace") ?? AvatarWorkspacePaths.DefaultWorkspaceRoot();

        try
        {
            var mgr = new AvatarWorkspaceManager(ws);
            switch (cmd)
            {
                case "serve":
                {
                    string host = GetArg(args, "--host") ?? "127.0.0.1";
                    int port = int.TryParse(GetArg(args, "--port"), out int p) ? p : AvatarForgeApiServer.DefaultPort;
                    using var server = new AvatarForgeApiServer(mgr, host, port);
                    server.Start();
                    Console.WriteLine($"Avatar Forge v0.2.0 serving at {server.BaseUrl}");
                    Console.WriteLine($"Workspace: {mgr.Paths.Root}");
                    using var stop = new ManualResetEventSlim(false);
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
                    stop.Wait();
                    server.Stop();
                    return 0;
                }
                case "seed":
                {
                    int added = mgr.SeedStarterKit();
                    Console.WriteLine($"Seeded canonical VRM 1.0 humanoid rig + 4 BVH motion clips (+{added} entries).");
                    return 0;
                }
                case "audit-rig":
                {
                    string? file = GetArg(args, "--file") ?? (args.Length >= 2 ? args[1] : null);
                    if (string.IsNullOrWhiteSpace(file)) { Console.Error.WriteLine("Missing --file"); return 1; }
                    var rep = AvatarRigEngine.AuditAvatar(file);
                    string extra = rep.XWearItemType != null ? $" | XWearType={rep.XWearItemType} | Meshes/Res={rep.XWearResourceCount} | Textures={rep.TextureCount}" : "";
                    Console.WriteLine($"Avatar Rig Audit [{rep.FileName}] ({rep.Format}): {rep.ReadinessScore}/100 ({rep.Grade}) | Bones={rep.PresentRequiredBones}/{rep.TotalRequiredBones} | Verts={rep.VertexCount} | Morphs={rep.MorphTargetCount}{extra} | SanctuaryReady={rep.SanctuaryHavenReady}");
                    return 0;
                }
                case "convert":
                {
                    string? file = GetArg(args, "--file") ?? (args.Length >= 2 ? args[1] : null);
                    string target = GetArg(args, "--to") ?? "vrm";
                    string? outPath = GetArg(args, "--out");
                    if (string.IsNullOrWhiteSpace(file)) { Console.Error.WriteLine("Missing --file"); return 1; }
                    var (_, report) = mgr.ConvertAvatarFormat(file, target, outPath);
                    Console.WriteLine(report.Summary);
                    Console.WriteLine($"Output: {report.OutputPath}");
                    return 0;
                }
                case "visemes":
                {
                    string? wav = GetArg(args, "--wav");
                    string? text = GetArg(args, "--text");
                    var tl = !string.IsNullOrWhiteSpace(wav)
                        ? VisemeExpressionEngine.AnalyzeWavToVisemes(wav, 30)
                        : VisemeExpressionEngine.SynthesizeTextToVisemes(text ?? "Hello Haven!", 30);
                    Console.WriteLine($"Lip-Sync Timeline ({tl.Source}): {tl.Frames.Count} frames @ {tl.Fps} fps ({tl.DurationSec}s)");
                    return 0;
                }
                case "train":
                {
                    int steps = int.TryParse(GetArg(args, "--steps"), out int s) ? s : 40;
                    var aflats = Directory.GetFiles(mgr.Paths.CacheDir, "*.aflat").ToList();
                    if (aflats.Count == 0) { mgr.SeedStarterKit(); aflats = Directory.GetFiles(mgr.Paths.CacheDir, "*.aflat").ToList(); }
                    var res = AvatarMotionTrainer.TrainMotionFlow(mgr.Paths, aflats, new AvatarTrainConfig { Steps = steps });
                    Console.WriteLine($"Trained {res.RunName}: {res.InitialLoss:F5} -> {res.FinalLoss:F5} ({res.DurationSec}s)");
                    return 0;
                }
                case "export":
                {
                    string quant = GetArg(args, "--quant") ?? "Q8_0";
                    string? ckptPath = mgr.GetLatestCheckpointPath() ?? throw new InvalidOperationException("No trained checkpoint found.");
                    var rep = AvatarPackager.ExportHavenAvatarBundle(mgr.Paths, AvatarMotionCheckpoint.Load(ckptPath), "haven-avatar-motion", quant, mgr.GetLatestVrmPath());
                    Console.WriteLine(rep.Summary);
                    return 0;
                }
                default:
                    Console.Error.WriteLine($"Unknown command: {cmd}");
                    PrintUsage();
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Avatar Forge v0.2.0 — Zero-NuGet .NET 10 VRM / glTF / XWear (.xwear & .xavatar) Studio

            Commands:
              serve [--host 127.0.0.1] [--port 19000] [--workspace <dir>]
              seed [--workspace <dir>]
              audit-rig --file <path.vrm|glb|xwear|xavatar>
              convert --file <input> --to <vrm|xavatar|xwear> [--out <outputPath>] [--workspace <dir>]
              visemes [--wav <speech.wav> | --text "Hello Haven"]
              train [--steps 40] [--workspace <dir>]
              export [--quant Q8_0|F16|F32] [--workspace <dir>]
            """);
    }
}
