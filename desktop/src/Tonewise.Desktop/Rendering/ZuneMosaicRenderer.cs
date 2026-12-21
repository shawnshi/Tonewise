using SkiaSharp;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.Desktop.Rendering;

public sealed class ZuneMosaicRenderer : IDisposable
{
    private const int TileDecodeSize = 220;
    private const int MaxCovers = 64;
    private static readonly SKSamplingOptions HighSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly SKSamplingOptions MotionSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    private readonly struct CellDrawItem
    {
        public readonly int Col;
        public readonly int Row;
        public readonly int Span;
        public readonly int CurrentCoverIndex;
        public readonly int NextCoverIndex;
        public readonly float EasedTransition;
        public readonly float BreathPhase;
        public readonly int AlphaBias;
        public readonly bool IsTransitioning;

        public CellDrawItem(ZuneMosaicCell cell)
        {
            Col = cell.Col;
            Row = cell.Row;
            Span = cell.Span;
            CurrentCoverIndex = cell.CurrentCoverIndex;
            NextCoverIndex = cell.NextCoverIndex;
            EasedTransition = cell.EasedTransition;
            BreathPhase = cell.BreathPhase;
            AlphaBias = cell.AlphaBias;
            IsTransitioning = cell.IsTransitioning;
        }
    }

