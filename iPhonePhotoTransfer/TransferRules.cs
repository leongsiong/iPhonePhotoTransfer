using System.Globalization;

namespace iPhonePhotoTransfer;

public static class TransferRules
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".heic", ".png", ".dng", ".gif", ".webp", ".mov", ".mp4" };

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    public static bool IsSupportedMedia(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && SupportedExtensions.Contains(Path.GetExtension(fileName));

    public static bool IsHeic(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && Path.GetExtension(fileName).Equals(".heic", StringComparison.OrdinalIgnoreCase);

    public static DateTime? GetCaptureDate(DateTime? authored, DateTime? created, DateTime? modified) =>
        new[] { authored, created, modified }.FirstOrDefault(IsValidPhotoDate);

    public static string GetDateFolder(DateTime? captureDate) =>
        IsValidPhotoDate(captureDate)
            ? Path.Combine(captureDate!.Value.ToString("yyyy", CultureInfo.InvariantCulture), captureDate.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            : "UnknownDate";

    public static string SanitizeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return "unnamed";
        return string.Create(name.Length, name, (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
                span[i] = Array.IndexOf(InvalidChars, src[i]) >= 0 ? '_' : src[i];
        });
    }

    public static (string Path, bool ShouldSkip) ResolveDestination(string targetDir, string fileName, long expectedSize, bool convertHeicToJpg = false)
    {
        var safeName = SanitizeFileName(fileName);
        if (convertHeicToJpg && IsHeic(safeName))
        {
            var jpgName = Path.ChangeExtension(safeName, ".jpg");
            var jpgPath = Path.Combine(targetDir, jpgName);
            return (jpgPath, File.Exists(jpgPath) && ValidateDownloadedFile(jpgPath, jpgName, 0) is null);
        }

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            var altPng = Path.Combine(targetDir, stem + ".png");
            if (expectedSize > 0 && File.Exists(altPng) && new FileInfo(altPng).Length == expectedSize)
                return (altPng, true);

            var altHeicJpg = Path.Combine(targetDir, stem + ".heic.jpg");
            if (convertHeicToJpg && File.Exists(altHeicJpg) && ValidateDownloadedFile(altHeicJpg, stem + ".heic.jpg", 0) is null)
                return (altHeicJpg, true);
        }

        for (var i = 0; ; i++)
        {
            var candidate = Path.Combine(targetDir, i == 0 ? safeName : $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return (candidate, false);

            var len = new FileInfo(candidate).Length;
            // Pass expectedSize=0 so an existing valid file is never judged against a different incoming file's size.
            if (len == 0 || ValidateDownloadedFile(candidate, safeName, 0) is not null) return (candidate, false);
            if (expectedSize > 0 && len == expectedSize) return (candidate, true);
        }
    }

    public static string? ValidateDownloadedFile(string filePath, string fileName, long expectedSize)
    {
        if (!File.Exists(filePath)) return "File was not created.";
        var actualSize = new FileInfo(filePath).Length;
        if (actualSize == 0) return "iPhone returned 0 bytes (keep iPhone unlocked, or check if photo is still in iCloud).";

        if (Path.GetExtension(fileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".heic" or ".gif" or ".webp")
        {
            var format = DetectImageFormat(filePath, out var hex);
            if (format is null) return $"Invalid image header [{hex}] ({actualSize} bytes).";
            if (format == "jpg" && expectedSize > 0 && actualSize < expectedSize && !HasJpegEoi(filePath, actualSize))
                return $"Truncated JPEG: got {actualSize:N0} of {expectedSize:N0} bytes.";
        }
        return null;
    }

    public static string? DetectImageFormat(string filePath) => DetectImageFormat(filePath, out _);
    public static bool IsJpegFile(string filePath) => DetectImageFormat(filePath) == "jpg";

    private static string? DetectImageFormat(string filePath, out string hex)
    {
        hex = "";
        if (!File.Exists(filePath)) return null;
        Span<byte> h = stackalloc byte[12];
        int n;
        using (var fs = File.OpenRead(filePath)) n = fs.Read(h);
        hex = Convert.ToHexString(h[..Math.Min(n, 8)]);

        if (n >= 3 && h[..3].SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF })) return "jpg";
        if (n >= 4 && h[..4].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 })) return "png";
        if (n >= 8 && h[4..8].SequenceEqual("ftyp"u8)) return "heic";
        if (n >= 4 && h[..4].SequenceEqual("GIF8"u8)) return "gif";
        if (n >= 12 && h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WEBP"u8)) return "webp";
        return null;
    }

    private static bool HasJpegEoi(string filePath, long length)
    {
        Span<byte> tail = stackalloc byte[(int)Math.Min(64, length)];
        using var fs = File.OpenRead(filePath);
        fs.Seek(length - tail.Length, SeekOrigin.Begin);
        return tail[..fs.Read(tail)].LastIndexOf(new byte[] { 0xFF, 0xD9 }) >= 0;
    }

    private static bool IsValidPhotoDate(DateTime? dt) => dt is { Year: >= 1980 and <= 2100 };
}
