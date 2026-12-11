namespace OnePlatform.Media.Linux;

internal static unsafe class YuvConvert
{
    /// <summary>
    /// Converts a two-plane 4:2:0 picture (luma, then interleaved Cb/Cr) to opaque BGRA, cropping to the visible rectangle. Samples are bytes at
    /// 8 bits, or 16-bit values with the <paramref name="bitDepth"/> significant bits on top (the layout of P010) above 8. A positive
    /// <paramref name="strideBytes"/> is the distance between rows of both planes when the decoder pads them; the chroma plane then starts
    /// <paramref name="codedH"/> rows after the luma plane.
    /// </summary>
    public static void ToBgra(byte* planes, int bitDepth, int codedW, int codedH, int cropX, int cropY, int w, int h, Span<byte> bgra, YuvColor color, int strideBytes = 0)
    {
        var wide = bitDepth > 8;
        var bpp = wide ? 2 : 1;
        var stride = strideBytes > 0 ? strideBytes : codedW * bpp;
        var luma = planes;
        var chroma = planes + (long)stride * codedH;
        var shift = wide ? 16 - bitDepth : 0;
        var m = new YuvMatrix(color, bitDepth);
        for (var y = 0; y < h; y++)
        {
            var sy = y + cropY;
            var yRow = luma + (long)sy * stride;
            var cRow = chroma + (long)(sy >> 1) * stride;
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

                m.Write(bgra, o, yv, cb, cr);
                o += 4;
            }
        }
    }
}
