using System.Buffers.Binary;
using System.Text;

namespace AvatarForge.Core;

/// <summary>
/// Full 15-viseme speech lip-sync & facial expression engine for VRM / Haven / Sanctuary avatars.
/// Supports both real-time acoustic WAV-to-Viseme formant/energy analysis and text-to-viseme synthesis.
/// </summary>
public static class VisemeExpressionEngine
{
    public static readonly string[] VisemeNames =
    {
        "sil", "PP", "FF", "TH", "DD", "kk", "CH", "SS", "nn", "RR", "aa", "E", "ih", "oh", "ou"
    };

    public static readonly string[] ExpressionNames =
    {
        "joy", "angry", "sorrow", "surprised", "blinkLeft", "blinkRight", "lookUp", "lookDown"
    };

    /// <summary>
    /// Converts any PCM16 / Float32 WAV speech clip (e.g., from haven-voice or Vocal Forge)
    /// into a smooth 30 fps 15-viseme + mouthOpen + natural eye-blink animation timeline.
    /// </summary>
    public static LipSyncTimeline AnalyzeWavToVisemes(string wavPath, int fps = 30)
    {
        if (!File.Exists(wavPath))
            throw new FileNotFoundException($"WAV file not found: {wavPath}");

        var (samples, sr) = ReadMonoSamples(wavPath);
        int winLen = Math.Max(1, sr / Math.Clamp(fps, 15, 60));
        int numFrames = Math.Max(1, samples.Length / winLen);

        var timeline = new LipSyncTimeline
        {
            Source = Path.GetFileName(wavPath),
            Fps = fps,
            DurationSec = Math.Round((double)samples.Length / Math.Max(1, sr), 2)
        };

        float smoothOpen = 0f;
        for (int f = 0; f < numFrames; f++)
        {
            int start = f * winLen;
            int end = Math.Min(samples.Length, start + winLen);
            int count = Math.Max(1, end - start);

            double sumSq = 0, diffSq = 0;
            int zcr = 0;
            float prev = samples[start];
            for (int i = start; i < end; i++)
            {
                float s = samples[i];
                sumSq += s * s;
                float d = s - prev;
                diffSq += d * d;
                if ((s >= 0 && prev < 0) || (s < 0 && prev >= 0)) zcr++;
                prev = s;
            }

            float rms = (float)Math.Sqrt(sumSq / count);
            float zcrRate = (float)zcr / count; // proxy for high-frequency sibilance
            float brightness = (float)(Math.Sqrt(diffSq / count) / Math.Max(1e-5, rms));

            float rawOpen = Math.Clamp((rms - 0.015f) * 4.5f, 0f, 1f);
            smoothOpen = 0.55f * smoothOpen + 0.45f * rawOpen;

            var weights = new Dictionary<string, float>();
            foreach (string v in VisemeNames) weights[v] = 0f;

            string dom;
            if (smoothOpen < 0.06f)
            {
                dom = "sil";
                weights["sil"] = 1f;
            }
            else if (zcrRate > 0.22f)
            {
                dom = brightness > 0.9f ? "SS" : "FF";
                weights[dom] = MathF.Min(1f, smoothOpen * 1.1f);
            }
            else if (brightness > 0.65f)
            {
                dom = "ih";
                weights["ih"] = smoothOpen;
                weights["E"] = smoothOpen * 0.35f;
            }
            else if (brightness > 0.35f)
            {
                dom = "aa";
                weights["aa"] = smoothOpen;
                weights["oh"] = smoothOpen * 0.25f;
            }
            else
            {
                dom = "ou";
                weights["ou"] = smoothOpen;
                weights["oh"] = smoothOpen * 0.4f;
            }

            float timeSec = (float)f / fps;
            float blink = ComputeNaturalBlink(timeSec);

            timeline.Frames.Add(new VisemeFrame
            {
                TimeSec = MathF.Round(timeSec, 3),
                DominantViseme = dom,
                MouthOpen = MathF.Round(smoothOpen, 3),
                Blink = blink,
                Weights = weights
            });
        }

        return timeline;
    }

