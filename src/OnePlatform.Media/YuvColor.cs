namespace OnePlatform.Media;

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

/// <summary>The integer constants (16 fractional bits) that turn a stream's Y'CbCr samples of one bit depth into 8-bit R'G'B'.</summary>
internal readonly struct YuvMatrix
{
    public readonly int Black, Mid;
    public readonly long YScale, RCr, BCb, GCb, GCr;

    public YuvMatrix(YuvColor color, int bitDepth)
    {
        Black = color.FullRange ? 0 : 16 << (bitDepth - 8);
        Mid = 128 << (bitDepth - 8);
        var maxV = (1 << bitDepth) - 1;
        var yRange = color.FullRange ? maxV : 219 << (bitDepth - 8);
        var cRange = color.FullRange ? maxV : 224 << (bitDepth - 8);
        YScale = (long)Math.Round(255.0 * 65536 / yRange);
        var cScale = 255.0 * 65536 / cRange;
        var kg = 1 - color.Kr - color.Kb;
        RCr = (long)Math.Round(2 * (1 - color.Kr) * cScale);
        BCb = (long)Math.Round(2 * (1 - color.Kb) * cScale);
        GCb = (long)Math.Round(2 * color.Kb * (1 - color.Kb) / kg * cScale);
        GCr = (long)Math.Round(2 * color.Kr * (1 - color.Kr) / kg * cScale);
    }

    /// <summary>Converts one sample triple (values at the stream's bit depth) to a blue, green, red triple written at <paramref name="o"/>, with opaque alpha.</summary>
    public void Write(Span<byte> bgra, int o, int y, int cb, int cr)
    {
        var c = (y - Black) * YScale + 32768;
        long u = cb - Mid, v = cr - Mid;
        bgra[o] = Clamp((c + BCb * u) >> 16);
        bgra[o + 1] = Clamp((c - GCb * u - GCr * v) >> 16);
        bgra[o + 2] = Clamp((c + RCr * v) >> 16);
        bgra[o + 3] = 255;
    }

    private static byte Clamp(long v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
