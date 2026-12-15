using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class AppIconHelperTests
{
    [Fact]
    public void ToGrayscale_ConvertsColorsToLuminanceAndPreservesAlpha()
    {
        byte[] srcPixels =
        [
            240, 120, 20, 200, // Blue-ish semi-transparent pixel (B, G, R, A)
            0, 255, 0, 0       // Fully transparent green pixel
        ];
        var src = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, srcPixels, 8);
        src.Freeze();

        BitmapSource gray = AppIconHelper.ToGrayscale(src);

        byte[] dstPixels = new byte[8];
        gray.CopyPixels(dstPixels, 8, 0);

        byte expectedLum = (byte)Math.Round(0.299 * 20 + 0.587 * 120 + 0.114 * 240);
        Assert.Equal(expectedLum, dstPixels[0]);
        Assert.Equal(expectedLum, dstPixels[1]);
        Assert.Equal(expectedLum, dstPixels[2]);
        Assert.Equal(200, dstPixels[3]);

        Assert.Equal(dstPixels[4], dstPixels[5]);
        Assert.Equal(dstPixels[5], dstPixels[6]);
        Assert.Equal(0, dstPixels[7]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryCreateIconFromIcoBytes_CreatesValidHandleForColorAndGrayscale(bool grayscale)
    {
        byte[] icoBytes = BuildSinglePngIco(16, 16);

        bool ok = AppIconHelper.TryCreateIconFromIcoBytes(icoBytes, 16, 16, grayscale, out IntPtr hIcon);
        try
        {
            Assert.True(ok);
            Assert.NotEqual(IntPtr.Zero, hIcon);
        }
        finally
        {
            if (hIcon != IntPtr.Zero)
                NativeMethods.DestroyIcon(hIcon);
        }
    }

    private static byte[] BuildSinglePngIco(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 250;     // B
            pixels[i + 1] = 130; // G
            pixels[i + 2] = 30;  // R
            pixels[i + 3] = 255; // A
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var pngStream = new MemoryStream();
        encoder.Save(pngStream);
        byte[] png = pngStream.ToArray();

        using var icoStream = new MemoryStream();
        using var bw = new BinaryWriter(icoStream);
        bw.Write((ushort)0); // reserved
        bw.Write((ushort)1); // type: icon
        bw.Write((ushort)1); // count
        bw.Write((byte)width);
        bw.Write((byte)height);
        bw.Write((byte)0);   // color count
        bw.Write((byte)0);   // reserved
        bw.Write((ushort)1); // planes
        bw.Write((ushort)32); // bpp
        bw.Write((uint)png.Length);
        bw.Write((uint)22);  // offset = 6 + 16
        bw.Write(png);
        bw.Flush();
        return icoStream.ToArray();
    }

    [Fact]
    public void TryCreateIconFromIcoBytes_MultiEntryAndCorruptedInputs_HandledSafely()
    {
        // Multi-entry ICO with 16px and 256px (encoded as byte 0) frames
        byte[] png16 = BuildPngBytes(16, 16);
        byte[] png256 = BuildPngBytes(256, 256);

        using var icoStream = new MemoryStream();
        using (var bw = new BinaryWriter(icoStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);

            uint offset1 = 6 + (2 * 16);
            uint offset2 = offset1 + (uint)png16.Length;

            bw.Write((byte)16); bw.Write((byte)16); bw.Write((byte)0); bw.Write((byte)0);
            bw.Write((ushort)1); bw.Write((ushort)32); bw.Write((uint)png16.Length); bw.Write(offset1);

            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
            bw.Write((ushort)1); bw.Write((ushort)32); bw.Write((uint)png256.Length); bw.Write(offset2);

            bw.Write(png16);
            bw.Write(png256);
        }

        byte[] multiIco = icoStream.ToArray();
        Assert.True(AppIconHelper.TryCreateIconFromIcoBytes(multiIco, 48, 48, grayscale: false, out IntPtr hIcon));
        try
        {
            Assert.NotEqual(IntPtr.Zero, hIcon);
        }
        finally
        {
            if (hIcon != IntPtr.Zero)
                NativeMethods.DestroyIcon(hIcon);
        }

        // Extreme target size must not overflow frame-scoring math and selects the largest (256px) entry
        Assert.True(AppIconHelper.TrySelectBestIcoEntry(multiIco, int.MaxValue, out uint maxOffset, out uint maxSize));
        Assert.Equal((uint)png256.Length, maxSize);
        Assert.Equal(6u + (2u * 16u) + (uint)png16.Length, maxOffset);

        // Corrupted / truncated ICO bytes fail cleanly
        Assert.False(AppIconHelper.TryCreateIconFromIcoBytes([1, 2, 3], 16, 16, grayscale: false, out IntPtr bad1));
        Assert.Equal(IntPtr.Zero, bad1);
        Assert.False(AppIconHelper.TryCreateIconFromIcoBytes([0, 0, 1, 0, 1, 0, 16, 16, 0, 0, 1, 0, 32, 0, 99, 0, 0, 0, 22, 0, 0, 0], 16, 16, grayscale: true, out IntPtr bad2));
        Assert.Equal(IntPtr.Zero, bad2);
    }

    [Fact]
    public void ToGrayscale_NonBgra32Format_ConvertsCorrectly()
    {
        byte[] bgr24 = [255, 0, 0, 0, 255, 0]; // Blue, Green (2x1 Bgr24)
        var src = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgr24, null, bgr24, 6);
        src.Freeze();

        BitmapSource gray = AppIconHelper.ToGrayscale(src);
        Assert.Equal(PixelFormats.Bgra32, gray.Format);
        Assert.True(gray.IsFrozen);

        byte[] outPixels = new byte[8];
        gray.CopyPixels(outPixels, 8, 0);
        Assert.Equal(outPixels[0], outPixels[1]);
        Assert.Equal(outPixels[1], outPixels[2]);
        Assert.Equal(255, outPixels[3]);
    }

    private static byte[] BuildPngBytes(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 200;
            pixels[i + 1] = 120;
            pixels[i + 2] = 40;
            pixels[i + 3] = 255;
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var pngStream = new MemoryStream();
        encoder.Save(pngStream);
        return pngStream.ToArray();
    }
}
