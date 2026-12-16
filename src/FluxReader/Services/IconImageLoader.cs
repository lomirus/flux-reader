using FluxReader.Core.Services;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace FluxReader.Services;

internal static class IconImageLoader
{
    private const int CachePruneThreshold = 128;
    private static readonly Dictionary<string, WeakReference<ImageSource>> BitmapCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Task<ImageSource?>> PendingBitmapLoads =
        new(StringComparer.OrdinalIgnoreCase);

    public static async Task<ImageSource?> LoadAsync(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !uri.IsFile ||
            !File.Exists(uri.LocalPath))
        {
            return null;
        }

        var path = uri.LocalPath;
        if (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
        {
            return await LoadSvgAsync(path);
        }

        if (BitmapCache.TryGetValue(path, out var cachedReference))
        {
            if (cachedReference.TryGetTarget(out var cached))
            {
                return cached;
            }

            BitmapCache.Remove(path);
        }

        if (PendingBitmapLoads.TryGetValue(path, out var pendingLoad))
        {
            return await pendingLoad;
        }

        var loadTask = LoadBitmapAsync(path);
        PendingBitmapLoads[path] = loadTask;
        try
        {
            return await loadTask;
        }
        finally
        {
            PendingBitmapLoads.Remove(path);
        }
    }

    private static async Task<ImageSource?> LoadSvgAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var svgSource = new SvgImageSource();
            var status = await svgSource.SetSourceAsync(stream);
            return status == SvgImageSourceLoadStatus.Success ? svgSource : null;
        }
        catch (Exception exception) when (IsRecoverableLoadException(exception))
        {
            return null;
        }
    }

    private static async Task<ImageSource?> LoadBitmapAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var decodeSize = IconDecodeSizeCalculator.CalculateDecodePixelSize(
                decoder.OrientedPixelWidth,
                decoder.OrientedPixelHeight);
            stream.Seek(0);

            var bitmapSource = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Physical
            };
            if (decodeSize.Width > 0)
            {
                bitmapSource.DecodePixelWidth = decodeSize.Width;
            }

            if (decodeSize.Height > 0)
            {
                bitmapSource.DecodePixelHeight = decodeSize.Height;
            }

            await bitmapSource.SetSourceAsync(stream);
            if (BitmapCache.Count >= CachePruneThreshold)
            {
                PruneDeadCacheEntries();
            }

            BitmapCache[path] = new WeakReference<ImageSource>(bitmapSource);
            return bitmapSource;
        }
        catch (Exception exception) when (IsRecoverableLoadException(exception))
        {
            return null;
        }
    }

    private static void PruneDeadCacheEntries()
    {
        List<string>? deadKeys = null;
        foreach (var pair in BitmapCache)
        {
            if (!pair.Value.TryGetTarget(out _))
            {
                deadKeys ??= [];
                deadKeys.Add(pair.Key);
            }
        }

        if (deadKeys is null)
        {
            return;
        }

        foreach (var key in deadKeys)
        {
            BitmapCache.Remove(key);
        }
    }

    private static bool IsRecoverableLoadException(Exception exception) =>
        exception is ArgumentException or
            FileNotFoundException or
            IOException or
            UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException;
}
