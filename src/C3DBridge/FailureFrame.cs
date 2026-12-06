// C3D Print Bridge — JPEG -> luminance grid for failure
// detection (2026.1206.1807-failure-detection).
//
// Thin decode step only: the analysis itself lives in
// FailureDetector and never sees a JPEG. Runs on Windows (the
// shop PC) via System.Drawing; a frame that does not decode
// returns null and is simply skipped — an undecodable frame is
// never evidence of anything.

using System.Drawing;
using System.Drawing.Imaging;

namespace C3DBridge;

public static class FailureFrame
{
    /// <summary>Decode JPEG bytes to the 64x48 luminance grid
    /// the detector analyses. Null when the bytes are not a
    /// decodable image (or are not a JPEG at all) — never
    /// throws.</summary>
    public static LuminanceFrame? FromJpeg(byte[] jpeg)
    {
        if (jpeg is null || jpeg.Length < 100 || jpeg.Length > 2_000_000 ||
            jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            return null;
        try
        {
            using var ms = new MemoryStream(jpeg);
            using var src = new Bitmap(ms);
            using var small = new Bitmap(FailureDetector.GridWidth, FailureDetector.GridHeight, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(small))
            {
                g.DrawImage(src, 0, 0, FailureDetector.GridWidth, FailureDetector.GridHeight);
            }
            var data = small.LockBits(
                new Rectangle(0, 0, small.Width, small.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var lum = new byte[FailureDetector.GridWidth * FailureDetector.GridHeight];
                var stride = data.Stride;
                var bytes = new byte[Math.Abs(stride) * small.Height];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                for (var y = 0; y < FailureDetector.GridHeight; y++)
                {
                    for (var x = 0; x < FailureDetector.GridWidth; x++)
                    {
                        var o = y * stride + x * 4;
                        // BGRA order: B, G, R, A.
                        var b = bytes[o];
                        var g = bytes[o + 1];
                        var r = bytes[o + 2];
                        lum[y * FailureDetector.GridWidth + x] =
                            (byte)((r * 299 + g * 587 + b * 114) / 1000);
                    }
                }
                return new LuminanceFrame(lum, FailureDetector.GridWidth, FailureDetector.GridHeight);
            }
            finally
            {
                small.UnlockBits(data);
            }
        }
        catch
        {
            return null;
        }
    }
}
