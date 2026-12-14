using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;

namespace FluxReader.Services;

internal static class IconImageLoader
{
    private static readonly Dictionary<string, ImageSource> BitmapCache = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<ImageSource?> LoadAsync(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !uri.IsFile ||
            !File.Exists(uri.LocalPath))
        {
            return null;
        }

        var path = uri.LocalPath;
        var isSvg = Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase);
        if (!isSvg && BitmapCache.TryGetValue(path, out var cached))
        {
            return cached;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            if (isSvg)
            {
                var svgSource = new SvgImageSource();
                var status = await svgSource.SetSourceAsync(stream);
                return status == SvgImageSourceLoadStatus.Success ? svgSource : null;
            }

            var bitmapSource = new BitmapImage();
            await bitmapSource.SetSourceAsync(stream);
            BitmapCache[path] = bitmapSource;
            return bitmapSource;
        }
        catch (Exception exception) when (exception is
                                           ArgumentException or
                                           FileNotFoundException or
                                           IOException or
                                           UnauthorizedAccessException or
                                           System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
