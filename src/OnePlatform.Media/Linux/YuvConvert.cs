namespace OnePlatform.Media.Linux;

/// <summary>The luma coefficients (Kr, Kb) a stream's colour matrix uses to turn Y'CbCr into R'G'B'.</summary>
internal readonly record struct YuvColor(double Kr, double Kb, bool FullRange)
{
    /// <summary>
    /// The colour description of a stream. <paramref name="matrixCoefficients"/> are ITU-T H.273's codes, which H.264 and H.265 carry in the VUI and
    /// AV1 in the sequence header; 2 (unspecified) and anything unknown fall back on the picture height, BT.601 below 720 lines and BT.709 from 720.
    /// </summary>
    public static YuvColor FromMatrixCoefficients(int matrixCoefficients, bool fullRange, int height) => matrixCoefficients switch
    {
        1 => new YuvColor(0.2126, 0.0722, fullRange),
        4 => new YuvColor(0.30, 0.11, fullRange),
        5 or 6 => new YuvColor(0.299, 0.114, fullRange),
        7 => new YuvColor(0.212, 0.087, fullRange),
        9 or 10 => new YuvColor(0.2627, 0.0593, fullRange),
        _ => height >= 720 ? new YuvColor(0.2126, 0.0722, fullRange) : new YuvColor(0.299, 0.114, fullRange),
    };

    /// <summary>VP9's color_space values: 1 BT.601, 2 BT.709, 3 SMPTE 170M, 4 SMPTE 240M, 5 BT.2020.</summary>
    public static YuvColor FromVp9(int colorSpace, bool fullRange, int height) => FromMatrixCoefficients(colorSpace switch
    {
        1 => 6,
        2 => 1,
        3 => 6,
        4 => 7,
        5 => 9,
        _ => 2,
    }, fullRange, height);
}

internal static unsafe class YuvConvert
{
    /// <summary>
    /// Converts a two-plane 4:2:0 picture (luma, then interleaved Cb/Cr) to opaque BGRA, cropping to the visible rectangle. Samples are bytes at
    /// 8 bits, or 16-bit values with the <paramref name="bitDepth"/> significant bits on top (the layout of P010) above 8.
    /// </summary>
    public static void ToBgra(byte* planes, int bitDepth, int codedW, int codedH, int cropX, int cropY, int w, int h, Span<byte> bgra, YuvColor color)
    {
        var wide = bitDepth > 8;
        var bpp = wide ? 2 : 1;
        var luma = planes;
        var chroma = planes + codedW * codedH * bpp;
        var shift = wide ? 16 - bitDepth : 0;
        var maxV = (1 << bitDepth) - 1;

        // Fixed point with 16 fractional bits: the range expansion folded into the matrix.
        var black = color.FullRange ? 0 : Up(16, bitDepth);
        var yRange = color.FullRange ? maxV : Up(219, bitDepth);
        var mid = Up(128, bitDepth);
        var cRange = color.FullRange ? maxV : Up(224, bitDepth);
        var yScale = (long)Math.Round(255.0 * 65536 / yRange);
        var cScale = 255.0 * 65536 / cRange;
        var kg = 1 - color.Kr - color.Kb;
        var rCr = (long)Math.Round(2 * (1 - color.Kr) * cScale);
        var bCb = (long)Math.Round(2 * (1 - color.Kb) * cScale);
        var gCb = (long)Math.Round(2 * color.Kb * (1 - color.Kb) / kg * cScale);
        var gCr = (long)Math.Round(2 * color.Kr * (1 - color.Kr) / kg * cScale);

        for (var y = 0; y < h; y++)
        {
            var sy = y + cropY;
            var yRow = luma + sy * codedW * bpp;
            var cRow = chroma + (sy >> 1) * codedW * bpp;
            var o = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var sx = x + cropX;
                int yv, cb, cr;
                if (wide)
                {
                    yv = ((ushort*)yRow)[sx] >> shift;
                    cb = ((ushort*)cRow)[sx & ~1] >> shift;
                    cr = ((ushort*)cRow)[(sx & ~1) + 1] >> shift;
                }
                else
                {
                    yv = yRow[sx];
                    cb = cRow[sx & ~1];
                    cr = cRow[(sx & ~1) + 1];
                }

                var c = (yv - black) * yScale + 32768;
                long u = cb - mid, v = cr - mid;
                bgra[o] = Clamp((c + bCb * u) >> 16);
                bgra[o + 1] = Clamp((c - gCb * u - gCr * v) >> 16);
                bgra[o + 2] = Clamp((c + rCr * v) >> 16);
                bgra[o + 3] = 255;
                o += 4;
            }
        }
    }

    private static int Up(int v8, int bitDepth) => v8 << (bitDepth - 8);

    private static byte Clamp(long v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
