using SkiaSharp;

namespace Paperwright.Core;

public sealed record PreparedImage(byte[] Png, int Width, int Height);

/// <summary>Turns a photo or scan of a signature into a clean, transparent picture.</summary>
public sealed class ImagePreparer
{
    private const int WorkingSize = 2000, StoredSize = 1400;

    private readonly int _width, _height;
    private readonly SKColor[] _pixels;
    private readonly float[] _paper;

    /// <summary>True when the picture looks like dark ink on light paper, so clearing the paper is a sensible default.</summary>
    public bool LooksLikeInkOnPaper { get; }

    public ImagePreparer(byte[] file) : this(Load(file)) { }

    private ImagePreparer(SKBitmap source)
    {
        using var bitmap = source;
        _width = bitmap.Width;
        _height = bitmap.Height;
        _pixels = bitmap.Pixels;
        _paper = EstimatePaper();
        LooksLikeInkOnPaper = DetectInkOnPaper();
    }

    /// <summary>The same picture, turned a quarter clockwise.</summary>
    public ImagePreparer Turned()
    {
        var result = new SKBitmap(new SKImageInfo(_height, _width, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        var pixels = new SKColor[_pixels.Length];
        for (var y = 0; y < _height; y++)
        for (var x = 0; x < _width; x++) pixels[x * _height + _height - 1 - y] = _pixels[y * _width + x];
        result.Pixels = pixels;
        return new ImagePreparer(result);
    }

    /// <param name="clearPaper">Make the paper transparent and keep the ink.</param>
    /// <param name="strength">0 keeps faint strokes, 1 removes more of the paper's texture and shadows.</param>
    public PreparedImage Prepare(bool clearPaper, double strength = 0.4)
    {
        var pixels = clearPaper ? ClearPaper(strength) : _pixels;
        var bounds = FindContent(pixels);
        if (bounds.IsEmpty)
            throw new PdfException(clearPaper ? "Nothing is left of the image. Lower the strength, or keep the background." : "This image is empty.");

        using var full = new SKBitmap(new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Unpremul)) { Pixels = pixels };
        using var cropped = new SKBitmap();
        full.ExtractSubset(cropped, bounds);
        var scale = Math.Min(1, (double)StoredSize / Math.Max(bounds.Width, bounds.Height));
        using var result = scale < 1 ? Resize(cropped, scale) : cropped.Copy();
        using var data = result.Encode(SKEncodedImageFormat.Png, 100);
        return new PreparedImage(data.ToArray(), result.Width, result.Height);
    }

    private SKColor[] ClearPaper(double strength)
    {
        // Ink is what is clearly darker (or more colourful) than the paper around it. Edges fade between the two limits.
        var none = 0.94f - 0.30f * (float)Math.Clamp(strength, 0, 1);
        var solid = none - 0.30f;
        var result = new SKColor[_pixels.Length];
        Parallel.For(0, _height, y =>
        {
            for (var i = y * _width; i < (y + 1) * _width; i++)
            {
                var pixel = _pixels[i];
                var ratio = Darkest(pixel) / _paper[i];
                var t = Math.Clamp((none - ratio) / (none - solid), 0, 1);
                var alpha = t * t * (3 - 2 * t);
                if (alpha <= 0.02f) continue;
                // Take the paper's share out of the colour so soft edges have no pale halo.
                result[i] = new SKColor(Unmix(pixel.Red, _paper[i], alpha), Unmix(pixel.Green, _paper[i], alpha),
                    Unmix(pixel.Blue, _paper[i], alpha), (byte)(alpha * pixel.Alpha));
            }
        });
        return result;

        static byte Unmix(byte channel, float paper, float alpha) =>
            (byte)Math.Clamp((channel - paper * (1 - alpha)) / alpha, 0, 255);
    }

    // The darkest channel, so that blue or red ink counts as strongly as black.
    private static float Darkest(SKColor c) => Math.Min(c.Red, Math.Min(c.Green, c.Blue));

    /// <summary>Estimates how bright the paper is at each pixel, which copes with shadows across a phone photo.</summary>
    private float[] EstimatePaper()
    {
        var cell = Math.Max(4, Math.Max(_width, _height) / 48);
        int columns = (_width + cell - 1) / cell, rows = (_height + cell - 1) / cell;
        var grid = new float[columns * rows];
        var values = new List<float>(cell * cell);
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < columns; column++)
        {
            values.Clear();
            for (var y = row * cell; y < Math.Min((row + 1) * cell, _height); y++)
            for (var x = column * cell; x < Math.Min((column + 1) * cell, _width); x++)
                values.Add(Darkest(_pixels[y * _width + x]));
            values.Sort();
            grid[row * columns + column] = values[(int)((values.Count - 1) * 0.85)];
        }

        // A cell inside a thick stroke has no paper in it: borrow the brightness around it, then smooth.
        grid = Filter(grid, columns, rows, 2, (a, b) => Math.Max(a, b), n => 1);
        grid = Filter(grid, columns, rows, 2, (a, b) => a + b, n => n);

        var paper = new float[_pixels.Length];
        Parallel.For(0, _height, y =>
        {
            var gy = Math.Clamp((y + 0.5f) / cell - 0.5f, 0, rows - 1);
            int y0 = (int)gy, y1 = Math.Min(y0 + 1, rows - 1);
            for (var x = 0; x < _width; x++)
            {
                var gx = Math.Clamp((x + 0.5f) / cell - 0.5f, 0, columns - 1);
                int x0 = (int)gx, x1 = Math.Min(x0 + 1, columns - 1);
                var upper = float.Lerp(grid[y0 * columns + x0], grid[y0 * columns + x1], gx - x0);
                var lower = float.Lerp(grid[y1 * columns + x0], grid[y1 * columns + x1], gx - x0);
                paper[y * _width + x] = Math.Max(1, float.Lerp(upper, lower, gy - y0));
            }
        });
        return paper;
    }

