namespace BatteryHub;

public static class AppInfo
{
    /// <summary>Display name used in the window title, tooltips and notifications.</summary>
    public const string Name = "BatteryHub";
    public static string Version => typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "";

    static readonly Dictionary<int, Bitmap> _bitmaps = new();

    /// <summary>The app icon (all sizes), from Assets\BatteryHub.ico embedded in the exe.</summary>
    public static Icon Icon(int? size = null)
    {
        using var stream = typeof(AppInfo).Assembly.GetManifestResourceStream("BatteryHub.ico")!;
        return size is int s ? new Icon(stream, s, s) : new Icon(stream);
    }

    /// <summary>The app icon as a bitmap at the given pixel size (cached), for drawing in our own UI.</summary>
    public static Bitmap IconBitmap(int size)
    {
        if (!_bitmaps.TryGetValue(size, out var bmp))
        {
            using var icon = Icon(size);
            _bitmaps[size] = bmp = icon.ToBitmap();
        }
        return bmp;
    }
}
