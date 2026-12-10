using System.Runtime.CompilerServices;

namespace BackThread.Audio;

public enum SpatialSpeakerRole
{
    Stereo = 0,
    Mono = 1,
    FrontLeft = 2,
    FrontRight = 3,
    Center = 4,
    SurroundLeft = 5,
    SurroundRight = 6,
    Subwoofer = 7
}

public static class SpatialSpeakerRoleExtensions
{
    public static SpatialSpeakerRole Parse(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return SpatialSpeakerRole.Stereo;

        return name.Trim().ToLowerInvariant() switch
        {
            "stereo" => SpatialSpeakerRole.Stereo,
            "mono" => SpatialSpeakerRole.Mono,
            "fl" or "frontleft" or "front_left" => SpatialSpeakerRole.FrontLeft,
            "fr" or "frontright" or "front_right" => SpatialSpeakerRole.FrontRight,
            "c" or "center" => SpatialSpeakerRole.Center,
            "sl" or "surroundleft" or "surround_left" => SpatialSpeakerRole.SurroundLeft,
            "sr" or "surroundright" or "surround_right" => SpatialSpeakerRole.SurroundRight,
            "sub" or "lfe" or "subwoofer" => SpatialSpeakerRole.Subwoofer,
            _ => SpatialSpeakerRole.Stereo
        };
    }

    public static string ToWireName(this SpatialSpeakerRole role) => role switch
    {
        SpatialSpeakerRole.Stereo => "stereo",
        SpatialSpeakerRole.Mono => "mono",
        SpatialSpeakerRole.FrontLeft => "fl",
        SpatialSpeakerRole.FrontRight => "fr",
        SpatialSpeakerRole.Center => "center",
        SpatialSpeakerRole.SurroundLeft => "sl",
        SpatialSpeakerRole.SurroundRight => "sr",
        SpatialSpeakerRole.Subwoofer => "sub",
        _ => "stereo"
    };

    public static int DefaultTingFreqHz(this SpatialSpeakerRole role) => role switch
    {
        SpatialSpeakerRole.FrontLeft => 523,
        SpatialSpeakerRole.Center => 659,
        SpatialSpeakerRole.FrontRight => 784,
        SpatialSpeakerRole.SurroundRight => 880,
        SpatialSpeakerRole.SurroundLeft => 698,
        SpatialSpeakerRole.Subwoofer => 110,
        SpatialSpeakerRole.Mono => 587,
        _ => 587
    };
}

/// <summary>
/// Zero-allocation managed mirror of bt_spatial_dsp.c for 48 kHz interleaved stereo PCM16.
/// </summary>
public sealed class SpatialAudioProcessor
{
    private const double A1 = -1.9777864837767641;
    private const double A2 =  0.9780305084925224;

    private const double LpfB0 = 0.000061006178939543;
    private const double LpfB1 = 0.000122012357879086;
    private const double LpfB2 = 0.000061006178939543;

    private const double HpfB0 =  0.9889542480673216;
    private const double HpfB1 = -1.9779084961346432;
    private const double HpfB2 =  0.9889542480673216;

    private const float HaflerMain = 0.70710678f;
    private const float HaflerOpp = 0.50000000f;

    private SpatialSpeakerRole role = SpatialSpeakerRole.Stereo;
    private float gain = 1.0f;
    private bool muted;
    private double z1;
    private double z2;

    public SpatialSpeakerRole Role => role;
    public float Gain => gain;
    public bool Muted => muted;

    public void SetRole(SpatialSpeakerRole nextRole)
    {
        if (role != nextRole)
        {
            role = nextRole;
            Reset();
        }
    }

    public void SetGain(float nextGain, bool isMuted)
    {
        gain = float.IsFinite(nextGain) ? Math.Clamp(nextGain, 0.0f, 1.5f) : 0.0f;
        muted = isMuted;
    }

