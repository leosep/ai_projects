namespace PhotoProcessor.ConsoleApp
{
    using PhotoProcessor.Application.UseCases;
    using PhotoProcessor.Domain.Entities;
    using PhotoProcessor.Domain.Services;
    using PhotoProcessor.Infrastructure.Utilities;

    internal static class Program
    {
        // Códigos de salida.
        private const int ExitOk = 0;
        private const int ExitFatal = 1;
        private const int ExitPartialFailure = 2;
        private const int ExitUsage = 64;
        private const int ExitCancelled = 130;

        private static readonly string[] AllowedExtensions = { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp" };

        // Como usar: PhotoProcessor.exe "C:\FotosTests\Originales" "C:\FotosTests\Convertidas" 400 400 300
        // arg[0]: Ruta del directorio de entrada
        // arg[1]: Ruta del directorio de salida (debe ser distinto del de entrada)
        // arg[2] (opcional): Ancho de la foto en px (por defecto 400)
        // arg[3] (opcional): Alto de la foto en px (por defecto 400)
        // arg[4] (opcional): DPI (por defecto 300)
        private static async Task<int> Main(string[] args)
        {
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("Error: esta aplicación solo funciona en Windows (usa System.Drawing/GDI+).");
                return ExitFatal;
            }

            if (args.Length < 2 || args.Length > 5)
            {
                PrintUsage();
                return ExitUsage;
            }

            if (!TryParseOptional(args, 2, "ancho", 400, ImageProcessingOptions.MaxDimension, out int targetWidth) ||
                !TryParseOptional(args, 3, "alto", 400, ImageProcessingOptions.MaxDimension, out int targetHeight) ||
                !TryParseOptional(args, 4, "dpi", 300, ImageProcessingOptions.MaxDpi, out int dpi))
            {
                PrintUsage();
                return ExitUsage;
            }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                // Termina el archivo en curso y se detiene limpiamente.
                e.Cancel = true;
                cts.Cancel();
                Console.Error.WriteLine("Cancelando... se terminará el archivo en curso.");
            };

            try
            {
                var options = new ImageProcessingOptions(targetWidth, targetHeight, dpi, AppSettings.GetHaarCascadePath());
                using var imageProcessorService = new ImageProcessorService(options);
                var processImagesBatch = new ProcessImagesBatch(imageProcessorService, options);

                BatchResult result = await processImagesBatch.Execute(args[0], args[1], AllowedExtensions, cts.Token);

                if (result.Cancelled) return ExitCancelled;
                return result.Failed > 0 ? ExitPartialFailure : ExitOk;
            }
            catch (DirectoryNotFoundException ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                Console.Error.WriteLine($"Error de permisos: {ex.Message}");
            }
            catch (InvalidOperationException ex)
            {
                Console.Error.WriteLine($"Error de configuración: {ex.Message}");
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"Error de argumento: {ex.Message}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Ha ocurrido un error inesperado: {ex}");
            }

            return ExitFatal;
        }

        private static bool TryParseOptional(string[] args, int index, string name, int defaultValue, int max, out int value)
        {
            value = defaultValue;
            if (args.Length <= index)
                return true;

            if (int.TryParse(args[index], System.Globalization.NumberStyles.Integer,
                             System.Globalization.CultureInfo.InvariantCulture, out value) &&
                value > 0 && value <= max)
                return true;

            Console.Error.WriteLine($"Error: el valor de {name} '{args[index]}' no es válido (debe ser un entero entre 1 y {max}).");
            return false;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Uso: PhotoProcessor <ruta_entrada> <ruta_salida> [ancho] [alto] [dpi]");
            Console.WriteLine("Ejemplo: PhotoProcessor \"C:\\fotos_originales\" \"C:\\fotos_procesadas\" 400 400 300");
            Console.WriteLine($"Formatos admitidos: {string.Join(", ", AllowedExtensions)}. La salida siempre es JPEG.");
        }
    }
}