    private sealed class MosaicTileSnapshot(List<SKImage> tiles)
    {
        private int _refCount = 1;
        public IReadOnlyList<SKImage> Tiles { get; } = tiles;

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0) return false;
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                foreach (var img in Tiles) img.Dispose();
            }
        }
    }

    private readonly object _lock = new();
    private readonly ZuneMosaicWallState _wallState = new();
    private readonly List<CellDrawItem> _drawBuffer = [];
    private readonly SKPaint _tilePaint = new() { IsAntialias = false };
    private readonly SKPaint _cellBorderPaint = new() { Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = false };
    private readonly SKPaint _scrimPaint = new();
    private readonly SKPaint _accentGlowPaint = new();

    private MosaicTileSnapshot? _currentSnapshot;
    private string _loadedSignature = "";
    private int _disposed;
    private CancellationTokenSource? _loadCts;

    private SKShader? _cachedLinearScrimShader;
    private SKShader? _cachedAccentGlowShader;
    private SKShader? _cachedAmbientShader;
    private SKShader? _cachedAmbientSecondaryShader;
    private SKShader? _cachedAmbientVignetteShader;
    private int _cachedScrimWidth = -1;
    private int _cachedScrimHeight = -1;
    private bool _cachedScrimDark;
    private (byte R, byte G, byte B) _cachedAccentRgb;
    private int _cachedAmbientWidth = -1;
    private int _cachedAmbientHeight = -1;
    private bool _cachedAmbientDark;
    private bool _cachedAmbientPure;
    private int _cachedVignetteWidth = -1;
    private int _cachedVignetteHeight = -1;
    private bool _cachedVignetteDark;
    private (byte R, byte G, byte B) _cachedAmbientSeedRgb;
    private (byte R, byte G, byte B)? _currentAmbientRgb;
    private (byte R, byte G, byte B)? _fromAmbientRgb;
    private (byte R, byte G, byte B)? _targetAmbientRgb;
    private float _ambientTransitionT = 1f;

    public bool HasCovers
    {
        get
        {
            lock (_lock)
            {
                return _currentSnapshot is { Tiles.Count: > 0 };
            }
        }
    }

    public void UpdateCoversAsync(IReadOnlyList<string> coverPaths, Action onReady)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var filtered = coverPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxCovers)
            .ToList();

        string sig = string.Join("|", filtered);
        if (string.Equals(sig, _loadedSignature, StringComparison.Ordinal))
        {
            return;
        }
        _loadedSignature = sig;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        _ = Task.Run(() =>
        {
            var decoded = new List<SKImage>(filtered.Count);
            try
            {
                foreach (string path in filtered)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) break;
                    if (!File.Exists(path)) continue;

                    try
                    {
                        using var raw = DecodeScaledBitmap(path, TileDecodeSize);
                        if (raw is null || raw.Width <= 0 || raw.Height <= 0) continue;

                        using var thumb = new SKBitmap(TileDecodeSize, TileDecodeSize, SKColorType.Bgra8888, SKAlphaType.Premul);
                        using (var canvas = new SKCanvas(thumb))
                        {
                            canvas.Clear(SKColors.Transparent);
                            int side = Math.Min(raw.Width, raw.Height);
                            int sx = (raw.Width - side) / 2;
                            int sy = (raw.Height - side) / 2;
                            var srcRect = new SKRect(sx, sy, sx + side, sy + side);
                            var dstRect = new SKRect(0, 0, TileDecodeSize, TileDecodeSize);
                            using var rawImg = SKImage.FromBitmap(raw);
                            using var paint = new SKPaint { IsAntialias = true };
                            canvas.DrawImage(rawImg, srcRect, dstRect, HighSampling, paint);
                        }

                        var tileImg = SKImage.FromPixelCopy(thumb.Info, thumb.GetPixels(), thumb.RowBytes);
                        if (tileImg is not null)
                        {
                            decoded.Add(tileImg);
                        }
                    }
                    catch
                    {
                        // Skip unreadable image file
                    }
                }

                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    foreach (var img in decoded) img.Dispose();
                    return;
                }

                var newSnapshot = new MosaicTileSnapshot(decoded);
                MosaicTileSnapshot? oldSnapshot;
                lock (_lock)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    {
                        newSnapshot.Release();
                        return;
                    }
                    oldSnapshot = _currentSnapshot;
                    _currentSnapshot = newSnapshot;
                }
                oldSnapshot?.Release();

                onReady();
            }
            catch
            {
                foreach (var img in decoded) img.Dispose();
            }
        }, ct);
    }

    public bool AdvanceFrame(double deltaSeconds)
    {
        lock (_lock)
        {
            if (_currentSnapshot is not { Tiles.Count: > 0 } snap)
            {
                return false;
            }
            return _wallState.Advance(deltaSeconds, snap.Tiles.Count);
        }
    }

    public void AdvanceSwapTick()
    {
        lock (_lock)
        {
            if (_currentSnapshot is { Tiles.Count: > 1 } snap)
            {
                _wallState.TriggerManualSwap(snap.Tiles.Count);
            }
        }
    }

    public bool IsAmbientTransitioning => _ambientTransitionT < 1f;

    public bool StepAmbientBackdrop(double deltaSeconds)
    {
        if (_ambientTransitionT >= 1f || !double.IsFinite(deltaSeconds) || deltaSeconds <= 0.0)
        {
            return false;
        }
        _ambientTransitionT = MathF.Min(1f, _ambientTransitionT + (float)(Math.Clamp(deltaSeconds, 0.0, 0.1) / 0.36));
        if (_ambientTransitionT >= 1f && _targetAmbientRgb is { } target)
        {
            _currentAmbientRgb = target;
            _fromAmbientRgb = target;
        }
        return _ambientTransitionT < 1f;
    }

    public void RenderAmbientBackdrop(
        SKCanvas canvas,
        int width,
        int height,
        bool isDarkTheme,
        (byte R, byte G, byte B)? coverSeedRgb,
        bool pureCanvas = false)
    {
        if (width <= 0 || height <= 0 || Volatile.Read(ref _disposed) != 0) return;

        var baseColor = isDarkTheme ? SKColors.Black : SKColors.White;
        canvas.Clear(baseColor);

        var rawSeed = coverSeedRgb ?? (isDarkTheme ? ((byte)0x8A, (byte)0x6D, (byte)0x3B) : ((byte)0x3B, (byte)0x6E, (byte)0x8C));
        if (_targetAmbientRgb is null)
        {
            _currentAmbientRgb = rawSeed;
            _fromAmbientRgb = rawSeed;
            _targetAmbientRgb = rawSeed;
            _ambientTransitionT = 1f;
        }
        else if (_targetAmbientRgb.Value != rawSeed)
        {
            _fromAmbientRgb = GetInterpolatedAmbientSeed(rawSeed);
            _targetAmbientRgb = rawSeed;
            _ambientTransitionT = 0f;
        }

        var seed = GetInterpolatedAmbientSeed(rawSeed);
        if (_cachedAmbientShader is null
            || _cachedAmbientWidth != width
            || _cachedAmbientHeight != height
            || _cachedAmbientDark != isDarkTheme
            || _cachedAmbientPure != pureCanvas
            || _cachedAmbientSeedRgb != seed)
        {
            _cachedAmbientShader?.Dispose();
            _cachedAmbientSecondaryShader?.Dispose();
            _cachedAmbientSecondaryShader = null;

            static SKColor BlendOverBase(SKColor bg, (byte R, byte G, byte B) fg, float weight) =>
                new(
                    (byte)Math.Clamp(Math.Round(bg.Red + (fg.R - bg.Red) * weight), 0, 255),
                    (byte)Math.Clamp(Math.Round(bg.Green + (fg.G - bg.Green) * weight), 0, 255),
                    (byte)Math.Clamp(Math.Round(bg.Blue + (fg.B - bg.Blue) * weight), 0, 255),
                    255);

            if (pureCanvas)
            {
                byte edgeAlpha = isDarkTheme ? (byte)0 : (byte)12;
                _cachedAmbientShader = SKShader.CreateRadialGradient(
                    new SKPoint(width * 0.5f, height * 0.5f),
                    Math.Max(width, height) * 0.72f,
                    [baseColor, new SKColor(0, 0, 0, edgeAlpha)],
                    [0.62f, 1f],
                    SKShaderTileMode.Clamp);
                _cachedAmbientVignetteShader?.Dispose();
                _cachedAmbientVignetteShader = null;
                _cachedVignetteWidth = -1;
            }
            else
            {
                float glowWeight = isDarkTheme ? 0.28f : 0.16f;
                float midWeight = isDarkTheme ? 0.11f : 0.065f;
                _cachedAmbientShader = SKShader.CreateRadialGradient(
                    new SKPoint(width * 0.28f, height * 0.44f),
                    Math.Max(width, height) * 0.68f,
                    [
                        BlendOverBase(baseColor, seed, glowWeight),
                        BlendOverBase(baseColor, seed, midWeight),
                        baseColor,
                    ],
                    [0f, 0.54f, 1f],
                    SKShaderTileMode.Clamp);

                var (hNorm, s, l) = ZuneColorMath.RgbToHsl(seed.R, seed.G, seed.B);
                var shifted = ZuneColorMath.HslToRgb((hNorm + 28.0 / 360.0) % 1.0, Math.Clamp(s * 0.85, 0.0, 1.0), l);
                byte secAlpha = isDarkTheme ? (byte)46 : (byte)28;
                byte secMidAlpha = isDarkTheme ? (byte)16 : (byte)10;
                _cachedAmbientSecondaryShader = SKShader.CreateRadialGradient(
                    new SKPoint(width * 0.78f, height * 0.68f),
                    Math.Max(width, height) * 0.62f,
                    [
                        new SKColor(shifted.R, shifted.G, shifted.B, secAlpha),
                        new SKColor(shifted.R, shifted.G, shifted.B, secMidAlpha),
                        SKColors.Transparent,
                    ],
                    [0f, 0.52f, 1f],
                    SKShaderTileMode.Clamp);

                if (_cachedAmbientVignetteShader is null
                    || _cachedVignetteWidth != width
                    || _cachedVignetteHeight != height
                    || _cachedVignetteDark != isDarkTheme)
                {
                    _cachedAmbientVignetteShader?.Dispose();
                    // Subtle editorial readability scrim across the center-right typography column
                    _cachedAmbientVignetteShader = SKShader.CreateLinearGradient(
                        new SKPoint(0, 0),
                        new SKPoint(width, height * 0.6f),
                        isDarkTheme
                            ? [new SKColor(0, 0, 0, 48), new SKColor(0, 0, 0, 88), new SKColor(0, 0, 0, 118)]
                            : [new SKColor(255, 255, 255, 36), new SKColor(255, 255, 255, 68), new SKColor(255, 255, 255, 92)],
                        [0f, 0.50f, 1f],
                        SKShaderTileMode.Clamp);
                    _cachedVignetteWidth = width;
                    _cachedVignetteHeight = height;
                    _cachedVignetteDark = isDarkTheme;
                }
            }

            _cachedAmbientWidth = width;
            _cachedAmbientHeight = height;
            _cachedAmbientDark = isDarkTheme;
            _cachedAmbientPure = pureCanvas;
            _cachedAmbientSeedRgb = seed;
        }

        _accentGlowPaint.Shader = _cachedAmbientShader;
        canvas.DrawRect(0, 0, width, height, _accentGlowPaint);
        if (_cachedAmbientSecondaryShader is not null)
        {
            _accentGlowPaint.Shader = _cachedAmbientSecondaryShader;
            canvas.DrawRect(0, 0, width, height, _accentGlowPaint);
        }
        if (_cachedAmbientVignetteShader is not null)
        {
            _accentGlowPaint.Shader = _cachedAmbientVignetteShader;
            canvas.DrawRect(0, 0, width, height, _accentGlowPaint);
        }
        _accentGlowPaint.Shader = _cachedAccentGlowShader;
    }

    private (byte R, byte G, byte B) GetInterpolatedAmbientSeed((byte R, byte G, byte B) fallback)
    {
        if (_ambientTransitionT >= 1f || _fromAmbientRgb is not { } from || _targetAmbientRgb is not { } to)
        {
            return _targetAmbientRgb ?? fallback;
        }
        float t = 1f - MathF.Pow(1f - Math.Clamp(_ambientTransitionT, 0f, 1f), 2f);
        byte r = (byte)Math.Clamp(Math.Round(from.R + (to.R - from.R) * t), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(from.G + (to.G - from.G) * t), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(from.B + (to.B - from.B) * t), 0, 255);
        _currentAmbientRgb = (r, g, b);
        return (r, g, b);
    }

    public void Render(SKCanvas canvas, int width, int height, bool isDarkTheme, (byte R, byte G, byte B) accentRgb)
    {
        if (width <= 0 || height <= 0 || Volatile.Read(ref _disposed) != 0) return;

        canvas.Clear(isDarkTheme ? SKColors.Black : SKColors.White);

        MosaicTileSnapshot? snapshot = null;
        int baseTile = 0;
        int patternWidth = 0;
        float driftX = 0f;
        float driftY = 0f;
        float elapsedSec = 0f;

        lock (_lock)
        {
            if (_currentSnapshot is { Tiles.Count: > 0 } cur && cur.TryAddRef())
            {
                snapshot = cur;
                _wallState.EnsureLayout(width, height, cur.Tiles.Count);
                baseTile = _wallState.BaseTileSize;
                patternWidth = _wallState.PatternWidthPx;
                driftX = _wallState.DriftXPx;
                driftY = _wallState.DriftYPx;
                elapsedSec = (float)_wallState.ElapsedSec;
                _drawBuffer.Clear();
                var cells = _wallState.Cells;
                for (int i = 0; i < cells.Count; i++)
                {
                    _drawBuffer.Add(new CellDrawItem(cells[i]));
                }
            }
        }

        if (snapshot is null || baseTile <= 0 || patternWidth <= 0)
        {
            snapshot?.Release();
            DrawMinimalGeometricGrid(canvas, width, height, isDarkTheme, accentRgb);
            return;
        }

        try
        {
            var tiles = snapshot.Tiles;
            int tileCount = tiles.Count;
            byte baseAlpha = isDarkTheme ? (byte)124 : (byte)94;
            _cellBorderPaint.Color = isDarkTheme ? new SKColor(255, 255, 255, 18) : new SKColor(0, 0, 0, 16);

            float yOrigin = driftY - baseTile * 0.25f;
            for (int pass = 0; pass < 2; pass++)
            {
                float passOffsetX = pass == 0 ? -driftX : (-driftX + patternWidth);
                if (passOffsetX >= width || passOffsetX + patternWidth <= 0f) continue;

                for (int i = 0; i < _drawBuffer.Count; i++)
                {
                    var cell = _drawBuffer[i];
                    float size = cell.Span * baseTile;
                    float left = passOffsetX + cell.Col * baseTile;
                    float right = left + size;
                    if (right <= 0f || left >= width) continue;

                    float top = yOrigin + cell.Row * baseTile;
                    float bottom = top + size;
                    if (bottom <= 0f || top >= height) continue;

                    var dst = new SKRect(left + 1f, top + 1f, right - 1f, bottom - 1f);
                    float breath = MathF.Sin(elapsedSec * 0.55f + cell.BreathPhase) * 10f;
                    byte cellAlpha = (byte)Math.Clamp(baseAlpha + cell.AlphaBias + breath, 56f, 168f);

                    if (!cell.IsTransitioning)
                    {
                        _tilePaint.Color = new SKColor(255, 255, 255, cellAlpha);
                        canvas.DrawImage(tiles[cell.CurrentCoverIndex % tileCount], dst, MotionSampling, _tilePaint);
                    }
                    else
                    {
                        float t = cell.EasedTransition;
                        byte outAlpha = (byte)Math.Clamp(cellAlpha * (1f - t), 0f, 255f);
                        byte inAlpha = (byte)Math.Clamp(cellAlpha * t, 0f, 255f);

                        if (outAlpha > 0)
                        {
                            _tilePaint.Color = new SKColor(255, 255, 255, outAlpha);
                            canvas.DrawImage(tiles[cell.CurrentCoverIndex % tileCount], dst, MotionSampling, _tilePaint);
                        }

                        if (inAlpha > 0)
                        {
                            float scale = 1.03f - 0.03f * t;
                            float cx = dst.MidX;
                            float cy = dst.MidY;
                            float halfW = (dst.Width * 0.5f) * scale;
                            float halfH = (dst.Height * 0.5f) * scale;
                            var zoomedDst = new SKRect(cx - halfW, cy - halfH, cx + halfW, cy + halfH);

                            canvas.Save();
                            canvas.ClipRect(dst);
                            _tilePaint.Color = new SKColor(255, 255, 255, inAlpha);
                            canvas.DrawImage(tiles[cell.NextCoverIndex % tileCount], zoomedDst, MotionSampling, _tilePaint);
                            canvas.Restore();
                        }
                    }

                    canvas.DrawRect(dst, _cellBorderPaint);
                }
            }

            DrawCachedScrim(canvas, width, height, isDarkTheme, accentRgb);
        }
        finally
        {
            snapshot.Release();
        }
    }

    private void DrawCachedScrim(SKCanvas canvas, int width, int height, bool isDarkTheme, (byte R, byte G, byte B) accentRgb)
    {
        if (_cachedLinearScrimShader is null
            || _cachedAccentGlowShader is null
            || _cachedScrimWidth != width
            || _cachedScrimHeight != height
            || _cachedScrimDark != isDarkTheme
            || _cachedAccentRgb != accentRgb)
        {
            _cachedLinearScrimShader?.Dispose();
            _cachedAccentGlowShader?.Dispose();

            // Gallery-grade editorial vignette: >= 7:1 contrast across both left hero art and right-column metadata
            SKColor[] stops = isDarkTheme
                ? [
                    new SKColor(0, 0, 0, 228),
                    new SKColor(0, 0, 0, 196),
                    new SKColor(0, 0, 0, 182),
                    new SKColor(0, 0, 0, 210),
                  ]
                : [
                    new SKColor(255, 255, 255, 234),
                    new SKColor(255, 255, 255, 204),
                    new SKColor(255, 255, 255, 190),
                    new SKColor(255, 255, 255, 218),
                  ];

            _cachedLinearScrimShader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(width, height * 0.5f),
                stops,
                [0f, 0.36f, 0.72f, 1f],
                SKShaderTileMode.Clamp);

            _cachedAccentGlowShader = SKShader.CreateRadialGradient(
                new SKPoint(width * 0.18f, height * 0.42f),
                Math.Max(width, height) * 0.48f,
                [
                    new SKColor(accentRgb.R, accentRgb.G, accentRgb.B, isDarkTheme ? (byte)28 : (byte)18),
                    new SKColor(accentRgb.R, accentRgb.G, accentRgb.B, 0),
                ],
                [0f, 1f],
                SKShaderTileMode.Clamp);

            _scrimPaint.Shader = _cachedLinearScrimShader;
            _accentGlowPaint.Shader = _cachedAccentGlowShader;
            _cachedScrimWidth = width;
            _cachedScrimHeight = height;
            _cachedScrimDark = isDarkTheme;
            _cachedAccentRgb = accentRgb;
        }

        canvas.DrawRect(0, 0, width, height, _scrimPaint);
        canvas.DrawRect(0, 0, width, height, _accentGlowPaint);
    }

    private static void DrawMinimalGeometricGrid(SKCanvas canvas, int width, int height, bool isDarkTheme, (byte R, byte G, byte B) accentRgb)
    {
        int step = 120;
        var lineColor = isDarkTheme ? new SKColor(255, 255, 255, 16) : new SKColor(0, 0, 0, 16);
        using var linePaint = new SKPaint
        {
            Color = lineColor,
            StrokeWidth = 1f,
            IsAntialias = false,
        };

        for (int x = 0; x < width; x += step)
        {
            canvas.DrawLine(x, 0, x, height, linePaint);
        }
        for (int y = 0; y < height; y += step)
        {
            canvas.DrawLine(0, y, width, y, linePaint);
        }

        using var accentBlock = new SKPaint
        {
            Color = new SKColor(accentRgb.R, accentRgb.G, accentRgb.B, isDarkTheme ? (byte)22 : (byte)16),
            Style = SKPaintStyle.Fill,
        };
        canvas.DrawRect(step * 2, step, step, step, accentBlock);
        canvas.DrawRect(width - step * 2, height - step * 2, step, step, accentBlock);
    }

    internal static SKBitmap? DecodeScaledBitmap(string path, int targetSize)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec is not null)
            {
                var info = codec.Info;
                if (info.Width > 0 && info.Height > 0)
                {
                    int minSide = Math.Min(info.Width, info.Height);
                    float scale = targetSize > 0 && minSide > targetSize
                        ? (float)targetSize / minSide
                        : 1f;
                    var scaledDim = codec.GetScaledDimensions(scale);
                    var targetInfo = new SKImageInfo(
                        Math.Max(1, scaledDim.Width),
                        Math.Max(1, scaledDim.Height),
                        SKColorType.Bgra8888,
                        SKAlphaType.Premul);
                    var bmp = new SKBitmap(targetInfo);
                    var result = codec.GetPixels(targetInfo, bmp.GetPixels());
                    if (result == SKCodecResult.Success || result == SKCodecResult.IncompleteInput)
                    {
                        return bmp;
                    }
                    bmp.Dispose();
                }
            }
        }
        catch
        {
            // Fall through to standard SKBitmap.Decode
        }
        return SKBitmap.Decode(path);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        MosaicTileSnapshot? oldSnapshot;
        lock (_lock)
        {
            oldSnapshot = _currentSnapshot;
            _currentSnapshot = null;
        }
        oldSnapshot?.Release();
        _cachedLinearScrimShader?.Dispose();
        _cachedLinearScrimShader = null;
        _cachedAccentGlowShader?.Dispose();
        _cachedAccentGlowShader = null;
        _cachedAmbientShader?.Dispose();
        _cachedAmbientShader = null;
        _cachedAmbientSecondaryShader?.Dispose();
        _cachedAmbientSecondaryShader = null;
        _cachedAmbientVignetteShader?.Dispose();
        _cachedAmbientVignetteShader = null;
        _tilePaint.Dispose();
        _cellBorderPaint.Dispose();
        _scrimPaint.Dispose();
        _accentGlowPaint.Dispose();
    }
}
