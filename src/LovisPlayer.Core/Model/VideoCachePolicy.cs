using System.Collections.Immutable;

namespace LovisPlayer.Core;

/// <summary>Video read-ahead limits offered to users and restored from saved profiles.</summary>
public static class VideoCachePolicy
{
    public const int MinMiB = 256;
    public const int DefaultMiB = MinMiB;
    public const int MaxMiB = 8192;
    public const int DecoderQueueMiB = 16;
    public const long MaxBytes = MaxMiB * 1024L * 1024;
    public static ImmutableArray<int> LimitsMiB { get; } = [MinMiB, 512, 1024, 2048, 4096, MaxMiB];

    // Keep supported values exactly. Round legacy values to the nearest tier,
    // choosing the smaller budget at a midpoint.
    public static int NormalizeMiB(int value)
    {
        for (int i = 1; i < LimitsMiB.Length; i++)
            if (value <= (LimitsMiB[i - 1] + LimitsMiB[i]) / 2)
                return LimitsMiB[i - 1];
        return MaxMiB;
    }
}
