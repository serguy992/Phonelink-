using System;

namespace PhoneLink.Video;

/// <summary>
/// CPU reference color transform for tightly packed BGRA32 frames.
/// Keep this implementation allocation-free; a future GPU shader can
/// implement the same contract for high-resolution streams.
/// </summary>
public static class VideoFrameProcessor
{
    /// <summary>
    /// Adjusts saturation in-place. 100 means original colors, 120 means +20%.
    /// Alpha is preserved. The integer path avoids per-pixel floating point work.
    /// </summary>
    public static void ApplySaturation(Span<byte> bgra, int percent)
    {
        if ((bgra.Length & 3) != 0)
            throw new ArgumentException("BGRA frame length must be divisible by four.", nameof(bgra));

        percent = Math.Clamp(percent, 0, 250);
        if (percent == 100)
            return;

        // Fixed-point scale 1000. BT.601 luma coefficients.
        int factor = percent * 10;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int b = bgra[i];
            int g = bgra[i + 1];
            int r = bgra[i + 2];
            int y = (114 * b + 587 * g + 299 * r + 500) / 1000;

            bgra[i]     = ClampByte(y + ((b - y) * factor + 500) / 1000);
            bgra[i + 1] = ClampByte(y + ((g - y) * factor + 500) / 1000);
            bgra[i + 2] = ClampByte(y + ((r - y) * factor + 500) / 1000);
        }
    }

    private static byte ClampByte(int value) => (byte)Math.Clamp(value, 0, 255);
}
