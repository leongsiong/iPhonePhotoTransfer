using System.Threading.Channels;
using ImageMagick;

namespace iPhonePhotoTransfer;

public sealed record DeviceItem(string DeviceId, string DisplayName) { public override string ToString() => DisplayName; }
public sealed record TransferProgress(int Processed, int Total, int Copied, int Skipped, int Failed, string StatusText, string? LogMessage = null);

public static class PhotoTransferService
{
    private const int ShellThisPc = 17, CopyHereFlags = 4 | 16 | 512 | 1024;
    private sealed record ShellRoot(dynamic Folder, string Path);
    private sealed record ShellFile(dynamic Item, string DisplayPath, string Name, long Size, DateTime? CaptureDate);
    private sealed record ProcessJob(string RawPath, string DestPath, ShellFile File);

    public static List<DeviceItem> ListDevices() =>
        GetPortableDevices(CreateShell()).Select(x => new DeviceItem(x.Path, x.Name)).ToList();

    public static async Task TransferAsync(string deviceId, string destinationRoot, bool convertHeicToJpg, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        var stagingDir = Path.Combine(destinationRoot, ".iphone_tmp_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stagingDir);

        int total = 0, processed = 0, copied = 0, skipped = 0, failed = 0;
        long lastReportTick = 0;
        void Report(string status, string? log = null, bool force = false)
        {
            var now = Environment.TickCount64;
            if (!force && log is null && now - Interlocked.Read(ref lastReportTick) < 50) return;
            Interlocked.Exchange(ref lastReportTick, now);
            progress.Report(new(Volatile.Read(ref processed), Volatile.Read(ref total), Volatile.Read(ref copied), Volatile.Read(ref skipped), Volatile.Read(ref failed), status, log));
        }

        // Bounded pipeline: STA thread keeps USB saturated while all CPU cores validate & convert HEIC->JPG in parallel.
        var workerCount = Math.Max(2, Environment.ProcessorCount);
        var channel = Channel.CreateBounded<ProcessJob>(new BoundedChannelOptions(workerCount * 2) { SingleWriter = true });
        var moveLock = new object();

        var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            await foreach (var job in channel.Reader.ReadAllAsync(ct))
            {
                string? partPath = null;
                try
                {
                    if (TransferRules.ValidateDownloadedFile(job.RawPath, job.File.Name, job.File.Size) is { } err)
                        throw new InvalidDataException(err);

                    var destPath = job.DestPath;
                    var ext = Path.GetExtension(destPath);
                    var isJpgExt = ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
                    var fmt = isJpgExt ? TransferRules.DetectImageFormat(job.RawPath) : null;
                    var convert = convertHeicToJpg && (TransferRules.IsHeic(job.File.Name) || fmt == "heic");
                    var extChanged = false;

                    if (isJpgExt && fmt == "png") { destPath = Path.ChangeExtension(destPath, ".png"); extChanged = true; }
                    else if (isJpgExt && fmt == "heic" && convertHeicToJpg) { destPath = Path.ChangeExtension(destPath, ".heic.jpg"); extChanged = true; }

                    partPath = destPath + "." + Guid.NewGuid().ToString("N")[..6] + ".part";
                    if (convert) { ConvertToJpg(job.RawPath, partPath); TryDelete(job.RawPath); }
                    else File.Move(job.RawPath, partPath, overwrite: true);

                    if (job.File.CaptureDate.HasValue) File.SetLastWriteTime(partPath, job.File.CaptureDate.Value);
                    lock (moveLock)
                    {
                        // If extension changed (.png / .heic.jpg), avoid overwriting an unrelated existing file with the same stem.
                        if (extChanged && File.Exists(destPath))
                            destPath = TransferRules.ResolveDestination(Path.GetDirectoryName(destPath)!, Path.GetFileName(destPath), new FileInfo(partPath).Length).Path;
                        File.Move(partPath, destPath, overwrite: true);
                    }
                    partPath = null;
                    Interlocked.Increment(ref copied);
                    Interlocked.Increment(ref processed);
                    Report($"Processing {job.File.Name}...");
                }
                catch (OperationCanceledException) { TryDelete(job.RawPath); TryDelete(partPath); throw; }
                catch (Exception ex)
                {
                    TryDelete(job.RawPath); TryDelete(partPath);
                    Interlocked.Increment(ref failed);
                    Interlocked.Increment(ref processed);
                    Report($"Failed: {job.File.Name}", $"ERROR [{job.File.DisplayPath}]: {ex.Message}", force: true);
                }
            }
        }, ct)).ToArray();

        try
        {
            await RunOnSta(() =>
            {
                try
                {
                    dynamic shell = CreateShell();
                    dynamic deviceItem = FindDevice(shell, deviceId) ?? throw new InvalidOperationException("Selected device is no longer connected.");
                    Report("Scanning iPhone storage...", force: true);

                    List<ShellRoot> roots = FindPhotoRoots(deviceItem.GetFolder ?? throw new InvalidOperationException("Unlock the iPhone and tap 'Trust This Computer'."));
                    if (roots.Count == 0) throw new InvalidOperationException("No storage folders found. Unlock the iPhone, tap 'Trust This Computer', and try again.");

                    var rootSummary = string.Join(", ", roots.Select(r => r.Path));
                    Report($"Scanning {rootSummary}...", $"Scanning: {rootSummary}", force: true);

                    var files = new List<ShellFile>();
                    foreach (var r in roots) CollectFiles(r.Folder, r.Path, files, ct);
                    Volatile.Write(ref total, files.Count);
                    if (files.Count == 0) { Report("No photos or videos found.", $"No supported media files found under {rootSummary}.", force: true); return; }

                    Report($"Found {files.Count} media files. Starting transfer ({workerCount} CPU workers)...", $"Found {files.Count} media files.", force: true);
                    dynamic stagingFolder = shell.NameSpace(stagingDir) ?? throw new IOException($"Unable to open staging folder: {stagingDir}");
                    var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var file in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        var targetDir = Path.Combine(destinationRoot, TransferRules.GetDateFolder(file.CaptureDate));
                        try
                        {
                            var (destPath, shouldSkip) = TransferRules.ResolveDestination(targetDir, file.Name, file.Size, convertHeicToJpg);
                            if (shouldSkip)
                            {
                                Interlocked.Increment(ref skipped);
                                Interlocked.Increment(ref processed);
                                Report($"Skipped {file.Name}...");
                                continue;
                            }

                            // Avoid two in-flight workers colliding on the same destination path or an existing (n) file on disk.
                            if (!reserved.Add(destPath))
                            {
                                var stem = Path.GetFileNameWithoutExtension(destPath);
                                var ext = Path.GetExtension(destPath);
                                for (var n = 1; ; n++)
                                {
                                    var next = Path.Combine(targetDir, $"{stem} ({n}){ext}");
                                    if (!File.Exists(next) && reserved.Add(next)) { destPath = next; break; }
                                }
                            }

                            Directory.CreateDirectory(targetDir);
                            ClearDir(stagingDir);
                            var staged = CopyToStaging(stagingFolder, stagingDir, file, ct);
                            var rawWork = destPath + "." + Guid.NewGuid().ToString("N")[..6] + ".raw.part";
                            File.Move(staged, rawWork, overwrite: true);

                            channel.Writer.WriteAsync(new ProcessJob(rawWork, destPath, file), ct).AsTask().GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) { ClearDir(stagingDir); throw; }
                        catch (Exception ex)
                        {
                            ClearDir(stagingDir);
                            Interlocked.Increment(ref failed);
                            Interlocked.Increment(ref processed);
                            Report($"Failed: {file.Name}", $"ERROR [{file.DisplayPath}]: {ex.Message}", force: true);
                            if (FindDevice(shell, deviceId) is null)
                                throw new IOException("iPhone disconnected. Reconnect the USB cable and run Transfer again to resume.");
                        }
                    }
                }
                finally { channel.Writer.TryComplete(); }
            }, ct);

            await Task.WhenAll(workers);
            if (Volatile.Read(ref total) > 0)
            {
                var summary = $"Done. Copied: {copied}, Skipped: {skipped}, Failed: {failed}.";
                Report(summary, summary, force: true);
            }
        }
        finally
        {
            channel.Writer.TryComplete();
            try { await Task.WhenAll(workers); } catch { }
            while (channel.Reader.TryRead(out var leftover)) TryDelete(leftover.RawPath);
            TryDelete(stagingDir, dir: true);
        }
    }

    public static void ConvertToJpg(string sourcePath, string destinationJpgPath)
    {
        if (TransferRules.IsJpegFile(sourcePath))
            File.Copy(sourcePath, destinationJpgPath, overwrite: true);
        else
        {
            using var image = new MagickImage(sourcePath);
            image.AutoOrient();
            image.Quality = 92;
            image.Write(destinationJpgPath, MagickFormat.Jpg);
        }
        if (TransferRules.ValidateDownloadedFile(destinationJpgPath, Path.GetFileName(destinationJpgPath), 0) is { } err)
            throw new InvalidDataException($"HEIC-to-JPG conversion failed: {err}");
    }

    private static object CreateShell() =>
        Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application") ?? throw new InvalidOperationException("Shell.Application unavailable."))!;

    private static IEnumerable<(dynamic Item, string Path, string Name)> GetPortableDevices(object shellObj)
    {
        dynamic shell = shellObj;
        if (shell.NameSpace(ShellThisPc) is not { } pc) yield break;
        foreach (dynamic item in pc.Items())
            if ((bool)item.IsFolder && ((string?)item.Path ?? "") is var p && p.StartsWith("::", StringComparison.Ordinal))
                yield return (item, p, (string?)item.Name ?? p);
    }

    private static dynamic? FindDevice(object shell, string deviceId) =>
        GetPortableDevices(shell).FirstOrDefault(x => string.Equals(x.Path, deviceId, StringComparison.OrdinalIgnoreCase)).Item;

    private static List<ShellRoot> FindPhotoRoots(dynamic deviceFolder)
    {
        var top = new List<ShellRoot>();
        foreach (dynamic d in deviceFolder.Items())
            if ((bool)d.IsFolder && d.GetFolder is { } f) top.Add(new(f, "\\" + (string)d.Name));

        var dcim = new List<ShellRoot>();
        foreach (var d in top)
        {
            if (d.Path.EndsWith("\\DCIM", StringComparison.OrdinalIgnoreCase)) { dcim.Add(d); continue; }
            foreach (dynamic sub in d.Folder.Items())
                if ((bool)sub.IsFolder && string.Equals((string?)sub.Name, "DCIM", StringComparison.OrdinalIgnoreCase) && sub.GetFolder is { } sf)
                    dcim.Add(new(sf, d.Path + "\\" + (string)sub.Name));
        }
        return dcim.Count > 0 ? dcim : top;
    }

    private static void CollectFiles(dynamic folder, string parentPath, List<ShellFile> results, CancellationToken ct)
    {
        foreach (dynamic item in folder.Items())
        {
            ct.ThrowIfCancellationRequested();
            if ((bool)item.IsFolder) { if (item.GetFolder is { } sub) CollectFiles(sub, parentPath + "\\" + (string)item.Name, results, ct); continue; }

            // Short-circuit COM ExtendedProperty calls: avoid ~20,000 redundant USB/WPD property queries on large libraries.
            var name = (string?)item.Name ?? "";
            if (string.IsNullOrEmpty(Path.GetExtension(name)))
                name = Try(() => (string?)item.ExtendedProperty("System.FileName")) ?? name;
            if (!TransferRules.IsSupportedMedia(name)) continue;

            var size = Try(() => Convert.ToInt64(item.ExtendedProperty("System.Size")));
            if (size <= 0) size = Try(() => Convert.ToInt64(item.Size));

            var date = GetFastCaptureDate(item);
            results.Add(new(item, parentPath + "\\" + name, name, size, date));
        }
    }

    private static DateTime? GetFastCaptureDate(dynamic item)
    {
        var d = TransferRules.GetCaptureDate(Try(() => item.ExtendedProperty("System.Photo.DateTaken") as DateTime?), null, null);
        if (d.HasValue) return d;
        d = TransferRules.GetCaptureDate(Try(() => item.ExtendedProperty("System.Media.DateEncoded") as DateTime?), null, null);
        if (d.HasValue) return d;
        d = TransferRules.GetCaptureDate(null, Try(() => item.ExtendedProperty("System.DateCreated") as DateTime?), null);
        if (d.HasValue) return d;
        return TransferRules.GetCaptureDate(null, null, Try(() => item.ExtendedProperty("System.DateModified") as DateTime?) ?? Try(() => item.ModifyDate as DateTime?));
    }

    private static string CopyToStaging(dynamic stagingFolder, string stagingDir, ShellFile file, CancellationToken ct)
    {
        stagingFolder.CopyHere(file.Item, CopyHereFlags);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        string? staged = null;
        long lastSize = -1;
        int delayMs = 5, stableChecks = 0;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            staged ??= Directory.GetFiles(stagingDir).FirstOrDefault();
            if (staged is not null && File.Exists(staged))
            {
                try
                {
                    using var fs = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.None);
                    if (fs.Length > lastSize)
                    {
                        lastSize = fs.Length;
                        stableChecks = 0;
                        deadline = DateTime.UtcNow.AddSeconds(30); // Inactivity timeout so large 4K videos keep copying.
                    }
                    else if (fs.Length > 0)
                    {
                        stableChecks++;
                    }
                    if (fs.Length > 0 && ((file.Size > 0 && fs.Length >= file.Size) || stableChecks >= 3)) return staged;
                }
                catch (IOException) { deadline = DateTime.UtcNow.AddSeconds(30); }
            }
            Thread.Sleep(delayMs);
            if (delayMs < 25) delayMs += 5;
        }
        return staged is not null && File.Exists(staged) ? staged : throw new IOException("Windows Shell did not copy the file (check iPhone is unlocked).");
    }

    private static Task RunOnSta(Action action, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() => { try { action(); tcs.TrySetResult(); } catch (OperationCanceledException) { tcs.TrySetCanceled(ct); } catch (Exception ex) { tcs.TrySetException(ex); } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    private static T? Try<T>(Func<T> f) { try { return f(); } catch { return default; } }
    private static void ClearDir(string dir) { if (Directory.Exists(dir)) foreach (var p in Directory.GetFiles(dir)) TryDelete(p); }
    private static void TryDelete(string? path, bool dir = false) { try { if (string.IsNullOrEmpty(path)) return; if (dir && Directory.Exists(path)) Directory.Delete(path, true); else if (!dir && File.Exists(path)) File.Delete(path); } catch { } }
}
