using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using AvatarForge.Core;

namespace AvatarForge.App;

public partial class MainWindow : Window
{
    private readonly AvatarWorkspaceManager _mgr;
    private AvatarForgeApiServer? _server;

    public MainWindow()
    {
        InitializeComponent();
        _mgr = new AvatarWorkspaceManager(AvatarWorkspacePaths.DefaultWorkspaceRoot());
        SetNav("Rig");
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AttachTaskbarSafeMaximizeHook();
        try
        {
            _server = new AvatarForgeApiServer(_mgr, "127.0.0.1", AvatarForgeApiServer.DefaultPort);
            _server.Start();
            TxtUrl.Text = _server.BaseUrl;
        }
        catch (Exception ex) { TxtUrl.Text = ex.Message; }
        RefreshStats();
    }

    protected override void OnClosed(EventArgs e) { _server?.Dispose(); base.OnClosed(e); }

    private void Nav_Click(object sender, RoutedEventArgs e) { if (sender is Button b && b.Tag is string t) SetNav(t); }

    private void SetNav(string t)
    {
        PanelRig.Visibility = t == "Rig" ? Visibility.Visible : Visibility.Collapsed;
        PanelViseme.Visibility = t == "Viseme" ? Visibility.Visible : Visibility.Collapsed;
        PanelTrain.Visibility = t == "Train" ? Visibility.Visible : Visibility.Collapsed;
        PanelExport.Visibility = t == "Export" ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = new SolidColorBrush(Color.FromArgb(46, 168, 85, 247));
        var activeBd = new SolidColorBrush(Color.FromArgb(130, 168, 85, 247));
        var activeFg = new SolidColorBrush(Color.FromRgb(232, 121, 249));
        var normalFg = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        foreach (var (btn, k) in new[] { (NavRig, "Rig"), (NavViseme, "Viseme"), (NavTrain, "Train"), (NavExport, "Export") })
        {
            bool a = k == t;
            btn.Background = a ? activeBg : Brushes.Transparent;
            btn.BorderBrush = a ? activeBd : Brushes.Transparent;
            btn.Foreground = a ? activeFg : normalFg;
        }
    }

    private void RefreshStats()
    {
        var s = _mgr.GetSummary();
        TxtStats.Text = $"Avatars/XWear: {s.AvatarCount} | BVH: {s.MotionClipCount}\n.aflat: {s.CachedAflatCount} | GGUF: {s.ExportCount}";
    }

    private void BtnSeed_Click(object sender, RoutedEventArgs e)
    {
        int added = _mgr.SeedStarterKit();
        string? vrm = _mgr.GetLatestVrmPath();
        if (vrm != null)
        {
            TxtRigPath.Text = vrm;
            var rep = AvatarRigEngine.AuditVrmOrGlb(vrm);
            TxtRigLog.Text = $"Seeded VRM 1.0 Rig + 4 BVH Clips (+{added})\r\nFile: {vrm}\r\nScore: {rep.ReadinessScore}/100 ({rep.Grade}) | Sanctuary/Haven Ready: {rep.SanctuaryHavenReady}\r\nJoints: {rep.JointCount} | Required Bones: {rep.PresentRequiredBones}/{rep.TotalRequiredBones} | Morphs: {rep.MorphTargetCount}\r\n- " + string.Join("\r\n- ", rep.Findings);
        }
        RefreshStats();
    }

