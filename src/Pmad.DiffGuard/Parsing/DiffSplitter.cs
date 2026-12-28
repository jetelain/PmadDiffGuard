using System.Text;

namespace Pmad.DiffGuard;

/// <summary>
/// Semantic chunking and token optimization engine for unified git diffs.
/// </summary>
public static class DiffSplitter
{
    /// <summary>
    /// Filters out long contiguous blocks of deleted lines to save LLM tokens,
    /// retaining boundary lines and a clear suppression marker.
    /// </summary>
    /// <param name="hunk">The source diff hunk to filter.</param>
    /// <param name="maxConsecutiveDeleted">Maximum consecutive deleted lines allowed before compression triggers. Default: 3.</param>
    /// <returns>A new <see cref="DiffHunk"/> with compressed deleted line sequences.</returns>
    public static DiffHunk FilterDeletedLines(DiffHunk hunk, int maxConsecutiveDeleted = 3)
    {
        ArgumentNullException.ThrowIfNull(hunk);
        maxConsecutiveDeleted = Math.Max(1, maxConsecutiveDeleted);

        var result = new DiffHunk
        {
            Header = hunk.Header,
            OldStartingLine = hunk.OldStartingLine,
            OldLineCount = hunk.OldLineCount,
            NewStartingLine = hunk.NewStartingLine,
            NewLineCount = hunk.NewLineCount,
            AddedLines = new List<DiffAddedLine>(hunk.AddedLines),
            DeletedLines = new List<DiffDeletedLine>(hunk.DeletedLines)
        };

        var deletedBlock = new List<string>();

        void FlushDeleted()
        {
            if (deletedBlock.Count == 0) return;

            if (deletedBlock.Count <= maxConsecutiveDeleted)
            {
                result.Lines.AddRange(deletedBlock);
            }
            else
            {
                // Keep the first line of deletion
                result.Lines.Add(deletedBlock[0]);

                int suppressedCount = deletedBlock.Count - 2;
                if (suppressedCount > 0)
                {
                    result.Lines.Add($"- ... [{suppressedCount} lines of deleted code suppressed to reduce tokens] ...");
                    result.Lines.Add(deletedBlock[^1]);
                }
                else
                {
                    result.Lines.AddRange(deletedBlock.Skip(1));
                }
            }

            deletedBlock.Clear();
        }

        foreach (var line in hunk.Lines)
        {
            if (line.StartsWith('-'))
            {
                deletedBlock.Add(line);
            }
            else
            {
                FlushDeleted();
                result.Lines.Add(line);
            }
        }

        FlushDeleted();
        return result;
    }

    /// <summary>
    /// Splits raw unified git diff text into bounded chunks respecting the byte threshold.
    /// </summary>
    /// <param name="diffText">The raw unified diff text.</param>
    /// <param name="maxChunkBytes">Maximum byte size per chunk. Default: 120,000.</param>
    /// <param name="filterDeletedLines">Whether to compress long deleted-line blocks. Default: false.</param>
    /// <param name="maxConsecutiveDeletedLines">Maximum consecutive deleted lines allowed before compression triggers. Default: 3.</param>
    /// <param name="excludedGlobs">Optional file globs to exclude before chunking.</param>
    /// <returns>A read-only list of <see cref="DiffChunk"/> instances.</returns>
    public static IReadOnlyList<DiffChunk> SplitIntoChunks(
        string diffText,
        int maxChunkBytes = 120_000,
        bool filterDeletedLines = false,
        int maxConsecutiveDeletedLines = 3,
        IEnumerable<string>? excludedGlobs = null)
    {
        ArgumentNullException.ThrowIfNull(diffText);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChunkBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConsecutiveDeletedLines);

