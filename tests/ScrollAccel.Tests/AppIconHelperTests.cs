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
}
