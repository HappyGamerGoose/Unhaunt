using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Cleaner.App;

/// <summary>The pictures of installed apps, as Windows shows them. Only for paths that passed Figures.Picture.</summary>
internal static class Icons
{
    private static readonly Dictionary<string, ImageSource?> Known = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<ImageSource?> Load(string path)
    {
        if (Known.TryGetValue(path, out var known)) return known;
        ImageSource? image = null;
        try
        {
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 32 };
            if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                if (new FileInfo(path) is { Exists: true, Length: < 2_000_000 })
                {
                    using var bytes = new MemoryStream(await File.ReadAllBytesAsync(path));
                    await bitmap.SetSourceAsync(bytes.AsRandomAccessStream());
                    image = bitmap;
                }
            }
            else
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                using var picture = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 32, ThumbnailOptions.UseCurrentScale);
                if (picture is not null) { await bitmap.SetSourceAsync(picture); image = bitmap; }
            }
        }
        // A missing or broken picture is no reason for anything: the plain one stands in.
        catch (Exception) { }
        return Known[path] = image;
    }
}