    public static LipSyncTimeline SynthesizeTextToVisemes(string text, int fps = 30)
    {
        string clean = (text ?? "Hello Haven, welcome to Avatar Forge!").Trim();
        if (clean.Length == 0) clean = "hello haven";

        var timeline = new LipSyncTimeline
        {
            Source = $"text:{(clean.Length > 40 ? clean[..40] : clean)}",
            Fps = fps
        };

        int framesPerChar = Math.Max(2, fps / 14);
        int frameIdx = 0;
        foreach (char rawC in clean.ToLowerInvariant())
        {
            string vis = rawC switch
            {
                'a' => "aa",
                'e' => "E",
                'i' or 'y' => "ih",
                'o' => "oh",
                'u' or 'w' => "ou",
                'p' or 'b' or 'm' => "PP",
                'f' or 'v' => "FF",
                's' or 'z' or 'c' => "SS",
                't' or 'd' => "DD",
                'k' or 'g' => "kk",
                'n' or 'l' => "nn",
                'r' => "RR",
                'j' or 'h' => "CH",
                _ => "sil"
            };
            float open = vis switch
            {
                "aa" => 0.92f, "oh" => 0.78f, "E" => 0.65f, "ou" => 0.58f, "ih" => 0.52f,
                "sil" => 0.0f, "PP" => 0.05f, _ => 0.32f
            };

            for (int k = 0; k < framesPerChar; k++)
            {
                float t = (float)frameIdx / fps;
                float env = k == 0 ? 0.65f : 1.0f;
                var w = new Dictionary<string, float>();
                foreach (string v in VisemeNames) w[v] = 0f;
                w[vis] = MathF.Round(vis == "sil" ? 1f : env * MathF.Max(0.25f, open), 3);

                timeline.Frames.Add(new VisemeFrame
                {
                    TimeSec = MathF.Round(t, 3),
                    DominantViseme = vis,
                    MouthOpen = MathF.Round(open * env, 3),
                    Blink = ComputeNaturalBlink(t),
                    Weights = w
                });
                frameIdx++;
            }
        }

        timeline.DurationSec = Math.Round((double)timeline.Frames.Count / fps, 2);
        return timeline;
    }

    private static float ComputeNaturalBlink(float timeSec)
    {
        float cycle = timeSec % 3.6f;
        if (cycle >= 3.40f && cycle <= 3.55f)
            return MathF.Round(MathF.Sin(MathF.PI * (cycle - 3.40f) / 0.15f), 3);
        return 0f;
    }

    private static (float[] Samples, int SampleRate) ReadMonoSamples(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.ASCII);
        string riff = new(br.ReadChars(4));
        br.ReadUInt32();
        string wave = new(br.ReadChars(4));
        if (riff != "RIFF" || wave != "WAVE")
            throw new InvalidDataException("Not a valid RIFF/WAVE file.");

        ushort fmt = 1, ch = 1, bps = 16;
        uint sr = 24000;
        byte[]? data = null;

        while (fs.Position + 8 <= fs.Length)
        {
            string id = new(br.ReadChars(4));
            uint size = br.ReadUInt32();
            long next = fs.Position + size + (size % 2);
            if (id == "fmt ")
            {
                fmt = br.ReadUInt16(); ch = br.ReadUInt16(); sr = br.ReadUInt32();
                br.ReadUInt32(); br.ReadUInt16(); bps = br.ReadUInt16();
            }
            else if (id == "data")
            {
                data = br.ReadBytes((int)Math.Min(size, (uint)Math.Max(0, fs.Length - fs.Position)));
            }
            fs.Position = Math.Min(fs.Length, next);
        }

        if (data == null || ch == 0) throw new InvalidDataException("WAV missing data chunk.");
        int bytesPerSample = Math.Max(1, bps / 8);
        int frames = data.Length / (bytesPerSample * ch);
        float[] mono = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++)
            {
                int idx = (f * ch + c) * bytesPerSample;
                if (fmt == 1 && bps == 16) sum += BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(idx, 2)) / 32768f;
                else if (fmt == 3 && bps == 32) sum += BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(idx, 4));
            }
            mono[f] = sum / ch;
        }
        return (mono, (int)sr);
    }
}
