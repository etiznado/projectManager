using ImageMagick;

namespace RaceIT.ProjectManager.Services;

internal static class ActivityPhotoProcessor
{
    public const int MaxUploadBytes = 12 * 1024 * 1024;
    public const int MaxSide = 1200;
    private const int MaxSourcePixels = 36_000_000;
    private const int ThumbnailSide = 240;

    internal sealed record ProcessedPhoto(int Width, int Height, byte[] Image, byte[] Thumbnail);

    public static ProcessedPhoto Process(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxUploadBytes)
            throw new ArgumentException("Selecciona una imagen de hasta 12 MB.");

        var format = DetectFormat(bytes);
        try
        {
            var settings = new MagickReadSettings { Format = format, FrameIndex = 0, FrameCount = 1 };
            using var image = new MagickImage();
            image.Ping(bytes, settings);
            if (image.Width == 0 || image.Height == 0 || (long)image.Width * image.Height > MaxSourcePixels)
                throw new ArgumentException("La imagen supera el máximo de 36 megapíxeles.");

            image.Read(bytes, settings);
            image.AutoOrient();
            image.Strip();
            image.ColorSpace = ColorSpace.sRGB;
            Resize(image, MaxSide);
            image.Quality = 85;
            var normalized = image.ToByteArray(MagickFormat.WebP);
            var width = (int)image.Width;
            var height = (int)image.Height;
            Resize(image, ThumbnailSide);
            return new(width, height, normalized, image.ToByteArray(MagickFormat.WebP));
        }
        catch (MagickException exception)
        {
            throw new ArgumentException("No se pudo leer la imagen.", exception);
        }
    }

    private static void Resize(MagickImage image, uint side)
    {
        if (image.Width > side || image.Height > side)
            image.Resize(side, side);
    }

    private static MagickFormat DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return MagickFormat.Jpeg;
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return MagickFormat.Png;
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return MagickFormat.Gif;
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return MagickFormat.WebP;

        throw new ArgumentException("Selecciona una imagen JPEG, PNG, GIF o WebP.");
    }
}