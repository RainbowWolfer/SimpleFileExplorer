using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Unicode;
using System.Threading;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum SearchTargetKind {
	All = 0,
	FilesOnly = 1,
	DirectoriesOnly = 2,
}

public enum SearchSizePreset {
	Any = 0,
	EmptyZero = 1,
	TinyUnder16KB = 2,
	Small16KBTo1MB = 3,
	Medium1MBTo100MB = 4,
	LargeOver100MB = 5,
	HugeOver1GB = 6,
	CustomRange = 7,
}

public enum SearchDatePreset {
	Any = 0,
	Today = 1,
	Last24Hours = 2,
	Last7Days = 3,
	Last30Days = 4,
	Last1Year = 5,
}

/// <summary>
/// 递归搜索高级多维筛选配置（按标签页独立持有，支持空文件名纯条件搜索）。
/// </summary>
public sealed record RecursiveSearchFilterProfile(
	SearchTargetKind TargetKind = SearchTargetKind.All,
	bool UseRegex = false,
	bool CaseSensitive = false,
	SearchSizePreset SizePreset = SearchSizePreset.Any,
	string CustomMinSizeText = "",
	string CustomMaxSizeText = "",
	SearchDatePreset DatePreset = SearchDatePreset.Any,
	int MaxDepth = 0,
	bool ApplyCustomHideRules = false,
	bool? IncludeHiddenOverride = null,
	bool SearchInsideArchives = false,
	string ContentQuery = ""
) {
	public const long KB = 1024L;
	public const long MB = 1024L * 1024L;
	public const long GB = 1024L * 1024L * 1024L;
	public const long TB = 1024L * 1024L * 1024L * 1024L;

	public static RecursiveSearchFilterProfile Default { get; } = new();

	public bool HasSizeConstraint => SizePreset switch {
		SearchSizePreset.Any => false,
		SearchSizePreset.CustomRange => !string.IsNullOrWhiteSpace(CustomMinSizeText) || !string.IsNullOrWhiteSpace(CustomMaxSizeText),
		_ => true,
	};

	public bool HasDateConstraint => DatePreset != SearchDatePreset.Any;

	public bool HasContentConstraint => !string.IsNullOrWhiteSpace(ContentQuery);

	public int ActiveFilterCount {
		get {
			int count = 0;
			if (TargetKind != SearchTargetKind.All) {
				count++;
			}
			if (UseRegex) {
				count++;
			}
			if (CaseSensitive) {
				count++;
			}
			if (HasSizeConstraint) {
				count++;
			}
			if (HasDateConstraint) {
				count++;
			}
			if (MaxDepth > 0) {
				count++;
			}
			if (ApplyCustomHideRules) {
				count++;
			}
			if (IncludeHiddenOverride.HasValue) {
				count++;
			}
			if (SearchInsideArchives) {
				count++;
			}
			if (HasContentConstraint) {
				count++;
			}
			return count;
		}
	}

	public bool HasActiveFilters => ActiveFilterCount > 0;

	/// <summary>
	/// 判断是否可在文件名关键词为空时直接发起纯条件搜索。
	/// 仅切换正则/大小写/包含隐藏/搜压缩包本身不构成筛选收敛条件，其余类型/大小/时间/深度/自定义隐藏规则排除/文件内容均可空文件名执行。
	/// </summary>
	public bool CanRunWithoutNameQuery =>
		TargetKind != SearchTargetKind.All
		|| HasSizeConstraint
		|| HasDateConstraint
		|| MaxDepth > 0
		|| ApplyCustomHideRules
		|| HasContentConstraint;

	public bool ResolveIncludeHidden(bool defaultShowHidden) => IncludeHiddenOverride ?? defaultShowHidden;

	public bool TryResolveSizeBounds(out long? minBytes, out long? maxBytes, out string? validationError) {
		minBytes = null;
		maxBytes = null;
		validationError = null;

		switch (SizePreset) {
			case SearchSizePreset.Any:
				return true;
			case SearchSizePreset.EmptyZero:
				minBytes = 0L;
				maxBytes = 0L;
				return true;
			case SearchSizePreset.TinyUnder16KB:
				minBytes = 1L;
				maxBytes = (16L * KB) - 1L;
				return true;
			case SearchSizePreset.Small16KBTo1MB:
				minBytes = 16L * KB;
				maxBytes = MB;
				return true;
			case SearchSizePreset.Medium1MBTo100MB:
				minBytes = MB + 1L;
				maxBytes = 100L * MB;
				return true;
			case SearchSizePreset.LargeOver100MB:
				minBytes = 100L * MB;
				maxBytes = null;
				return true;
			case SearchSizePreset.HugeOver1GB:
				minBytes = GB;
				maxBytes = null;
				return true;
			case SearchSizePreset.CustomRange: {
				string minRaw = CustomMinSizeText?.Trim() ?? string.Empty;
				string maxRaw = CustomMaxSizeText?.Trim() ?? string.Empty;
				if (minRaw.Length > 0) {
					if (!TryParseSizeText(minRaw, out long parsedMin)) {
						validationError = AppStrings.SearchFilter_InvalidMinSize;
						return false;
					}
					minBytes = parsedMin;
				}
				if (maxRaw.Length > 0) {
					if (!TryParseSizeText(maxRaw, out long parsedMax)) {
						validationError = AppStrings.SearchFilter_InvalidMaxSize;
						return false;
					}
					maxBytes = parsedMax;
				}
				if (minBytes.HasValue && maxBytes.HasValue && minBytes.Value > maxBytes.Value) {
					validationError = AppStrings.SearchFilter_MinExceedsMax;
					return false;
				}
				return true;
			}
			default:
				return true;
		}
	}

	public DateTime? ResolveMinModifiedLocalTime(DateTime referenceLocalNow) => DatePreset switch {
		SearchDatePreset.Today => referenceLocalNow.Date,
		SearchDatePreset.Last24Hours => referenceLocalNow.AddHours(-24),
		SearchDatePreset.Last7Days => referenceLocalNow.AddDays(-7),
		SearchDatePreset.Last30Days => referenceLocalNow.AddDays(-30),
		SearchDatePreset.Last1Year => referenceLocalNow.AddYears(-1),
		_ => null,
	};

	public static bool MatchesSizeBounds(long fileSizeBytes, long? minBytes, long? maxBytes) {
		if (fileSizeBytes < 0) {
			return false;
		}
		if (minBytes.HasValue && fileSizeBytes < minBytes.Value) {
			return false;
		}
		if (maxBytes.HasValue && fileSizeBytes > maxBytes.Value) {
			return false;
		}
		return true;
	}

	public static bool TryParseSizeText(string? rawText, out long bytes) {
		bytes = 0L;
		if (string.IsNullOrWhiteSpace(rawText)) {
			return false;
		}

		ReadOnlySpan<char> span = rawText.AsSpan().Trim();
		int unitStart = span.Length;
		while (unitStart > 0 && (char.IsLetter(span[unitStart - 1]) || span[unitStart - 1] == ' ')) {
			unitStart--;
		}

		ReadOnlySpan<char> numberPart = span[..unitStart].Trim();
		ReadOnlySpan<char> unitPart = span[unitStart..].Trim();
		if (numberPart.IsEmpty) {
			return false;
		}

		if (!double.TryParse(numberPart, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double value)
			&& !double.TryParse(numberPart, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out value)) {
			return false;
		}

		if (double.IsNaN(value) || double.IsInfinity(value) || value < 0.0) {
			return false;
		}

		double multiplier;
		if (unitPart.IsEmpty || unitPart.Equals("B", StringComparison.OrdinalIgnoreCase)) {
			multiplier = 1.0;
		} else if (unitPart.Equals("K", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("KB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("KIB", StringComparison.OrdinalIgnoreCase)) {
			multiplier = KB;
		} else if (unitPart.Equals("M", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("MB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("MIB", StringComparison.OrdinalIgnoreCase)) {
			multiplier = MB;
		} else if (unitPart.Equals("G", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("GB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("GIB", StringComparison.OrdinalIgnoreCase)) {
			multiplier = GB;
		} else if (unitPart.Equals("T", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("TB", StringComparison.OrdinalIgnoreCase)
			|| unitPart.Equals("TIB", StringComparison.OrdinalIgnoreCase)) {
			multiplier = TB;
		} else {
			return false;
		}

		double total = value * multiplier;
		if (total > long.MaxValue - 1024.0) {
			return false;
		}

		bytes = (long)Math.Round(total, MidpointRounding.AwayFromZero);
		return true;
	}

	/// <summary>
	/// 对 MFT 候选结果执行完整内存二次精筛（含路径深度、自定义隐藏规则剪枝排除、类型、大小、时间、大小写敏感名与可选文件内容）。
	/// </summary>
	public bool MatchesFetchedLocalEntry(
		in FileEntry entry,
		string normalizedRootDir,
		FileQueryMatcher matcher,
		long? minBytes,
		long? maxBytes,
		DateTime? minModifiedLocal,
		FileContentSearchMatcher? contentMatcher,
		CancellationToken cancellationToken,
		CompiledCustomHideFilter? customHideFilter = null
	) {
		bool isDir = entry.IsDirectoryLike;
		if (isDir && TargetKind == SearchTargetKind.FilesOnly) {
			return false;
		}
		if (!isDir && TargetKind == SearchTargetKind.DirectoriesOnly) {
			return false;
		}

		bool hasSize = minBytes.HasValue || maxBytes.HasValue;
		if (isDir && (hasSize || contentMatcher is not null)) {
			return false;
		}

		if (!matcher.IsMatch(entry.Name.AsSpan())) {
			return false;
		}

		if (!isDir && hasSize && !MatchesSizeBounds(entry.SizeBytes, minBytes, maxBytes)) {
			return false;
		}

		if (minModifiedLocal.HasValue && entry.ModifiedTime < minModifiedLocal.Value) {
			return false;
		}

		CompiledCustomHideFilter activeHide = ApplyCustomHideRules
			? (customHideFilter ?? CompiledCustomHideFilter.Compile(AppSettingsService.Instance.Model.CustomHideRules))
			: CompiledCustomHideFilter.Empty;

		// 计算相对路径层级与中间目录自定义隐藏规则排除
		if (MaxDepth > 0 || activeHide.HasActiveRules) {
			ReadOnlySpan<char> fullSpan = entry.FullPath.AsSpan();
			ReadOnlySpan<char> rootSpan = normalizedRootDir.AsSpan().TrimEnd('\\');
			if (fullSpan.StartsWith(rootSpan, StringComparison.OrdinalIgnoreCase)) {
				ReadOnlySpan<char> rel = fullSpan[rootSpan.Length..].TrimStart('\\');
				if (!rel.IsEmpty) {
					int depth = 0;
					int segStart = 0;
					for (int i = 0; i <= rel.Length; i++) {
						if (i == rel.Length || rel[i] == '\\') {
							int segLen = i - segStart;
							if (segLen > 0) {
								depth++;
								if (activeHide.HasActiveRules) {
									ReadOnlySpan<char> seg = rel.Slice(segStart, segLen);
									bool isLeafFile = (i == rel.Length) && !isDir;
									if (activeHide.ShouldHide(seg, isDirectory: !isLeafFile)) {
										return false;
									}
								}
							}
							segStart = i + 1;
						}
					}
					if (MaxDepth > 0 && depth > MaxDepth) {
						return false;
					}
				}
			}
		}

		if (contentMatcher is not null) {
			if (isDir || !contentMatcher.FileContainsText(entry.FullPath, entry.SizeBytes, cancellationToken)) {
				return false;
			}
		}

		return true;
	}

	public string DescribeCriteriaForDisplay() {
		List<string> parts = new(4);
		if (TargetKind == SearchTargetKind.FilesOnly) {
			parts.Add(AppStrings.SearchFilter_FilesOnly);
		} else if (TargetKind == SearchTargetKind.DirectoriesOnly) {
			parts.Add(AppStrings.SearchFilter_DirsOnly);
		}
		if (HasSizeConstraint) {
			parts.Add(SizePreset switch {
				SearchSizePreset.EmptyZero => "0 B",
				SearchSizePreset.TinyUnder16KB => "< 16 KB",
				SearchSizePreset.Small16KBTo1MB => "16 KB–1 MB",
				SearchSizePreset.Medium1MBTo100MB => "1–100 MB",
				SearchSizePreset.LargeOver100MB => ">= 100 MB",
				SearchSizePreset.HugeOver1GB => ">= 1 GB",
				SearchSizePreset.CustomRange => AppStrings.SearchFilter_CustomSize,
				_ => string.Empty,
			});
		}
		if (HasDateConstraint) {
			parts.Add(DatePreset switch {
				SearchDatePreset.Today => AppStrings.SearchFilter_Date_Today,
				SearchDatePreset.Last24Hours => AppStrings.SearchFilter_Date_Last24Hours,
				SearchDatePreset.Last7Days => AppStrings.SearchFilter_Date_Last7Days,
				SearchDatePreset.Last30Days => AppStrings.SearchFilter_Date_Last30Days,
				SearchDatePreset.Last1Year => AppStrings.SearchFilter_Date_Last1Year,
				_ => string.Empty,
			});
		}
		if (HasContentConstraint) {
			parts.Add(LocalizationManager.Format(nameof(AppStrings.SearchFilter_ContainsTextFormat), "Contains \"{0}\"", ContentQuery.Trim()));
		}
		if (MaxDepth > 0) {
			parts.Add(MaxDepth == 1
				? AppStrings.SearchFilter_CurrentLevelOnly
				: LocalizationManager.Format(nameof(AppStrings.SearchFilter_DepthLimitFormat), "Up to {0} levels", MaxDepth));
		}
		if (ApplyCustomHideRules) {
			parts.Add(AppStrings.SearchFilter_ApplyHideRules);
		}
		if (SearchInsideArchives) {
			parts.Add(AppStrings.SearchFilter_IncludeArchives);
		}
		return parts.Count > 0 ? string.Join(AppStrings.SearchFilter_ListSeparator, parts) : AppStrings.SearchFilter_CurrentCriteria;
	}
}

/// <summary>
/// 流式零句柄泄漏文件内容文本匹配器：
/// 1. 自动拦截超大文件（> 32 MB）、已知纯二进制媒体/可执行扩展名及头部含 NUL 字节的二进制流；
/// 2. 支持 UTF-8 / UTF-16LE / UTF-16BE BOM 识别与无 BOM UTF-8 / GB18030 自动回退；
/// 3. 采用 <see cref="ArrayPool{T}"/> 滑动窗口跨块扫描，杜绝关键词跨缓冲区边界漏配，并以 <c>FileShare.ReadWrite | FileShare.Delete</c> 共享打开保证零占用锁死。
/// </summary>
public sealed class FileContentSearchMatcher {
	public const long MaxContentScanFileBytes = 32L * 1024L * 1024L;
	private const int HeadProbeByteCount = 8192;
	private const int CharChunkSize = 16384;

	private static readonly Encoding Gb18030FallbackEncoding;

	private static readonly FrozenSet<string> BinarySkipExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".exe", ".dll", ".pdb", ".obj", ".lib", ".so", ".dylib", ".sys", ".drv", ".msi", ".cab",
		".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".zst", ".tzst", ".nupkg",
		".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".tif", ".tiff", ".heic", ".avif", ".psd",
		".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".flv", ".m4v", ".ts",
		".mp3", ".flac", ".wav", ".ogg", ".m4a", ".aac", ".opus", ".wma",
		".ttf", ".otf", ".woff", ".woff2", ".eot",
		".pdf", ".iso", ".img", ".vhd", ".vhdx", ".vmdk", ".dmp", ".sqlite", ".db",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	static FileContentSearchMatcher() {
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		Encoding fallback;
		try {
			fallback = Encoding.GetEncoding(54936);
		} catch {
			try {
				fallback = Encoding.GetEncoding(936);
			} catch {
				fallback = Encoding.UTF8;
			}
		}
		Gb18030FallbackEncoding = fallback;
	}

	private readonly StringComparison comparison;

	public string Needle { get; }

	public bool CaseSensitive { get; }

	public FileContentSearchMatcher(string rawContentQuery, bool caseSensitive) {
		Needle = rawContentQuery?.Trim() ?? string.Empty;
		CaseSensitive = caseSensitive;
		comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
	}

	public bool IsEmpty => Needle.Length == 0;

	public static bool ShouldFastSkipByExtension(ReadOnlySpan<char> fileNameOrExtension) {
		if (fileNameOrExtension.IsEmpty) {
			return false;
		}
		int dotIdx = fileNameOrExtension.LastIndexOf('.');
		if (dotIdx < 0 || dotIdx >= fileNameOrExtension.Length - 1) {
			return false;
		}
		ReadOnlySpan<char> ext = fileNameOrExtension[dotIdx..];
		FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = BinarySkipExtensions.GetAlternateLookup<ReadOnlySpan<char>>();
		return lookup.Contains(ext);
	}

	public bool FileContainsText(string localFilePath, long knownFileSizeBytes, CancellationToken cancellationToken) {
		if (Needle.Length == 0 || cancellationToken.IsCancellationRequested) {
			return false;
		}
		if (knownFileSizeBytes is <= 0 or > MaxContentScanFileBytes) {
			return false;
		}
		if (ShouldFastSkipByExtension(localFilePath.AsSpan())) {
			return false;
		}

		try {
			string extPath = Win32FileSystemNative.ToExtendedLengthPath(localFilePath);
			using FileStream fs = new(extPath, new FileStreamOptions {
				Mode = FileMode.Open,
				Access = FileAccess.Read,
				Share = FileShare.ReadWrite | FileShare.Delete,
				BufferSize = 16384,
				Options = FileOptions.SequentialScan,
			});
			return StreamContainsText(fs, fs.Length, cancellationToken);
		} catch {
			return false;
		}
	}

	public bool StreamContainsText(Stream stream, long declaredLength, CancellationToken cancellationToken) {
		if (Needle.Length == 0 || cancellationToken.IsCancellationRequested) {
			return false;
		}
		if (declaredLength is 0 or > MaxContentScanFileBytes) {
			return false;
		}

		byte[] headBuf = ArrayPool<byte>.Shared.Rent(HeadProbeByteCount);
		try {
			int headRead = 0;
			while (headRead < HeadProbeByteCount) {
				if (cancellationToken.IsCancellationRequested) {
					return false;
				}
				int got = stream.Read(headBuf, headRead, HeadProbeByteCount - headRead);
				if (got <= 0) {
					break;
				}
				headRead += got;
			}

			if (headRead == 0) {
				return false;
			}

			ReadOnlySpan<byte> headSpan = headBuf.AsSpan(0, headRead);
			if (!TryDetectTextEncoding(headSpan, streamEnded: headRead < HeadProbeByteCount, out Encoding encoding, out int bomOffset)) {
				return false;
			}

			// 将已读取的头部与底层剩余流无缝拼合，无需底层 Stream 支持 Seek（兼容压缩包解压流）
			using PrefixedReadStream combined = new(headBuf, bomOffset, headRead - bomOffset, stream);
			using StreamReader reader = new(combined, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
			return ScanReaderSliding(reader, cancellationToken);
		} catch {
			return false;
		} finally {
			ArrayPool<byte>.Shared.Return(headBuf);
		}
	}

	private bool ScanReaderSliding(StreamReader reader, CancellationToken cancellationToken) {
		int overlapTarget = Math.Max(0, Needle.Length - 1);
		int rentLen = Math.Max(CharChunkSize, Needle.Length * 4);
		char[] charBuf = ArrayPool<char>.Shared.Rent(rentLen);
		try {
			int carryCount = 0;
			ReadOnlySpan<char> needleSpan = Needle.AsSpan();

			while (!cancellationToken.IsCancellationRequested) {
				int readCount = reader.Read(charBuf, carryCount, rentLen - carryCount);
				if (readCount <= 0) {
					break;
				}

				int totalValid = carryCount + readCount;
				ReadOnlySpan<char> window = charBuf.AsSpan(0, totalValid);
				if (window.IndexOf(needleSpan, comparison) >= 0) {
					return true;
				}

				if (overlapTarget > 0) {
					carryCount = Math.Min(overlapTarget, totalValid);
					window[(totalValid - carryCount)..].CopyTo(charBuf.AsSpan(0, carryCount));
				} else {
					carryCount = 0;
				}
			}

			return false;
		} finally {
			ArrayPool<char>.Shared.Return(charBuf);
		}
	}

	private static bool TryDetectTextEncoding(
		ReadOnlySpan<byte> head,
		bool streamEnded,
		out Encoding encoding,
		out int bomLength
	) {
		// 1. BOM 精确识别
		if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) {
			encoding = Encoding.UTF8;
			bomLength = 3;
			return head[3..].IndexOf((byte)0) < 0;
		}
		if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE) {
			// 排除 UTF-32 LE BOM (FF FE 00 00) 之外的常规 UTF-16 LE
			if (head.Length >= 4 && head[2] == 0x00 && head[3] == 0x00) {
				encoding = Encoding.UTF32;
				bomLength = 4;
				return true;
			}
			encoding = Encoding.Unicode;
			bomLength = 2;
			return true;
		}
		if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF) {
			encoding = Encoding.BigEndianUnicode;
			bomLength = 2;
			return true;
		}

		bomLength = 0;

		// 2. 无 BOM 文件：只要前 8 KB 出现 0x00 字节即判定为二进制文件直接跳过
		if (head.IndexOf((byte)0) >= 0) {
			encoding = Encoding.UTF8;
			return false;
		}

		// 3. 校验 UTF-8（若未读到流末尾，剥离末尾可能被截断的半个多字节 UTF-8 码点后再校验）
		ReadOnlySpan<byte> utf8CheckSlice = streamEnded ? head : TrimIncompleteTrailingUtf8Sequence(head);
		encoding = Utf8.IsValid(utf8CheckSlice) ? Encoding.UTF8 : Gb18030FallbackEncoding;
		return true;
	}

	private static ReadOnlySpan<byte> TrimIncompleteTrailingUtf8Sequence(ReadOnlySpan<byte> span) {
		if (span.Length < 4) {
			return span;
		}

		int idx = span.Length - 1;
		int contBytes = 0;
		while (idx >= 0 && contBytes < 3 && (span[idx] & 0b1100_0000) == 0b1000_0000) {
			contBytes++;
			idx--;
		}

		if (idx < 0) {
			return span;
		}

		byte lead = span[idx];
		int expectedTotal = (lead & 0b1000_0000) == 0 ? 1
			: (lead & 0b1110_0000) == 0b1100_0000 ? 2
			: (lead & 0b1111_0000) == 0b1110_0000 ? 3
			: (lead & 0b1111_1000) == 0b1111_0000 ? 4
			: 1;

		int actualTotal = 1 + contBytes;
		return actualTotal < expectedTotal ? span[..idx] : span;
	}

	private sealed class PrefixedReadStream : Stream {
		private readonly byte[] prefixBuffer;
		private int prefixOffset;
		private int prefixRemaining;
		private readonly Stream tailStream;

		public PrefixedReadStream(byte[] prefixBuffer, int prefixOffset, int prefixCount, Stream tailStream) {
			this.prefixBuffer = prefixBuffer;
			this.prefixOffset = prefixOffset;
			prefixRemaining = prefixCount;
			this.tailStream = tailStream;
		}

		public override bool CanRead => true;

		public override bool CanSeek => false;

		public override bool CanWrite => false;

		public override long Length => throw new NotSupportedException();

		public override long Position {
			get => throw new NotSupportedException();
			set => throw new NotSupportedException();
		}

		public override int Read(byte[] buffer, int offset, int count) {
			if (count <= 0) {
				return 0;
			}
			if (prefixRemaining > 0) {
				int copy = Math.Min(count, prefixRemaining);
				Buffer.BlockCopy(prefixBuffer, prefixOffset, buffer, offset, copy);
				prefixOffset += copy;
				prefixRemaining -= copy;
				return copy;
			}
			return tailStream.Read(buffer, offset, count);
		}

		public override int Read(Span<byte> buffer) {
			if (buffer.IsEmpty) {
				return 0;
			}
			if (prefixRemaining > 0) {
				int copy = Math.Min(buffer.Length, prefixRemaining);
				prefixBuffer.AsSpan(prefixOffset, copy).CopyTo(buffer);
				prefixOffset += copy;
				prefixRemaining -= copy;
				return copy;
			}
			return tailStream.Read(buffer);
		}

		public override void Flush() {
		}

		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

		public override void SetLength(long value) => throw new NotSupportedException();

		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}
}
