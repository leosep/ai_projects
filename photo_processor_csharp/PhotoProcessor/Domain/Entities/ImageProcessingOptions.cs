namespace PhotoProcessor.Domain.Entities
{
    public sealed class ImageProcessingOptions
    {
        public const int MaxDimension = 10000;
        public const int MaxDpi = 2400;

        public int TargetWidth { get; }
        public int TargetHeight { get; }
        public int Dpi { get; }
        public int JpegQuality { get; }
        public string HaarCascadePath { get; }

        public ImageProcessingOptions(int targetWidth, int targetHeight, int dpi, string haarCascadePath, int jpegQuality = 95)
        {
            if (targetWidth <= 0 || targetHeight <= 0)
                throw new ArgumentException("El ancho y alto objetivo deben ser mayores que cero.");
            if (targetWidth > MaxDimension || targetHeight > MaxDimension)
                throw new ArgumentException($"El ancho y alto objetivo no pueden superar {MaxDimension} px.");
            if (dpi <= 0 || dpi > MaxDpi)
                throw new ArgumentException($"Los DPI deben estar entre 1 y {MaxDpi}.");
            if (jpegQuality < 1 || jpegQuality > 100)
                throw new ArgumentException("La calidad JPEG debe estar entre 1 y 100.");
            if (string.IsNullOrWhiteSpace(haarCascadePath))
                throw new ArgumentException("La ruta del Haar Cascade no puede estar vacía.");

            TargetWidth = targetWidth;
            TargetHeight = targetHeight;
            Dpi = dpi;
            JpegQuality = jpegQuality;
            HaarCascadePath = haarCascadePath;
        }
    }
}
