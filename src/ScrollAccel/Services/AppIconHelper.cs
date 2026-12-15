using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WpfApplication = System.Windows.Application;

namespace ScrollAccel.Services;

internal static unsafe class AppIconHelper
{
    private const string AppIconPackUri = "pack://application:,,,/ScrollAccel;component/Assets/app.ico";

    private static readonly object CacheLock = new();
    private static byte[]? _cachedAppIconBytes;
    private static BitmapSource? _enabledTitleBarIcon;
    private static BitmapSource? _disabledTitleBarIcon;

    public static BitmapSource? GetTitleBarIcon(bool enabled)
    {
        lock (CacheLock)
        {
            if (enabled && _enabledTitleBarIcon is not null)
                return _enabledTitleBarIcon;
            if (!enabled && _disabledTitleBarIcon is not null)
                return _disabledTitleBarIcon;
        }

        byte[]? icoBytes = LoadAppIconBytes();
        if (icoBytes is null)
            return null;

        BitmapSource? decoded = DecodeBestBitmapFrame(icoBytes, targetSize: 48);
        if (decoded is null)
            return null;

        BitmapSource enabledIcon = EnsureFrozenBgra32(decoded);
        BitmapSource disabledIcon;
        try
        {
            disabledIcon = ToGrayscale(enabledIcon);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or OverflowException)
        {
            return null;
        }

        lock (CacheLock)
        {
            _enabledTitleBarIcon ??= enabledIcon;
            _disabledTitleBarIcon ??= disabledIcon;
            return enabled ? _enabledTitleBarIcon : _disabledTitleBarIcon;
        }
    }

