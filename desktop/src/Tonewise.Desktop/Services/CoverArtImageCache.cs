using Microsoft.UI.Xaml.Media.Imaging;

namespace Tonewise.Desktop.Services;

/// <summary>
/// Bounded bitmap cache for Quickplay tiles, track rows, and entity cover grids.
/// Exposed as static methods for compiled {x:Bind} inside DataTemplates as well as code-behind recycling.
/// </summary>
public static class CoverArtImageCache
{
    private const int MaxCacheEntries = 600;
    private const int MaxMissingEntries = 2000;
    private const int MaxForceRefreshEntries = 256;
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (BitmapImage Image, LinkedListNode<string> Node, string Path)> Cache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> KeysByPath =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> LruOrder = new();
    private static readonly HashSet<string> MissingPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ForceRefreshPaths = new(StringComparer.OrdinalIgnoreCase);

    public static BitmapImage? GetQuickplayCover(string? coverArtPath) =>
        GetBitmap(coverArtPath, decodeWidth: 220);

    public static BitmapImage? GetRowCover(string? coverArtPath) =>
        GetBitmap(coverArtPath, decodeWidth: 80);

    public static void Evict(string? coverArtPath)
    {
        if (string.IsNullOrWhiteSpace(coverArtPath)) return;
        lock (CacheLock)
        {
            MissingPaths.Remove(coverArtPath);
            if (ForceRefreshPaths.Count >= MaxForceRefreshEntries)
            {
                ForceRefreshPaths.Clear();
            }
            ForceRefreshPaths.Add(coverArtPath);
            if (KeysByPath.Remove(coverArtPath, out var keys))
            {
                foreach (string key in keys)
                {
                    if (Cache.Remove(key, out var entry))
                    {
                        LruOrder.Remove(entry.Node);
                    }
                }
            }
        }
    }

    public static void Clear()
    {
        lock (CacheLock)
        {
            Cache.Clear();
            KeysByPath.Clear();
            LruOrder.Clear();
            MissingPaths.Clear();
            ForceRefreshPaths.Clear();
        }
    }

    private static void MarkMissing(string coverArtPath, string cacheKey)
    {
        lock (CacheLock)
        {
            if (Cache.Remove(cacheKey, out var entry))
            {
                LruOrder.Remove(entry.Node);
                if (KeysByPath.TryGetValue(entry.Path, out var keys))
                {
                    keys.Remove(cacheKey);
                    if (keys.Count == 0) KeysByPath.Remove(entry.Path);
                }
            }
            if (MissingPaths.Count >= MaxMissingEntries)
            {
                MissingPaths.Clear();
            }
            MissingPaths.Add(coverArtPath);
        }
    }

    public static BitmapImage? GetBitmap(string? coverArtPath, int decodeWidth = 80)
    {
        if (string.IsNullOrWhiteSpace(coverArtPath)) return null;

        string cacheKey = $"{decodeWidth}|{coverArtPath}";
        bool forceIgnoreCache = false;
        lock (CacheLock)
        {
            if (MissingPaths.Contains(coverArtPath)) return null;
            if (Cache.TryGetValue(cacheKey, out var existing))
            {
                LruOrder.Remove(existing.Node);
                LruOrder.AddFirst(existing.Node);
                return existing.Image;
            }
            forceIgnoreCache = ForceRefreshPaths.Remove(coverArtPath);
        }

        try
        {
            string fullPath = Path.GetFullPath(coverArtPath);
            if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                fullPath = fullPath[4..];
            }
            var uri = new Uri(fullPath);
            var bmp = new BitmapImage
            {
                DecodePixelWidth = decodeWidth,
                DecodePixelType = DecodePixelType.Logical,
                CreateOptions = forceIgnoreCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None,
                UriSource = uri,
            };
            bmp.ImageFailed += (_, _) => MarkMissing(coverArtPath, cacheKey);

            lock (CacheLock)
            {
                if (Cache.TryGetValue(cacheKey, out var existing))
                {
                    LruOrder.Remove(existing.Node);
                    LruOrder.AddFirst(existing.Node);
                    return existing.Image;
                }
                while (Cache.Count >= MaxCacheEntries && LruOrder.Last is { } oldest)
                {
                    LruOrder.RemoveLast();
                    if (Cache.Remove(oldest.Value, out var removed)
                        && KeysByPath.TryGetValue(removed.Path, out var oldKeys))
                    {
                        oldKeys.Remove(oldest.Value);
                        if (oldKeys.Count == 0) KeysByPath.Remove(removed.Path);
                    }
                }
                var node = LruOrder.AddFirst(cacheKey);
                Cache[cacheKey] = (bmp, node, coverArtPath);
                if (!KeysByPath.TryGetValue(coverArtPath, out var pathKeys))
                {
                    pathKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    KeysByPath[coverArtPath] = pathKeys;
                }
                pathKeys.Add(cacheKey);
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
