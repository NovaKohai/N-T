using System.IO;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace NT.App;

public sealed record ArchiveExtractResult(string DestinationDirectory, int ExtractedFiles, long ExtractedBytes, string? ArchiveRootVolume);

/// <summary>
/// Hardened archive extractor powered by SharpCompress (ZIP, RAR, 7z, TAR, GZ/BZ2/XZ, multi-volume splits).
/// Enforces Zip-Slip traversal checks, symlink/hardlink &amp; ReparsePoint rejection, streaming Zip-bomb byte caps,
/// DPAPI-backed multi-password trials, and leaves source archives intact on failure or cancellation.
/// </summary>
public static partial class ArchiveExtractor
{
    public const long DefaultMaxExtractedBytes = 32L * 1024 * 1024 * 1024; // 32 GiB
    public const int DefaultMaxEntries = 100_000;

    private static readonly HashSet<string> SingleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".z01", ".r00"
    };

    [GeneratedRegex(@"^(?<stem>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex PartRarRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.r(?<num>\d{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex LegacyRarVolRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.z(?<num>\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex SplitZipVolRegex();

    [GeneratedRegex(@"^(?<stem>.+?)(?<inner>\.(?:7z|zip|rar|tar))?\.(?<num>\d{3})$", RegexOptions.IgnoreCase)]
    private static partial Regex NumericSplitRegex();

    public static bool IsZip(string? filePath) =>
        !string.IsNullOrWhiteSpace(filePath) &&
        string.Equals(Path.GetExtension(filePath), ".zip", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(filePath);

    public static bool IsSupportedArchive(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        var ext = Path.GetExtension(filePath);
        if (SingleExtensions.Contains(ext)) return true;
        return NumericSplitRegex().IsMatch(filePath);
    }

    public static bool AreAllVolumesPresent(string filePath)
    {
        try
        {
            var plan = BuildVolumePlan(filePath);
            return plan.MissingError is null && plan.Volumes.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Backward-compatible entry point expected by completion actions and existing unit tests.</summary>
    public static string ExtractZip(string zipPath, string? targetDirectory = null) =>
        ExtractArchive(zipPath, targetDirectory).DestinationDirectory;

    public static ArchiveExtractResult ExtractArchive(
        string archivePath,
        string? targetDirectory = null,
        IEnumerable<string>? passwords = null,
        long maxExtractedBytes = DefaultMaxExtractedBytes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new FileNotFoundException("Archive file not found.", archivePath);

        var plan = BuildVolumePlan(archivePath);
        if (plan.MissingError is not null)
            throw new InvalidDataException(plan.MissingError);

        string parentDir = Path.GetDirectoryName(Path.GetFullPath(plan.PrimaryFile))!;
        string destDir = string.IsNullOrWhiteSpace(targetDirectory)
            ? UniqueExtractionFolder(parentDir, plan.Stem)
            : Path.GetFullPath(targetDirectory);

        var candidatePasswords = new List<string?> { null };
        if (passwords is not null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pw in passwords)
            {
                if (!string.IsNullOrEmpty(pw) && seen.Add(pw))
                    candidatePasswords.Add(pw);
            }
        }

        Exception? lastCryptoError = null;
        for (int attempt = 0; attempt < candidatePasswords.Count; attempt++)
        {
            var pw = candidatePasswords[attempt];
            bool hasMorePasswords = attempt + 1 < candidatePasswords.Count;
            try
            {
                return TryExtractWithPassword(plan, destDir, pw, maxExtractedBytes, ct);
            }
            catch (Exception ex) when (hasMorePasswords && IsPasswordRelatedFailure(ex))
            {
                lastCryptoError = ex;
            }
        }

        throw lastCryptoError is not null
            ? new InvalidOperationException("Archive is password-protected or the password did not match.", lastCryptoError)
            : new InvalidOperationException("Could not extract archive.");
    }

    private static bool IsPasswordRelatedFailure(Exception ex)
    {
        if (ex is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException) return true;
        if (ex is InvalidFormatException && ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)) return true;
        if (ex is InvalidOperationException && ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)) return true;
        return ex.InnerException is not null && IsPasswordRelatedFailure(ex.InnerException);
    }

    private static ArchiveExtractResult TryExtractWithPassword(
        VolumePlan plan,
        string destDir,
        string? password,
        long maxExtractedBytes,
        CancellationToken ct)
    {
        var opts = new ReaderOptions
        {
            LeaveStreamOpen = false,
            Password = string.IsNullOrEmpty(password) ? null : password,
            ExtensionHint = plan.ExtensionHint
        };

        using var archive = plan.UseStreamReader ? null : OpenArchiveForPlan(plan, opts);
        if (archive is not null && string.IsNullOrEmpty(password) && archive.Entries.Any(e => e.IsEncrypted))
        {
            throw new SharpCompress.Common.CryptographicException("Archive entries are encrypted and require a password.");
        }

        string fullRoot = Path.GetFullPath(destDir);
        string rootWithSep = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Directory.Exists(fullRoot))
        {
            AssertNoReparsePointOnPath(Path.GetDirectoryName(fullRoot), fullRoot);
        }

        var createdFiles = new List<string>();
        bool dirCreatedByUs = !Directory.Exists(fullRoot);
        Directory.CreateDirectory(fullRoot);
        long totalBytes = 0;
        int extractedFiles = 0;
        int entryCount = 0;

        try
        {
            var buffer = new byte[65536];
            void ProcessEntry(IEntry entry, Func<Stream> openEntry)
            {
                ct.ThrowIfCancellationRequested();
                entryCount++;
                if (entryCount > DefaultMaxEntries)
                    throw new InvalidOperationException($"Archive exceeds the maximum entry limit ({DefaultMaxEntries}).");

                string rawKey = entry.Key ?? "";
                if (!string.IsNullOrEmpty(entry.LinkTarget))
                    throw new InvalidOperationException($"Malicious archive entry rejected (link target): {rawKey}");

                if (entry.IsDirectory)
                {
                    if (!string.IsNullOrWhiteSpace(rawKey))
                    {
                        var dirTarget = ResolveSafeEntryPath(fullRoot, rootWithSep, rawKey);
                        Directory.CreateDirectory(dirTarget);
                        AssertNoReparsePointOnPath(fullRoot, dirTarget);
                    }
                    return;
                }

                if (entry.IsEncrypted && string.IsNullOrEmpty(password))
                    throw new SharpCompress.Common.CryptographicException($"Encrypted archive entry requires a password: {rawKey}");

                string targetPath = ResolveSafeEntryPath(fullRoot, rootWithSep, rawKey);
                string parent = Path.GetDirectoryName(targetPath)!;
                Directory.CreateDirectory(parent);
                AssertNoReparsePointOnPath(fullRoot, parent);

                createdFiles.Add(targetPath);
                using var entryStream = openEntry();
                using var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan);
                int read;
                while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    totalBytes += read;
                    if (totalBytes > maxExtractedBytes)
                        throw new InvalidOperationException($"Extracted archive size exceeds safety limit ({maxExtractedBytes} bytes).");
                    outStream.Write(buffer, 0, read);
                }
                extractedFiles++;
            }

            if (plan.UseStreamReader)
            {
                using var fs = new FileStream(plan.PrimaryFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var reader = ReaderFactory.OpenReader(fs, opts);
                while (reader.MoveToNextEntry())
                {
                    ProcessEntry(reader.Entry, () => reader.OpenEntryStream());
                }
            }
            else if (archive!.IsSolid || archive.Type == ArchiveType.SevenZip)
            {
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    ProcessEntry(reader.Entry, () => reader.OpenEntryStream());
                }
            }
            else
            {
                foreach (var entry in archive.Entries)
                {
                    ProcessEntry(entry, () => entry.OpenEntryStream());
                }
            }

            return new ArchiveExtractResult(fullRoot, extractedFiles, totalBytes, plan.PrimaryFile);
        }
        catch
        {
            // Roll back partially written files ONLY; never touch pre-existing files or source archives
            foreach (var f in createdFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            if (dirCreatedByUs)
            {
                try { if (Directory.Exists(fullRoot) && !Directory.EnumerateFileSystemEntries(fullRoot).Any()) Directory.Delete(fullRoot); } catch { }
            }
            throw;
        }
    }

    private static IArchive OpenArchiveForPlan(VolumePlan plan, ReaderOptions opts)
    {
        if (plan.ConcatenateByteStreams)
        {
            var streams = plan.Volumes.Select(f => new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read)).ToArray();
            var concat = new ConcatenatedReadStream(streams);
            return ArchiveFactory.OpenArchive(concat, opts);
        }
        return plan.Volumes.Count == 1
            ? ArchiveFactory.OpenArchive(plan.Volumes[0], opts)
            : ArchiveFactory.OpenArchive(plan.Volumes, opts);
    }

    private static string ResolveSafeEntryPath(string fullRoot, string rootWithSep, string rawKey)
    {
        string normalized = rawKey.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized) || normalized.StartsWith(Path.DirectorySeparatorChar))
            throw new InvalidOperationException($"Malicious archive entry rejected: {rawKey}");

        var segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new InvalidOperationException($"Malicious archive entry rejected: {rawKey}");

        foreach (var seg in segments)
        {
            if (seg is "." or ".." || seg.Contains(':') || seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException($"Malicious archive entry rejected: {rawKey}");
        }

        string candidate = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(segments)));
        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Malicious archive entry rejected: {rawKey}");

        return candidate;
    }

    private static void AssertNoReparsePointOnPath(string? rootBoundary, string dirPath)
    {
        string? cur = Path.GetFullPath(dirPath);
        string? stop = rootBoundary is null ? null : Path.GetFullPath(rootBoundary).TrimEnd(Path.DirectorySeparatorChar);
        while (!string.IsNullOrEmpty(cur))
        {
            if (Directory.Exists(cur) && (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Malicious archive entry rejected (directory reparse point): {cur}");
            if (stop is not null && cur.TrimEnd(Path.DirectorySeparatorChar).Equals(stop, StringComparison.OrdinalIgnoreCase))
                break;
            cur = Path.GetDirectoryName(cur);
        }
    }

    private sealed record VolumePlan(string PrimaryFile, string Stem, IReadOnlyList<FileInfo> Volumes, bool ConcatenateByteStreams, string? ExtensionHint, string? MissingError = null, bool UseStreamReader = false);

    private static VolumePlan BuildVolumePlan(string path)
    {
        string full = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(full)!;
        string name = Path.GetFileName(full);
        if (!File.Exists(full))
            return new VolumePlan(full, Path.GetFileNameWithoutExtension(name), [], false, null, $"Archive volume '{name}' is missing.");

        // 1. Modern RAR (.part1.rar, .part02.rar...)
        var partMatch = PartRarRegex().Match(name);
        if (partMatch.Success)
        {
            string stem = partMatch.Groups["stem"].Value;
            var found = new SortedDictionary<int, FileInfo>();
            foreach (var f in Directory.EnumerateFiles(dir, "*.rar"))
            {
                var m = PartRarRegex().Match(Path.GetFileName(f));
                if (m.Success && m.Groups["stem"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase) && int.TryParse(m.Groups["num"].Value, out int idx))
                    found[idx] = new FileInfo(f);
            }
            if (!found.ContainsKey(1))
                return new VolumePlan(full, stem, [], false, ".rar", $"Archive volume 1 ({stem}.part1.rar) is missing.");
            int max = found.Keys.Max();
            for (int i = 1; i <= max; i++)
                if (!found.ContainsKey(i))
                    return new VolumePlan(found[1].FullName, stem, [], false, ".rar", $"Archive volume part{i} is missing.");
            return new VolumePlan(found[1].FullName, stem, found.Values.ToList(), false, ".rar");
        }

        // 2. Numeric byte splits (.7z.001, .zip.001, .001...)
        var numMatch = NumericSplitRegex().Match(name);
        if (numMatch.Success)
        {
            string stem = numMatch.Groups["stem"].Value;
            string inner = numMatch.Groups["inner"].Value;
            string? hint = inner.Length > 0 ? inner.ToLowerInvariant() : null;
            var found = new SortedDictionary<int, FileInfo>();
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var m = NumericSplitRegex().Match(Path.GetFileName(f));
                if (m.Success && m.Groups["stem"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase) &&
                    m.Groups["inner"].Value.Equals(inner, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(m.Groups["num"].Value, out int idx))
                {
                    found[idx] = new FileInfo(f);
                }
            }
            if (!found.ContainsKey(1))
                return new VolumePlan(full, stem, [], true, hint, $"First split volume ({stem}{inner}.001) is missing.");
            int max = found.Keys.Max();
            for (int i = 1; i <= max; i++)
                if (!found.ContainsKey(i))
                    return new VolumePlan(found[1].FullName, stem, [], true, hint, $"Split volume .{i:D3} is missing.");
            return new VolumePlan(found[1].FullName, stem, found.Values.ToList(), true, hint);
        }

        // 3. Legacy RAR (.rar + .r00, .r01...) or Split ZIP (.z01 + .zip)
        string stemBase = Path.GetFileNameWithoutExtension(name);
        if (name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) || LegacyRarVolRegex().IsMatch(name))
        {
            string mainRar = Path.Combine(dir, stemBase + ".rar");
            var rVols = new SortedDictionary<int, FileInfo>();
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var m = LegacyRarVolRegex().Match(Path.GetFileName(f));
                if (m.Success && m.Groups["stem"].Value.Equals(stemBase, StringComparison.OrdinalIgnoreCase) && int.TryParse(m.Groups["num"].Value, out int idx))
                    rVols[idx] = new FileInfo(f);
            }
            if (rVols.Count > 0)
            {
                if (!File.Exists(mainRar))
                    return new VolumePlan(full, stemBase, [], false, ".rar", $"Main archive volume ({stemBase}.rar) is missing.");
                for (int i = 0; i <= rVols.Keys.Max(); i++)
                    if (!rVols.ContainsKey(i))
                        return new VolumePlan(mainRar, stemBase, [], false, ".rar", $"Archive volume .r{i:D2} is missing.");
                var ordered = new List<FileInfo> { new(mainRar) };
                ordered.AddRange(rVols.Values);
                return new VolumePlan(mainRar, stemBase, ordered, false, ".rar");
            }
        }

        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || SplitZipVolRegex().IsMatch(name))
        {
            string mainZip = Path.Combine(dir, stemBase + ".zip");
            var zVols = new SortedDictionary<int, FileInfo>();
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var m = SplitZipVolRegex().Match(Path.GetFileName(f));
                if (m.Success && m.Groups["stem"].Value.Equals(stemBase, StringComparison.OrdinalIgnoreCase) && int.TryParse(m.Groups["num"].Value, out int idx))
                    zVols[idx] = new FileInfo(f);
            }
            if (zVols.Count > 0)
            {
                if (!File.Exists(mainZip))
                    return new VolumePlan(full, stemBase, [], false, ".zip", $"Final split ZIP volume ({stemBase}.zip) is missing.");
                for (int i = 1; i <= zVols.Keys.Max(); i++)
                    if (!zVols.ContainsKey(i))
                        return new VolumePlan(zVols[1].FullName, stemBase, [], false, ".zip", $"Split ZIP volume .z{i:D2} is missing.");
                var ordered = new List<FileInfo>(zVols.Values) { new(mainZip) };
                return new VolumePlan(mainZip, stemBase, ordered, false, ".zip");
            }
        }

        bool useStreamReader = Path.GetExtension(full).ToLowerInvariant() is ".tar" or ".gz" or ".tgz" or ".bz2" or ".tbz2" or ".xz" or ".txz";
        if (useStreamReader && stemBase.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            stemBase = stemBase[..^4];

        return new VolumePlan(full, stemBase, [new FileInfo(full)], false, Path.GetExtension(full), UseStreamReader: useStreamReader);
    }

    private static string UniqueExtractionFolder(string parentDir, string stem)
    {
        string cleanStem = string.IsNullOrWhiteSpace(stem) ? "Extracted" : stem;
        string candidate = Path.Combine(parentDir, cleanStem);
        int i = 1;
        while (Directory.Exists(candidate) || File.Exists(candidate))
        {
            candidate = Path.Combine(parentDir, $"{cleanStem} ({i++})");
        }
        return candidate;
    }

    /// <summary>Seekable read-only stream concatenating split volume files (.7z.001, .zip.001, etc.).</summary>
    private sealed class ConcatenatedReadStream : Stream
    {
        private readonly FileStream[] _streams;
        private readonly long[] _starts;
        private readonly long _length;
        private long _position;
        private bool _disposed;

        public ConcatenatedReadStream(FileStream[] streams)
        {
            _streams = streams;
            _starts = new long[streams.Length];
            long offset = 0;
            for (int i = 0; i < streams.Length; i++)
            {
                _starts[i] = offset;
                offset += streams[i].Length;
            }
            _length = offset;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0) throw new IOException("Seek before start of stream.");
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_position >= _length || buffer.Length == 0) return 0;

            int totalRead = 0;
            while (totalRead < buffer.Length && _position < _length)
            {
                int idx = Array.BinarySearch(_starts, _position);
                if (idx < 0) idx = (~idx) - 1;
                if (idx < 0) idx = 0;

                var fs = _streams[idx];
                long localPos = _position - _starts[idx];
                if (localPos >= fs.Length) break;

                if (fs.Position != localPos) fs.Seek(localPos, SeekOrigin.Begin);
                int toRead = (int)Math.Min(buffer.Length - totalRead, fs.Length - localPos);
                int read = fs.Read(buffer.Slice(totalRead, toRead));
                if (read == 0) break;
                totalRead += read;
                _position += read;
            }
            return totalRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0) throw new IOException("Attempted to seek before start of archive stream.");
            _position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing)
            {
                foreach (var s in _streams)
                {
                    try { s.Dispose(); } catch { }
                }
            }
            base.Dispose(disposing);
        }
    }
}