    public static IntPtr CreateSmallTrayIcon(bool enabled, uint dpi = 0)
    {
        int cx = dpi > 0
            ? NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXSMICON, dpi)
            : NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON);
        int cy = dpi > 0
            ? NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CYSMICON, dpi)
            : NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSMICON);
        if (cx <= 0) cx = 16;
        if (cy <= 0) cy = 16;

        byte[]? icoBytes = LoadAppIconBytes();
        if (icoBytes is not null &&
            TryCreateIconFromIcoBytes(icoBytes, cx, cy, grayscale: !enabled, out IntPtr hIcon))
        {
            return hIcon;
        }

        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(procPath))
        {
            IntPtr small = IntPtr.Zero;
            if (NativeMethods.ExtractIconExW(procPath, 0, null, &small, 1) > 0 && small != IntPtr.Zero)
                return small;
        }

        return IntPtr.Zero;
    }

    internal static bool TryCreateIconFromIcoBytes(
        byte[] icoBytes,
        int targetCx,
        int targetCy,
        bool grayscale,
        out IntPtr hIcon)
    {
        hIcon = IntPtr.Zero;
        if (!grayscale)
        {
            return TrySelectBestIcoEntry(icoBytes, targetCx, out uint imgOffset, out uint imgSize) &&
                   CreateIconFromImageBytes(icoBytes.AsSpan((int)imgOffset, (int)imgSize), targetCx, targetCy, out hIcon);
        }

        try
        {
            BitmapSource? decoded = DecodeBestBitmapFrame(icoBytes, targetCx);
            if (decoded is null)
                return false;

            BitmapSource grayFrame = ToGrayscale(decoded);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(grayFrame));

            using var outStream = new MemoryStream();
            encoder.Save(outStream);
            ReadOnlySpan<byte> pngSpan = outStream.TryGetBuffer(out ArraySegment<byte> buffer)
                ? buffer.AsSpan()
                : outStream.ToArray();
            return CreateIconFromImageBytes(pngSpan, targetCx, targetCy, out hIcon);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal static BitmapSource ToGrayscale(BitmapSource source)
    {
        BitmapSource bgra = EnsureFrozenBgra32(source);
        int width = bgra.PixelWidth;
        int height = bgra.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new ArgumentException("Bitmap must have positive dimensions.", nameof(source));

        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        bgra.CopyPixels(pixels, stride, 0);

        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            byte lum = (byte)Math.Clamp((int)Math.Round((0.299 * r) + (0.587 * g) + (0.114 * b)), 0, 255);
            pixels[i] = lum;
            pixels[i + 1] = lum;
            pixels[i + 2] = lum;
        }

        var result = BitmapSource.Create(
            width,
            height,
            bgra.DpiX > 0 ? bgra.DpiX : 96.0,
            bgra.DpiY > 0 ? bgra.DpiY : 96.0,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        result.Freeze();
        return result;
    }

    private static BitmapSource EnsureFrozenBgra32(BitmapSource source)
    {
        BitmapSource formatted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        if (!formatted.IsFrozen && formatted.CanFreeze)
            formatted.Freeze();

        return formatted;
    }

    private static BitmapFrame? DecodeBestBitmapFrame(byte[] icoBytes, int targetSize)
    {
        try
        {
            if (TrySelectBestIcoEntry(icoBytes, targetSize, out uint offset, out uint size) &&
                IsPngSignature(icoBytes.AsSpan((int)offset, (int)size)))
            {
                using var frameStream = new MemoryStream(icoBytes, (int)offset, (int)size, writable: false);
                var frameDecoder = BitmapDecoder.Create(frameStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (frameDecoder.Frames.Count > 0)
                    return frameDecoder.Frames[0];
            }

            using var fullStream = new MemoryStream(icoBytes, writable: false);
            var icoDecoder = BitmapDecoder.Create(fullStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return SelectClosestFrame(icoDecoder.Frames, targetSize);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArgumentException or FileFormatException)
        {
            return null;
        }
    }

    private static bool IsPngSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 8 &&
        data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
        data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;

    private static BitmapFrame? SelectClosestFrame(ReadOnlyCollection<BitmapFrame> frames, int targetSize)
    {
        BitmapFrame? best = null;
        long bestScore = long.MaxValue;
        for (int i = 0; i < frames.Count; i++)
        {
            int w = frames[i].PixelWidth;
            long score = w >= targetSize ? ((long)w - targetSize) : (1000L + targetSize - w);
            if (score < bestScore)
            {
                bestScore = score;
                best = frames[i];
            }
        }
        return best;
    }

    internal static bool TrySelectBestIcoEntry(byte[] icoBytes, int targetCx, out uint imgOffset, out uint imgSize)
    {
        imgOffset = 0;
        imgSize = 0;

        if (icoBytes.Length < 6)
            return false;

        ushort type = BitConverter.ToUInt16(icoBytes, 2);
        ushort count = BitConverter.ToUInt16(icoBytes, 4);
        if (type != 1 || count == 0 || icoBytes.Length < 6 + count * 16)
            return false;

        int bestIdx = 0;
        long bestScore = long.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int entryOff = 6 + i * 16;
            int w = icoBytes[entryOff] == 0 ? 256 : icoBytes[entryOff];
            long score = w >= targetCx ? ((long)w - targetCx) : (1000L + targetCx - w);
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        int chosenOff = 6 + bestIdx * 16;
        imgSize = BitConverter.ToUInt32(icoBytes, chosenOff + 8);
        imgOffset = BitConverter.ToUInt32(icoBytes, chosenOff + 12);

        return imgSize > 0 &&
               imgOffset <= int.MaxValue &&
               imgSize <= int.MaxValue &&
               (ulong)imgOffset + imgSize <= (ulong)icoBytes.Length;
    }

    private static bool CreateIconFromImageBytes(ReadOnlySpan<byte> imageBytes, int targetCx, int targetCy, out IntPtr hIcon)
    {
        hIcon = IntPtr.Zero;
        if (imageBytes.IsEmpty)
            return false;

        fixed (byte* pData = imageBytes)
        {
            hIcon = NativeMethods.CreateIconFromResourceEx(
                pData,
                (uint)imageBytes.Length,
                true,
                0x00030000,
                targetCx,
                targetCy,
                0);
            return hIcon != IntPtr.Zero;
        }
    }

    private static byte[]? LoadAppIconBytes()
    {
        lock (CacheLock)
        {
            if (_cachedAppIconBytes is not null)
                return _cachedAppIconBytes;
        }

        try
        {
            var streamInfo = WpfApplication.GetResourceStream(new Uri(AppIconPackUri));
            if (streamInfo?.Stream is null)
                return null;

            using var ms = new MemoryStream();
            using (streamInfo.Stream)
                streamInfo.Stream.CopyTo(ms);
            byte[] bytes = ms.ToArray();

            lock (CacheLock)
            {
                _cachedAppIconBytes ??= bytes;
                return _cachedAppIconBytes;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UriFormatException or ArgumentException)
        {
            return null;
        }
    }
}
