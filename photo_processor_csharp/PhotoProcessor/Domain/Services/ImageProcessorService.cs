namespace PhotoProcessor.Domain.Services
{
    using Emgu.CV;
    using Emgu.CV.CvEnum;
    using PhotoProcessor.Domain.Entities;
    using System.Drawing;
    using System.Drawing.Drawing2D;
    using System.Drawing.Imaging;
    using System.Runtime.InteropServices;

    public sealed class ImageProcessorService : IDisposable
    {
        // Tamaño máximo (lado mayor) con el que se ejecuta la detección de rostros.
        // Detectar sobre una copia reducida es mucho más rápido y estable en fotos grandes.
        private const int DetectionMaxDimension = 1024;

        // Relación entre el alto del recorte y el alto del rostro detectado
        // (rostro + 70 % arriba + 70 % abajo, igual que la versión original).
        private const double CropHeightToFaceRatio = 2.4;

        // Posición vertical del centro del rostro dentro del recorte (0 = arriba, 1 = abajo).
        // Ligeramente por encima del centro para dejar espacio a hombros.
        private const double FaceVerticalPosition = 0.45;

        private const int ExifOrientationId = 0x0112;

        private readonly CascadeClassifier _faceCascade;
        private readonly ImageProcessingOptions _options;
        private bool _disposed;

        public ImageProcessorService(ImageProcessingOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            if (!File.Exists(_options.HaarCascadePath))
                throw new InvalidOperationException(
                    $"No se encontró el archivo Haar Cascade en '{_options.HaarCascadePath}'.");

            try
            {
                _faceCascade = new CascadeClassifier(_options.HaarCascadePath);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Error al cargar Haar Cascade '{_options.HaarCascadePath}': {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Carga una imagen desde disco, corrige la orientación EXIF y la normaliza a 24 bpp
        /// sobre fondo blanco (resuelve imágenes indexadas, con transparencia o en escala de grises).
        /// No deja el archivo bloqueado.
        /// </summary>
        public static Bitmap LoadNormalized(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length == 0)
                throw new InvalidDataException("El archivo está vacío.");

            using var stream = new MemoryStream(data, writable: false);
            Image source;
            try
            {
                source = Image.FromStream(stream, useEmbeddedColorManagement: true, validateImageData: true);
            }
            catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or ExternalException)
            {
                // GDI+ no soporta algunos formatos (p. ej. WebP, a veces con extensión .jpg).
                // Se intenta con el decodificador de OpenCV, que además aplica la orientación EXIF.
                return DecodeWithOpenCv(data)
                       ?? throw new InvalidDataException("El archivo no es una imagen válida o está dañado.", ex);
            }

            using (source)
            {
                if (source.Width <= 0 || source.Height <= 0)
                    throw new InvalidDataException("La imagen no tiene dimensiones válidas.");

                var normalized = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);
                try
                {
                    using (var g = Graphics.FromImage(normalized))
                    {
                        g.Clear(Color.White);
                        // Se especifica el tamaño de destino explícitamente para que GDI+ no
                        // reescale la imagen según los DPI del archivo original.
                        g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height));
                    }

                    var rotateFlip = GetExifRotateFlip(source);
                    if (rotateFlip != RotateFlipType.RotateNoneFlipNone)
                        normalized.RotateFlip(rotateFlip);

                    return normalized;
                }
                catch
                {
                    normalized.Dispose();
                    throw;
                }
            }
        }

        /// <summary>
        /// Procesa una imagen para fotos de identificación: detecta el rostro principal,
        /// lo encuadra y genera una imagen con exactamente las dimensiones objetivo.
        /// </summary>
        public ProcessedImage ProcessImageForID(Bitmap originalImage, string fileName)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(originalImage);
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

            Rectangle? face = DetectLargestFace(originalImage);

            Rectangle crop = face.HasValue
                ? ComputeFaceCrop(face.Value, originalImage.Width, originalImage.Height)
                : ComputeCenterCrop(originalImage.Width, originalImage.Height);

            Bitmap result = CropAndResize(originalImage, crop, _options.TargetWidth, _options.TargetHeight);
            try
            {
                result.SetResolution(_options.Dpi, _options.Dpi);
                return new ProcessedImage(result, fileName, face.HasValue);
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private Rectangle? DetectLargestFace(Bitmap image)
        {
            using Mat source = image.ToMat();
            using var gray = new Mat();

            switch (source.NumberOfChannels)
            {
                case 1: source.CopyTo(gray); break;
                case 3: CvInvoke.CvtColor(source, gray, ColorConversion.Bgr2Gray); break;
                case 4: CvInvoke.CvtColor(source, gray, ColorConversion.Bgra2Gray); break;
                default:
                    throw new NotSupportedException($"Número de canales no soportado: {source.NumberOfChannels}.");
            }

            double scale = Math.Min(1.0, (double)DetectionMaxDimension / Math.Max(gray.Width, gray.Height));
            using var detectImg = new Mat();
            if (scale < 1.0)
                CvInvoke.Resize(gray, detectImg, Size.Empty, scale, scale, Inter.Area);
            else
                gray.CopyTo(detectImg);

            CvInvoke.EqualizeHist(detectImg, detectImg);

            // Tamaño mínimo de rostro relativo a la imagen (10 % del lado menor), con un piso de 24 px.
            int minFace = Math.Max(24, (int)(Math.Min(detectImg.Width, detectImg.Height) * 0.10));
            if (minFace > Math.Min(detectImg.Width, detectImg.Height))
                return null; // Imagen demasiado pequeña para contener un rostro detectable.

            Rectangle[] faces = _faceCascade.DetectMultiScale(
                detectImg, scaleFactor: 1.1, minNeighbors: 6, minSize: new Size(minFace, minFace));

            if (faces.Length == 0)
                return null;

            Rectangle best = faces.MaxBy(f => (long)f.Width * f.Height);

            // Vuelve a coordenadas de la imagen original.
            var mapped = new Rectangle(
                (int)Math.Round(best.X / scale),
                (int)Math.Round(best.Y / scale),
                (int)Math.Round(best.Width / scale),
                (int)Math.Round(best.Height / scale));

            mapped.Intersect(new Rectangle(0, 0, image.Width, image.Height));
            return mapped.Width > 0 && mapped.Height > 0 ? mapped : null;
        }

        /// <summary>
        /// Calcula un recorte con la relación de aspecto objetivo centrado en el rostro.
        /// Si no cabe en la imagen, se reduce manteniendo la proporción y se desplaza
        /// para quedar siempre dentro de los límites.
        /// </summary>
        private Rectangle ComputeFaceCrop(Rectangle face, int imageWidth, int imageHeight)
        {
            double aspect = (double)_options.TargetWidth / _options.TargetHeight;

            double cropH = face.Height * CropHeightToFaceRatio;
            double cropW = cropH * aspect;

            // Asegura que el recorte quepa en la imagen sin deformar la proporción.
            double fit = Math.Min(1.0, Math.Min(imageWidth / cropW, imageHeight / cropH));
            cropW *= fit;
            cropH *= fit;

            double faceCenterX = face.X + face.Width / 2.0;
            double faceCenterY = face.Y + face.Height / 2.0;

            double x = faceCenterX - cropW / 2.0;
            double y = faceCenterY - cropH * FaceVerticalPosition;

            return ClampRect(x, y, cropW, cropH, imageWidth, imageHeight);
        }

        /// <summary>
        /// Recorte centrado más grande posible con la relación de aspecto objetivo (sin rostro detectado).
        /// </summary>
        private Rectangle ComputeCenterCrop(int imageWidth, int imageHeight)
        {
            double aspect = (double)_options.TargetWidth / _options.TargetHeight;
            double cropW = imageWidth;
            double cropH = cropW / aspect;
            if (cropH > imageHeight)
            {
                cropH = imageHeight;
                cropW = cropH * aspect;
            }

            return ClampRect((imageWidth - cropW) / 2.0, (imageHeight - cropH) / 2.0,
                             cropW, cropH, imageWidth, imageHeight);
        }

        private static Rectangle ClampRect(double x, double y, double w, double h, int maxW, int maxH)
        {
            int width = Math.Clamp((int)Math.Round(w), 1, maxW);
            int height = Math.Clamp((int)Math.Round(h), 1, maxH);
            int left = Math.Clamp((int)Math.Round(x), 0, maxW - width);
            int top = Math.Clamp((int)Math.Round(y), 0, maxH - height);
            return new Rectangle(left, top, width, height);
        }

        private static Bitmap CropAndResize(Bitmap source, Rectangle crop, int width, int height)
        {
            var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            try
            {
                using var g = Graphics.FromImage(result);
                using var attributes = new ImageAttributes();
                // Evita bordes oscuros/semitransparentes que GDI+ genera al interpolar en los extremos.
                attributes.SetWrapMode(WrapMode.TileFlipXY);

                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(source, new Rectangle(0, 0, width, height),
                            crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel, attributes);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private static Bitmap? DecodeWithOpenCv(byte[] data)
        {
            try
            {
                using var mat = new Mat();
                CvInvoke.Imdecode(data, ImreadModes.ColorBgr, mat);
                if (mat.IsEmpty || mat.Width <= 0 || mat.Height <= 0)
                    return null;

                using Bitmap decoded = mat.ToBitmap();
                // Copia a 24 bpp para garantizar el mismo formato que la ruta GDI+.
                var normalized = new Bitmap(decoded.Width, decoded.Height, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(normalized))
                {
                    g.Clear(Color.White);
                    g.DrawImage(decoded, new Rectangle(0, 0, decoded.Width, decoded.Height));
                }
                return normalized;
            }
            catch (Exception ex) when (ex is Emgu.CV.Util.CvException or ArgumentException or ExternalException)
            {
                return null;
            }
        }

        private static RotateFlipType GetExifRotateFlip(Image image)
        {
            if (Array.IndexOf(image.PropertyIdList, ExifOrientationId) < 0)
                return RotateFlipType.RotateNoneFlipNone;

            try
            {
                PropertyItem? item = image.GetPropertyItem(ExifOrientationId);
                if (item?.Value is not { Length: >= 2 } value)
                    return RotateFlipType.RotateNoneFlipNone;

                // GDI+ siempre expone los valores EXIF en little-endian.
                int orientation = BitConverter.ToUInt16(value, 0);
                return orientation switch
                {
                    2 => RotateFlipType.RotateNoneFlipX,
                    3 => RotateFlipType.Rotate180FlipNone,
                    4 => RotateFlipType.Rotate180FlipX,
                    5 => RotateFlipType.Rotate90FlipX,
                    6 => RotateFlipType.Rotate90FlipNone,
                    7 => RotateFlipType.Rotate270FlipX,
                    8 => RotateFlipType.Rotate270FlipNone,
                    _ => RotateFlipType.RotateNoneFlipNone,
                };
            }
            catch (ArgumentException)
            {
                return RotateFlipType.RotateNoneFlipNone;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _faceCascade.Dispose();
            _disposed = true;
        }
    }
}