    public void Reset()
    {
        z1 = 0.0;
        z2 = 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double StepBiquad(double x, double b0, double b1, double b2)
    {
        double y = b0 * x + z1;
        z1 = b1 * x - A1 * y + z2;
        z2 = b2 * x - A2 * y;
        if (z1 is > -1e-24 and < 1e-24) z1 = 0.0;
        if (z2 is > -1e-24 and < 1e-24) z2 = 0.0;
        return y;
    }

    public void Apply(Span<short> interleavedStereo)
    {
        int frames = interleavedStereo.Length / 2;
        if (frames <= 0) return;

        if (muted || gain <= 0.0f)
        {
            interleavedStereo.Clear();
            return;
        }

        const float InvScale = 1.0f / 32768.0f;
        float g = Math.Clamp(gain, 0.0f, 1.5f);

        for (int i = 0; i < frames; i++)
        {
            int idx = i * 2;
            float l = interleavedStereo[idx] * InvScale;
            float r = interleavedStereo[idx + 1] * InvScale;
            float outL = l;
            float outR = r;

            switch (role)
            {
                case SpatialSpeakerRole.Stereo:
                    outL = l;
                    outR = r;
                    break;
                case SpatialSpeakerRole.Mono:
                {
                    float m = 0.5f * (l + r);
                    outL = m;
                    outR = m;
                    break;
                }
                case SpatialSpeakerRole.FrontLeft:
                    outL = l;
                    outR = l;
                    break;
                case SpatialSpeakerRole.FrontRight:
                    outL = r;
                    outR = r;
                    break;
                case SpatialSpeakerRole.Center:
                {
                    double m = 0.5 * ((double)l + (double)r);
                    float hpf = (float)StepBiquad(m, HpfB0, HpfB1, HpfB2);
                    outL = hpf;
                    outR = hpf;
                    break;
                }
                case SpatialSpeakerRole.SurroundLeft:
                {
                    float amb = Math.Clamp(HaflerMain * l - HaflerOpp * r, -1.0f, 1.0f);
                    outL = amb;
                    outR = amb;
                    break;
                }
                case SpatialSpeakerRole.SurroundRight:
                {
                    float amb = Math.Clamp(HaflerMain * r - HaflerOpp * l, -1.0f, 1.0f);
                    outL = amb;
                    outR = amb;
                    break;
                }
                case SpatialSpeakerRole.Subwoofer:
                {
                    double m = 0.5 * ((double)l + (double)r);
                    float lpf = (float)StepBiquad(m, LpfB0, LpfB1, LpfB2);
                    outL = lpf;
                    outR = lpf;
                    break;
                }
            }

            float scaledL = Math.Clamp(outL * g, -1.0f, 1.0f) * 32767.0f;
            float scaledR = Math.Clamp(outR * g, -1.0f, 1.0f) * 32767.0f;
            interleavedStereo[idx] = (short)(scaledL >= 0.0f ? scaledL + 0.5f : scaledL - 0.5f);
            interleavedStereo[idx + 1] = (short)(scaledR >= 0.0f ? scaledR + 0.5f : scaledR - 0.5f);
        }
    }

    public static short[] GenerateTing(int freqHz, int durationMs = 350)
    {
        int hz = Math.Clamp(freqHz, 80, 4000);
        int ms = Math.Clamp(durationMs, 80, 1200);
        int totalFrames = ms * 48;
        int attackFrames = 240; // 5 ms attack @ 48 kHz
        short[] pcm = new short[totalFrames * 2];

        for (int i = 0; i < totalFrames; i++)
        {
            double env;
            if (i < attackFrames)
            {
                env = (double)i / attackFrames;
            }
            else
            {
                double rem = (double)(totalFrames - i) / (totalFrames - attackFrames);
                env = rem * rem * rem;
            }

            double phase1 = 2.0 * Math.PI * hz * i / 48000.0;
            double phase2 = 2.0 * Math.PI * (hz * 2) * i / 48000.0;
            double tone = 0.80 * Math.Sin(phase1) + 0.20 * Math.Sin(phase2);
            double scaled = Math.Clamp(tone * env * 14000.0, -32767.0, 32767.0);
            short sample = (short)(scaled >= 0.0 ? scaled + 0.5 : scaled - 0.5);
            pcm[i * 2] = sample;
            pcm[i * 2 + 1] = sample;
        }
        return pcm;
    }
}