    private static float[] Filter(float[] grid, int columns, int rows, int radius, Func<float, float, float> combine, Func<int, float> divisor)
    {
        var result = new float[grid.Length];
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < columns; column++)
        {
            float total = 0;
            var count = 0;
            for (var y = Math.Max(0, row - radius); y <= Math.Min(rows - 1, row + radius); y++)
            for (var x = Math.Max(0, column - radius); x <= Math.Min(columns - 1, column + radius); x++)
            {
                total = combine(total, grid[y * columns + x]);
                count++;
            }
            result[row * columns + column] = total / divisor(count);
        }
        return result;
    }

    private bool DetectInkOnPaper()
    {
        if (_pixels.Any(p => p.Alpha < 250)) return false; // Already cut out.
        var step = Math.Max(1, _pixels.Length / 40000);
        int samples = 0, paperLike = 0, ink = 0;
        for (var i = 0; i < _pixels.Length; i += step)
        {
            samples++;
            var ratio = Darkest(_pixels[i]) / _paper[i];
            if (_paper[i] > 90 && ratio > 0.85f) paperLike++;
            if (ratio < 0.65f) ink++;
        }
        return paperLike > samples * 0.7 && ink > 0;
    }

    private SKRectI FindContent(SKColor[] pixels)
    {
        const byte visible = 40;
        var columnCounts = new int[_width];
        var rowCounts = new int[_height];
        for (var y = 0; y < _height; y++)
        for (var x = 0; x < _width; x++)
        {
            if (pixels[y * _width + x].Alpha < visible) continue;
            columnCounts[x]++;
            rowCounts[y]++;
        }
        int left = Array.FindIndex(columnCounts, n => n > 0), right = Array.FindLastIndex(columnCounts, n => n > 0);
        int top = Array.FindIndex(rowCounts, n => n > 0), bottom = Array.FindLastIndex(rowCounts, n => n > 0);
        if (left < 0) return SKRectI.Empty;
        const int margin = 2;
        return new SKRectI(Math.Max(0, left - margin), Math.Max(0, top - margin),
            Math.Min(_width, right + 1 + margin), Math.Min(_height, bottom + 1 + margin));
    }

    private static SKBitmap Load(byte[] file)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(file));
        using var decoded = codec is null ? WindowsImages.Decode(file) : Decode(codec);
        var info = decoded.Info;

        // Phone photos are often stored sideways with a note saying which way is up.
        var origin = codec?.EncodedOrigin ?? SKEncodedOrigin.TopLeft;
        var turned = origin >= SKEncodedOrigin.LeftTop;
        var scale = Math.Min(1f, (float)WorkingSize / Math.Max(info.Width, info.Height));
        int w = Math.Max(1, (int)Math.Round(info.Width * scale)), h = Math.Max(1, (int)Math.Round(info.Height * scale));
        var upright = new SKBitmap(new SKImageInfo(turned ? h : w, turned ? w : h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(upright);
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        });
        using var image = SKImage.FromBitmap(decoded);
        canvas.DrawImage(image, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return upright;
    }

    private static SKBitmap Decode(SKCodec codec)
    {
        var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput) return bitmap;
        bitmap.Dispose();
        throw new PdfException("This image is damaged.");
    }

    private static SKBitmap Resize(SKBitmap source, double scale)
    {
        var info = new SKImageInfo(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul);
        var result = new SKBitmap(info);
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.Transparent);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, new SKRect(0, 0, info.Width, info.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return result;
    }
}