    private void BtnAudit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (asset, rep) = _mgr.ImportAndAuditAvatar(TxtRigPath.Text.Trim());
            string xwearLine = rep.XWearItemType != null
                ? $"\r\nXWear Package: Type={rep.XWearItemType} | Resources={rep.XWearResourceCount} | Materials={rep.MaterialCount} | Textures={rep.TextureCount} | Thumbnail={rep.HasThumbnail}"
                : "";
            TxtRigLog.Text = $"Audited {asset.Name} ({rep.Format.ToUpperInvariant()})\r\nScore: {rep.ReadinessScore}/100 ({rep.Grade}) | Sanctuary/Haven Ready: {rep.SanctuaryHavenReady}\r\nJoints: {rep.JointCount} | Required Bones: {rep.PresentRequiredBones}/{rep.TotalRequiredBones} | Verts: {rep.VertexCount:N0} | Morphs: {rep.MorphTargetCount} | Symmetry: {rep.SymmetryDeviationMm} mm{xwearLine}\r\n- " + string.Join("\r\n- ", rep.Findings);
            RefreshStats();
        }
        catch (Exception ex) { TxtRigLog.Text = ex.Message; }
    }

    private void BtnConvertVrm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (_, report) = _mgr.ConvertAvatarFormat(TxtRigPath.Text.Trim(), "vrm");
            TxtRigPath.Text = report.OutputPath;
            TxtRigLog.Text = $"{report.Summary}\r\nOutput VRM 1.0: {report.OutputPath}\r\nMeshes: {report.MeshCount} | Verts: {report.VertexCount:N0} | Tris: {report.TriangleCount:N0} | Bones: {report.BoneCount} | BlendShapes: {report.BlendShapeCount} | Textures: {report.EmbeddedTextures}";
            RefreshStats();
        }
        catch (Exception ex) { TxtRigLog.Text = ex.Message; }
    }

    private void BtnConvertXWear_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (_, report) = _mgr.ConvertAvatarFormat(TxtRigPath.Text.Trim(), "xwear");
            TxtRigPath.Text = report.OutputPath;
            TxtRigLog.Text = $"{report.Summary}\r\nOutput XWear: {report.OutputPath}\r\nMeshes: {report.MeshCount} | Verts: {report.VertexCount:N0} | Tris: {report.TriangleCount:N0} | Mapped Bones: {report.BoneCount} | BlendShapes: {report.BlendShapeCount}";
            RefreshStats();
        }
        catch (Exception ex) { TxtRigLog.Text = ex.Message; }
    }

    private void BtnViseme_Click(object sender, RoutedEventArgs e)
    {
        var tl = VisemeExpressionEngine.SynthesizeTextToVisemes(TxtVisPhrase.Text, 30);
        var sb = new StringBuilder($"Generated {tl.Frames.Count} lip-sync frames ({tl.DurationSec}s @ {tl.Fps}fps):\r\n");
        foreach (var f in tl.Frames.Take(40))
            sb.AppendLine($"  t={f.TimeSec,5:F2}s  viseme={f.DominantViseme,-4}  mouthOpen={f.MouthOpen:F2}  blink={f.Blink:F2}");
        TxtVisLog.Text = sb.ToString();
    }

    private async void BtnTrain_Click(object sender, RoutedEventArgs e)
    {
        TxtTrainLog.Text = "Training SIMD Temporal Humanoid Motion Flow DiT...";
        try
        {
            var res = await Task.Run(() =>
            {
                var aflats = Directory.GetFiles(_mgr.Paths.CacheDir, "*.aflat").ToList();
                if (aflats.Count == 0) { _mgr.SeedStarterKit(); aflats = Directory.GetFiles(_mgr.Paths.CacheDir, "*.aflat").ToList(); }
                return AvatarMotionTrainer.TrainMotionFlow(_mgr.Paths, aflats, new AvatarTrainConfig { Steps = 40 });
            });
            TxtTrainLog.Text = $"Trained {res.RunName} ({res.Steps} steps in {res.DurationSec}s)\r\nLoss: {res.InitialLoss:F5} -> {res.FinalLoss:F5}\r\nCheckpoint: {res.CheckpointPath}";
            RefreshStats();
        }
        catch (Exception ex) { TxtTrainLog.Text = ex.Message; }
    }

    private async void BtnAudition_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? ckptPath = _mgr.GetLatestCheckpointPath() ?? throw new InvalidOperationException("Run Training first.");
            var res = await Task.Run(() => AvatarMotionTrainer.AuditionMotion(_mgr.Paths, AvatarMotionCheckpoint.Load(ckptPath), "friendly greeting right hand wave", "Hello Haven!"));
            TxtTrainLog.Text = $"Audition {res.AuditionId} ({res.FrameCount} frames in {res.ElapsedMs} ms)\r\nBVH: {res.BvhPath}\r\nTimeline JSON: {res.TimelineJsonPath}";
            RefreshStats();
        }
        catch (Exception ex) { TxtTrainLog.Text = ex.Message; }
    }

    private void BtnKernels_Click(object sender, RoutedEventArgs e)
    {
        var (cuda, tpu) = AvatarMotionTrainer.EmitTrainingKernels(_mgr.Paths);
        TxtTrainLog.Text = $"Emitted CUDA & TPU motion scripts:\r\n  CUDA: {cuda}\r\n  TPU:  {tpu}";
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? ckptPath = _mgr.GetLatestCheckpointPath() ?? throw new InvalidOperationException("Run Training first.");
            var rep = AvatarPackager.ExportHavenAvatarBundle(_mgr.Paths, AvatarMotionCheckpoint.Load(ckptPath), TxtBundleName.Text.Trim(), "Q8_0", _mgr.GetLatestVrmPath());
            TxtExpLog.Text = $"{rep.Summary}\r\nSafeTensors: {rep.SafeTensorsPath}\r\n  SHA-256: {rep.SafeTensorsSha256}\r\nGGUF v3: {rep.GgufPath}\r\n  SHA-256: {rep.GgufSha256}\r\nVRM 1.0 Rig: {rep.VrmPath}";
            RefreshStats();
        }
        catch (Exception ex) { TxtExpLog.Text = ex.Message; }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Length > 0)
        {
            TxtRigPath.Text = f[0];
            SetNav("Rig");
            BtnAudit_Click(sender, e);
        }
    }

    private void BtnOpenWeb_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_server?.BaseUrl ?? $"http://127.0.0.1:{AvatarForgeApiServer.DefaultPort}") { UseShellExecute = true }); } catch { }
    }
    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMax_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_StateChanged(object sender, EventArgs e)
    {
        BtnMax.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
        RootBorder.CornerRadius = WindowState == WindowState.Maximized ? new CornerRadius(0) : new CornerRadius(10);
    }

    private void AttachTaskbarSafeMaximizeHook() => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0024)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            IntPtr mon = MonitorFromWindow(hwnd, 2);
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(mon, ref mi))
                {
                    mmi.ptMaxPosition.x = Math.Abs(mi.rcWork.left - mi.rcMonitor.left);
                    mmi.ptMaxPosition.y = Math.Abs(mi.rcWork.top - mi.rcMonitor.top);
                    mmi.ptMaxSize.x = Math.Abs(mi.rcWork.right - mi.rcWork.left);
                    mmi.ptMaxSize.y = Math.Abs(mi.rcWork.bottom - mi.rcWork.top);
                }
            }
            Marshal.StructureToPtr(mmi, lParam, true);
            handled = true;
        }
        return IntPtr.Zero;
    }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
}
