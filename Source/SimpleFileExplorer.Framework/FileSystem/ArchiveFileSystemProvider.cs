using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// 压缩包免解压内联直读虚拟文件系统提供者（M14 · <c>archive://</c>）：
/// 1. 双引擎混合读取：<c>.zip / .nupkg</c> 走 .NET 10 原生 <see cref="ZipArchive"/> 仅读末尾中央目录（毫秒级，零解压开销）；
///    <c>.tar / .tar.gz / .tgz</c> 走原生 <see cref="TarReader"/>；<c>.7z / .rar / .tar.bz2 / .tbz2 / .tar.xz / .txz / .tar.zst / .tzst</c> 走纯托管 SharpCompress；
/// 2. 自动兼容 UTF-8 与本地 OEM/ANSI 代码页（如 GB18030/CP936），消除历史中文压缩包文件名乱码；
/// 3. 内存 LRU 目录树缓存 + 自底向上自动汇总包内各子目录真实解压大小与文件数；
/// 4. 支持右侧预览栏零落盘内存流直读、毫秒级包内递归搜索，以及带 Zip-Slip 路径逃逸防护的按需流式解压与临时打开。
/// </summary>
public sealed class ArchiveFileSystemProvider : IFileSystemProvider {
	private const int MaxCachedCatalogs = 16;

	public static ArchiveFileSystemProvider Instance { get; } = new();

	private static readonly Encoding LegacyFallbackEncoding;
	private readonly object cacheGate = new();
	private readonly List<CachedCatalogSlot> catalogCache = new(MaxCachedCatalogs);
	private readonly object tempStagingGate = new();
	private readonly HashSet<string> stagedTempDirectories = new(StringComparer.OrdinalIgnoreCase);

	static ArchiveFileSystemProvider() {
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		Encoding resolved;
		try {
			int ansiCp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
			resolved = ansiCp > 0 ? Encoding.GetEncoding(ansiCp) : Encoding.GetEncoding(936);
		} catch {
			resolved = Encoding.UTF8;
		}
		LegacyFallbackEncoding = resolved;
	}

	private ArchiveFileSystemProvider() {
	}

	public string Scheme => ExplorerLocation.SchemeArchive;

	public bool CanHandle(ExplorerLocation location) => location.IsArchiveLocation;

	public static bool IsSupportedArchiveFile(string? filePathOrName) => filePathOrName is not null && IsSupportedArchiveFile(filePathOrName.AsSpan());

