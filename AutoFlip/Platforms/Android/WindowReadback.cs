using System.Runtime.InteropServices;
using Android.Graphics;
using Android.Hardware;
using Android.OS;
using Android.Runtime;
using Android.Util;

namespace AutoFlip;

// The caller owns the Java HardwareBuffer throughout this operation. No
// native address or borrowed JNI handle is retained past the worker callback.
internal static class WindowReadback
{
    private const int Disabled = -1, Unverified = 0, Verified = 1, Checking = 2;
    private const int Rgba8888 = 1;
    private const int BytesPerPixel = 4;
    private static int _state;
    private static int _reportedUnsupported;

    public static void Disable(string reason)
    {
        if (Interlocked.Exchange(ref _state, Disabled) is Verified or Checking)
            Log.Warn("KeywordFlipService", $"Window crop disabled: {reason}");
    }

    public static Bitmap? TryCopy(HardwareBuffer buffer, ColorSpace? colorSpace, PixelBox crop)
    {
        var state = Volatile.Read(ref _state);
        if (state is Disabled or Checking)
            return null;
        var window = new PixelBox(0, 0, buffer.Width, buffer.Height);
        if (crop == window || !crop.Fits(window))
            return null;

        var usage = (ulong)buffer.Usage;
        var cpuRead = usage & (ulong)HardwareBuffer.UsageCpuReadOften;
        if ((int)buffer.Format != Rgba8888 || cpuRead == 0 ||
            (usage & (ulong)HardwareBuffer.UsageProtectedContent) != 0 || colorSpace?.IsSrgb != true)
        {
            if (Interlocked.Exchange(ref _reportedUnsupported, 1) == 0)
                Log.Info("KeywordFlipService", $"Window crop unavailable: format={buffer.Format}, usage=0x{usage:X}, srgb={colorSpace?.IsSrgb == true}");
            return null;
        }

        var verify = state == Unverified;
        if (verify && Interlocked.CompareExchange(ref _state, Checking, Unverified) != Unverified)
            return null;

        Bitmap? region = null;
        try
        {
            var started = SystemClock.ElapsedRealtime();
            region = CopyRows(buffer, cpuRead, crop);
            var croppedMs = SystemClock.ElapsedRealtime() - started;
            if (region is null)
            {
                Disable("device buffer could not be mapped");
                return null;
            }
            if (Volatile.Read(ref _state) == Disabled)
                return null;
            if (verify)
            {
                started = SystemClock.ElapsedRealtime();
                using var hardware = Bitmap.WrapHardwareBuffer(buffer, colorSpace);
                using var full = hardware?.Copy(Bitmap.Config.Argb8888!, false);
                var fullMs = SystemClock.ElapsedRealtime() - started;
                using var expected = full is null ? null :
                    Bitmap.CreateBitmap(full, crop.X, crop.Y, crop.Width, crop.Height);
                if (expected is null || !region.SameAs(expected))
                {
                    Disable("direct crop differs from the full bitmap");
                    return null;
                }
                if (Interlocked.CompareExchange(ref _state, Verified, Checking) != Checking)
                    return null;
                Log.Info("KeywordFlipService", $"Window crop verified: {crop.Width}x{crop.Height}, direct={croppedMs}ms, fullCopy={fullMs}ms");
            }
            var result = region;
            region = null;
            return result;
        }
        catch (Exception e)
        {
            Disable($"{e.GetType().Name}: {e.Message}");
            return null;
        }
        finally
        {
            region?.Recycle();
            region?.Dispose();
        }
    }

    private static unsafe Bitmap? CopyRows(HardwareBuffer buffer, ulong cpuRead, PixelBox crop)
    {
        var env = JNIEnv.Handle;
        var native = AHardwareBuffer_fromHardwareBuffer(env, buffer.Handle);
        if (native == 0) return null;
        if (AHardwareBuffer_lockAndGetInfo(native, cpuRead, -1, 0, out var address,
                out var bytesPerPixel, out var stride) != 0)
            return null;

        Bitmap? destination = null;
        try
        {
            var rowLength = checked(crop.Width * BytesPerPixel);
            if (address == 0 || bytesPerPixel != BytesPerPixel || (long)crop.Right * BytesPerPixel > stride ||
                (long)crop.Bottom * stride > int.MaxValue)
                return null;
            destination = Bitmap.CreateBitmap(crop.Width, crop.Height, Bitmap.Config.Argb8888!);
            var rowBytes = destination.RowBytes;
            if (rowBytes < rowLength || (long)rowBytes * crop.Height > int.MaxValue ||
                AndroidBitmap_lockPixels(env, destination.Handle, out var dest) != 0)
                return null;
            try
            {
                if (dest == 0) return null;
                var srcRow = (byte*)address + crop.Y * stride + crop.X * BytesPerPixel;
                var dstRow = (byte*)dest;
                for (var row = 0; row < crop.Height; row++, srcRow += stride, dstRow += rowBytes)
                    Buffer.MemoryCopy(srcRow, dstRow, rowLength, rowLength);
            }
            finally
            {
                if (AndroidBitmap_unlockPixels(env, destination.Handle) != 0)
                    Disable("bitmap unlock failed");
            }
            if (Volatile.Read(ref _state) == Disabled)
                return null;
            var owned = destination;
            destination = null;
            return owned;
        }
        finally
        {
            if (AHardwareBuffer_unlock(native, 0) != 0)
                Disable("window buffer unlock failed");
            GC.KeepAlive(buffer);
            destination?.Recycle();
            destination?.Dispose();
        }
    }

    [DllImport("libandroid.so")]
    private static extern nint AHardwareBuffer_fromHardwareBuffer(nint env, nint buffer);
    [DllImport("libandroid.so")]
    private static extern int AHardwareBuffer_lockAndGetInfo(nint buffer, ulong usage, int fence, nint rect,
        out nint address, out int bytesPerPixel, out int stride);
    [DllImport("libandroid.so")]
    private static extern int AHardwareBuffer_unlock(nint buffer, nint fence);
    [DllImport("libjnigraphics.so")]
    private static extern int AndroidBitmap_lockPixels(nint env, nint bitmap, out nint address);
    [DllImport("libjnigraphics.so")]
    private static extern int AndroidBitmap_unlockPixels(nint env, nint bitmap);
}
