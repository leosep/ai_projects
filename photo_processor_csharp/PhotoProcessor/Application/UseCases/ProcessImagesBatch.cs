namespace PhotoProcessor.Application.UseCases
{
    using PhotoProcessor.Domain.Entities;
    using PhotoProcessor.Domain.Services;
    using System.Drawing.Imaging;

    public sealed record BatchResult(int Total, int Succeeded, int Failed, int WithoutFace, bool Cancelled);

    public sealed class ProcessImagesBatch
    {
        private readonly ImageProcessorService _imageProcessorService;
        private readonly ImageProcessingOptions _options;

        public ProcessImagesBatch(ImageProcessorService imageProcessorService, ImageProcessingOptions options)
        {
            _imageProcessorService = imageProcessorService ?? throw new ArgumentNullException(nameof(imageProcessorService));
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        /// <summary>
        /// Procesa todas las imágenes del directorio de entrada y guarda el resultado como JPEG
        /// en el directorio de salida. Un archivo con error no detiene el lote.
        /// </summary>
        public Task<BatchResult> Execute(string inputPath, string outputPath, IReadOnlyCollection<string> allowedExtensions,
                                         CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
            ArgumentNullException.ThrowIfNull(allowedExtensions);

            string inputFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputPath));
            string outputFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputPath));

            if (!Directory.Exists(inputFull))
                throw new DirectoryNotFoundException($"El directorio de entrada no existe: {inputFull}");

            // Evita sobrescribir las fotos originales.
            if (string.Equals(inputFull, outputFull, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("El directorio de salida debe ser distinto del de entrada para no sobrescribir los originales.");

            Directory.CreateDirectory(outputFull);

            var extensions = new HashSet<string>(allowedExtensions, StringComparer.OrdinalIgnoreCase);
            var files = Directory.EnumerateFiles(inputFull)
                                 .Where(f => extensions.Contains(Path.GetExtension(f)))
                                 .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                                 .ToList();

            Console.WriteLine($"Encontrados {files.Count} archivos para procesar.");

            ImageCodecInfo jpegCodec = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid)
                ?? throw new InvalidOperationException("No se encontró el codificador JPEG del sistema.");

            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int succeeded = 0, failed = 0, withoutFace = 0;
            bool cancelled = false;

            for (int i = 0; i < files.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                string file = files[i];
                string name = Path.GetFileName(file);
                Console.WriteLine($"[{i + 1}/{files.Count}] Procesando: {name}");

                try
                {
                    string outputName = GetUniqueOutputName(name, usedNames);
                    string outputFilePath = Path.Combine(outputFull, outputName);

                    using var original = ImageProcessorService.LoadNormalized(file);
                    using var processed = _imageProcessorService.ProcessImageForID(original, outputName);

                    SaveJpegAtomically(processed.Image, outputFilePath, jpegCodec, _options.JpegQuality);

                    if (!processed.FaceDetected)
                    {
                        withoutFace++;
                        Console.WriteLine("  Aviso: no se detectó rostro; se usó un recorte centrado.");
                    }
                    Console.WriteLine($"  Guardado: {outputFilePath}");
                    succeeded++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    Console.Error.WriteLine($"  Error al procesar '{name}': {ex.Message}");
                }
            }

            if (cancelled)
                Console.WriteLine("Proceso cancelado por el usuario.");

            Console.WriteLine($"Proceso completado. Correctos: {succeeded}, con error: {failed}, sin rostro: {withoutFace}, total: {files.Count}.");
            return Task.FromResult(new BatchResult(files.Count, succeeded, failed, withoutFace, cancelled));
        }

        /// <summary>
        /// Devuelve un nombre .jpg único dentro del lote (p. ej. "foto.jpg" y "foto.png" no se pisan).
        /// </summary>
        private static string GetUniqueOutputName(string inputName, HashSet<string> usedNames)
        {
            string baseName = Path.GetFileNameWithoutExtension(inputName);
            string candidate = baseName + ".jpg";
            for (int n = 2; !usedNames.Add(candidate); n++)
                candidate = $"{baseName}_{n}.jpg";
            return candidate;
        }

        /// <summary>
        /// Guarda primero en un archivo temporal y luego lo mueve, para no dejar archivos
        /// a medio escribir si el proceso falla o se interrumpe.
        /// </summary>
        private static void SaveJpegAtomically(System.Drawing.Bitmap image, string path, ImageCodecInfo codec, int quality)
        {
            string tempPath = path + ".tmp";
            try
            {
                using (var parameters = new EncoderParameters(1))
                {
                    parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
                    image.Save(tempPath, codec, parameters);
                }
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
