namespace PhotoProcessor.Domain.Entities
{
    public sealed class ProcessedImage : IDisposable
    {
        public System.Drawing.Bitmap Image { get; }
        public string FileName { get; }
        public bool FaceDetected { get; }

        public ProcessedImage(System.Drawing.Bitmap image, string fileName, bool faceDetected)
        {
            Image = image ?? throw new ArgumentNullException(nameof(image));
            FileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
            FaceDetected = faceDetected;
        }

        public void Dispose() => Image.Dispose();
    }
}
