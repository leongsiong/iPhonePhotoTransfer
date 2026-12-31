using ImageMagick;
using iPhonePhotoTransfer;
using Xunit;

namespace iPhonePhotoTransfer.Tests;

public sealed class TransferRulesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "iPhonePhotoTransferTests_" + Guid.NewGuid().ToString("N"));
    public TransferRulesTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Theory]
    [InlineData("IMG_0001.JPG", true), InlineData("IMG_0002.heic", true), InlineData("IMG_0003.MOV", true), InlineData("clip.mp4", true), InlineData("raw.DNG", true)]
    [InlineData("IMG_0001.AAE", false), InlineData("Thumbs.db", false), InlineData("", false)]
    public void IsSupportedMedia_FiltersExpectedExtensions(string fileName, bool expected) =>
        Assert.Equal(expected, TransferRules.IsSupportedMedia(fileName));

    [Fact]
    public void GetCaptureDate_PrefersAuthoredThenCreatedThenModified()
    {
        DateTime a = new(2026, 5, 10), c = new(2026, 6, 10), m = new(2026, 7, 10);
        Assert.Equal(a, TransferRules.GetCaptureDate(a, c, m));
        Assert.Equal(c, TransferRules.GetCaptureDate(null, c, m));
        Assert.Equal(m, TransferRules.GetCaptureDate(DateTime.MinValue, null, m));
        Assert.Null(TransferRules.GetCaptureDate(DateTime.MinValue, new DateTime(1601, 1, 1), null));
    }

    [Fact]
    public void GetDateFolder_FormatsYearAndYearMonth_OrUnknownDate()
    {
        Assert.Equal(Path.Combine("2026", "2026-04"), TransferRules.GetDateFolder(new DateTime(2026, 4, 2)));
        Assert.Equal("UnknownDate", TransferRules.GetDateFolder(null));
    }

    [Fact]
    public void SanitizeFileName_StripsPathTraversalAndInvalidChars()
    {
        Assert.Equal("photo_1.jpg", TransferRules.SanitizeFileName(@"..\..\photo:1.jpg"));
        Assert.Equal("unnamed", TransferRules.SanitizeFileName(".."));
    }

    [Fact]
    public void ResolveDestination_SkipsSameNameAndSize_AndRenamesDifferentSize()
    {
        var first = Write("IMG_1001.JPG", MakeJpeg(100));
        Assert.Equal((first, true), TransferRules.ResolveDestination(_dir, "IMG_1001.JPG", 100));

        var renamed = Path.Combine(_dir, "IMG_1001 (1).JPG");
        Assert.Equal((renamed, false), TransferRules.ResolveDestination(_dir, "IMG_1001.JPG", 250));

        File.WriteAllBytes(renamed, MakeJpeg(250));
        Assert.Equal((renamed, true), TransferRules.ResolveDestination(_dir, "IMG_1001.JPG", 250));
    }

    [Fact]
    public void ResolveDestination_ReplacesZeroByteOrCorruptFileInsteadOfSkippingOrRenaming()
    {
        var path = Write("IMG_2002.JPG", []);
        Assert.Equal((path, false), TransferRules.ResolveDestination(_dir, "IMG_2002.JPG", 500));

        File.WriteAllBytes(path, new byte[500]);
        Assert.Equal((path, false), TransferRules.ResolveDestination(_dir, "IMG_2002.JPG", 500));
    }

    [Fact]
    public void ResolveDestination_DoesNotOverwriteValidSmallerJpegWithTrailingMetadata()
    {
        var existing = new byte[200];
        existing[0] = 0xFF; existing[1] = 0xD8; existing[2] = 0xFF; existing[50] = 0xFF; existing[51] = 0xD9;
        Write("IMG_3003.JPG", existing);
        Assert.Equal((Path.Combine(_dir, "IMG_3003 (1).JPG"), false), TransferRules.ResolveDestination(_dir, "IMG_3003.JPG", 500));
    }

    [Fact]
    public void ValidateDownloadedFile_DetectsTruncatedAndWrongHeaderJpegs()
    {
        Assert.Null(TransferRules.ValidateDownloadedFile(Write("valid.jpg", MakeJpeg(128)), "valid.jpg", 128));

        var trunc = new byte[64]; trunc[0] = 0xFF; trunc[1] = 0xD8; trunc[2] = 0xFF;
        Assert.Contains("Truncated JPEG", TransferRules.ValidateDownloadedFile(Write("truncated.jpg", trunc), "truncated.jpg", 128));

        var heicAsJpg = Write("fake.jpg", [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c']);
        Assert.Null(TransferRules.ValidateDownloadedFile(heicAsJpg, "fake.jpg", 12));
        Assert.Equal("heic", TransferRules.DetectImageFormat(heicAsJpg));

        var pngAsJpg = Write("screenshot.jpg", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Assert.Null(TransferRules.ValidateDownloadedFile(pngAsJpg, "screenshot.jpg", 8));
        Assert.Equal("png", TransferRules.DetectImageFormat(pngAsJpg));

        Assert.Contains("Invalid image header", TransferRules.ValidateDownloadedFile(Write("bad.jpg", [1, 2, 3, 4, 5, 6, 7, 8]), "bad.jpg", 8));

        var jpgAsHeic = Write("IMG_6749.HEIC", MakeJpeg(128));
        Assert.Null(TransferRules.ValidateDownloadedFile(jpgAsHeic, "IMG_6749.HEIC", 128));
        Assert.True(TransferRules.IsJpegFile(jpgAsHeic));
    }

    [Fact]
    public void ResolveDestination_ConvertsHeicToJpgAndSkipsValidExistingJpg()
    {
        var jpg = Path.Combine(_dir, "IMG_4004.jpg");
        Assert.Equal((jpg, false), TransferRules.ResolveDestination(_dir, "IMG_4004.HEIC", 1000, convertHeicToJpg: true));

        File.WriteAllBytes(jpg, MakeJpeg(200));
        Assert.Equal((jpg, true), TransferRules.ResolveDestination(_dir, "IMG_4004.HEIC", 1000, convertHeicToJpg: true));

        File.WriteAllBytes(jpg, []);
        Assert.Equal((jpg, false), TransferRules.ResolveDestination(_dir, "IMG_4004.HEIC", 1000, convertHeicToJpg: true));
    }

    [Fact]
    public void ResolveDestination_SkipsPreviouslySavedMisnamedPngAndHeicJpg()
    {
        var altPng = Write("IMG_0257.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Assert.Equal((altPng, true), TransferRules.ResolveDestination(_dir, "IMG_0257.JPG", 8, convertHeicToJpg: true));

        var altHeicJpg = Write("IMG_0255.heic.jpg", MakeJpeg(128));
        Assert.Equal((altHeicJpg, true), TransferRules.ResolveDestination(_dir, "IMG_0255.JPG", 5000, convertHeicToJpg: true));
    }

    [Fact]
    public void ConvertToJpg_ProducesValidJpeg()
    {
        var src = Path.Combine(_dir, "sample.png");
        var dst = Path.Combine(_dir, "sample.jpg");
        using (var img = new MagickImage(MagickColors.CornflowerBlue, 4, 4)) img.Write(src, MagickFormat.Png);
        PhotoTransferService.ConvertToJpg(src, dst);
        Assert.Null(TransferRules.ValidateDownloadedFile(dst, "sample.jpg", 0));
    }

    private string Write(string name, byte[] data) { var p = Path.Combine(_dir, name); File.WriteAllBytes(p, data); return p; }
    private static byte[] MakeJpeg(int size) { var b = new byte[size]; b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[^2] = 0xFF; b[^1] = 0xD9; return b; }
}
