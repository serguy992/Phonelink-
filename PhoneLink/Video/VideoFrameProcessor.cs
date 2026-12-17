using System;

namespace PhoneLink.Video;

/// <summary>
/// CPU reference implementation of the BGRA frame color transform.
/// The decoder/render pipeline can replace this with a GPU shader without
/// changing the frame contract.
/// </summary>
public static class VideoFrameProcessor
{
    /// <summary>
    /// Adjusts saturation in-place on a tightly packed BGRA32 frame.
    /// Alpha is preserved. A factor of 1.0 leaves the frame unchanged.
    /// </summary>
    public static void ApplySaturation(Span<byte> bgra, float factor)
    {
        if (bgra.Length % 4 != 0)
            throw new ArgumentException("BGRA frame length must be divisible by four.", nameof(bgra));

        factor = Math.Clamp(factor, 0f, 2.5f);
        if (Math.Abs(factor - 1f) < 0.0001f)
            return;

        for (int i = 0; i < bgra.Length; i += 4)
        {
            // BT.601 luma approximation; byte order is blue, green, red, alpha.
            float b = bgra[i];
            float g = bgra[i + 1];
            float r = bgra[i + 2];
            float luma = 0.114f * b + 0.587f * g + 0.299f * r;

            bgra[i]     = ToByte(luma + (b - luma) * factor);
            bgra[i + 1] = ToByte(luma + (g - luma) * factor);
            bgra[i + 2] = ToByte(luma + (r - luma) * factor);
        }
    }

    private static byte ToByte(float value) =>
        (byte)Math.Clamp((int)(value + 0.5f), 0, 255);
}