        var files = DiffParser.Parse(diffText, excludedGlobs);
        return SplitIntoChunks(files, maxChunkBytes, filterDeletedLines, maxConsecutiveDeletedLines);
    }

    /// <summary>
    /// Splits parsed file diffs into isolated chunks respecting the maximum byte threshold.
    /// Files are kept together when possible. Large files are split by hunk.
    /// </summary>
    /// <param name="files">The list of file diffs to partition.</param>
    /// <param name="maxChunkBytes">Maximum byte size per chunk. Default: 120,000.</param>
    /// <param name="filterDeletedLines">Whether to compress long deleted-line blocks. Default: false.</param>
    /// <param name="maxConsecutiveDeletedLines">Maximum consecutive deleted lines allowed before compression triggers. Default: 3.</param>
    /// <returns>A read-only list of <see cref="DiffChunk"/> instances.</returns>
    public static IReadOnlyList<DiffChunk> SplitIntoChunks(
        IReadOnlyList<FileDiff> files,
        int maxChunkBytes = 120_000,
        bool filterDeletedLines = false,
        int maxConsecutiveDeletedLines = 3)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChunkBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConsecutiveDeletedLines);

        var chunks = new List<DiffChunk>();
        if (files.Count == 0)
        {
            return chunks;
        }

        var currentBatch = new List<FileDiff>();
        int currentBytes = 0;

        void FlushCurrentBatch()
        {
            if (currentBatch.Count == 0) return;

            var chunkContent = new StringBuilder();
            var chunkFiles = new List<string>();

            foreach (var f in currentBatch)
            {
                if (!string.IsNullOrEmpty(f.FilePath))
                {
                    chunkFiles.Add(f.FilePath);
                }
                chunkContent.Append(f.ToText());
            }

            var chunkText = chunkContent.ToString();
            chunks.Add(new DiffChunk
            {
                Index = chunks.Count + 1,
                FilePaths = chunkFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Content = chunkText,
                ByteSize = Encoding.UTF8.GetByteCount(chunkText),
                SourceFiles = currentBatch.ToList()
            });

            currentBatch.Clear();
            currentBytes = 0;
        }

        foreach (var originalFile in files)
        {
            var file = PrepareFileForChunking(originalFile, filterDeletedLines, maxConsecutiveDeletedLines);
            int fileBytes = file.GetByteCount(Encoding.UTF8);

            // Case 1: The file by itself exceeds maxChunkBytes -> Split by hunk
            if (fileBytes > maxChunkBytes)
            {
                FlushCurrentBatch();

                if (file.Hunks.Count == 0)
                {
                    // No hunks to split (e.g. large binary patch or metadata header)
                    currentBatch.Add(file);
                    FlushCurrentBatch();
                    continue;
                }

                var fileHeaderLines = file.HeaderLines;
                int headerBytes = fileHeaderLines.Sum(h => Encoding.UTF8.GetByteCount(h) + 1);

                var currentHunkGroup = new List<DiffHunk>();
                int currentHunkGroupBytes = headerBytes;

                foreach (var hunk in file.Hunks)
                {
                    int hunkBytes = hunk.GetByteCount(Encoding.UTF8);

                    // If a single hunk itself is larger than maxChunkBytes, split lines within it
                    if (hunkBytes + headerBytes > maxChunkBytes)
                    {
                        if (currentHunkGroup.Count > 0)
                        {
                            var partFile = new FileDiff
                            {
                                FilePath = file.FilePath,
                                HeaderLines = new List<string>(fileHeaderLines),
                                Hunks = new List<DiffHunk>(currentHunkGroup)
                            };
                            currentBatch.Add(partFile);
                            FlushCurrentBatch();
                            currentHunkGroup.Clear();
                            currentHunkGroupBytes = headerBytes;
                        }

                        var subHunks = SplitLargeHunk(hunk, maxChunkBytes - headerBytes);
                        foreach (var subHunk in subHunks)
                        {
                            var partFile = new FileDiff
                            {
                                FilePath = file.FilePath,
                                HeaderLines = new List<string>(fileHeaderLines),
                                Hunks = [subHunk]
                            };
                            currentBatch.Add(partFile);
                            FlushCurrentBatch();
                        }
                        continue;
                    }

                    if (currentHunkGroupBytes + hunkBytes > maxChunkBytes && currentHunkGroup.Count > 0)
                    {
                        var partFile = new FileDiff
                        {
                            FilePath = file.FilePath,
                            HeaderLines = new List<string>(fileHeaderLines),
                            Hunks = new List<DiffHunk>(currentHunkGroup)
                        };
                        currentBatch.Add(partFile);
                        FlushCurrentBatch();
                        currentHunkGroup.Clear();
                        currentHunkGroupBytes = headerBytes;
                    }

                    currentHunkGroup.Add(hunk);
                    currentHunkGroupBytes += hunkBytes;
                }

                if (currentHunkGroup.Count > 0)
                {
                    var partFile = new FileDiff
                    {
                        FilePath = file.FilePath,
                        HeaderLines = new List<string>(fileHeaderLines),
                        Hunks = new List<DiffHunk>(currentHunkGroup)
                    };
                    currentBatch.Add(partFile);
                    FlushCurrentBatch();
                }

                continue;
            }

            // Case 2: File fits in a normal chunk batch
            if (currentBytes + fileBytes > maxChunkBytes && currentBatch.Count > 0)
            {
                FlushCurrentBatch();
            }

            currentBatch.Add(file);
            currentBytes += fileBytes;
        }

        FlushCurrentBatch();

        // Update TotalChunks
        for (int i = 0; i < chunks.Count; i++)
        {
            chunks[i].Index = i + 1;
            chunks[i].TotalChunks = chunks.Count;
        }

        return chunks;
    }

    /// <summary>
    /// Semantically splits a single <see cref="DiffChunk"/> into smaller sub-chunks (used when an LLM request times out).
    /// Multi-file chunks are partitioned at file boundaries to minimize size imbalance; single-file chunks are split by hunk or lines.
    /// Returns the original chunk in a single-element list if it cannot be split further.
    /// </summary>
    public static IReadOnlyList<DiffChunk> SplitChunkInHalf(
        DiffChunk chunk,
        int minChunkBytes = 4_000,
        bool filterDeletedLines = false,
        int maxConsecutiveDeletedLines = 3)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        var files = chunk.SourceFiles is { Count: > 0 }
            ? chunk.SourceFiles
            : DiffParser.Parse(chunk.Content);

        if (files.Count >= 2)
        {
            var fileSizes = files.Select(f => f.GetByteCount(Encoding.UTF8)).ToArray();
            long totalBytes = 0;
            foreach (var size in fileSizes)
            {
                totalBytes += size;
            }

            long bestDiff = long.MaxValue;
            int bestSplitIdx = 1;
            long leftBytes = 0;
            for (int i = 0; i < files.Count - 1; i++)
            {
                leftBytes += fileSizes[i];
                long rightBytes = totalBytes - leftBytes;
                long diff = Math.Abs(leftBytes - rightBytes);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestSplitIdx = i + 1;
                }
            }

            var leftFiles = files.Take(bestSplitIdx).ToList();
            var rightFiles = files.Skip(bestSplitIdx).ToList();

            var leftChunk = BuildChunkFromFiles(leftFiles, 1, 2);
            var rightChunk = BuildChunkFromFiles(rightFiles, 2, 2);
            return [leftChunk, rightChunk];
        }

        if (files.Count == 1)
        {
            int effectiveMinBytes = Math.Max(256, minChunkBytes);
            if (chunk.ByteSize <= effectiveMinBytes)
            {
                return [chunk];
            }

            var singleFile = files[0];
            if (singleFile.Hunks.Count >= 2)
            {
                var hunkSizes = singleFile.Hunks.Select(h => h.GetByteCount(Encoding.UTF8)).ToArray();
                long totalHunkBytes = 0;
                foreach (var size in hunkSizes)
                {
                    totalHunkBytes += size;
                }

                long bestDiff = long.MaxValue;
                int bestSplitIdx = 1;
                long leftBytes = 0;
                for (int i = 0; i < singleFile.Hunks.Count - 1; i++)
                {
                    leftBytes += hunkSizes[i];
                    long rightBytes = totalHunkBytes - leftBytes;
                    long diff = Math.Abs(leftBytes - rightBytes);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestSplitIdx = i + 1;
                    }
                }

                var leftFile = CloneFileWithHunks(singleFile, singleFile.Hunks.Take(bestSplitIdx).ToList());
                var rightFile = CloneFileWithHunks(singleFile, singleFile.Hunks.Skip(bestSplitIdx).ToList());
                return
                [
                    BuildChunkFromFiles([leftFile], 1, 2),
                    BuildChunkFromFiles([rightFile], 2, 2)
                ];
            }

            int targetBytes = Math.Max(effectiveMinBytes, chunk.ByteSize / 2);
            var split = SplitIntoChunks(files, targetBytes, filterDeletedLines, maxConsecutiveDeletedLines);
            if (split.Count >= 2)
            {
                return split;
            }

            int fallbackTarget = Math.Max(256, chunk.ByteSize / 2);
            if (fallbackTarget < targetBytes)
            {
                split = SplitIntoChunks(files, fallbackTarget, filterDeletedLines, maxConsecutiveDeletedLines);
                if (split.Count >= 2)
                {
                    return split;
                }
            }

            return [chunk];
        }

        // Raw non-diff text fallback
        if (chunk.ByteSize > Math.Max(256, minChunkBytes) && !string.IsNullOrEmpty(chunk.Content))
        {
            var lines = chunk.Content.Split('\n');
            if (lines.Length >= 2)
            {
                int mid = lines.Length / 2;
                var leftText = string.Join('\n', lines.Take(mid));
                var rightText = string.Join('\n', lines.Skip(mid));
                if (!string.IsNullOrWhiteSpace(leftText) && !string.IsNullOrWhiteSpace(rightText))
                {
                    return
                    [
                        new DiffChunk
                        {
                            Index = 1,
                            TotalChunks = 2,
                            FilePaths = chunk.FilePaths,
                            Content = leftText,
                            ByteSize = Encoding.UTF8.GetByteCount(leftText)
                        },
                        new DiffChunk
                        {
                            Index = 2,
                            TotalChunks = 2,
                            FilePaths = chunk.FilePaths,
                            Content = rightText,
                            ByteSize = Encoding.UTF8.GetByteCount(rightText)
                        }
                    ];
                }
            }
        }

        return [chunk];
    }

    private static FileDiff CloneFileWithHunks(FileDiff source, List<DiffHunk> hunks) => new()
    {
        FilePath = source.FilePath,
        OldFilePath = source.OldFilePath,
        NewFileMode = source.NewFileMode,
        OldFileMode = source.OldFileMode,
        OldBlobSha = source.OldBlobSha,
        NewBlobSha = source.NewBlobSha,
        IsNewFile = source.IsNewFile,
        IsDeletedFile = source.IsDeletedFile,
        IsRenamedFile = source.IsRenamedFile,
        IsBinary = source.IsBinary,
        HeaderLines = new List<string>(source.HeaderLines),
        Hunks = hunks
    };

    private static DiffChunk BuildChunkFromFiles(IReadOnlyList<FileDiff> files, int index, int totalChunks)
    {
        var chunkContent = new StringBuilder();
        var chunkFiles = new List<string>();

        foreach (var f in files)
        {
            if (!string.IsNullOrEmpty(f.FilePath))
            {
                chunkFiles.Add(f.FilePath);
            }
            chunkContent.Append(f.ToText());
        }

        var chunkText = chunkContent.ToString();
        return new DiffChunk
        {
            Index = index,
            TotalChunks = totalChunks,
            FilePaths = chunkFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Content = chunkText,
            ByteSize = Encoding.UTF8.GetByteCount(chunkText),
            SourceFiles = files
        };
    }

    private static FileDiff PrepareFileForChunking(FileDiff file, bool filterDeletedLines, int maxConsecutiveDeleted = 3)
    {
        if (!filterDeletedLines || file.Hunks.Count == 0)
        {
            return file;
        }

        var filteredHunks = new List<DiffHunk>(file.Hunks.Count);
        foreach (var hunk in file.Hunks)
        {
            filteredHunks.Add(FilterDeletedLines(hunk, maxConsecutiveDeleted));
        }

        return new FileDiff
        {
            FilePath = file.FilePath,
            OldFilePath = file.OldFilePath,
            NewFileMode = file.NewFileMode,
            OldFileMode = file.OldFileMode,
            OldBlobSha = file.OldBlobSha,
            NewBlobSha = file.NewBlobSha,
            IsNewFile = file.IsNewFile,
            IsDeletedFile = file.IsDeletedFile,
            IsRenamedFile = file.IsRenamedFile,
            IsBinary = file.IsBinary,
            HeaderLines = new List<string>(file.HeaderLines),
            Hunks = filteredHunks,
            AddedLines = file.AddedLines,
            DeletedLines = file.DeletedLines
        };
    }

    private static List<DiffHunk> SplitLargeHunk(DiffHunk hunk, int maxHunkBytes)
    {
        int rawHeaderBytes = Encoding.UTF8.GetByteCount(hunk.Header);
        int partHeaderOverhead = rawHeaderBytes + 20; // Accounts for " [Part NNN]\n"
        int maxPartContentBytes = Math.Max(16, maxHunkBytes - partHeaderOverhead);

        var subHunks = new List<DiffHunk>();
        var currentLines = new List<string>();
        int currentBytes = 0;
        int part = 1;

        foreach (var line in hunk.Lines)
        {
            int lineBytes = Encoding.UTF8.GetByteCount(line) + 1;

            if (lineBytes > maxPartContentBytes)
            {
                if (currentLines.Count > 0)
                {
                    subHunks.Add(new DiffHunk
                    {
                        Header = $"{hunk.Header} [Part {part++}]",
                        Lines = new List<string>(currentLines)
                    });
                    currentLines.Clear();
                    currentBytes = 0;
                }

                string prefix = line.Length > 0 && line[0] is '+' or '-' or ' ' ? line[..1] : string.Empty;
                ReadOnlySpan<char> payload = prefix.Length > 0 ? line.AsSpan(1) : line.AsSpan();
                int segmentBudgetBytes = Math.Max(16, maxHunkBytes - (rawHeaderBytes + 56 + prefix.Length));

                int start = 0;
                while (start < payload.Length)
                {
                    int length = GetUtf8BoundedCharCount(payload[start..], segmentBudgetBytes);
                    var slice = string.Concat(prefix, payload.Slice(start, length));
                    subHunks.Add(new DiffHunk
                    {
                        Header = $"{hunk.Header} [Part {part++} - Segment {start + 1}..{start + length}]",
                        Lines = [slice]
                    });
                    start += length;
                }
                continue;
            }

            if (currentBytes + lineBytes > maxPartContentBytes && currentLines.Count > 0)
            {
                subHunks.Add(new DiffHunk
                {
                    Header = $"{hunk.Header} [Part {part++}]",
                    Lines = new List<string>(currentLines)
                });
                currentLines.Clear();
                currentBytes = 0;
            }

            currentLines.Add(line);
            currentBytes += lineBytes;
        }

        if (currentLines.Count > 0)
        {
            subHunks.Add(new DiffHunk
            {
                Header = $"{hunk.Header} [Part {part}]",
                Lines = new List<string>(currentLines)
            });
        }

        return subHunks;
    }

    private static int GetUtf8BoundedCharCount(ReadOnlySpan<char> span, int maxUtf8Bytes)
    {
        int offset = 0;
        int utf8Bytes = 0;

        while (offset < span.Length)
        {
            var status = Rune.DecodeFromUtf16(span[offset..], out var rune, out int charsConsumed);
            int runeBytes = status == System.Buffers.OperationStatus.Done ? rune.Utf8SequenceLength : 3;
            int stepChars = charsConsumed > 0 ? charsConsumed : 1;

            if (utf8Bytes + runeBytes > maxUtf8Bytes && offset > 0)
            {
                break;
            }

            utf8Bytes += runeBytes;
            offset += stepChars;
        }

        return Math.Max(1, offset);
    }
}