	public static bool IsSupportedArchiveFile(ReadOnlySpan<char> filePathOrName) {
		ReadOnlySpan<char> span = filePathOrName.Trim();
		if (span.IsEmpty) {
			return false;
		}
		return span.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tbz2", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".txz", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tzst", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase)
			|| span.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase);
	}

	public static string StripArchiveExtension(string archiveFileName) {
		if (string.IsNullOrWhiteSpace(archiveFileName)) {
			return "Extracted";
		}

		string[] compoundSuffixes = [".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst"];
		foreach (string compound in compoundSuffixes) {
			if (archiveFileName.EndsWith(compound, StringComparison.OrdinalIgnoreCase) && archiveFileName.Length > compound.Length) {
				return archiveFileName[..^compound.Length];
			}
		}

		string stem = Path.GetFileNameWithoutExtension(archiveFileName);
		return string.IsNullOrWhiteSpace(stem) ? archiveFileName : stem;
	}

	public static string GetArchiveFormatLabel(string filePathOrName) {
		if (string.IsNullOrWhiteSpace(filePathOrName)) {
			return "ARCHIVE";
		}

		string name = Path.GetFileName(filePathOrName.Trim());
		if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) {
			return "TAR.GZ";
		}
		if (name.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tbz2", StringComparison.OrdinalIgnoreCase)) {
			return "TAR.BZ2";
		}
		if (name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".txz", StringComparison.OrdinalIgnoreCase)) {
			return "TAR.XZ";
		}
		if (name.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tzst", StringComparison.OrdinalIgnoreCase)) {
			return "TAR.ZST";
		}

		string ext = Path.GetExtension(name).TrimStart('.');
		return ext.Length > 0 ? ext.ToUpperInvariant() : "ARCHIVE";
	}

	public bool TryGetArchiveBannerInfo(string archiveLocalPath, out ArchiveBannerInfo? info) {
		info = null;
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		if (normArchive.Length == 0) {
			return false;
		}

		CachedCatalogSlot? matchedSlot = null;
		lock (cacheGate) {
			for (int i = 0; i < catalogCache.Count; i++) {
				CachedCatalogSlot slot = catalogCache[i];
				if (string.Equals(slot.ArchivePath, normArchive, StringComparison.OrdinalIgnoreCase)) {
					matchedSlot = slot;
					break;
				}
			}
		}

		if (matchedSlot is null) {
			return false;
		}

		ArchiveCatalog catalog = matchedSlot.Catalog;
		long uncompressedBytes = 0L;
		int fileCount = 0;
		int dirCount = 0;
		if (catalog.Directories.TryGetValue(string.Empty, out ArchiveDirNode? rootNode)) {
			uncompressedBytes = rootNode.RecursiveBytes;
			fileCount = (int)Math.Clamp(rootNode.RecursiveFileCount, 0L, int.MaxValue);
			dirCount = (int)Math.Clamp(rootNode.RecursiveDirCount, 0L, int.MaxValue);
		}

		string fileName = Path.GetFileName(normArchive);
		bool isDiskReadOnly = false;
		try {
			string extArchive = Win32FileSystemNative.ToExtendedLengthPath(normArchive);
			if (File.Exists(extArchive)) {
				FileAttributes attrs = File.GetAttributes(extArchive);
				isDiskReadOnly = (attrs & FileAttributes.ReadOnly) != 0;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		info = new ArchiveBannerInfo(
			ArchiveLocalPath: normArchive,
			ArchiveFileName: string.IsNullOrEmpty(fileName) ? normArchive : fileName,
			FormatLabel: GetArchiveFormatLabel(fileName),
			CompressedBytes: Math.Max(0L, matchedSlot.ArchiveFileBytes),
			UncompressedBytes: Math.Max(0L, uncompressedBytes),
			FileCount: fileCount,
			DirectoryCount: dirCount,
			HasEncryptedEntries: catalog.HasEncryptedEntries,
			IsReadOnlyFile: isDiskReadOnly
		);
		return true;
	}

	public static string FormatCompressionRatioText(long compressedBytes, long uncompressedBytes) {
		if (uncompressedBytes <= 0L) {
			return string.Empty;
		}
		if (compressedBytes >= uncompressedBytes) {
			return AppStrings.Archive_Ratio100;
		}
		double safeCompressed = Math.Max(0L, compressedBytes);
		double ratioPercent = safeCompressed * 100.0 / uncompressedBytes;
		if (ratioPercent is > 0.0 and < 1.0) {
			return AppStrings.Archive_RatioUnder1;
		}
		return LocalizationManager.Format(nameof(AppStrings.Archive_RatioFormat), "Compression {0}%", Math.Round(ratioPercent).ToString("0", CultureInfo.InvariantCulture));
	}

	public bool TryGetOrBuildExtractPreview(
		string archiveLocalPath,
		int maxPreviewRows,
		out ArchiveExtractPreviewInfo? preview,
		CancellationToken cancellationToken = default
	) {
		preview = null;
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		if (normArchive.Length == 0) {
			return false;
		}

		if (!TryGetOrBuildCatalog(normArchive, cancellationToken, out ArchiveCatalog? catalog, out _, out _) || catalog is null) {
			return false;
		}

		long archiveFileBytes = 0L;
		lock (cacheGate) {
			for (int i = 0; i < catalogCache.Count; i++) {
				CachedCatalogSlot slot = catalogCache[i];
				if (string.Equals(slot.ArchivePath, normArchive, StringComparison.OrdinalIgnoreCase)) {
					archiveFileBytes = slot.ArchiveFileBytes;
					break;
				}
			}
		}

		if (!catalog.Directories.TryGetValue(string.Empty, out ArchiveDirNode? rootNode)) {
			return false;
		}

		List<ArchiveDirNode> sortedDirs = [.. rootNode.ChildDirectories];
		sortedDirs.Sort(static (a, b) => NaturalSortComparer.CompareNatural(a.Name, b.Name));

		List<ArchiveFileNode> sortedFiles = [.. rootNode.ChildFiles];
		sortedFiles.Sort(static (a, b) => NaturalSortComparer.CompareNatural(a.Name, b.Name));

		int totalTopLevel = sortedDirs.Count + sortedFiles.Count;
		int takeLimit = Math.Max(1, maxPreviewRows);
		List<string> allNames = new(totalTopLevel);
		List<ArchiveTopLevelPreviewItem> previewRows = new(Math.Min(totalTopLevel, takeLimit));

		foreach (ArchiveDirNode dir in sortedDirs) {
			allNames.Add(dir.Name);
			if (previewRows.Count < takeLimit) {
				previewRows.Add(new ArchiveTopLevelPreviewItem(
					Name: dir.Name,
					IsDirectory: true,
					SizeBytes: dir.RecursiveBytes,
					ChildItemCount: dir.RecursiveFileCount + dir.RecursiveDirCount
				));
			}
		}

		foreach (ArchiveFileNode file in sortedFiles) {
			allNames.Add(file.Name);
			if (previewRows.Count < takeLimit) {
				previewRows.Add(new ArchiveTopLevelPreviewItem(
					Name: file.Name,
					IsDirectory: false,
					SizeBytes: file.UncompressedSize,
					ChildItemCount: 0L
				));
			}
		}

		string fileName = Path.GetFileName(normArchive);
		string displayFileName = string.IsNullOrEmpty(fileName) ? normArchive : fileName;
		string stem = StripArchiveExtension(displayFileName);
		bool hasSingleMatchingRootFolder = sortedDirs.Count == 1
			&& sortedFiles.Count == 0
			&& string.Equals(sortedDirs[0].Name, stem, StringComparison.OrdinalIgnoreCase);

		preview = new ArchiveExtractPreviewInfo(
			ArchiveLocalPath: normArchive,
			ArchiveFileName: displayFileName,
			FormatLabel: GetArchiveFormatLabel(displayFileName),
			CompressedBytes: Math.Max(0L, archiveFileBytes),
			UncompressedBytes: Math.Max(0L, rootNode.RecursiveBytes),
			TotalFileCount: (int)Math.Clamp(rootNode.RecursiveFileCount, 0L, int.MaxValue),
			TotalDirectoryCount: (int)Math.Clamp(rootNode.RecursiveDirCount, 0L, int.MaxValue),
			HasEncryptedEntries: catalog.HasEncryptedEntries,
			TopLevelItemCount: totalTopLevel,
			AllTopLevelNames: allNames,
			PreviewTopLevelItems: previewRows,
			OverflowTopLevelCount: Math.Max(0, totalTopLevel - previewRows.Count),
			HasSingleMatchingRootFolder: hasSingleMatchingRootFolder
		);
		return true;
	}

	public ArchiveManifestPreviewData BuildArchiveManifestPreviewFromDisk(
		string archiveLocalPath,
		long fallbackFileBytes,
		int maxPreviewEntries,
		CancellationToken cancellationToken = default
	) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		string fileName = Path.GetFileName(normArchive);
		string displayName = string.IsNullOrEmpty(fileName) ? normArchive : fileName;
		string formatLabel = GetArchiveFormatLabel(displayName);

		if (!TryGetOrBuildCatalog(normArchive, cancellationToken, out ArchiveCatalog? catalog, out _, out string? errorMsg)
			|| catalog is null) {
			return new ArchiveManifestPreviewData(
				FormatLabel: formatLabel,
				CompressedBytes: Math.Max(0L, fallbackFileBytes),
				UncompressedBytes: 0L,
				CompressionRatioText: string.Empty,
				TotalFileCount: 0,
				TotalDirectoryCount: 0,
				HasEncryptedEntries: false,
				Entries: [],
				OverflowEntryCount: 0,
				WarningMessage: errorMsg ?? AppStrings.Archive_Error_ParseTreeWarningFallback
			);
		}

		long archiveFileBytes = Math.Max(0L, fallbackFileBytes);
		lock (cacheGate) {
			for (int i = 0; i < catalogCache.Count; i++) {
				CachedCatalogSlot slot = catalogCache[i];
				if (string.Equals(slot.ArchivePath, normArchive, StringComparison.OrdinalIgnoreCase)) {
					archiveFileBytes = slot.ArchiveFileBytes;
					break;
				}
			}
		}

		return BuildArchiveManifestDataFromCatalog(catalog, formatLabel, archiveFileBytes, maxPreviewEntries);
	}

	public static ArchiveManifestPreviewData BuildArchiveManifestPreviewFromBytes(
		byte[] rawArchiveBytes,
		string archiveFileName,
		long totalArchiveBytes,
		DateTime fallbackModTime,
		int maxPreviewEntries,
		CancellationToken cancellationToken = default
	) {
		string formatLabel = GetArchiveFormatLabel(archiveFileName);
		try {
			using MemoryStream ms = new(rawArchiveBytes, writable: false);
			ArchiveCatalog catalog = BuildCatalogFromStream(ms, archiveFileName, fallbackModTime, cancellationToken);
			return BuildArchiveManifestDataFromCatalog(catalog, formatLabel, Math.Max(0L, totalArchiveBytes), maxPreviewEntries);
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			bool encryptedHint = ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
				|| ex.Message.Contains("crypt", StringComparison.OrdinalIgnoreCase);
			string warn = encryptedHint
				? AppStrings.Archive_Error_PasswordTree
				: LocalizationManager.Format(nameof(AppStrings.Archive_Error_ParseTreeFailedFormat), "Failed to parse archive contents: {0}", ex.Message);
			return new ArchiveManifestPreviewData(
				FormatLabel: formatLabel,
				CompressedBytes: Math.Max(0L, totalArchiveBytes),
				UncompressedBytes: 0L,
				CompressionRatioText: string.Empty,
				TotalFileCount: 0,
				TotalDirectoryCount: 0,
				HasEncryptedEntries: encryptedHint,
				Entries: [],
				OverflowEntryCount: 0,
				WarningMessage: warn
			);
		}
	}

	private static ArchiveManifestPreviewData BuildArchiveManifestDataFromCatalog(
		ArchiveCatalog catalog,
		string formatLabel,
		long compressedBytes,
		int maxPreviewEntries
	) {
		int cap = Math.Max(1, maxPreviewEntries);
		long uncompressedBytes = 0L;
		int totalFiles = 0;
		int totalDirs = 0;
		List<ArchiveManifestEntryItem> rows = new(Math.Min(cap, 64));
		int totalLogicalNodes = 0;

		if (catalog.Directories.TryGetValue(string.Empty, out ArchiveDirNode? rootNode)) {
			uncompressedBytes = Math.Max(0L, rootNode.RecursiveBytes);
			totalFiles = (int)Math.Clamp(rootNode.RecursiveFileCount, 0L, int.MaxValue);
			totalDirs = (int)Math.Clamp(rootNode.RecursiveDirCount, 0L, int.MaxValue);

			List<ArchiveDirNode> topDirs = [.. rootNode.ChildDirectories];
			topDirs.Sort(static (a, b) => NaturalSortComparer.CompareNatural(a.Name, b.Name));

			List<ArchiveFileNode> topFiles = [.. rootNode.ChildFiles];
			topFiles.Sort(static (a, b) => NaturalSortComparer.CompareNatural(a.Name, b.Name));

			bool expandOneChildLevel = topDirs.Count > 0 && topDirs.Count <= 12;

			foreach (ArchiveDirNode dir in topDirs) {
				totalLogicalNodes++;
				if (rows.Count < cap) {
					rows.Add(CreateDirManifestRow(dir, depth: 0));
				}

				if (expandOneChildLevel) {
					List<ArchiveDirNode> subDirs = [.. dir.ChildDirectories];
					subDirs.Sort(static (a, b) => NaturalSortComparer.CompareNatural(a.Name, b.Name));
					foreach (ArchiveDirNode subDir in subDirs) {
						totalLogicalNodes++;
						if (rows.Count < cap) {
							rows.Add(CreateDirManifestRow(subDir, depth: 1));
						}
					}

					List<ArchiveFileNode> subFiles = [.. dir.ChildFiles];
					subFiles.Sort(static (a, b) => NaturalSortComparer.CompareNatural(a.Name, b.Name));
					foreach (ArchiveFileNode subFile in subFiles) {
						totalLogicalNodes++;
						if (rows.Count < cap) {
							rows.Add(CreateFileManifestRow(subFile, depth: 1));
						}
					}
				}
			}

			foreach (ArchiveFileNode file in topFiles) {
				totalLogicalNodes++;
				if (rows.Count < cap) {
					rows.Add(CreateFileManifestRow(file, depth: 0));
				}
			}
		}

		int totalAllNodes = totalFiles + totalDirs;
		int shownCount = rows.Count;
		int overflow = Math.Max(totalLogicalNodes - shownCount, totalAllNodes - shownCount);

		return new ArchiveManifestPreviewData(
			FormatLabel: formatLabel,
			CompressedBytes: Math.Max(0L, compressedBytes),
			UncompressedBytes: uncompressedBytes,
			CompressionRatioText: FormatCompressionRatioText(compressedBytes, uncompressedBytes),
			TotalFileCount: totalFiles,
			TotalDirectoryCount: totalDirs,
			HasEncryptedEntries: catalog.HasEncryptedEntries,
			Entries: rows,
			OverflowEntryCount: Math.Max(0, overflow),
			WarningMessage: null
		);
	}

	private static ArchiveManifestEntryItem CreateDirManifestRow(ArchiveDirNode dir, int depth) {
		long childItems = dir.RecursiveFileCount + dir.RecursiveDirCount;
		string rightMeta = dir.RecursiveBytes > 0L
			? LocalizationManager.Format(nameof(AppStrings.Archive_FolderSummaryWithSizeFormat), "{0} items · {1}", childItems.ToString("N0", CultureInfo.CurrentCulture), FileFormatHelper.FormatSize(dir.RecursiveBytes))
			: LocalizationManager.Format(nameof(AppStrings.Archive_FolderSummaryFormat), "{0} items", childItems.ToString("N0", CultureInfo.CurrentCulture));
		return new ArchiveManifestEntryItem(
			Name: dir.Name + "/",
			RelativePath: dir.InnerPath,
			IsDirectory: true,
			SizeBytes: dir.RecursiveBytes,
			ChildItemCount: childItems,
			ModifiedTime: dir.ModifiedTime,
			IsEncrypted: false,
			Depth: depth,
			RightMetaText: rightMeta
		);
	}

	private static ArchiveManifestEntryItem CreateFileManifestRow(ArchiveFileNode file, int depth) => new(
		Name: file.Name,
		RelativePath: file.InnerPath,
		IsDirectory: false,
		SizeBytes: file.UncompressedSize,
		ChildItemCount: 0L,
		ModifiedTime: file.ModifiedTime,
		IsEncrypted: file.IsEncrypted,
		Depth: depth,
		RightMetaText: FileFormatHelper.FormatSize(Math.Max(0L, file.UncompressedSize))
	);

	public Task<DirectoryLoadResult> LoadDirectoryAsync(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		CancellationToken cancellationToken = default
	) => Task.Run(() => LoadDirectoryCore(location, options, cancellationToken));

	public Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
		ExplorerLocation location,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		int timeoutMilliseconds = 4000,
		CancellationToken cancellationToken = default
	) {
		_ = includeHidden;
		_ = includeProtectedSystem;
		_ = timeoutMilliseconds;
		return Task.Run<IReadOnlyList<FileEntry>>(() => {
			if (cancellationToken.IsCancellationRequested) {
				return [];
			}
			if (!TryGetOrBuildCatalog(location.Path, cancellationToken, out ArchiveCatalog? catalog, out _, out _) || catalog is null) {
				return [];
			}

			string normDir = ExplorerLocation.NormalizeArchiveInnerPath(location.Query);
			if (!catalog.Directories.TryGetValue(normDir, out ArchiveDirNode? dirNode)) {
				return [];
			}

			List<FileEntry> subDirs = new(dirNode.ChildDirectories.Count);
			foreach (ArchiveDirNode childDir in dirNode.ChildDirectories) {
				subDirs.Add(childDir.ToFileEntry(location.Path));
			}

			FileEntryComparer dirComparer = new(FileSortOptions.Default);
			subDirs.Sort(dirComparer);
			return subDirs;
		});
	}

	private DirectoryLoadResult LoadDirectoryCore(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		CancellationToken cancellationToken
	) {
		Stopwatch sw = Stopwatch.StartNew();
		if (cancellationToken.IsCancellationRequested) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Cancelled,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}
		if (!TryGetOrBuildCatalog(location.Path, cancellationToken, out ArchiveCatalog? catalog, out DirectoryLoadStatus errStatus, out string? errMsg)
			|| catalog is null) {
			return new DirectoryLoadResult {
				Location = location,
				Status = errStatus,
				ErrorMessage = errMsg,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		string normInner = ExplorerLocation.NormalizeArchiveInnerPath(location.Query);
		if (!catalog.Directories.TryGetValue(normInner, out ArchiveDirNode? dirNode)) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.NotFound,
				ErrorMessage = LocalizationManager.Format(nameof(AppStrings.Archive_Error_DirectoryNotFoundFormat), "Directory not found in archive: {0}", normInner),
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		}

		List<FileEntry> items = new(dirNode.ChildDirectories.Count + dirNode.ChildFiles.Count);
		Dictionary<string, FolderSizeMetrics> dirMetricsBatch = new(dirNode.ChildDirectories.Count + 1, StringComparer.OrdinalIgnoreCase);

		string selfVirtualKey = ExplorerLocation.FormatArchiveVirtualPath(location.Path, normInner);
		dirMetricsBatch[selfVirtualKey] = new FolderSizeMetrics(
			TotalBytes: dirNode.RecursiveBytes,
			FileCount: dirNode.RecursiveFileCount,
			SubdirectoryCount: dirNode.RecursiveDirCount,
			ComputedUtcTicks: DateTime.UtcNow.Ticks
		);

		foreach (ArchiveDirNode childDir in dirNode.ChildDirectories) {
			FileEntry entry = childDir.ToFileEntry(location.Path);
			items.Add(entry);
			dirMetricsBatch[entry.FullPath] = new FolderSizeMetrics(
				TotalBytes: childDir.RecursiveBytes,
				FileCount: childDir.RecursiveFileCount,
				SubdirectoryCount: childDir.RecursiveDirCount,
				ComputedUtcTicks: DateTime.UtcNow.Ticks
			);
		}

		long directFileBytes = 0;
		foreach (ArchiveFileNode childFile in dirNode.ChildFiles) {
			items.Add(childFile.ToFileEntry(location.Path));
			directFileBytes += Math.Max(0L, childFile.UncompressedSize);
		}

		if (dirMetricsBatch.Count > 0) {
			FolderSizeService.Instance.InjectIndexedMetricsBatch(dirMetricsBatch);
		}

		FileEntry[] arr = items.ToArray();
		if (arr.Length > 1) {
			FileEntryComparer comparer = new(
				options.Sort,
				static e => FileIconService.Instance.GetTypeDescription(in e),
				static e => e.SizeBytes
			);
			Array.Sort(arr, comparer);
		}

		return new DirectoryLoadResult {
			Location = location,
			Status = DirectoryLoadStatus.Success,
			Entries = arr,
			DirectoryCount = dirNode.ChildDirectories.Count,
			FileCount = dirNode.ChildFiles.Count,
			TotalFileBytes = directFileBytes,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		};
	}

	public bool TrySearchSubtree(
		ExplorerLocation rootLocation,
		FileQueryMatcher matcher,
		int maxResults,
		CancellationToken cancellationToken,
		out FileEntry[] matches,
		out bool reachedCap,
		out int scannedDirectoryCount,
		RecursiveSearchFilterProfile? filterProfile = null,
		int maxDepthOverride = -1,
		DateTime? referenceLocalNow = null,
		CompiledCustomHideFilter? customHideFilter = null
	) {
		matches = [];
		reachedCap = false;
		scannedDirectoryCount = 0;

		if (!rootLocation.IsArchiveLocation || !matcher.HasEffectiveCriteria) {
			return false;
		}

		RecursiveSearchFilterProfile profile = filterProfile ?? RecursiveSearchFilterProfile.Default;
		if (!profile.TryResolveSizeBounds(out long? minBytes, out long? maxBytes, out _)) {
			return false;
		}

		int effectiveMaxDepth = maxDepthOverride >= 0 ? maxDepthOverride : profile.MaxDepth;
		DateTime? minModified = profile.ResolveMinModifiedLocalTime(referenceLocalNow ?? DateTime.Now);
		bool hasSize = minBytes.HasValue || maxBytes.HasValue;
		FileContentSearchMatcher? contentMatcher = profile.HasContentConstraint
			? new FileContentSearchMatcher(profile.ContentQuery, profile.CaseSensitive)
			: null;
		CompiledCustomHideFilter activeHide = profile.ApplyCustomHideRules
			? (customHideFilter ?? CompiledCustomHideFilter.Compile(AppSettingsService.Instance.Model.CustomHideRules))
			: CompiledCustomHideFilter.Empty;

		if (!TryGetOrBuildCatalog(rootLocation.Path, cancellationToken, out ArchiveCatalog? catalog, out _, out _) || catalog is null) {
			return false;
		}

		string scopePrefix = ExplorerLocation.NormalizeArchiveInnerPath(rootLocation.Query);
		string childPrefix = scopePrefix.Length == 0 ? string.Empty : (scopePrefix + "/");
		int cap = Math.Clamp(maxResults, 1, 50_000);
		List<FileEntry> hits = new(Math.Min(cap, 256));
		Dictionary<string, ArchiveFileNode>? pendingContentCandidates = contentMatcher is not null
			? new Dictionary<string, ArchiveFileNode>(StringComparer.OrdinalIgnoreCase)
			: null;

		foreach (KeyValuePair<string, ArchiveDirNode> kv in catalog.Directories) {
			if (cancellationToken.IsCancellationRequested) {
				return false;
			}
			string dirPath = kv.Key;
			if (scopePrefix.Length > 0
				&& !string.Equals(dirPath, scopePrefix, StringComparison.OrdinalIgnoreCase)
				&& !dirPath.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			int dirRelativeDepth = 0;
			if (dirPath.Length > 0 && !string.Equals(dirPath, scopePrefix, StringComparison.OrdinalIgnoreCase)) {
				string relDir = scopePrefix.Length == 0 ? dirPath : dirPath[childPrefix.Length..];
				dirRelativeDepth = CountPathSegments(relDir);
				if (effectiveMaxDepth > 0 && dirRelativeDepth > effectiveMaxDepth) {
					continue;
				}
				if (activeHide.HasActiveRules && ContainsHiddenInnerDirectory(relDir, activeHide)) {
					continue;
				}
			}

			scannedDirectoryCount++;
			ArchiveDirNode dir = kv.Value;

			if (dirRelativeDepth > 0
				&& profile.TargetKind != SearchTargetKind.FilesOnly
				&& !hasSize
				&& contentMatcher is null) {
				if ((!minModified.HasValue || dir.ModifiedTime >= minModified.Value)
					&& matcher.IsMatch(dir.Name.AsSpan())) {
					hits.Add(dir.ToFileEntry(rootLocation.Path));
					if (hits.Count >= cap) {
						reachedCap = true;
						break;
					}
				}
			}

			int fileRelativeDepth = dirRelativeDepth + 1;
			if (effectiveMaxDepth > 0 && fileRelativeDepth > effectiveMaxDepth) {
				continue;
			}
			if (profile.TargetKind == SearchTargetKind.DirectoriesOnly) {
				continue;
			}

			foreach (ArchiveFileNode file in dir.ChildFiles) {
				if (activeHide.HasActiveRules && activeHide.ShouldHide(file.Name.AsSpan(), isDirectory: false)) {
					continue;
				}
				if (hasSize && !RecursiveSearchFilterProfile.MatchesSizeBounds(file.UncompressedSize, minBytes, maxBytes)) {
					continue;
				}
				if (minModified.HasValue && file.ModifiedTime < minModified.Value) {
					continue;
				}
				if (!matcher.IsMatch(file.Name.AsSpan())) {
					continue;
				}

				if (pendingContentCandidates is not null) {
					if (!file.IsEncrypted
						&& file.UncompressedSize > 0
						&& file.UncompressedSize <= FileContentSearchMatcher.MaxContentScanFileBytes
						&& !FileContentSearchMatcher.ShouldFastSkipByExtension(file.Name.AsSpan())) {
						pendingContentCandidates[file.InnerPath] = file;
					}
				} else {
					hits.Add(file.ToFileEntry(rootLocation.Path));
					if (hits.Count >= cap) {
						reachedCap = true;
						break;
					}
				}
			}

			if (reachedCap) {
				break;
			}
		}

		if (pendingContentCandidates is { Count: > 0 } && contentMatcher is not null && !reachedCap) {
			FilterArchiveContentCandidatesSinglePass(
				rootLocation.Path,
				pendingContentCandidates,
				contentMatcher,
				cap,
				hits,
				ref reachedCap,
				cancellationToken
			);
		}

		matches = hits.ToArray();
		return true;
	}

	private static bool ContainsHiddenInnerDirectory(string relativeInnerPath, CompiledCustomHideFilter hideFilter) {
		ReadOnlySpan<char> span = relativeInnerPath.AsSpan();
		int segStart = 0;
		for (int i = 0; i <= span.Length; i++) {
			if (i == span.Length || span[i] == '/') {
				int len = i - segStart;
				if (len > 0 && hideFilter.ShouldHide(span.Slice(segStart, len), isDirectory: true)) {
					return true;
				}
				segStart = i + 1;
			}
		}
		return false;
	}

	private void FilterArchiveContentCandidatesSinglePass(
		string archiveLocalPath,
		Dictionary<string, ArchiveFileNode> candidates,
		FileContentSearchMatcher contentMatcher,
		int cap,
		List<FileEntry> hits,
		ref bool reachedCap,
		CancellationToken cancellationToken
	) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		string extArchive = Win32FileSystemNative.ToExtendedLengthPath(normArchive);
		if (!File.Exists(extArchive)) {
			return;
		}

		try {
			ArchiveEngineKind engine = DetectEngineKind(normArchive);
			using FileStream fs = new(extArchive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

			if (engine == ArchiveEngineKind.NativeZip) {
				using ZipArchive zip = new(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: LegacyFallbackEncoding);
				foreach (ZipArchiveEntry ze in zip.Entries) {
					if (cancellationToken.IsCancellationRequested || candidates.Count == 0) {
						return;
					}
					string zeInner = ExplorerLocation.NormalizeArchiveInnerPath(ze.FullName);
					if (candidates.Remove(zeInner, out ArchiveFileNode? node)) {
						using Stream es = ze.Open();
						if (contentMatcher.StreamContainsText(es, ze.Length, cancellationToken)) {
							hits.Add(node.ToFileEntry(normArchive));
							if (hits.Count >= cap) {
								reachedCap = true;
								return;
							}
						}
					}
				}
				return;
			}

			if (engine == ArchiveEngineKind.NativeTar) {
				using Stream tarInput = OpenTarDecompressionStream(fs, normArchive);
				using TarReader tr = new(tarInput, leaveOpen: false);
				TarEntry? te;
				while ((te = tr.GetNextEntry(copyData: false)) is not null) {
					if (cancellationToken.IsCancellationRequested || candidates.Count == 0) {
						return;
					}
					string teInner = ExplorerLocation.NormalizeArchiveInnerPath(te.Name);
					if (te.DataStream is not null && candidates.Remove(teInner, out ArchiveFileNode? node)) {
						if (contentMatcher.StreamContainsText(te.DataStream, te.Length, cancellationToken)) {
							hits.Add(node.ToFileEntry(normArchive));
							if (hits.Count >= cap) {
								reachedCap = true;
								return;
							}
						}
					}
				}
				return;
			}

			ReaderOptions readerOpts = CreateSharpCompressReaderOptions();
			if (engine == ArchiveEngineKind.SharpCompressArchive) {
				using IArchive archive = ArchiveFactory.OpenArchive(fs, readerOpts);
				foreach (IArchiveEntry ae in archive.Entries) {
					if (cancellationToken.IsCancellationRequested || candidates.Count == 0) {
						return;
					}
					if (ae.IsDirectory || ae.IsEncrypted) {
						continue;
					}
					string aeInner = ExplorerLocation.NormalizeArchiveInnerPath(ae.Key);
					if (candidates.Remove(aeInner, out ArchiveFileNode? node)) {
						using Stream es = ae.OpenEntryStream();
						if (contentMatcher.StreamContainsText(es, ae.Size, cancellationToken)) {
							hits.Add(node.ToFileEntry(normArchive));
							if (hits.Count >= cap) {
								reachedCap = true;
								return;
							}
						}
					}
				}
			} else {
				using IReader reader = ReaderFactory.OpenReader(fs, readerOpts);
				while (reader.MoveToNextEntry()) {
					if (cancellationToken.IsCancellationRequested || candidates.Count == 0) {
						return;
					}
					if (reader.Entry.IsDirectory || reader.Entry.IsEncrypted) {
						continue;
					}
					string reInner = ExplorerLocation.NormalizeArchiveInnerPath(reader.Entry.Key);
					if (candidates.Remove(reInner, out ArchiveFileNode? node)) {
						using EntryStream es = reader.OpenEntryStream();
						if (contentMatcher.StreamContainsText(es, reader.Entry.Size, cancellationToken)) {
							hits.Add(node.ToFileEntry(normArchive));
							if (hits.Count >= cap) {
								reachedCap = true;
								return;
							}
						}
					}
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public bool TryEnumerateBranchEntries(
		ExplorerLocation rootLocation,
		int maxDepth,
		CancellationToken cancellationToken,
		out FileEntry[] entries,
		out int scannedDirectoryCount
	) {
		entries = [];
		scannedDirectoryCount = 0;

		if (!rootLocation.IsArchiveLocation) {
			return false;
		}

		if (!TryGetOrBuildCatalog(rootLocation.Path, cancellationToken, out ArchiveCatalog? catalog, out _, out _) || catalog is null) {
			return false;
		}

		string scopePrefix = ExplorerLocation.NormalizeArchiveInnerPath(rootLocation.Query);
		string childPrefix = scopePrefix.Length == 0 ? string.Empty : (scopePrefix + "/");
		List<FileEntry> collected = new(256);

		foreach (KeyValuePair<string, ArchiveDirNode> kv in catalog.Directories) {
			if (cancellationToken.IsCancellationRequested) {
				return false;
			}
			string dirPath = kv.Key;
			if (scopePrefix.Length > 0
				&& !string.Equals(dirPath, scopePrefix, StringComparison.OrdinalIgnoreCase)
				&& !dirPath.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			int dirRelativeDepth = 0;
			if (dirPath.Length > 0 && !string.Equals(dirPath, scopePrefix, StringComparison.OrdinalIgnoreCase)) {
				string relDir = scopePrefix.Length == 0 ? dirPath : dirPath[childPrefix.Length..];
				dirRelativeDepth = CountPathSegments(relDir);
				if (maxDepth > 0 && dirRelativeDepth > maxDepth) {
					continue;
				}
				scannedDirectoryCount++;
				collected.Add(kv.Value.ToFileEntry(rootLocation.Path));
			} else {
				scannedDirectoryCount++;
			}

			int fileRelativeDepth = dirRelativeDepth + 1;
			if (maxDepth > 0 && fileRelativeDepth > maxDepth) {
				continue;
			}

			foreach (ArchiveFileNode file in kv.Value.ChildFiles) {
				collected.Add(file.ToFileEntry(rootLocation.Path));
			}
		}

		entries = collected.ToArray();
		return true;
	}

	private static int CountPathSegments(string relativePath) {
		if (string.IsNullOrEmpty(relativePath)) {
			return 0;
		}
		int count = 1;
		for (int i = 0; i < relativePath.Length; i++) {
			if (relativePath[i] == '/') {
				count++;
			}
		}
		return count;
	}

	public byte[]? ReadEntryHeadBytes(
		string archiveLocalPath,
		string innerRelativePath,
		int maxBytesToRead,
		out long totalUncompressedBytes,
		out bool isTruncated,
		out string? errorMessage,
		CancellationToken cancellationToken = default
	) {
		totalUncompressedBytes = 0;
		isTruncated = false;
		errorMessage = null;

		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		string normInner = ExplorerLocation.NormalizeArchiveInnerPath(innerRelativePath);
		if (normArchive.Length == 0 || normInner.Length == 0) {
			errorMessage = AppStrings.Archive_Error_InvalidEntryPath;
			return null;
		}

		string extArchive = Win32FileSystemNative.ToExtendedLengthPath(normArchive);
		if (!File.Exists(extArchive)) {
			errorMessage = AppStrings.Archive_Error_FileNotFoundOrMoved;
			return null;
		}

		try {
			ArchiveEngineKind engine = DetectEngineKind(normArchive);
			using FileStream fs = new(extArchive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

			if (engine == ArchiveEngineKind.NativeZip) {
				using ZipArchive zip = new(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: LegacyFallbackEncoding);
				foreach (ZipArchiveEntry ze in zip.Entries) {
					cancellationToken.ThrowIfCancellationRequested();
					string zeInner = ExplorerLocation.NormalizeArchiveInnerPath(ze.FullName);
					if (string.Equals(zeInner, normInner, StringComparison.OrdinalIgnoreCase)) {
						totalUncompressedBytes = ze.Length;
						using Stream es = ze.Open();
						return ReadBoundedStream(es, maxBytesToRead, ze.Length, out isTruncated, cancellationToken);
					}
				}
				errorMessage = AppStrings.Archive_Error_EntryNotFound;
				return null;
			}

			if (engine == ArchiveEngineKind.NativeTar) {
				using Stream tarInput = OpenTarDecompressionStream(fs, normArchive);
				using TarReader tr = new(tarInput, leaveOpen: false);
				TarEntry? te;
				while ((te = tr.GetNextEntry(copyData: false)) is not null) {
					cancellationToken.ThrowIfCancellationRequested();
					string teInner = ExplorerLocation.NormalizeArchiveInnerPath(te.Name);
					if (string.Equals(teInner, normInner, StringComparison.OrdinalIgnoreCase)) {
						totalUncompressedBytes = te.Length;
						if (te.DataStream is null) {
							return [];
						}
						return ReadBoundedStream(te.DataStream, maxBytesToRead, te.Length, out isTruncated, cancellationToken);
					}
				}
				errorMessage = AppStrings.Archive_Error_EntryNotFound;
				return null;
			}

			ReaderOptions readerOpts = CreateSharpCompressReaderOptions();
			if (engine == ArchiveEngineKind.SharpCompressArchive) {
				using IArchive archive = ArchiveFactory.OpenArchive(fs, readerOpts);
				foreach (IArchiveEntry ae in archive.Entries) {
					cancellationToken.ThrowIfCancellationRequested();
					if (ae.IsDirectory) {
						continue;
					}
					string aeInner = ExplorerLocation.NormalizeArchiveInnerPath(ae.Key);
					if (string.Equals(aeInner, normInner, StringComparison.OrdinalIgnoreCase)) {
						if (ae.IsEncrypted) {
							errorMessage = AppStrings.Archive_Error_PasswordPreview;
							return null;
						}
						totalUncompressedBytes = ae.Size;
						using Stream es = ae.OpenEntryStream();
						return ReadBoundedStream(es, maxBytesToRead, ae.Size, out isTruncated, cancellationToken);
					}
				}
			} else {
				using IReader reader = ReaderFactory.OpenReader(fs, readerOpts);
				while (reader.MoveToNextEntry()) {
					cancellationToken.ThrowIfCancellationRequested();
					if (reader.Entry.IsDirectory) {
						continue;
					}
					string reInner = ExplorerLocation.NormalizeArchiveInnerPath(reader.Entry.Key);
					if (string.Equals(reInner, normInner, StringComparison.OrdinalIgnoreCase)) {
						if (reader.Entry.IsEncrypted) {
							errorMessage = AppStrings.Archive_Error_PasswordPreview;
							return null;
						}
						totalUncompressedBytes = reader.Entry.Size;
						using EntryStream es = reader.OpenEntryStream();
						return ReadBoundedStream(es, maxBytesToRead, reader.Entry.Size, out isTruncated, cancellationToken);
					}
				}
			}

			errorMessage = AppStrings.Archive_Error_EntryNotFound;
			return null;
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Archive_Error_ReadEntryFailedFormat), "Failed to read archive entry: {0}", ex.Message);
			return null;
		}
	}

	public Task<ArchiveExtractResult> ExtractItemsToDirectoryAsync(
		string archiveLocalPath,
		IReadOnlyList<string>? selectedInnerPaths,
		string destinationDirectory,
		string? baseInnerFolderToStrip = null,
		CancellationToken cancellationToken = default,
		ArchiveExtractOptions? options = null
	) => Task.Run(
			() => ExtractItemsToDirectoryCore(archiveLocalPath, selectedInnerPaths, destinationDirectory, baseInnerFolderToStrip, cancellationToken, options),
			cancellationToken
		);

	public async Task<string?> ExtractSingleFileForExternalOpenAsync(
		string archiveLocalPath,
		string innerRelativePath,
		CancellationToken cancellationToken = default
	) {
		string normInner = ExplorerLocation.NormalizeArchiveInnerPath(innerRelativePath);
		if (normInner.Length == 0) {
			return null;
		}

		string sessionRoot = Path.Combine(
			Path.GetTempPath(),
			"SimpleFileExplorer",
			"ArchiveOpen",
			$"P{Environment.ProcessId}_{Guid.NewGuid().ToString("N")[..8]}"
		);
		RegisterTempDirectory(sessionRoot);
		_ = Directory.CreateDirectory(sessionRoot);

		string? parentInner = null;
		int lastSlash = normInner.LastIndexOf('/');
		if (lastSlash > 0) {
			parentInner = normInner[..lastSlash];
		}

		ArchiveExtractResult res = await ExtractItemsToDirectoryAsync(
			archiveLocalPath,
			[normInner],
			sessionRoot,
			baseInnerFolderToStrip: parentInner,
			cancellationToken: cancellationToken
		).ConfigureAwait(false);

		if (!res.IsSuccess || res.CreatedTopLevelPaths.Count == 0) {
			return null;
		}
		return res.CreatedTopLevelPaths[0];
	}

	public string? StageEntriesToTempForDragDrop(
		string archiveLocalPath,
		IReadOnlyList<string> selectedInnerPaths,
		string? currentInnerFolder,
		out IReadOnlyList<string> stagedFilePaths
	) {
		stagedFilePaths = [];
		if (selectedInnerPaths is null || selectedInnerPaths.Count == 0) {
			return null;
		}

		string stageDir = Path.Combine(
			Path.GetTempPath(),
			"SimpleFileExplorer",
			"DragOut",
			$"P{Environment.ProcessId}_{Guid.NewGuid().ToString("N")[..8]}"
		);
		RegisterTempDirectory(stageDir);
		_ = Directory.CreateDirectory(stageDir);

		ArchiveExtractResult res = ExtractItemsToDirectoryCore(
			archiveLocalPath,
			selectedInnerPaths,
			stageDir,
			baseInnerFolderToStrip: currentInnerFolder,
			cancellationToken: CancellationToken.None
		);

		if (!res.IsSuccess || res.CreatedTopLevelPaths.Count == 0) {
			return null;
		}

		stagedFilePaths = res.CreatedTopLevelPaths;
		return stageDir;
	}

	public void CleanupStagedTempDirectories() {
		List<string> snapshot;
		lock (tempStagingGate) {
			snapshot = [.. stagedTempDirectories];
			stagedTempDirectories.Clear();
		}

		foreach (string dir in snapshot) {
			try {
				if (Directory.Exists(dir)) {
					Directory.Delete(dir, recursive: true);
				}
			} catch (Exception ex) {
				AppLogger.Warn(AppLogCategory.Archive, $"Failed to clean up staged archive temp dir: \"{dir}\"", ex);
			}
		}
		if (snapshot.Count > 0) {
			AppLogger.Debug(AppLogCategory.Archive, $"Cleaned up {snapshot.Count} staged archive temp dir(s)");
		}
	}

	private void RegisterTempDirectory(string dir) {
		lock (tempStagingGate) {
			_ = stagedTempDirectories.Add(dir);
		}
	}

	private static ArchiveExtractResult ExtractItemsToDirectoryCore(
		string archiveLocalPath,
		IReadOnlyList<string>? selectedInnerPaths,
		string destinationDirectory,
		string? baseInnerFolderToStrip,
		CancellationToken cancellationToken,
		ArchiveExtractOptions? options = null
	) {
		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		string normDest = ExplorerLocation.NormalizeLocalPath(destinationDirectory);
		if (normArchive.Length == 0 || normDest.Length == 0) {
			return ArchiveExtractResult.Fail(AppStrings.Archive_Error_InvalidExtractPaths);
		}

		string extArchive = Win32FileSystemNative.ToExtendedLengthPath(normArchive);
		if (!File.Exists(extArchive)) {
			return ArchiveExtractResult.Fail(LocalizationManager.Format(nameof(AppStrings.Archive_Error_NotFoundFormat), "Archive does not exist: {0}", normArchive));
		}

		_ = Directory.CreateDirectory(Win32FileSystemNative.ToExtendedLengthPath(normDest));
		string destRootWithSep = normDest.EndsWith('\\') ? normDest : (normDest + "\\");

		bool extractAll = selectedInnerPaths is null || selectedInnerPaths.Count == 0;
		List<string> normalizedFilters = [];
		if (!extractAll && selectedInnerPaths is not null) {
			foreach (string raw in selectedInnerPaths) {
				string clean = ExplorerLocation.NormalizeArchiveInnerPath(raw);
				if (clean.Length > 0) {
					normalizedFilters.Add(clean);
				}
			}
			if (normalizedFilters.Count == 0) {
				extractAll = true;
			}
		}

		string stripPrefix = ExplorerLocation.NormalizeArchiveInnerPath(baseInnerFolderToStrip);
		string stripWithSlash = stripPrefix.Length > 0 ? (stripPrefix + "/") : string.Empty;

		HashSet<string> topLevelCreated = new(StringComparer.OrdinalIgnoreCase);
		int extractedFileCount = 0;
		int skippedFileCount = 0;
		int renamedFileCount = 0;
		int completedFileCount = 0;
		int totalFileCount = Math.Max(0, options?.ExpectedTotalFileCount ?? 0);
		long extractedBytes = 0L;
		long totalBytes = Math.Max(0L, options?.ExpectedTotalBytes ?? 0L);

		ArchiveExtractConflictPolicy activePolicy = options?.ConflictPolicy ?? ArchiveExtractConflictPolicy.OverwriteAll;
		IProgress<ArchiveExtractProgress>? progress = options?.Progress;
		long lastProgressTicks = 0L;
		long minProgressIntervalTicks = Stopwatch.Frequency / 20; // ~50ms 节流
		string currentEntryDisplay = string.Empty;

		void ReportProgress(bool force) {
			if (progress is null) {
				return;
			}
			long now = Stopwatch.GetTimestamp();
			if (!force && (now - lastProgressTicks) < minProgressIntervalTicks) {
				return;
			}
			lastProgressTicks = now;
			progress.Report(new ArchiveExtractProgress(
				CompletedFileCount: completedFileCount,
				TotalFileCount: Math.Max(totalFileCount, completedFileCount),
				ExtractedBytes: extractedBytes,
				TotalBytes: Math.Max(totalBytes, extractedBytes),
				CurrentEntryRelativePath: currentEntryDisplay
			));
		}

		bool MatchesSelection(string entryInner) {
			if (extractAll) {
				return true;
			}
			foreach (string f in normalizedFilters) {
				if (string.Equals(entryInner, f, StringComparison.OrdinalIgnoreCase)
					|| entryInner.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase)) {
					return true;
				}
			}
			return false;
		}

		bool TryMapSafeDestination(string entryInner, out string fullDestPath, out string relativeDisplay) {
			fullDestPath = string.Empty;
			relativeDisplay = string.Empty;
			string relativeInner = entryInner;
			if (stripWithSlash.Length > 0 && relativeInner.StartsWith(stripWithSlash, StringComparison.OrdinalIgnoreCase)) {
				relativeInner = relativeInner[stripWithSlash.Length..];
			}
			if (relativeInner.Length == 0) {
				return false;
			}

			string winRel = relativeInner.Replace('/', '\\');
			string candidate = Path.GetFullPath(Path.Combine(normDest, winRel));
			if (!candidate.StartsWith(destRootWithSep, StringComparison.OrdinalIgnoreCase)) {
				// 严格阻断 Zip-Slip (../) 目录逃逸
				return false;
			}

			fullDestPath = candidate;
			relativeDisplay = winRel;
			int firstSep = relativeInner.IndexOf('/');
			string topLeaf = firstSep > 0 ? relativeInner[..firstSep] : relativeInner;
			_ = topLevelCreated.Add(Path.Combine(normDest, topLeaf));
			return true;
		}

		bool TryResolveFileTarget(
			string relativeDisplay,
			ref string targetPath,
			long incomingSize,
			DateTime? incomingModified,
			out bool shouldSkip
		) {
			shouldSkip = false;
			string extCandidate = Win32FileSystemNative.ToExtendedLengthPath(targetPath);
			if (!File.Exists(extCandidate)) {
				return true;
			}

			ArchiveExtractConflictResolution chosen;
			if (activePolicy == ArchiveExtractConflictPolicy.OverwriteAll) {
				chosen = ArchiveExtractConflictResolution.Overwrite;
			} else if (activePolicy == ArchiveExtractConflictPolicy.SkipAll) {
				chosen = ArchiveExtractConflictResolution.Skip;
			} else if (activePolicy == ArchiveExtractConflictPolicy.AutoRenameAll) {
				chosen = ArchiveExtractConflictResolution.AutoRename;
			} else if (options?.ConflictResolver is not null) {
				FileInfo existingInfo = new(extCandidate);
				ArchiveExtractConflictPrompt prompt = new(
					RelativeInnerPath: relativeDisplay,
					DestinationPath: targetPath,
					ExistingSizeBytes: existingInfo.Exists ? existingInfo.Length : 0L,
					ExistingModifiedLocal: existingInfo.Exists ? existingInfo.LastWriteTime : DateTime.MinValue,
					IncomingSizeBytes: Math.Max(0L, incomingSize),
					IncomingModifiedLocal: incomingModified
				);
				ArchiveExtractConflictDecision decision = options.ConflictResolver(prompt, cancellationToken).GetAwaiter().GetResult();
				chosen = decision.Resolution;
				if (decision.ApplyToAll) {
					activePolicy = chosen switch {
						ArchiveExtractConflictResolution.Overwrite => ArchiveExtractConflictPolicy.OverwriteAll,
						ArchiveExtractConflictResolution.Skip => ArchiveExtractConflictPolicy.SkipAll,
						ArchiveExtractConflictResolution.AutoRename => ArchiveExtractConflictPolicy.AutoRenameAll,
						_ => activePolicy,
					};
				}
			} else {
				chosen = ArchiveExtractConflictResolution.Overwrite;
			}

			if (chosen == ArchiveExtractConflictResolution.Cancel) {
				throw new OperationCanceledException(cancellationToken);
			}
			if (chosen == ArchiveExtractConflictResolution.Skip) {
				shouldSkip = true;
				skippedFileCount++;
				completedFileCount++;
				extractedBytes += Math.Max(0L, incomingSize);
				ReportProgress(force: false);
				return true;
			}
			if (chosen == ArchiveExtractConflictResolution.AutoRename) {
				string renamed = GenerateUniqueDestinationPath(targetPath);
				targetPath = renamed;
				renamedFileCount++;
				string? relRenamed = Path.GetRelativePath(normDest, renamed);
				if (!string.IsNullOrEmpty(relRenamed)) {
					int sep = relRenamed.IndexOf('\\');
					string topLeaf = sep > 0 ? relRenamed[..sep] : relRenamed;
					_ = topLevelCreated.Add(Path.Combine(normDest, topLeaf));
				}
			}
			return true;
		}

		void ExtractSingleFileEntry(
			Stream? srcStream,
			string relativeDisplay,
			string initialTargetPath,
			long incomingSize,
			DateTime? modifiedLocalTime
		) {
			currentEntryDisplay = relativeDisplay;
			string finalTarget = initialTargetPath;
			_ = TryResolveFileTarget(relativeDisplay, ref finalTarget, incomingSize, modifiedLocalTime, out bool shouldSkip);
			if (shouldSkip) {
				return;
			}

			ReportProgress(force: false);
			WriteStreamToFile(
				srcStream,
				finalTarget,
				modifiedLocalTime,
				cancellationToken,
				deltaBytes => {
					extractedBytes += deltaBytes;
					ReportProgress(force: false);
				}
			);
			extractedFileCount++;
			completedFileCount++;
			ReportProgress(force: false);
		}

		try {
			ArchiveEngineKind engine = DetectEngineKind(normArchive);
			using FileStream fs = new(extArchive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

			if (engine == ArchiveEngineKind.NativeZip) {
				using ZipArchive zip = new(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: LegacyFallbackEncoding);
				if (totalFileCount <= 0 && progress is not null) {
					int countSum = 0;
					long byteSum = 0L;
					foreach (ZipArchiveEntry zeScan in zip.Entries) {
						if (zeScan.FullName.EndsWith('/') || zeScan.FullName.EndsWith('\\')) {
							continue;
						}
						string innerScan = ExplorerLocation.NormalizeArchiveInnerPath(zeScan.FullName);
						if (innerScan.Length > 0 && MatchesSelection(innerScan)) {
							countSum++;
							byteSum += Math.Max(0L, zeScan.Length);
						}
					}
					totalFileCount = countSum;
					totalBytes = byteSum;
				}

				ReportProgress(force: true);
				foreach (ZipArchiveEntry ze in zip.Entries) {
					cancellationToken.ThrowIfCancellationRequested();
					bool isDir = ze.FullName.EndsWith('/') || ze.FullName.EndsWith('\\');
					string inner = ExplorerLocation.NormalizeArchiveInnerPath(ze.FullName);
					if (inner.Length == 0 || !MatchesSelection(inner)) {
						continue;
					}
					if (!TryMapSafeDestination(inner, out string targetPath, out string relDisplay)) {
						continue;
					}

					if (isDir) {
						_ = Directory.CreateDirectory(Win32FileSystemNative.ToExtendedLengthPath(targetPath));
					} else {
						using Stream srcStream = ze.Open();
						ExtractSingleFileEntry(srcStream, relDisplay, targetPath, ze.Length, ze.LastWriteTime.LocalDateTime);
					}
				}
			} else if (engine == ArchiveEngineKind.NativeTar) {
				using Stream tarInput = OpenTarDecompressionStream(fs, normArchive);
				using TarReader tr = new(tarInput, leaveOpen: false);
				ReportProgress(force: true);
				TarEntry? te;
				while ((te = tr.GetNextEntry(copyData: false)) is not null) {
					cancellationToken.ThrowIfCancellationRequested();
					bool isDir = te.EntryType == TarEntryType.Directory;
					string inner = ExplorerLocation.NormalizeArchiveInnerPath(te.Name);
					if (inner.Length == 0 || !MatchesSelection(inner)) {
						continue;
					}
					if (!TryMapSafeDestination(inner, out string targetPath, out string relDisplay)) {
						continue;
					}

					if (isDir) {
						_ = Directory.CreateDirectory(Win32FileSystemNative.ToExtendedLengthPath(targetPath));
					} else if (te.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile) {
						ExtractSingleFileEntry(te.DataStream, relDisplay, targetPath, te.Length, te.ModificationTime.LocalDateTime);
					}
				}
			} else if (engine == ArchiveEngineKind.SharpCompressArchive) {
				using IArchive archive = ArchiveFactory.OpenArchive(fs, CreateSharpCompressReaderOptions());
				using IReader reader = archive.ExtractAllEntries();
				ReportProgress(force: true);
				while (reader.MoveToNextEntry()) {
					cancellationToken.ThrowIfCancellationRequested();
					IEntry entry = reader.Entry;
					string inner = ExplorerLocation.NormalizeArchiveInnerPath(entry.Key);
					if (inner.Length == 0 || !MatchesSelection(inner)) {
						continue;
					}
					if (entry.IsEncrypted) {
						return ArchiveExtractResult.Fail(AppStrings.Archive_Error_PasswordExtract);
					}
					if (!TryMapSafeDestination(inner, out string targetPath, out string relDisplay)) {
						continue;
					}

					if (entry.IsDirectory) {
						_ = Directory.CreateDirectory(Win32FileSystemNative.ToExtendedLengthPath(targetPath));
					} else {
						using EntryStream es = reader.OpenEntryStream();
						ExtractSingleFileEntry(es, relDisplay, targetPath, entry.Size, entry.LastModifiedTime);
					}
				}
			} else {
				using IReader reader = ReaderFactory.OpenReader(fs, CreateSharpCompressReaderOptions());
				ReportProgress(force: true);
				while (reader.MoveToNextEntry()) {
					cancellationToken.ThrowIfCancellationRequested();
					IEntry entry = reader.Entry;
					string inner = ExplorerLocation.NormalizeArchiveInnerPath(entry.Key);
					if (inner.Length == 0 || !MatchesSelection(inner)) {
						continue;
					}
					if (entry.IsEncrypted) {
						return ArchiveExtractResult.Fail(AppStrings.Archive_Error_PasswordExtract);
					}
					if (!TryMapSafeDestination(inner, out string targetPath, out string relDisplay)) {
						continue;
					}

					if (entry.IsDirectory) {
						_ = Directory.CreateDirectory(Win32FileSystemNative.ToExtendedLengthPath(targetPath));
					} else {
						using EntryStream es = reader.OpenEntryStream();
						ExtractSingleFileEntry(es, relDisplay, targetPath, entry.Size, entry.LastModifiedTime);
					}
				}
			}

			ReportProgress(force: true);
			return new ArchiveExtractResult(
				IsSuccess: true,
				ExtractedFileCount: extractedFileCount,
				DestinationDirectory: normDest,
				CreatedTopLevelPaths: [.. topLevelCreated],
				ErrorMessage: null,
				IsCancelled: false,
				SkippedFileCount: skippedFileCount,
				RenamedFileCount: renamedFileCount
			);
		} catch (OperationCanceledException) {
			return new ArchiveExtractResult(
				IsSuccess: false,
				ExtractedFileCount: extractedFileCount,
				DestinationDirectory: normDest,
				CreatedTopLevelPaths: [.. topLevelCreated],
				ErrorMessage: AppStrings.Archive_Error_ExtractCancelled,
				IsCancelled: true,
				SkippedFileCount: skippedFileCount,
				RenamedFileCount: renamedFileCount
			);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return ArchiveExtractResult.Fail(LocalizationManager.Format(nameof(AppStrings.Archive_Error_ExtractFailedFormat), "Extraction failed: {0}", ex.Message));
		}
	}

	internal static string GenerateUniqueDestinationPath(string targetLocalPath) {
		string dir = Path.GetDirectoryName(targetLocalPath) ?? string.Empty;
		string stem = Path.GetFileNameWithoutExtension(targetLocalPath);
		string ext = Path.GetExtension(targetLocalPath);
		for (int index = 2; index < 100_000; index++) {
			string candidate = Path.Combine(dir, $"{stem} ({index}){ext}");
			if (!File.Exists(Win32FileSystemNative.ToExtendedLengthPath(candidate))
				&& !Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(candidate))) {
				return candidate;
			}
		}
		return Path.Combine(dir, $"{stem}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
	}

	private static void WriteStreamToFile(
		Stream? source,
		string targetLocalPath,
		DateTime? modifiedLocalTime,
		CancellationToken cancellationToken,
		Action<int>? onChunkWritten = null
	) {
		string extTarget = Win32FileSystemNative.ToExtendedLengthPath(targetLocalPath);
		string? parentDir = Path.GetDirectoryName(extTarget);
		if (!string.IsNullOrEmpty(parentDir)) {
			_ = Directory.CreateDirectory(parentDir);
		}

		bool completed = false;
		try {
			using (FileStream outFs = new(extTarget, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536)) {
				if (source is not null) {
					byte[] buf = new byte[65536];
					int read;
					while ((read = source.Read(buf, 0, buf.Length)) > 0) {
						cancellationToken.ThrowIfCancellationRequested();
						outFs.Write(buf, 0, read);
						onChunkWritten?.Invoke(read);
					}
				}
			}
			completed = true;
		} finally {
			if (!completed) {
				try {
					if (File.Exists(extTarget)) {
						File.Delete(extTarget);
					}
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		}

		if (modifiedLocalTime is DateTime dt && dt.Year >= 1980 && dt.Year <= 2100) {
			try {
				File.SetLastWriteTime(extTarget, dt);
			} catch {
			}
		}
	}

	private static byte[] ReadBoundedStream(
		Stream stream,
		int maxBytes,
		long knownLength,
		out bool isTruncated,
		CancellationToken cancellationToken
	) {
		int cap = Math.Max(1, maxBytes);
		int initialCap = knownLength > 0 ? (int)Math.Min(knownLength, Math.Min(cap, 262144)) : Math.Min(cap, 65536);
		using MemoryStream ms = new(initialCap);
		byte[] chunk = new byte[32768];
		int remaining = cap;

		while (remaining > 0) {
			cancellationToken.ThrowIfCancellationRequested();
			int n = stream.Read(chunk, 0, Math.Min(chunk.Length, remaining));
			if (n <= 0) {
				isTruncated = false;
				return ms.ToArray();
			}
			ms.Write(chunk, 0, n);
			remaining -= n;
		}

		// 再试探读 1 字节判断是否被截断
		int probe = stream.Read(chunk, 0, 1);
		isTruncated = probe > 0 || (knownLength > cap);
		return ms.ToArray();
	}

	private bool TryGetOrBuildCatalog(
		string archiveLocalPath,
		CancellationToken cancellationToken,
		out ArchiveCatalog? catalog,
		out DirectoryLoadStatus failStatus,
		out string? errorMessage
	) {
		catalog = null;
		failStatus = DirectoryLoadStatus.Error;
		errorMessage = null;

		string normArchive = ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		if (normArchive.Length == 0) {
			failStatus = DirectoryLoadStatus.NotFound;
			errorMessage = AppStrings.Archive_Error_EmptyPath;
			return false;
		}

		string extArchive = Win32FileSystemNative.ToExtendedLengthPath(normArchive);
		FileInfo fi = new(extArchive);
		if (!fi.Exists) {
			failStatus = DirectoryLoadStatus.NotFound;
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Archive_Error_FileNotFoundFormat), "Archive not found: {0}", normArchive);
			return false;
		}

		long modTicks = fi.LastWriteTimeUtc.Ticks;
		long fileSize = fi.Length;

		lock (cacheGate) {
			for (int i = 0; i < catalogCache.Count; i++) {
				CachedCatalogSlot slot = catalogCache[i];
				if (string.Equals(slot.ArchivePath, normArchive, StringComparison.OrdinalIgnoreCase)
					&& slot.ModifiedUtcTicks == modTicks
					&& slot.ArchiveFileBytes == fileSize) {
					if (i > 0) {
						catalogCache.RemoveAt(i);
						catalogCache.Insert(0, slot);
					}
					catalog = slot.Catalog;
					failStatus = DirectoryLoadStatus.Success;
					return true;
				}
			}
		}

		try {
			Stopwatch catSw = Stopwatch.StartNew();
			ArchiveCatalog built = BuildCatalogFromDisk(normArchive, extArchive, fi.LastWriteTime, cancellationToken);
			lock (cacheGate) {
				catalogCache.RemoveAll(s => string.Equals(s.ArchivePath, normArchive, StringComparison.OrdinalIgnoreCase));
				if (catalogCache.Count >= MaxCachedCatalogs) {
					catalogCache.RemoveAt(catalogCache.Count - 1);
				}
				catalogCache.Insert(0, new CachedCatalogSlot(normArchive, modTicks, fileSize, built));
			}

			AppLogger.Info(
				AppLogCategory.Archive,
				$"Parsed archive directory tree: \"{normArchive}\" ({fileSize:N0} bytes) -> dirs={built.Directories.Count}, elapsed={catSw.Elapsed.TotalMilliseconds:F1} ms"
			);

			catalog = built;
			failStatus = DirectoryLoadStatus.Success;
			return true;
		} catch (OperationCanceledException) {
			failStatus = DirectoryLoadStatus.Cancelled;
			errorMessage = AppStrings.Archive_Error_Cancelled;
			return false;
		} catch (UnauthorizedAccessException ex) {
			AppLogger.Error(AppLogCategory.Archive, "ArchiveAccessDenied", ex, $"Access denied reading archive: {normArchive}");
			failStatus = DirectoryLoadStatus.AccessDenied;
			errorMessage = LocalizationManager.Format(nameof(AppStrings.Archive_Error_AccessDeniedFormat), "Access denied reading archive: {0}", ex.Message);
			return false;
		} catch (Exception ex) {
			bool encryptedHint = ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
				|| ex.Message.Contains("crypt", StringComparison.OrdinalIgnoreCase);
			if (encryptedHint) {
				AppLogger.Warn(AppLogCategory.Archive, $"Archive is password-protected and cannot be browsed directly: \"{normArchive}\"", ex);
			} else {
				AppLogger.Error(AppLogCategory.Archive, "ArchiveParseError", ex, $"Failed to parse archive: {normArchive}");
			}
			failStatus = encryptedHint ? DirectoryLoadStatus.AccessDenied : DirectoryLoadStatus.Error;
			errorMessage = encryptedHint
				? AppStrings.Archive_Error_PasswordBrowse
				: LocalizationManager.Format(nameof(AppStrings.Archive_Error_ParseFailedFormat), "Failed to parse archive structure: {0}", ex.Message);
			return false;
		}
	}

	private static ArchiveCatalog BuildCatalogFromDisk(
		string normArchive,
		string extArchive,
		DateTime archiveFallbackTime,
		CancellationToken cancellationToken
	) {
		using FileStream fs = new(extArchive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		return BuildCatalogFromStream(fs, normArchive, archiveFallbackTime, cancellationToken);
	}

	private static ArchiveCatalog BuildCatalogFromStream(
		Stream fs,
		string normArchive,
		DateTime archiveFallbackTime,
		CancellationToken cancellationToken
	) {
		ArchiveCatalog catalog = new(archiveFallbackTime);
		ArchiveEngineKind engine = DetectEngineKind(normArchive);

		if (engine == ArchiveEngineKind.NativeZip) {
			using ZipArchive zip = new(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: LegacyFallbackEncoding);
			foreach (ZipArchiveEntry ze in zip.Entries) {
				cancellationToken.ThrowIfCancellationRequested();
				bool isDir = ze.FullName.EndsWith('/') || ze.FullName.EndsWith('\\');
				string inner = ExplorerLocation.NormalizeArchiveInnerPath(ze.FullName);
				if (inner.Length == 0) {
					continue;
				}
				DateTime modTime = ze.LastWriteTime.Year >= 1980 ? ze.LastWriteTime.LocalDateTime : archiveFallbackTime;
				if (isDir) {
					_ = catalog.EnsureDirectory(inner, modTime);
				} else {
					catalog.AddFile(inner, ze.Length, modTime, isEncrypted: ze.IsEncrypted);
				}
			}
		} else if (engine == ArchiveEngineKind.NativeTar) {
			using Stream tarInput = OpenTarDecompressionStream(fs, normArchive);
			using TarReader tr = new(tarInput, leaveOpen: false);
			TarEntry? te;
			while ((te = tr.GetNextEntry(copyData: false)) is not null) {
				cancellationToken.ThrowIfCancellationRequested();
				string inner = ExplorerLocation.NormalizeArchiveInnerPath(te.Name);
				if (inner.Length == 0) {
					continue;
				}
				DateTime modTime = te.ModificationTime.Year >= 1971 ? te.ModificationTime.LocalDateTime : archiveFallbackTime;
				if (te.EntryType == TarEntryType.Directory) {
					_ = catalog.EnsureDirectory(inner, modTime);
				} else if (te.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.SymbolicLink or TarEntryType.HardLink) {
					catalog.AddFile(inner, te.Length, modTime, isEncrypted: false);
				}
			}
		} else if (engine == ArchiveEngineKind.SharpCompressArchive) {
			using IArchive archive = ArchiveFactory.OpenArchive(fs, CreateSharpCompressReaderOptions());
			foreach (IArchiveEntry ae in archive.Entries) {
				cancellationToken.ThrowIfCancellationRequested();
				string inner = ExplorerLocation.NormalizeArchiveInnerPath(ae.Key);
				if (inner.Length == 0) {
					continue;
				}
				DateTime modTime = ae.LastModifiedTime ?? archiveFallbackTime;
				if (ae.IsDirectory) {
					_ = catalog.EnsureDirectory(inner, modTime);
				} else {
					catalog.AddFile(inner, ae.Size, modTime, ae.IsEncrypted);
				}
			}
		} else {
			using IReader reader = ReaderFactory.OpenReader(fs, CreateSharpCompressReaderOptions());
			while (reader.MoveToNextEntry()) {
				cancellationToken.ThrowIfCancellationRequested();
				IEntry re = reader.Entry;
				string inner = ExplorerLocation.NormalizeArchiveInnerPath(re.Key);
				if (inner.Length == 0) {
					continue;
				}
				DateTime modTime = re.LastModifiedTime ?? archiveFallbackTime;
				if (re.IsDirectory) {
					_ = catalog.EnsureDirectory(inner, modTime);
				} else {
					catalog.AddFile(inner, re.Size, modTime, re.IsEncrypted);
				}
			}
		}

		catalog.FinalizeDirectoryRollups();
		return catalog;
	}

	private static ReaderOptions CreateSharpCompressReaderOptions() {
		ArchiveEncoding archEnc = new() {
			Default = LegacyFallbackEncoding,
		};
		return new ReaderOptions {
			ArchiveEncoding = archEnc,
			LeaveStreamOpen = false,
		};
	}

	private static Stream OpenTarDecompressionStream(Stream rawFs, string normArchivePath) {
		if (normArchivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
			|| normArchivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) {
			return new GZipStream(rawFs, CompressionMode.Decompress, leaveOpen: false);
		}
		return rawFs;
	}

	private static ArchiveEngineKind DetectEngineKind(string normArchivePath) {
		if (normArchivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
			|| normArchivePath.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) {
			return ArchiveEngineKind.NativeZip;
		}
		if (normArchivePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
			|| normArchivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
			|| normArchivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) {
			return ArchiveEngineKind.NativeTar;
		}
		if (normArchivePath.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
			|| normArchivePath.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) {
			return ArchiveEngineKind.SharpCompressArchive;
		}
		return ArchiveEngineKind.SharpCompressReader;
	}

	private enum ArchiveEngineKind : byte {
		NativeZip = 0,
		NativeTar = 1,
		SharpCompressArchive = 2,
		SharpCompressReader = 3,
	}

	private sealed record CachedCatalogSlot(
		string ArchivePath,
		long ModifiedUtcTicks,
		long ArchiveFileBytes,
		ArchiveCatalog Catalog
	);

	private sealed class ArchiveCatalog {
		private readonly DateTime defaultTimestamp;

		public Dictionary<string, ArchiveDirNode> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);

		public bool HasEncryptedEntries { get; set; }

		public ArchiveCatalog(DateTime defaultTimestamp) {
			this.defaultTimestamp = defaultTimestamp;
			Directories[string.Empty] = new ArchiveDirNode(string.Empty, string.Empty, defaultTimestamp, depth: 0);
		}

		public ArchiveDirNode EnsureDirectory(string normalizedInnerDir, DateTime modifiedTime) {
			if (Directories.TryGetValue(normalizedInnerDir, out ArchiveDirNode? existing)) {
				return existing;
			}

			int slash = normalizedInnerDir.LastIndexOf('/');
			string parentInner = slash > 0 ? normalizedInnerDir[..slash] : string.Empty;
			string leafName = slash > 0 ? normalizedInnerDir[(slash + 1)..] : normalizedInnerDir;

			ArchiveDirNode parentNode = EnsureDirectory(parentInner, defaultTimestamp);
			ArchiveDirNode created = new(leafName, normalizedInnerDir, modifiedTime, parentNode.Depth + 1);
			Directories[normalizedInnerDir] = created;
			parentNode.ChildDirectories.Add(created);
			return created;
		}

		public void AddFile(string normalizedInnerFile, long uncompressedBytes, DateTime modifiedTime, bool isEncrypted) {
			int slash = normalizedInnerFile.LastIndexOf('/');
			string parentInner = slash > 0 ? normalizedInnerFile[..slash] : string.Empty;
			string fileName = slash > 0 ? normalizedInnerFile[(slash + 1)..] : normalizedInnerFile;
			if (fileName.Length == 0) {
				return;
			}

			ArchiveDirNode parentNode = EnsureDirectory(parentInner, defaultTimestamp);
			if (parentNode.ChildFileNameSet.Add(fileName)) {
				if (isEncrypted) {
					HasEncryptedEntries = true;
				}
				parentNode.ChildFiles.Add(new ArchiveFileNode(
					Name: fileName,
					InnerPath: normalizedInnerFile,
					UncompressedSize: Math.Max(0L, uncompressedBytes),
					ModifiedTime: modifiedTime,
					IsEncrypted: isEncrypted
				));
			}
		}

		public void FinalizeDirectoryRollups() {
			List<ArchiveDirNode> allDirs = [.. Directories.Values];
			allDirs.Sort(static (a, b) => b.Depth.CompareTo(a.Depth));

			foreach (ArchiveDirNode dir in allDirs) {
				long totalBytes = 0;
				long fileCount = dir.ChildFiles.Count;
				long dirCount = dir.ChildDirectories.Count;

				foreach (ArchiveFileNode f in dir.ChildFiles) {
					totalBytes += f.UncompressedSize;
				}
				foreach (ArchiveDirNode sub in dir.ChildDirectories) {
					totalBytes += sub.RecursiveBytes;
					fileCount += sub.RecursiveFileCount;
					dirCount += sub.RecursiveDirCount;
				}

				dir.RecursiveBytes = totalBytes;
				dir.RecursiveFileCount = fileCount;
				dir.RecursiveDirCount = dirCount;
			}
		}
	}

	private sealed class ArchiveDirNode {
		public string Name { get; }
		public string InnerPath { get; }
		public DateTime ModifiedTime { get; }
		public int Depth { get; }
		public List<ArchiveDirNode> ChildDirectories { get; } = [];
		public List<ArchiveFileNode> ChildFiles { get; } = [];
		public HashSet<string> ChildFileNameSet { get; } = new(StringComparer.OrdinalIgnoreCase);
		public long RecursiveBytes { get; set; }
		public long RecursiveFileCount { get; set; }
		public long RecursiveDirCount { get; set; }

		public ArchiveDirNode(string name, string innerPath, DateTime modifiedTime, int depth) {
			Name = name;
			InnerPath = innerPath;
			ModifiedTime = modifiedTime;
			Depth = depth;
		}

		public FileEntry ToFileEntry(string archiveLocalPath) => new(
				Name: Name,
				FullPath: ExplorerLocation.FormatArchiveVirtualPath(archiveLocalPath, InnerPath),
				Extension: string.Empty,
				Kind: FileEntryKind.Directory,
				Attributes: FileAttributes.Directory | FileAttributes.ReadOnly,
				SizeBytes: RecursiveBytes,
				ModifiedTime: ModifiedTime,
				CreatedTime: ModifiedTime
			);
	}

	private sealed record ArchiveFileNode(
		string Name,
		string InnerPath,
		long UncompressedSize,
		DateTime ModifiedTime,
		bool IsEncrypted
	) {
		public FileEntry ToFileEntry(string archiveLocalPath) {
			FileAttributes attrs = FileAttributes.ReadOnly | FileAttributes.Archive;
			if (IsEncrypted) {
				attrs |= FileAttributes.Encrypted;
			}
			return new FileEntry(
				Name: Name,
				FullPath: ExplorerLocation.FormatArchiveVirtualPath(archiveLocalPath, InnerPath),
				Extension: FileEntry.ExtractNormalizedExtension(Name),
				Kind: FileEntryKind.File,
				Attributes: attrs,
				SizeBytes: UncompressedSize,
				ModifiedTime: ModifiedTime,
				CreatedTime: ModifiedTime
			);
		}
	}
}

public sealed record ArchiveBannerInfo(
	string ArchiveLocalPath,
	string ArchiveFileName,
	string FormatLabel,
	long CompressedBytes,
	long UncompressedBytes,
	int FileCount,
	int DirectoryCount,
	bool HasEncryptedEntries,
	bool IsReadOnlyFile = false
);

public sealed record ArchiveTopLevelPreviewItem(
	string Name,
	bool IsDirectory,
	long SizeBytes,
	long ChildItemCount
);

public sealed record ArchiveExtractPreviewInfo(
	string ArchiveLocalPath,
	string ArchiveFileName,
	string FormatLabel,
	long CompressedBytes,
	long UncompressedBytes,
	int TotalFileCount,
	int TotalDirectoryCount,
	bool HasEncryptedEntries,
	int TopLevelItemCount,
	IReadOnlyList<string> AllTopLevelNames,
	IReadOnlyList<ArchiveTopLevelPreviewItem> PreviewTopLevelItems,
	int OverflowTopLevelCount,
	bool HasSingleMatchingRootFolder
);

public enum ArchiveExtractConflictPolicy : byte {
	Ask = 0,
	OverwriteAll = 1,
	SkipAll = 2,
	AutoRenameAll = 3,
}

public enum ArchiveExtractConflictResolution : byte {
	Overwrite = 0,
	Skip = 1,
	AutoRename = 2,
	Cancel = 3,
}

public sealed record ArchiveExtractConflictPrompt(
	string RelativeInnerPath,
	string DestinationPath,
	long ExistingSizeBytes,
	DateTime ExistingModifiedLocal,
	long IncomingSizeBytes,
	DateTime? IncomingModifiedLocal
);

public sealed record ArchiveExtractConflictDecision(
	ArchiveExtractConflictResolution Resolution,
	bool ApplyToAll
);

public sealed record ArchiveExtractProgress(
	int CompletedFileCount,
	int TotalFileCount,
	long ExtractedBytes,
	long TotalBytes,
	string CurrentEntryRelativePath
);

public sealed record ArchiveExtractOptions(
	ArchiveExtractConflictPolicy ConflictPolicy = ArchiveExtractConflictPolicy.OverwriteAll,
	int ExpectedTotalFileCount = 0,
	long ExpectedTotalBytes = 0,
	IProgress<ArchiveExtractProgress>? Progress = null,
	Func<ArchiveExtractConflictPrompt, CancellationToken, Task<ArchiveExtractConflictDecision>>? ConflictResolver = null
);

public sealed record ArchiveExtractResult(
	bool IsSuccess,
	int ExtractedFileCount,
	string DestinationDirectory,
	IReadOnlyList<string> CreatedTopLevelPaths,
	string? ErrorMessage,
	bool IsCancelled = false,
	int SkippedFileCount = 0,
	int RenamedFileCount = 0
) {
	public static ArchiveExtractResult Fail(string message) => new(
		IsSuccess: false,
		ExtractedFileCount: 0,
		DestinationDirectory: string.Empty,
		CreatedTopLevelPaths: [],
		ErrorMessage: message
	);
}
