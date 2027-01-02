using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace SimpleFileExplorer.Framework.Services;

public enum FilePreviewKind : byte {
	None = 0,
	DirectoryOrDrive = 1,
	PlainText = 2,
	Markdown = 3,
	TabularCsv = 4,
	Image = 5,
	PeAssembly = 6,
	BinaryHex = 7,
	Error = 8,
	StructuredJson = 9,
	FontSpecimen = 10,
	PdfDocument = 11,
	MediaVideo = 12,
	MediaAudio = 13,
	PluginCustomView = 14,
	ArchiveManifest = 15,
}

public enum MarkdownBlockKind : byte {
	Heading1 = 0,
	Heading2 = 1,
	Heading3 = 2,
	Paragraph = 3,
	BulletItem = 4,
	Quote = 5,
	CodeBlock = 6,
	Table = 7,
}

public enum MarkdownTableAlignment : byte {
	Left = 0,
	Center = 1,
	Right = 2,
}

public sealed record MarkdownPreviewBlock(
	MarkdownBlockKind Kind,
	string Text,
	string? LanguageTag = null,
	IReadOnlyList<string>? TableHeaders = null,
	IReadOnlyList<IReadOnlyList<string>>? TableRows = null,
	IReadOnlyList<MarkdownTableAlignment>? TableAlignments = null
);

public sealed record PreviewKeyValueItem(
	string Key,
	string Value
);

public sealed record TabularPreviewData(
	IReadOnlyList<string> Headers,
	IReadOnlyList<IReadOnlyList<string>> Rows,
	int TotalParsedRows,
	bool IsTruncated
);

public sealed record PeAssemblyPreviewData(
	string ArchitectureSummary,
	string SubsystemSummary,
	bool IsManagedDotNet,
	string? TargetFramework,
	string? AssemblyFullName,
	string? MetadataRuntimeVersion,
	IReadOnlyList<PreviewKeyValueItem> Properties,
	IReadOnlyList<string> ReferencedAssemblies
);

public sealed record ImagePreviewData(
	BitmapSource Bitmap,
	int NaturalWidth,
	int NaturalHeight,
	int BitsPerPixel,
	string PixelFormatLabel,
	byte[]? AnimatedGifBytes = null,
	int FrameCount = 1
);

public sealed record MediaPreviewData(
	string MediaPath,
	bool IsVideo,
	bool IsArchiveEntry,
	string ContainerLabel,
	long FileSizeBytes,
	long Duration100Ns,
	uint BitrateBps,
	int VideoWidth,
	int VideoHeight,
	BitmapSource? PosterBitmap,
	IReadOnlyList<PreviewKeyValueItem> Properties
);

public sealed record ArchiveManifestEntryItem(
	string Name,
	string RelativePath,
	bool IsDirectory,
	long SizeBytes,
	long ChildItemCount,
	DateTime ModifiedTime,
	bool IsEncrypted,
	int Depth,
	string RightMetaText
) {
	public double IndentWidth => Depth * 16.0;
}

public sealed record ArchiveManifestPreviewData(
	string FormatLabel,
	long CompressedBytes,
	long UncompressedBytes,
	string CompressionRatioText,
	int TotalFileCount,
	int TotalDirectoryCount,
	bool HasEncryptedEntries,
	IReadOnlyList<ArchiveManifestEntryItem> Entries,
	int OverflowEntryCount,
	string? WarningMessage = null
);

public sealed class FilePreviewSnapshot {
	public required FilePreviewKind Kind { get; init; }

	public required string FullPath { get; init; }

	public required string FileName { get; init; }

	public string SubtitleMeta { get; init; } = string.Empty;

	public string EncodingLabel { get; init; } = string.Empty;

	public string LineEndingLabel { get; init; } = string.Empty;

	public bool IsTruncated { get; init; }

	public bool CanLoadMore { get; init; }

	public long LoadedBytes { get; init; }

	public long TotalFileBytes { get; init; }

	public int LoadedLineCount { get; init; }

	public int RequestedHexBytes { get; init; }

	public int RequestedTextBytes { get; init; }

	public int RequestedTextLines { get; init; }

	public string LineNumbersGutter { get; init; } = string.Empty;

	public string RawTextContent { get; init; } = string.Empty;

	public string DetectedSyntaxLanguageId { get; init; } = "plaintext";

	public string? SyntaxLanguageOverride { get; init; }

	public string? PluginId { get; init; }

	public Func<System.Windows.UIElement>? PluginViewFactory { get; init; }

	public IReadOnlyList<PreviewKeyValueItem>? PluginProperties { get; init; }

	public byte[]? BinaryBytes { get; init; }

	public IReadOnlyList<MarkdownPreviewBlock> MarkdownBlocks { get; init; } = [];

	public TabularPreviewData? TabularData { get; init; }

	public ImagePreviewData? ImageData { get; init; }

	public PeAssemblyPreviewData? PeData { get; init; }

	public StructuredJsonPreviewData? JsonData { get; init; }

	public FontSpecimenPreviewData? FontData { get; init; }

	public PdfDocumentPreviewData? PdfData { get; init; }

	public MediaPreviewData? MediaData { get; init; }

	public ArchiveManifestPreviewData? ArchiveData { get; init; }

	public IReadOnlyList<PreviewKeyValueItem> SummaryItems { get; init; } = [];

	public string? ErrorMessage { get; init; }
}

public interface IFilePreviewService {
	Task<FilePreviewSnapshot> BuildPreviewAsync(
		FileEntry entry,
		CancellationToken cancellationToken = default
	);

	Task<FilePreviewSnapshot> BuildExtendedPreviewAsync(
		FileEntry entry,
		int requestedHexBytes,
		int requestedTextBytes,
		int requestedTextLines,
		CancellationToken cancellationToken = default
	);

	Task<FilePreviewSnapshot> BuildPdfPagePreviewAsync(
		FileEntry entry,
		int pageNumber,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 零句柄滞留、全后台流式截取的文件内联预览服务：
/// 所有文件一律以 <c>FileShare.ReadWrite | FileShare.Delete</c> 打开并在毫秒内读入内存立即释放句柄，绝不锁死正在预览的文件。
/// </summary>
public sealed class FilePreviewService : IFilePreviewService {
	public const int MinBinaryHexPreviewBytes = 64;
	public const int MaxBinaryHexPreviewStepBytes = 65536;
	public const int DefaultBinaryHexPreviewBytes = 1024;
	public const int MaxCumulativeBinaryHexBytes = 1024 * 1024;
	public const int DefaultTextPreviewBytes = 65536;
	public const int DefaultTextPreviewLines = 500;
	public const int MaxCumulativeTextPreviewBytes = 2 * 1024 * 1024;
	public const int MaxCumulativeTextPreviewLines = 20000;

	private const int MaxCsvPreviewRows = 80;
	private const int MaxCsvColumns = 16;
	private const long MaxImageFileBytes = 96L * 1024L * 1024L;

	private static readonly FrozenSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico", ".tif", ".tiff", ".wdp", ".jfif",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> PeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".exe", ".dll", ".sys", ".ocx", ".winmd", ".scr",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> MarkdownExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".md", ".markdown", ".mdx",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> CsvExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".csv", ".tsv",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> JsonExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".json", ".jsonc", ".geojson", ".webmanifest", ".har",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> FontExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".ttf", ".otf", ".ttc",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> PdfExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".pdf",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".wmv", ".flv", ".ts", ".m2ts", ".mts",
		".mpg", ".mpeg", ".3gp", ".3g2", ".ogv", ".vob", ".asf", ".rmvb", ".rm", ".f4v", ".divx",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".mp3", ".flac", ".wav", ".ogg", ".opus", ".m4a", ".aac", ".wma", ".aiff", ".aif",
		".ape", ".alac", ".mka", ".ac3", ".dts", ".mid", ".midi", ".amr",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> KnownTextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".txt", ".log", ".out", ".err", ".trace", ".json", ".jsonc", ".json5", ".jsonl", ".ndjson",
		".xml", ".xaml", ".axaml", ".xamlx", ".xsd", ".xsl", ".xslt", ".config", ".csproj", ".vbproj",
		".fsproj", ".props", ".targets", ".sln", ".slnx", ".nuspec", ".resx", ".plist", ".editorconfig",
		".gitignore", ".gitattributes", ".gitconfig", ".gitmodules", ".npmrc", ".yarnrc", ".yml", ".yaml",
		".toml", ".ini", ".cfg", ".conf", ".inf", ".properties", ".reg", ".service", ".desktop", ".bat",
		".cmd", ".ps1", ".psm1", ".psd1", ".sh", ".bash", ".zsh", ".fish", ".ksh", ".cs", ".csx", ".cake",
		".fs", ".fsi", ".fsx", ".vb", ".vbs", ".cpp", ".c", ".cc", ".cxx", ".h", ".hh", ".hpp", ".hxx",
		".inl", ".cu", ".cuh", ".rs", ".go", ".py", ".pyi", ".pyw", ".js", ".mjs", ".cjs", ".ts", ".mts",
		".cts", ".tsx", ".jsx", ".vue", ".svelte", ".astro", ".cshtml", ".razor", ".html", ".htm", ".xhtml",
		".css", ".scss", ".sass", ".less", ".sql", ".ddl", ".dml", ".pgsql", ".sqlite", ".graphql", ".gql",
		".proto", ".prisma", ".java", ".kt", ".kts", ".scala", ".groovy", ".gradle", ".swift", ".dart",
		".lua", ".luau", ".gd", ".tscn", ".tres", ".php", ".phtml", ".rb", ".rake", ".pl", ".r", ".rmd",
		".jl", ".iss", ".manifest", ".env", ".dockerfile", ".makefile", ".mk", ".cmake", ".svg", ".diff",
		".patch", ".tf", ".tfvars", ".hcl", ".bicep", ".hlsl", ".hlsli", ".fx", ".glsl", ".vert", ".frag",
		".comp", ".wgsl", ".shader", ".zig", ".nim", ".ex", ".exs", ".erl", ".hrl", ".hs", ".clj", ".cljs",
		".edn", ".asm", ".s", ".inc", ".clang-format", ".clang-tidy", ".prettierrc", ".eslintrc", ".babelrc",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> KnownTextExactFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		"Dockerfile", "Containerfile", "Makefile", "GNUmakefile", "CMakeLists.txt", "Gemfile", "Rakefile",
		"PKGBUILD", "go.mod", "go.sum", "Cargo.lock", "Pipfile", "LICENSE", "NOTICE", "AUTHORS", "CHANGELOG",
		"README", ".gitignore", ".gitattributes", ".gitconfig", ".gitmodules", ".editorconfig", ".bashrc",
		".zshrc", ".profile", ".bash_profile", ".zprofile", ".npmrc", ".yarnrc", ".env",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static bool IsKnownTextFileName(string? fileName) {
		if (string.IsNullOrWhiteSpace(fileName)) {
			return false;
		}
		if (KnownTextExactFileNames.Contains(fileName)) {
			return true;
		}
		return fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
			|| fileName.StartsWith("Containerfile.", StringComparison.OrdinalIgnoreCase)
			|| fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase);
	}

	public static FilePreviewService Instance { get; } = new();

	static FilePreviewService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

	private FilePreviewService() {
	}

	public static int GetConfiguredBinaryHexStepBytes() {
		int raw = AppSettingsService.Instance.Model.BinaryHexPreviewBytes;
		if (raw <= 0) {
			return DefaultBinaryHexPreviewBytes;
		}
		return Math.Clamp(raw, MinBinaryHexPreviewBytes, MaxBinaryHexPreviewStepBytes);
	}

	public Task<FilePreviewSnapshot> BuildPreviewAsync(
		FileEntry entry,
		CancellationToken cancellationToken = default
	) {
		int hexBytes = GetConfiguredBinaryHexStepBytes();
		return Task.Run(() => BuildPreviewSafeAsync(
			entry,
			pdfPageNumber: 1,
			requestedHexBytes: hexBytes,
			requestedTextBytes: DefaultTextPreviewBytes,
			requestedTextLines: DefaultTextPreviewLines,
			cancellationToken
		));
	}

	public Task<FilePreviewSnapshot> BuildExtendedPreviewAsync(
		FileEntry entry,
		int requestedHexBytes,
		int requestedTextBytes,
		int requestedTextLines,
		CancellationToken cancellationToken = default
	) {
		int clampedHex = Math.Clamp(requestedHexBytes, MinBinaryHexPreviewBytes, MaxCumulativeBinaryHexBytes);
		int clampedTextBytes = Math.Clamp(requestedTextBytes, DefaultTextPreviewBytes, MaxCumulativeTextPreviewBytes);
		int clampedTextLines = Math.Clamp(requestedTextLines, DefaultTextPreviewLines, MaxCumulativeTextPreviewLines);
		return Task.Run(() => BuildPreviewSafeAsync(
			entry,
			pdfPageNumber: 1,
			requestedHexBytes: clampedHex,
			requestedTextBytes: clampedTextBytes,
			requestedTextLines: clampedTextLines,
			cancellationToken
		));
	}

	public Task<FilePreviewSnapshot> BuildPdfPagePreviewAsync(
		FileEntry entry,
		int pageNumber,
		CancellationToken cancellationToken = default
	) {
		int hexBytes = GetConfiguredBinaryHexStepBytes();
		return Task.Run(() => BuildPreviewSafeAsync(
			entry,
			Math.Max(1, pageNumber),
			requestedHexBytes: hexBytes,
			requestedTextBytes: DefaultTextPreviewBytes,
			requestedTextLines: DefaultTextPreviewLines,
			cancellationToken
		));
	}

	private static async Task<FilePreviewSnapshot> BuildPreviewSafeAsync(
		FileEntry entry,
		int pdfPageNumber,
		int requestedHexBytes,
		int requestedTextBytes,
		int requestedTextLines,
		CancellationToken cancellationToken
	) {
		if (cancellationToken.IsCancellationRequested) {
			return CreateCancelledSnapshot(in entry);
		}
		Stopwatch sw = Stopwatch.StartNew();
		try {
			FilePreviewSnapshot snap = await BuildPreviewCoreAsync(
				entry,
				pdfPageNumber,
				requestedHexBytes,
				requestedTextBytes,
				requestedTextLines,
				cancellationToken
			).ConfigureAwait(false);
			if (snap.Kind == FilePreviewKind.Error) {
				AppLogger.Warn(AppLogCategory.Preview, $"File preview returned error state: \"{entry.FullPath}\" -> {snap.ErrorMessage}");
			} else if (entry.Kind == FileEntryKind.File) {
				AppLogger.Trace(
					AppLogCategory.Preview,
					$"Built file preview: \"{entry.FullPath}\" (Kind={snap.Kind}, Size={entry.SizeBytes:N0} B, elapsed={sw.Elapsed.TotalMilliseconds:F1} ms)"
				);
			}
			return snap;
		} catch (OperationCanceledException) {
			return CreateCancelledSnapshot(in entry);
		} catch (Exception ex) {
			AppLogger.Error(AppLogCategory.Preview, "BuildPreview", ex, $"Unexpected exception decoding file preview: {entry.FullPath}");
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = entry.FullPath,
				FileName = entry.Name,
				ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_Err_LoadExceptionFormat, ex.Message),
			};
		}
	}

	private static FilePreviewSnapshot CreateCancelledSnapshot(in FileEntry entry) => new() {
		Kind = FilePreviewKind.None,
		FullPath = entry.FullPath,
		FileName = entry.Name,
	};

	private static async Task<FilePreviewSnapshot> BuildPreviewCoreAsync(
		FileEntry entry,
		int pdfPageNumber,
		int requestedHexBytes,
		int requestedTextBytes,
		int requestedTextLines,
		CancellationToken cancellationToken
	) {
		cancellationToken.ThrowIfCancellationRequested();

		if (entry.Kind is FileEntryKind.Directory or FileEntryKind.Drive) {
			return BuildDirectoryOrDriveSummary(in entry);
		}

		if (string.IsNullOrWhiteSpace(entry.FullPath)) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.None,
				FullPath = string.Empty,
				FileName = entry.Name,
			};
		}

		string ext = entry.Extension ?? Path.GetExtension(entry.Name) ?? string.Empty;

		if (ExplorerLocation.TryParseArchiveVirtualPath(entry.FullPath, out string archivePath, out string archiveInner)) {
			return await BuildArchiveEntryPreviewAsync(
				archivePath,
				archiveInner,
				ext,
				pdfPageNumber,
				requestedHexBytes,
				requestedTextBytes,
				requestedTextLines,
				entry,
				cancellationToken
			).ConfigureAwait(false);
		}

		if (ExplorerLocation.TryParseMtpVirtualPath(entry.FullPath, out _, out _)) {
			const long maxMtpPreviewBytes = 64L * 1024 * 1024;
			if (entry.SizeBytes > maxMtpPreviewBytes) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.Error,
					FullPath = entry.FullPath,
					FileName = entry.Name,
					ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_Err_MtpTooLargeFormat, FileFormatHelper.FormatSize(entry.SizeBytes)),
				};
			}

			string? stagedMtpPath = await MtpFileSystemProvider.Instance.StageEntryToTempFileAsync(
				entry.FullPath,
				entry.Name,
				cancellationToken
			).ConfigureAwait(false);
			if (string.IsNullOrEmpty(stagedMtpPath)) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.Error,
					FullPath = entry.FullPath,
					FileName = entry.Name,
					ErrorMessage = AppStrings.Preview_Err_MtpReadFailed,
				};
			}

			FileEntry stagedEntry = entry with { FullPath = stagedMtpPath };
			FilePreviewSnapshot stagedSnapshot = await BuildPreviewCoreAsync(
				stagedEntry,
				pdfPageNumber,
				requestedHexBytes,
				requestedTextBytes,
				requestedTextLines,
				cancellationToken
			).ConfigureAwait(false);
			return stagedSnapshot;
		}

		string normPath = ExplorerLocation.NormalizeLocalPath(entry.FullPath);
		string extPath = Win32FileSystemNative.ToExtendedLengthPath(normPath);
		if (!File.Exists(extPath)) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = normPath,
				FileName = entry.Name,
				ErrorMessage = AppStrings.Preview_Err_FileMissingOrInaccessible,
			};
		}

		try {
			FilePreviewSnapshot? pluginSnap = await PluginManagerService.Instance.TryBuildPluginPreviewAsync(entry, cancellationToken).ConfigureAwait(false);
			if (pluginSnap is not null) {
				return pluginSnap;
			}

			if (PdfExtensions.Contains(ext)) {
				byte[]? pdfBytes = ReadZeroLockWholeFileBounded(extPath, MaxImageFileBytes, out long pdfTotalLen, out string? pdfSizeErr, cancellationToken);
				if (pdfBytes is null) {
					return new FilePreviewSnapshot {
						Kind = FilePreviewKind.Error,
						FullPath = normPath,
						FileName = entry.Name,
						ErrorMessage = pdfSizeErr ?? AppStrings.Preview_Err_PdfReadFailed,
					};
				}
				return await FilePreviewAdvancedDecoders.BuildPdfDocumentPreviewAsync(normPath, pdfBytes, pdfTotalLen, pdfPageNumber, entry, cancellationToken).ConfigureAwait(false);
			}

			if (FontExtensions.Contains(ext)) {
				byte[]? fontBytes = ReadZeroLockWholeFileBounded(extPath, MaxImageFileBytes, out long fontTotalLen, out string? fontSizeErr, cancellationToken);
				if (fontBytes is null) {
					return new FilePreviewSnapshot {
						Kind = FilePreviewKind.Error,
						FullPath = normPath,
						FileName = entry.Name,
						ErrorMessage = fontSizeErr ?? AppStrings.Preview_Err_FontReadFailed,
					};
				}
				return FilePreviewAdvancedDecoders.BuildFontSpecimenPreview(normPath, ext, fontBytes, fontTotalLen, in entry, cancellationToken);
			}

			if (PeExtensions.Contains(ext)) {
				FilePreviewSnapshot? peSnap = TryBuildPeAssemblyPreview(normPath, extPath, in entry, cancellationToken);
				if (peSnap is not null) {
					return peSnap;
				}
			}

			if (ImageExtensions.Contains(ext)) {
				return BuildImagePreview(normPath, extPath, in entry, cancellationToken);
			}

			if (VideoExtensions.Contains(ext)) {
				return BuildMediaPreview(normPath, extPath, ext, isVideo: true, in entry, cancellationToken);
			}

			if (AudioExtensions.Contains(ext)) {
				return BuildMediaPreview(normPath, extPath, ext, isVideo: false, in entry, cancellationToken);
			}

			if (ArchiveFileSystemProvider.IsSupportedArchiveFile(entry.Name)) {
				return BuildLocalArchivePreview(normPath, extPath, requestedHexBytes, in entry, cancellationToken);
			}

			return BuildTextOrBinaryPreview(
				normPath,
				extPath,
				ext,
				requestedHexBytes,
				requestedTextBytes,
				requestedTextLines,
				in entry,
				cancellationToken
			);
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = normPath,
				FileName = entry.Name,
				ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_Err_CannotPreviewFormat, ex.Message),
			};
		}
	}

	private static byte[]? ReadZeroLockWholeFileBounded(
		string extPath,
		long maxAllowedBytes,
		out long totalLength,
		out string? sizeErrorMessage,
		CancellationToken cancellationToken
	) {
		sizeErrorMessage = null;
		using FileStream fs = new(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		totalLength = fs.Length;
		if (totalLength <= 0) {
			sizeErrorMessage = AppStrings.Preview_Err_FileEmpty;
			return null;
		}
		if (totalLength > maxAllowedBytes) {
			sizeErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_Err_FileTooLargeFormat, FileFormatHelper.FormatSize(totalLength));
			return null;
		}

		byte[] bytes = new byte[(int)totalLength];
		int offset = 0;
		while (offset < bytes.Length) {
			cancellationToken.ThrowIfCancellationRequested();
			int read = fs.Read(bytes, offset, bytes.Length - offset);
			if (read <= 0) {
				break;
			}
			offset += read;
		}
		return bytes;
	}

	private static async Task<FilePreviewSnapshot> BuildArchiveEntryPreviewAsync(
		string archivePath,
		string innerPath,
		string ext,
		int pdfPageNumber,
		int requestedHexBytes,
		int requestedTextBytes,
		int requestedTextLines,
		FileEntry entry,
		CancellationToken cancellationToken
	) {
		string virtualFullPath = entry.FullPath;
		bool isArchiveVideo = VideoExtensions.Contains(ext);
		bool isArchiveAudio = !isArchiveVideo && AudioExtensions.Contains(ext);
		if (isArchiveVideo || isArchiveAudio) {
			string containerLabel = FormatMediaContainerLabel(ext, isArchiveVideo);
			List<PreviewKeyValueItem> archiveMediaProps = [
				new PreviewKeyValueItem(AppStrings.Preview_Prop_Format, containerLabel),
				new PreviewKeyValueItem(AppStrings.Preview_Prop_FileSize, FileFormatHelper.FormatSize(entry.SizeBytes)),
				new PreviewKeyValueItem(AppStrings.Preview_Prop_Source, AppStrings.Preview_ArchiveEntrySource),
			];
			if (entry.ModifiedTime.Year > 1970) {
				archiveMediaProps.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_ModifiedTime, FileFormatHelper.FormatDateTime(entry.ModifiedTime)));
			}
			return new FilePreviewSnapshot {
				Kind = isArchiveVideo ? FilePreviewKind.MediaVideo : FilePreviewKind.MediaAudio,
				FullPath = virtualFullPath,
				FileName = entry.Name,
				SubtitleMeta = LocalizationManager.FormatText(isArchiveVideo ? AppStrings.Preview_ArchiveVideoSubtitleFormat : AppStrings.Preview_ArchiveAudioSubtitleFormat, FileFormatHelper.FormatSize(entry.SizeBytes)),
				SummaryItems = archiveMediaProps,
				MediaData = new MediaPreviewData(
					MediaPath: virtualFullPath,
					IsVideo: isArchiveVideo,
					IsArchiveEntry: true,
					ContainerLabel: containerLabel,
					FileSizeBytes: entry.SizeBytes,
					Duration100Ns: 0,
					BitrateBps: 0,
					VideoWidth: 0,
					VideoHeight: 0,
					PosterBitmap: null,
					Properties: archiveMediaProps
				),
			};
		}

		bool isNestedArchive = ArchiveFileSystemProvider.IsSupportedArchiveFile(entry.Name);
		bool isLargeBinaryKind = ImageExtensions.Contains(ext)
			|| PeExtensions.Contains(ext)
			|| FontExtensions.Contains(ext)
			|| PdfExtensions.Contains(ext)
			|| isNestedArchive;
		int textOrHexReadCap = Math.Max(
			JsonExtensions.Contains(ext) ? Math.Max(524288, requestedTextBytes) : requestedTextBytes,
			requestedHexBytes
		);
		int readCap = isLargeBinaryKind ? (int)MaxImageFileBytes : textOrHexReadCap;

		byte[]? bytes = ArchiveFileSystemProvider.Instance.ReadEntryHeadBytes(
			archivePath,
			innerPath,
			readCap,
			out long uncompressedBytes,
			out bool truncated,
			out string? readErr,
			cancellationToken
		);

		if (bytes is null) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = virtualFullPath,
				FileName = entry.Name,
				ErrorMessage = readErr ?? AppStrings.Preview_ArchiveEntryReadFailed,
			};
		}

		try {
			FilePreviewSnapshot? pluginSnap = await PluginManagerService.Instance.TryBuildPluginPreviewAsync(entry, cancellationToken).ConfigureAwait(false);
			if (pluginSnap is not null) {
				return pluginSnap;
			}

			if (PdfExtensions.Contains(ext)) {
				if (truncated) {
					return new FilePreviewSnapshot {
						Kind = FilePreviewKind.Error,
						FullPath = virtualFullPath,
						FileName = entry.Name,
						ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_ArchivePdfTooLargeFormat, FileFormatHelper.FormatSize(uncompressedBytes)),
					};
				}
				return await FilePreviewAdvancedDecoders.BuildPdfDocumentPreviewAsync(virtualFullPath, bytes, bytes.Length, pdfPageNumber, entry, cancellationToken).ConfigureAwait(false);
			}

			if (FontExtensions.Contains(ext)) {
				if (truncated) {
					return new FilePreviewSnapshot {
						Kind = FilePreviewKind.Error,
						FullPath = virtualFullPath,
						FileName = entry.Name,
						ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_ArchiveFontTooLargeFormat, FileFormatHelper.FormatSize(uncompressedBytes)),
					};
				}
				return FilePreviewAdvancedDecoders.BuildFontSpecimenPreview(virtualFullPath, ext, bytes, bytes.Length, in entry, cancellationToken);
			}

			if (PeExtensions.Contains(ext) && !truncated && bytes.Length >= 64) {
				using MemoryStream peMs = new(bytes, writable: false);
				FilePreviewSnapshot? peSnap = TryBuildPeAssemblyPreviewFromStream(
					virtualFullPath,
					localVersionInfoPath: null,
					peMs,
					bytes.Length,
					in entry,
					cancellationToken
				);
				if (peSnap is not null) {
					return peSnap;
				}
			}

			if (ImageExtensions.Contains(ext)) {
				if (truncated) {
					return new FilePreviewSnapshot {
						Kind = FilePreviewKind.Error,
						FullPath = virtualFullPath,
						FileName = entry.Name,
						ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_ArchiveImageTooLargeFormat, FileFormatHelper.FormatSize(uncompressedBytes)),
					};
				}
				return BuildImagePreviewFromBytes(virtualFullPath, bytes, bytes.Length, in entry, cancellationToken);
			}

			if (isNestedArchive) {
				long totalNestedBytes = Math.Max(uncompressedBytes, bytes.Length);
				ArchiveManifestPreviewData nestedManifest = truncated
					? new ArchiveManifestPreviewData(
						FormatLabel: ArchiveFileSystemProvider.GetArchiveFormatLabel(entry.Name),
						CompressedBytes: totalNestedBytes,
						UncompressedBytes: 0L,
						CompressionRatioText: string.Empty,
						TotalFileCount: 0,
						TotalDirectoryCount: 0,
						HasEncryptedEntries: false,
						Entries: [],
						OverflowEntryCount: 0,
						WarningMessage: LocalizationManager.FormatText(AppStrings.Preview_NestedArchiveWarningFormat, FileFormatHelper.FormatSize(totalNestedBytes))
					)
					: ArchiveFileSystemProvider.BuildArchiveManifestPreviewFromBytes(
						bytes,
						entry.Name,
						totalNestedBytes,
						entry.ModifiedTime,
						maxPreviewEntries: 200,
						cancellationToken
					);
				FilePreviewSnapshot hexSlice = BuildBinaryHexPreview(virtualFullPath, in entry, bytes, totalNestedBytes, requestedHexBytes);
				return CombineArchiveManifestAndHexSnapshot(virtualFullPath, entry.Name, nestedManifest, hexSlice);
			}

			return BuildTextOrBinaryPreviewFromBuffer(
				virtualFullPath,
				ext,
				bytes,
				Math.Max(uncompressedBytes, bytes.Length),
				truncated,
				requestedHexBytes,
				requestedTextBytes,
				requestedTextLines,
				in entry,
				cancellationToken
			);
		} catch (OperationCanceledException) {
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = virtualFullPath,
				FileName = entry.Name,
				ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_ArchiveFailedFormat, ex.Message),
			};
		}
	}

	private static FilePreviewSnapshot BuildDirectoryOrDriveSummary(in FileEntry entry) {
		List<PreviewKeyValueItem> props = [];

		if (entry.Kind == FileEntryKind.Drive) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Path, entry.FullPath));
			if (entry.DriveKind == DriveKind.Network) {
				string? remoteUnc = LocalFileSystemProvider.TryGetNetworkDriveRemotePath(entry.FullPath);
				if (!string.IsNullOrEmpty(remoteUnc)) {
					props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_NetworkAddress, remoteUnc));
				}
			}
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_VolumeType, entry.DriveFormat is { Length: > 0 } fmt ? fmt : entry.DriveKind.ToString()));
			if (entry.SizeBytes > 0) {
				props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_TotalCapacity, FileFormatHelper.FormatSize(entry.SizeBytes)));
				if (entry.DriveFreeBytes >= 0) {
					props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FreeSpace, FileFormatHelper.FormatSize(entry.DriveFreeBytes)));
				}
			}
		} else if (RecycleBinService.Instance.TryGetMetadata(entry.FullPath, out RecycleBinEntryMetadata rbMeta)) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_OriginalPath, rbMeta.OriginalFullPath));
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_OriginalSize, FileFormatHelper.FormatSize(rbMeta.OriginalSizeBytes)));
			if (rbMeta.DeletedLocalTime.Year > 1970) {
				props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_DeletedTime, FileFormatHelper.FormatDateTime(rbMeta.DeletedLocalTime)));
			}
			if (entry.CreatedTime.Year > 1970) {
				props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_CreatedTime, FileFormatHelper.FormatDateTime(entry.CreatedTime)));
			}
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Attributes, FormatFileAttributes(entry.Attributes)));
		} else {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FullPath, entry.FullPath));
			if (FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics metrics)) {
				props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_CalculatedSize, FileFormatHelper.FormatSize(metrics.TotalBytes)));
				props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Contains, LocalizationManager.FormatText(AppStrings.Preview_DirContentsFormat, metrics.FileCount.ToString("N0"), metrics.SubdirectoryCount.ToString("N0"))));
			}
			if (entry.ModifiedTime.Year > 1970) {
				props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_ModifiedTime, FileFormatHelper.FormatDateTime(entry.ModifiedTime)));
			}
			if (entry.CreatedTime.Year > 1970) {
				props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_CreatedTime, FileFormatHelper.FormatDateTime(entry.CreatedTime)));
			}
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Attributes, FormatFileAttributes(entry.Attributes)));
		}

		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.DirectoryOrDrive,
			FullPath = entry.FullPath,
			FileName = entry.Name,
			SubtitleMeta = string.Empty,
			SummaryItems = props,
		};
	}

	private static FilePreviewSnapshot BuildMediaPreview(
		string normPath,
		string extPath,
		string ext,
		bool isVideo,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		cancellationToken.ThrowIfCancellationRequested();

		long fileSizeBytes;
		using (FileStream fs = new(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
			fileSizeBytes = fs.Length;
		}

		if (fileSizeBytes <= 0) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = normPath,
				FileName = entry.Name,
				ErrorMessage = isVideo ? AppStrings.Preview_VideoEmpty : AppStrings.Preview_AudioEmpty,
			};
		}

		_ = FileExtendedMetadataService.TryReadMediaMetadataFastOrShell(
			normPath,
			ext,
			fileSizeBytes,
			out long duration100Ns,
			out uint bitrateBps,
			out int videoWidth,
			out int videoHeight
		);

		BitmapSource? poster = null;
		if (isVideo) {
			poster = ThumbnailCacheService.Instance.ResolveThumbnail(in entry, 512, autoQueue: false).Thumbnail;
		}

		string containerLabel = FormatMediaContainerLabel(ext, isVideo);
		List<string> metaParts = [];
		if (videoWidth > 0 && videoHeight > 0) {
			metaParts.Add($"{videoWidth} × {videoHeight}");
		}
		string durRate = FileExtendedMetadataService.FormatMediaDurationAndBitrate(duration100Ns, bitrateBps);
		if (!string.IsNullOrEmpty(durRate)) {
			metaParts.Add(durRate);
		} else {
			metaParts.Add(containerLabel);
		}
		metaParts.Add(FileFormatHelper.FormatSize(fileSizeBytes));

		List<PreviewKeyValueItem> props = [
			new PreviewKeyValueItem(AppStrings.Preview_Prop_Format, containerLabel),
			new PreviewKeyValueItem(AppStrings.Preview_Prop_FileSize, FileFormatHelper.FormatSize(fileSizeBytes)),
		];
		if (videoWidth > 0 && videoHeight > 0) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Resolution, FileExtendedMetadataService.FormatDimensionsWithAspectRatio(videoWidth, videoHeight)));
		}
		if (duration100Ns > 0) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Duration, FormatMediaDurationClock(duration100Ns)));
		}
		if (bitrateBps > 0) {
			double kbps = bitrateBps / 1000.0;
			string rateStr = kbps >= 2500.0 ? $"{kbps / 1000.0:F1} Mbps" : $"{Math.Round(kbps):F0} kbps";
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_Bitrate, rateStr));
		}
		if (entry.ModifiedTime.Year > 1970) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_ModifiedTime, FileFormatHelper.FormatDateTime(entry.ModifiedTime)));
		}

		return new FilePreviewSnapshot {
			Kind = isVideo ? FilePreviewKind.MediaVideo : FilePreviewKind.MediaAudio,
			FullPath = normPath,
			FileName = entry.Name,
			SubtitleMeta = string.Join("  ·  ", metaParts),
			SummaryItems = props,
			MediaData = new MediaPreviewData(
				MediaPath: normPath,
				IsVideo: isVideo,
				IsArchiveEntry: false,
				ContainerLabel: containerLabel,
				FileSizeBytes: fileSizeBytes,
				Duration100Ns: duration100Ns,
				BitrateBps: bitrateBps,
				VideoWidth: videoWidth,
				VideoHeight: videoHeight,
				PosterBitmap: poster,
				Properties: props
			),
		};
	}

	private static string FormatMediaContainerLabel(string ext, bool isVideo) {
		string clean = string.IsNullOrWhiteSpace(ext)
			? (isVideo ? AppStrings.Preview_Video : AppStrings.Preview_Audio)
			: ext.TrimStart('.').ToUpperInvariant();
		return LocalizationManager.FormatText(isVideo ? AppStrings.Preview_VideoFormat : AppStrings.Preview_AudioFormat, clean);
	}

	internal static string FormatMediaDurationClock(long duration100Ns) {
		if (duration100Ns <= 0L) {
			return "00:00";
		}
		long effectiveTicks = duration100Ns < TimeSpan.TicksPerSecond
			? TimeSpan.TicksPerSecond
			: duration100Ns;
		TimeSpan ts = TimeSpan.FromTicks(effectiveTicks);
		return ts.TotalHours >= 1.0
			? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
			: $"{ts.Minutes:D2}:{ts.Seconds:D2}";
	}

	private static FilePreviewSnapshot BuildImagePreview(
		string normPath,
		string extPath,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		byte[] bytes;
		long totalLength;
		using (FileStream fs = new(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
			totalLength = fs.Length;
			if (totalLength <= 0) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.Error,
					FullPath = normPath,
					FileName = entry.Name,
					ErrorMessage = AppStrings.Preview_ImageEmpty,
				};
			}
			if (totalLength > MaxImageFileBytes) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.Error,
					FullPath = normPath,
					FileName = entry.Name,
					ErrorMessage = LocalizationManager.FormatText(AppStrings.Preview_ImageTooLargeFormat, FileFormatHelper.FormatSize(totalLength)),
				};
			}

			bytes = new byte[(int)totalLength];
			int offset = 0;
			while (offset < bytes.Length) {
				cancellationToken.ThrowIfCancellationRequested();
				int read = fs.Read(bytes, offset, bytes.Length - offset);
				if (read <= 0) {
					break;
				}
				offset += read;
			}
		}

		return BuildImagePreviewFromBytes(normPath, bytes, totalLength, in entry, cancellationToken);
	}

	private static FilePreviewSnapshot BuildImagePreviewFromBytes(
		string displayFullPath,
		byte[] bytes,
		long totalLength,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		if (bytes.Length == 0) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Error,
				FullPath = displayFullPath,
				FileName = entry.Name,
				ErrorMessage = AppStrings.Preview_ImageEmpty,
			};
		}

		cancellationToken.ThrowIfCancellationRequested();

		int naturalW;
		int naturalH;
		int bpp;
		int frameCount;
		bool isAnimatedGif;
		string formatLabel;
		using (MemoryStream probeMs = new(bytes, writable: false)) {
			BitmapDecoder decoder = BitmapDecoder.Create(probeMs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
			frameCount = Math.Max(1, decoder.Frames.Count);
			BitmapFrame frame = decoder.Frames[0];
			naturalW = frame.PixelWidth;
			naturalH = frame.PixelHeight;
			bpp = frame.Format.BitsPerPixel;
			formatLabel = $"{bpp}-bit {frame.Format}";
			isAnimatedGif = frameCount > 1 && (decoder is GifBitmapDecoder || HasGifSignature(bytes));
			if (isAnimatedGif && TryReadGifLogicalDimensions(bytes, out int gifW, out int gifH)) {
				naturalW = Math.Max(gifW, naturalW);
				naturalH = Math.Max(gifH, naturalH);
			}
		}

		BitmapImage bmp = new();
		using (MemoryStream decodeMs = new(bytes, writable: false)) {
			bmp.BeginInit();
			bmp.CacheOption = BitmapCacheOption.OnLoad;
			bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
			if (naturalW > 6144) {
				bmp.DecodePixelWidth = 6144;
			}
			bmp.StreamSource = decodeMs;
			bmp.EndInit();
			bmp.Freeze();
		}

		byte[]? animatedGifPayload = isAnimatedGif
			? NormalizeAnimatedGifHeaderIfNeeded(bytes, naturalW, naturalH)
			: null;

		string sizeLabel = FileFormatHelper.FormatSize(totalLength);
		string subtitleMeta = isAnimatedGif
			? LocalizationManager.FormatText(AppStrings.Preview_GifSubtitleFormat, naturalW, naturalH, frameCount, sizeLabel)
			: $"{naturalW} × {naturalH}  ·  {bpp}-bit  ·  {sizeLabel}";
		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.Image,
			FullPath = displayFullPath,
			FileName = entry.Name,
			SubtitleMeta = subtitleMeta,
			ImageData = new ImagePreviewData(
				Bitmap: bmp,
				NaturalWidth: naturalW,
				NaturalHeight: naturalH,
				BitsPerPixel: bpp,
				PixelFormatLabel: formatLabel,
				AnimatedGifBytes: animatedGifPayload,
				FrameCount: frameCount
			),
		};
	}

	private static bool HasGifSignature(ReadOnlySpan<byte> data) => data.Length >= 10
			&& data[0] == (byte)'G'
			&& data[1] == (byte)'I'
			&& data[2] == (byte)'F'
			&& data[3] == (byte)'8'
			&& (data[4] == (byte)'7' || data[4] == (byte)'9')
			&& data[5] == (byte)'a';

	private static bool TryReadGifLogicalDimensions(ReadOnlySpan<byte> data, out int width, out int height) {
		if (HasGifSignature(data)) {
			width = data[6] | (data[7] << 8);
			height = data[8] | (data[9] << 8);
			if (width > 0 && height > 0) {
				return true;
			}
		}
		width = 0;
		height = 0;
		return false;
	}

	private static byte[] NormalizeAnimatedGifHeaderIfNeeded(byte[] rawBytes, int naturalW, int naturalH) {
		if (!TryReadGifLogicalDimensions(rawBytes, out int lw, out int lh)) {
			return rawBytes;
		}
		if (naturalW <= lw && naturalH <= lh) {
			return rawBytes;
		}
		int patchedW = Math.Clamp(Math.Max(lw, naturalW), 1, ushort.MaxValue);
		int patchedH = Math.Clamp(Math.Max(lh, naturalH), 1, ushort.MaxValue);
		byte[] copy = (byte[])rawBytes.Clone();
		copy[6] = (byte)(patchedW & 0xFF);
		copy[7] = (byte)((patchedW >> 8) & 0xFF);
		copy[8] = (byte)(patchedH & 0xFF);
		copy[9] = (byte)((patchedH >> 8) & 0xFF);
		return copy;
	}

	private static FilePreviewSnapshot? TryBuildPeAssemblyPreview(
		string normPath,
		string extPath,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		using FileStream fs = new(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		return TryBuildPeAssemblyPreviewFromStream(normPath, normPath, fs, fs.Length, in entry, cancellationToken);
	}

	private static FilePreviewSnapshot? TryBuildPeAssemblyPreviewFromStream(
		string displayFullPath,
		string? localVersionInfoPath,
		Stream peStream,
		long fileLength,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		string archSummary;
		string subsysSummary;
		bool isManaged = false;
		string? targetFramework = null;
		string? asmFullName = null;
		string? metadataVersion = null;
		List<string> referencedAssemblies = [];

		{
			if (fileLength < 64) {
				return null;
			}

			int b0 = peStream.ReadByte();
			int b1 = peStream.ReadByte();
			if (b0 != 'M' || b1 != 'Z') {
				return null;
			}
			peStream.Position = 0;

			using PEReader peReader = new(peStream, PEStreamOptions.LeaveOpen);
			PEHeaders headers = peReader.PEHeaders;
			Machine machine = headers.CoffHeader.Machine;
			CorHeader? corHeader = headers.CorHeader;

			isManaged = corHeader is not null && peReader.HasMetadata;
			archSummary = FormatPeArchitecture(machine, corHeader);
			subsysSummary = headers.PEHeader is { } peHdr
				? FormatSubsystem(peHdr.Subsystem)
				: AppStrings.Preview_Pe_CoffObjLib;

			cancellationToken.ThrowIfCancellationRequested();

			if (isManaged) {
				MetadataReader mr = peReader.GetMetadataReader();
				metadataVersion = mr.MetadataVersion;

				if (mr.IsAssembly) {
					AssemblyDefinition asmDef = mr.GetAssemblyDefinition();
					AssemblyName asmName = asmDef.GetAssemblyName();
					asmFullName = $"{asmName.Name}  (v{asmName.Version})";
				}

				targetFramework = TryReadTargetFrameworkAttribute(mr);

				foreach (AssemblyReferenceHandle refHandle in mr.AssemblyReferences) {
					AssemblyReference asmRef = mr.GetAssemblyReference(refHandle);
					string refName = mr.GetString(asmRef.Name);
					referencedAssemblies.Add($"{refName} ({asmRef.Version})");
				}
				referencedAssemblies.Sort(StringComparer.OrdinalIgnoreCase);
			}
		}

		List<PreviewKeyValueItem> props = [
			new PreviewKeyValueItem(AppStrings.Preview_Prop_TargetArch, archSummary),
			new PreviewKeyValueItem(AppStrings.Preview_Prop_Runtime, isManaged ? AppStrings.Preview_Pe_ManagedAssembly : AppStrings.Preview_Pe_NativeBinary),
			new PreviewKeyValueItem(AppStrings.Preview_Prop_Subsystem, subsysSummary),
		];

		if (!string.IsNullOrEmpty(targetFramework)) {
			props.Add(new PreviewKeyValueItem("TargetFramework", FormatFriendlyTargetFramework(targetFramework)));
		}
		if (!string.IsNullOrEmpty(asmFullName)) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_AssemblyIdentity, asmFullName));
		}
		if (!string.IsNullOrEmpty(metadataVersion)) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_ClrMetadata, metadataVersion));
		}

		if (!string.IsNullOrEmpty(localVersionInfoPath)) {
			try {
				FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(localVersionInfoPath);
				AddIfNonEmpty(props, AppStrings.Preview_Prop_ProductName, fvi.ProductName);
				AddIfNonEmpty(props, AppStrings.Preview_Prop_FileDescription, fvi.FileDescription);
				AddIfNonEmpty(props, AppStrings.Preview_Prop_FileVersion, fvi.FileVersion);
				AddIfNonEmpty(props, AppStrings.Preview_Prop_ProductVersion, fvi.ProductVersion);
				AddIfNonEmpty(props, AppStrings.Preview_Prop_Company, fvi.CompanyName);
				AddIfNonEmpty(props, AppStrings.Preview_Prop_Copyright, fvi.LegalCopyright);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_FileSize, FileFormatHelper.FormatSize(fileLength)));
		if (entry.ModifiedTime.Year > 1970) {
			props.Add(new PreviewKeyValueItem(AppStrings.Preview_Prop_ModifiedTime, FileFormatHelper.FormatDateTime(entry.ModifiedTime)));
		}

		string shortMeta = !string.IsNullOrEmpty(targetFramework)
			? $"{archSummary}  ·  {FormatFriendlyTargetFramework(targetFramework)}"
			: $"{archSummary}  ·  {subsysSummary}";

		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.PeAssembly,
			FullPath = displayFullPath,
			FileName = entry.Name,
			SubtitleMeta = shortMeta,
			PeData = new PeAssemblyPreviewData(
				ArchitectureSummary: archSummary,
				SubsystemSummary: subsysSummary,
				IsManagedDotNet: isManaged,
				TargetFramework: targetFramework,
				AssemblyFullName: asmFullName,
				MetadataRuntimeVersion: metadataVersion,
				Properties: props,
				ReferencedAssemblies: referencedAssemblies
			),
		};
	}

	private static string FormatPeArchitecture(Machine machine, CorHeader? corHeader) {
		if (corHeader is not null) {
			CorFlags flags = corHeader.Flags;
			bool ilOnly = (flags & CorFlags.ILOnly) != 0;
			bool req32 = (flags & CorFlags.Requires32Bit) != 0;
			bool pref32 = (flags & CorFlags.Prefers32Bit) != 0;

			if (machine == Machine.Amd64) {
				return ilOnly ? ".NET x64" : ".NET x64 (ReadyToRun)";
			}
			if (machine == Machine.Arm64) {
				return ilOnly ? ".NET ARM64" : ".NET ARM64 (ReadyToRun)";
			}
			if (machine == Machine.I386) {
				if (req32) {
					return pref32 ? AppStrings.Preview_Pe_AnyCpu32Pref : ".NET x86";
				}
				return ilOnly ? ".NET AnyCPU" : ".NET Mixed x86";
			}
		}

		return machine switch {
			Machine.Amd64 => "x64",
			Machine.Arm64 => "ARM64",
			Machine.I386 => "x86",
			Machine.ArmThumb2 or Machine.Arm => "ARM32",
			_ => machine.ToString(),
		};
	}

	private static string FormatSubsystem(Subsystem subsys) => subsys switch {
		Subsystem.WindowsGui => "Windows GUI",
		Subsystem.WindowsCui => AppStrings.Preview_Pe_SubsysConsole,
		Subsystem.Native or Subsystem.NativeWindows => AppStrings.Preview_Pe_SubsysKernel,
		Subsystem.EfiApplication => AppStrings.Preview_Pe_SubsysEfi,
		_ => subsys.ToString(),
	};

	private static string? TryReadTargetFrameworkAttribute(MetadataReader mr) {
		foreach (CustomAttributeHandle caHandle in mr.CustomAttributes) {
			CustomAttribute ca = mr.GetCustomAttribute(caHandle);
			if (!IsTargetFrameworkAttributeConstructor(mr, ca.Constructor)) {
				continue;
			}

			BlobReader blob = mr.GetBlobReader(ca.Value);
			if (blob.Length < 4 || blob.ReadUInt16() != 0x0001) {
				continue;
			}

			string? frameworkName = blob.ReadSerializedString();
			if (!string.IsNullOrWhiteSpace(frameworkName)) {
				return frameworkName;
			}
		}
		return null;
	}

	private static bool IsTargetFrameworkAttributeConstructor(MetadataReader mr, EntityHandle ctorHandle) {
		if (ctorHandle.Kind == HandleKind.MemberReference) {
			MemberReference memberRef = mr.GetMemberReference((MemberReferenceHandle)ctorHandle);
			if (memberRef.Parent.Kind == HandleKind.TypeReference) {
				TypeReference typeRef = mr.GetTypeReference((TypeReferenceHandle)memberRef.Parent);
				return mr.StringComparer.Equals(typeRef.Name, "TargetFrameworkAttribute")
					&& mr.StringComparer.Equals(typeRef.Namespace, "System.Runtime.Versioning");
			}
		}
		return false;
	}

	private static string FormatFriendlyTargetFramework(string rawFramework) {
		// ".NETCoreApp,Version=v10.0" -> ".NET 10.0"
		const string netCorePrefix = ".NETCoreApp,Version=v";
		if (rawFramework.StartsWith(netCorePrefix, StringComparison.OrdinalIgnoreCase)) {
			string ver = rawFramework[netCorePrefix.Length..];
			if (double.TryParse(ver, NumberStyles.Float, CultureInfo.InvariantCulture, out double major) && major >= 5.0) {
				return $".NET {ver}";
			}
			return $".NET Core {ver}";
		}

		const string netFwPrefix = ".NETFramework,Version=v";
		if (rawFramework.StartsWith(netFwPrefix, StringComparison.OrdinalIgnoreCase)) {
			return $".NET Framework {rawFramework[netFwPrefix.Length..]}";
		}

		const string netStdPrefix = ".NETStandard,Version=v";
		if (rawFramework.StartsWith(netStdPrefix, StringComparison.OrdinalIgnoreCase)) {
			return $".NET Standard {rawFramework[netStdPrefix.Length..]}";
		}

		return rawFramework;
	}

	private static void AddIfNonEmpty(List<PreviewKeyValueItem> target, string key, string? value) {
		if (!string.IsNullOrWhiteSpace(value)) {
			target.Add(new PreviewKeyValueItem(key, value.Trim()));
		}
	}

	private static FilePreviewSnapshot BuildTextOrBinaryPreview(
		string normPath,
		string extPath,
		string ext,
		int requestedHexBytes,
		int requestedTextBytes,
		int requestedTextLines,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		byte[] buffer;
		long totalFileBytes;
		bool truncatedByBytes;

		using (FileStream fs = new(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
			totalFileBytes = fs.Length;
			if (totalFileBytes == 0) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.PlainText,
					FullPath = normPath,
					FileName = entry.Name,
					EncodingLabel = "UTF-8",
					LineEndingLabel = AppStrings.Preview_EmptyFile,
					SubtitleMeta = AppStrings.Preview_EmptyFileZeroBytes,
					LineNumbersGutter = "1",
					RawTextContent = string.Empty,
					LoadedBytes = 0,
					TotalFileBytes = 0,
					LoadedLineCount = 1,
					RequestedHexBytes = requestedHexBytes,
					RequestedTextBytes = requestedTextBytes,
					RequestedTextLines = requestedTextLines,
				};
			}

			int maxRead = Math.Max(
				JsonExtensions.Contains(ext) ? Math.Max(524288, requestedTextBytes) : requestedTextBytes,
				requestedHexBytes
			);
			int toRead = (int)Math.Min(totalFileBytes, maxRead);
			truncatedByBytes = totalFileBytes > toRead;
			buffer = new byte[toRead];
			int offset = 0;
			while (offset < toRead) {
				cancellationToken.ThrowIfCancellationRequested();
				int n = fs.Read(buffer, offset, toRead - offset);
				if (n <= 0) {
					break;
				}
				offset += n;
			}
			if (offset < buffer.Length) {
				Array.Resize(ref buffer, offset);
			}
		}

		return BuildTextOrBinaryPreviewFromBuffer(
			normPath,
			ext,
			buffer,
			totalFileBytes,
			truncatedByBytes,
			requestedHexBytes,
			requestedTextBytes,
			requestedTextLines,
			in entry,
			cancellationToken
		);
	}

	private static FilePreviewSnapshot BuildTextOrBinaryPreviewFromBuffer(
		string normPath,
		string ext,
		byte[] buffer,
		long totalFileBytes,
		bool truncatedByBytes,
		int requestedHexBytes,
		int requestedTextBytes,
		int requestedTextLines,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		if (buffer.Length == 0) {
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.PlainText,
				FullPath = normPath,
				FileName = entry.Name,
				EncodingLabel = "UTF-8",
				LineEndingLabel = AppStrings.Preview_EmptyFile,
				SubtitleMeta = AppStrings.Preview_EmptyFileZeroBytes,
				LineNumbersGutter = "1",
				RawTextContent = string.Empty,
				LoadedBytes = 0,
				TotalFileBytes = 0,
				LoadedLineCount = 1,
				RequestedHexBytes = requestedHexBytes,
				RequestedTextBytes = requestedTextBytes,
				RequestedTextLines = requestedTextLines,
			};
		}

		cancellationToken.ThrowIfCancellationRequested();

		bool forceTextHint = KnownTextExtensions.Contains(ext)
			|| MarkdownExtensions.Contains(ext)
			|| CsvExtensions.Contains(ext)
			|| IsKnownTextFileName(entry.Name);
		if (!TrySniffAndDecodeText(buffer, truncatedByBytes, forceTextHint, out string decodedText, out string encodingLabel)) {
			return BuildBinaryHexPreview(normPath, in entry, buffer, totalFileBytes, requestedHexBytes);
		}

		int textByteLimit = JsonExtensions.Contains(ext) ? Math.Max(524288, requestedTextBytes) : requestedTextBytes;
		bool textTruncatedByBytes = truncatedByBytes;
		if (buffer.Length > textByteLimit) {
			byte[] textSlice = new byte[textByteLimit];
			Buffer.BlockCopy(buffer, 0, textSlice, 0, textByteLimit);
			textTruncatedByBytes = true;
			if (TrySniffAndDecodeText(textSlice, isTruncatedSlice: true, forceTextHint, out string resniffedText, out string resniffedEnc)) {
				decodedText = resniffedText;
				encodingLabel = resniffedEnc;
			}
		}

		string lineEndingLabel = SniffLineEndingStyle(decodedText);
		BuildBoundedLinesAndGutter(
			decodedText,
			requestedTextLines,
			out string clampedText,
			out string gutterText,
			out int shownLineCount,
			out int consumedChars,
			out bool truncatedByLines
		);
		bool isTruncated = textTruncatedByBytes || truncatedByLines;
		int effectiveBufferBytes = Math.Min(buffer.Length, textByteLimit);
		long loadedBytes;
		if (!isTruncated) {
			loadedBytes = totalFileBytes;
		} else if (truncatedByLines && decodedText.Length > 0) {
			double ratio = Math.Clamp((double)consumedChars / decodedText.Length, 0.0, 1.0);
			long approx = (long)Math.Round(effectiveBufferBytes * ratio);
			loadedBytes = Math.Clamp(approx, 1L, Math.Max(1L, totalFileBytes - 1L));
		} else {
			loadedBytes = Math.Clamp(effectiveBufferBytes, 1L, Math.Max(1L, totalFileBytes - 1L));
		}

		bool canLoadMore = isTruncated
			&& shownLineCount < MaxCumulativeTextPreviewLines
			&& (truncatedByLines || effectiveBufferBytes < MaxCumulativeTextPreviewBytes);

		string meta = $"{encodingLabel}  ·  {lineEndingLabel}  ·  {FileFormatHelper.FormatSize(totalFileBytes)}";
		string detectedLanguageId = SyntaxHighlightingEngine.Instance.DetectLanguage(entry.Name, ext, clampedText);

		if (CsvExtensions.Contains(ext)) {
			char delimiter = ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase)
				? '\t'
				: SniffCsvDelimiter(decodedText);
			TabularPreviewData table = ParseDelimitedTable(decodedText, delimiter, isTruncated);
			if (table.Headers.Count >= 2 && table.Rows.Count > 0) {
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.TabularCsv,
					FullPath = normPath,
					FileName = entry.Name,
					SubtitleMeta = meta,
					EncodingLabel = encodingLabel,
					LineEndingLabel = lineEndingLabel,
					IsTruncated = isTruncated,
					CanLoadMore = canLoadMore,
					LoadedBytes = loadedBytes,
					TotalFileBytes = totalFileBytes,
					LoadedLineCount = shownLineCount,
					RequestedHexBytes = requestedHexBytes,
					RequestedTextBytes = effectiveBufferBytes,
					RequestedTextLines = requestedTextLines,
					LineNumbersGutter = gutterText,
					RawTextContent = clampedText,
					DetectedSyntaxLanguageId = detectedLanguageId,
					TabularData = table,
				};
			}
		}

		if (JsonExtensions.Contains(ext)) {
			StructuredJsonPreviewData? jsonData = FilePreviewAdvancedDecoders.TryParseStructuredJson(decodedText, textTruncatedByBytes);
			if (jsonData is not null) {
				string jsonMeta = $"{jsonData.RootKindSummary}  ·  {encodingLabel}  ·  {FileFormatHelper.FormatSize(totalFileBytes)}";
				return new FilePreviewSnapshot {
					Kind = FilePreviewKind.StructuredJson,
					FullPath = normPath,
					FileName = entry.Name,
					SubtitleMeta = jsonMeta,
					EncodingLabel = encodingLabel,
					LineEndingLabel = lineEndingLabel,
					IsTruncated = isTruncated,
					CanLoadMore = canLoadMore,
					LoadedBytes = loadedBytes,
					TotalFileBytes = totalFileBytes,
					LoadedLineCount = shownLineCount,
					RequestedHexBytes = requestedHexBytes,
					RequestedTextBytes = effectiveBufferBytes,
					RequestedTextLines = requestedTextLines,
					LineNumbersGutter = gutterText,
					RawTextContent = clampedText,
					DetectedSyntaxLanguageId = "json",
					JsonData = jsonData,
				};
			}
		}

		if (MarkdownExtensions.Contains(ext)) {
			IReadOnlyList<MarkdownPreviewBlock> blocks = ParseMarkdownBlocks(clampedText);
			return new FilePreviewSnapshot {
				Kind = FilePreviewKind.Markdown,
				FullPath = normPath,
				FileName = entry.Name,
				SubtitleMeta = meta,
				EncodingLabel = encodingLabel,
				LineEndingLabel = lineEndingLabel,
				IsTruncated = isTruncated,
				CanLoadMore = canLoadMore,
				LoadedBytes = loadedBytes,
				TotalFileBytes = totalFileBytes,
				LoadedLineCount = shownLineCount,
				RequestedHexBytes = requestedHexBytes,
				RequestedTextBytes = effectiveBufferBytes,
				RequestedTextLines = requestedTextLines,
				LineNumbersGutter = gutterText,
				RawTextContent = clampedText,
				DetectedSyntaxLanguageId = "markdown",
				MarkdownBlocks = blocks,
			};
		}

		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.PlainText,
			FullPath = normPath,
			FileName = entry.Name,
			SubtitleMeta = meta,
			EncodingLabel = encodingLabel,
			LineEndingLabel = lineEndingLabel,
			IsTruncated = isTruncated,
			CanLoadMore = canLoadMore,
			LoadedBytes = loadedBytes,
			TotalFileBytes = totalFileBytes,
			LoadedLineCount = shownLineCount,
			RequestedHexBytes = requestedHexBytes,
			RequestedTextBytes = effectiveBufferBytes,
			RequestedTextLines = requestedTextLines,
			LineNumbersGutter = gutterText,
			RawTextContent = clampedText,
			DetectedSyntaxLanguageId = detectedLanguageId,
		};
	}

	internal static bool TrySniffAndDecodeText(
		byte[] bytes,
		bool isTruncatedSlice,
		bool forceTextIfNoNullBytes,
		out string decoded,
		out string encodingLabel
	) {
		decoded = string.Empty;
		encodingLabel = string.Empty;

		if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) {
			int validLen = isTruncatedSlice ? TrimIncompleteUtf8Tail(bytes, 3, bytes.Length - 3) : (bytes.Length - 3);
			decoded = Encoding.UTF8.GetString(bytes, 3, validLen);
			encodingLabel = "UTF-8 BOM";
			return true;
		}

		if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00) {
			int evenLen = (bytes.Length - 4) / 4 * 4;
			decoded = Encoding.UTF32.GetString(bytes, 4, evenLen);
			encodingLabel = "UTF-32 LE";
			return true;
		}

		if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) {
			int evenLen = (bytes.Length - 2) / 2 * 2;
			decoded = Encoding.Unicode.GetString(bytes, 2, evenLen);
			encodingLabel = "UTF-16 LE";
			return true;
		}

		if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) {
			int evenLen = (bytes.Length - 2) / 2 * 2;
			decoded = Encoding.BigEndianUnicode.GetString(bytes, 2, evenLen);
			encodingLabel = "UTF-16 BE";
			return true;
		}

		// 检查前 8 KB 空字节分布，区分无 BOM UTF-16 与纯二进制文件
		int sampleLen = Math.Min(bytes.Length, 8192);
		int evenNulls = 0;
		int oddNulls = 0;
		for (int i = 0; i < sampleLen; i++) {
			if (bytes[i] == 0) {
				if ((i & 1) == 0) {
					evenNulls++;
				} else {
					oddNulls++;
				}
			}
		}

		if (oddNulls > sampleLen / 5 && evenNulls == 0) {
			int evenLen = bytes.Length / 2 * 2;
			decoded = Encoding.Unicode.GetString(bytes, 0, evenLen);
			encodingLabel = AppStrings.Preview_Enc_Utf16LeNoBom;
			return true;
		}
		if (evenNulls > sampleLen / 5 && oddNulls == 0) {
			int evenLen = bytes.Length / 2 * 2;
			decoded = Encoding.BigEndianUnicode.GetString(bytes, 0, evenLen);
			encodingLabel = AppStrings.Preview_Enc_Utf16BeNoBom;
			return true;
		}

		if (evenNulls + oddNulls > 0) {
			return false;
		}

		// 严格校验无 BOM UTF-8（若因 64 KB 截断切在多字节码点中间，先裁剪末尾残缺字节）
		int utf8ValidLen = isTruncatedSlice ? TrimIncompleteUtf8Tail(bytes, 0, bytes.Length) : bytes.Length;
		try {
			UTF8Encoding strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
			decoded = strictUtf8.GetString(bytes, 0, utf8ValidLen);
			if (!HasExcessiveControlChars(decoded) || forceTextIfNoNullBytes) {
				encodingLabel = "UTF-8";
				return true;
			}
		} catch (DecoderFallbackException) {
		}

		// 回退至 GB18030（兼容 GBK / GB2312 中文无 BOM 源码、CSV 与旧日志）
		try {
			Encoding gb18030 = Encoding.GetEncoding("GB18030");
			int gbLen = isTruncatedSlice && bytes.Length > 1 && bytes[^1] >= 0x81 ? bytes.Length - 1 : bytes.Length;
			string gbCandidate = gb18030.GetString(bytes, 0, gbLen);
			if (!HasExcessiveControlChars(gbCandidate) || forceTextIfNoNullBytes) {
				decoded = gbCandidate;
				encodingLabel = "GB18030";
				return true;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return false;
	}

	private static int TrimIncompleteUtf8Tail(byte[] bytes, int startOffset, int count) {
		if (count <= 0) {
			return 0;
		}

		int end = startOffset + count;
		int idx = end - 1;
		int continuationBytes = 0;
		while (idx >= startOffset && continuationBytes < 3 && (bytes[idx] & 0xC0) == 0x80) {
			continuationBytes++;
			idx--;
		}

		if (idx < startOffset) {
			return count;
		}

		byte lead = bytes[idx];
		int expectedSeqLen;
		if ((lead & 0x80) == 0x00) {
			expectedSeqLen = 1;
		} else if ((lead & 0xE0) == 0xC0) {
			expectedSeqLen = 2;
		} else if ((lead & 0xF0) == 0xE0) {
			expectedSeqLen = 3;
		} else if ((lead & 0xF8) == 0xF0) {
			expectedSeqLen = 4;
		} else {
			return count;
		}

		int actualSeqLen = continuationBytes + 1;
		if (actualSeqLen < expectedSeqLen) {
			return idx - startOffset;
		}
		return count;
	}

	private static bool HasExcessiveControlChars(string sample) {
		int checkLen = Math.Min(sample.Length, 4096);
		if (checkLen == 0) {
			return false;
		}

		int weirdCtrl = 0;
		for (int i = 0; i < checkLen; i++) {
			char c = sample[i];
			if (c is < (char)32 and not ('\r' or '\n' or '\t' or '\f' or '\b')) {
				weirdCtrl++;
			}
		}
		return (weirdCtrl * 20) > checkLen;
	}

	internal static string SniffLineEndingStyle(string text) {
		int crlf = 0;
		int loneLf = 0;
		int loneCr = 0;

		for (int i = 0; i < text.Length; i++) {
			char c = text[i];
			if (c == '\r') {
				if (i + 1 < text.Length && text[i + 1] == '\n') {
					crlf++;
					i++;
				} else {
					loneCr++;
				}
			} else if (c == '\n') {
				loneLf++;
			}
		}

		if (crlf > 0 && loneLf == 0 && loneCr == 0) {
			return "CRLF";
		}
		if (loneLf > 0 && crlf == 0 && loneCr == 0) {
			return "LF";
		}
		if (loneCr > 0 && crlf == 0 && loneLf == 0) {
			return "CR";
		}
		if (crlf == 0 && loneLf == 0 && loneCr == 0) {
			return AppStrings.Preview_LineEnding_SingleLine;
		}
		return AppStrings.Preview_LineEnding_Mixed;
	}

	private static void BuildBoundedLinesAndGutter(
		string rawText,
		int maxLines,
		out string boundedContent,
		out string gutterNumbers,
		out int lineCount,
		out int consumedChars,
		out bool truncatedByLines
	) {
		int safeMaxLines = Math.Max(1, maxLines);
		StringBuilder textBuilder = new(Math.Min(rawText.Length, 32768));
		StringBuilder gutterBuilder = new(2048);

		using StringReader reader = new(rawText);
		lineCount = 0;
		consumedChars = 0;
		truncatedByLines = false;

		string? line;
		while ((line = reader.ReadLine()) is not null) {
			if (lineCount >= safeMaxLines) {
				truncatedByLines = true;
				break;
			}
			lineCount++;
			consumedChars += line.Length + 1;
			if (lineCount > 1) {
				_ = textBuilder.AppendLine();
				_ = gutterBuilder.AppendLine();
			}
			// 展开 Tab 为 4 空格，保证等宽代码预览缩进与行号基线严格对齐
			_ = textBuilder.Append(line.Replace("\t", "    ", StringComparison.Ordinal));
			_ = gutterBuilder.Append(lineCount.ToString(CultureInfo.InvariantCulture));
		}

		if (!truncatedByLines) {
			consumedChars = rawText.Length;
		} else {
			consumedChars = Math.Min(consumedChars, rawText.Length);
		}

		if (lineCount == 0) {
			lineCount = 1;
			_ = gutterBuilder.Append('1');
		}

		boundedContent = textBuilder.ToString();
		gutterNumbers = gutterBuilder.ToString();
	}

	private static char SniffCsvDelimiter(string text) {
		int firstBreak = text.IndexOfAny(['\r', '\n']);
		ReadOnlySpan<char> firstLine = firstBreak >= 0 ? text.AsSpan(0, firstBreak) : text.AsSpan();
		int commas = 0;
		int semicolons = 0;
		int tabs = 0;
		bool inQuotes = false;

		for (int i = 0; i < firstLine.Length; i++) {
			char c = firstLine[i];
			if (c == '"') {
				inQuotes = !inQuotes;
			} else if (!inQuotes) {
				if (c == ',') {
					commas++;
				} else if (c == ';') {
					semicolons++;
				} else if (c == '\t') {
					tabs++;
				}
			}
		}

		if (tabs > commas && tabs >= semicolons) {
			return '\t';
		}
		if (semicolons > commas) {
			return ';';
		}
		return ',';
	}

	internal static TabularPreviewData ParseDelimitedTable(string text, char delimiter, bool outerTruncated) {
		List<List<string>> rawRows = [];
		List<string> currentRow = [];
		StringBuilder cell = new();
		bool inQuotes = false;
		bool hitRowLimit = false;

		for (int i = 0; i < text.Length; i++) {
			char c = text[i];
			if (inQuotes) {
				if (c == '"') {
					if (i + 1 < text.Length && text[i + 1] == '"') {
						_ = cell.Append('"');
						i++;
					} else {
						inQuotes = false;
					}
				} else {
					_ = cell.Append(c);
				}
			} else {
				if (c == '"' && cell.Length == 0) {
					inQuotes = true;
				} else if (c == delimiter) {
					if (currentRow.Count < MaxCsvColumns) {
						currentRow.Add(cell.ToString());
					}
					_ = cell.Clear();
				} else if (c is '\r' or '\n') {
					if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') {
						i++;
					}
					if (currentRow.Count < MaxCsvColumns) {
						currentRow.Add(cell.ToString());
					}
					_ = cell.Clear();

					if (currentRow.Count > 1 || (currentRow.Count == 1 && currentRow[0].Length > 0)) {
						rawRows.Add(currentRow);
						currentRow = [];
						if (rawRows.Count > MaxCsvPreviewRows) {
							hitRowLimit = true;
							break;
						}
					} else {
						currentRow.Clear();
					}
				} else {
					_ = cell.Append(c);
				}
			}
		}

		if (!hitRowLimit && (cell.Length > 0 || currentRow.Count > 0)) {
			if (currentRow.Count < MaxCsvColumns) {
				currentRow.Add(cell.ToString());
			}
			if (currentRow.Count > 1 || (currentRow.Count == 1 && currentRow[0].Length > 0)) {
				rawRows.Add(currentRow);
			}
		}

		if (rawRows.Count == 0) {
			return new TabularPreviewData([], [], 0, outerTruncated);
		}

		int colCount = 0;
		for (int r = 0; r < rawRows.Count; r++) {
			if (rawRows[r].Count > colCount) {
				colCount = rawRows[r].Count;
			}
		}
		colCount = Math.Min(colCount, MaxCsvColumns);

		List<string> headers = new(colCount);
		List<string> firstRow = rawRows[0];
		for (int c = 0; c < colCount; c++) {
			string h = c < firstRow.Count && !string.IsNullOrWhiteSpace(firstRow[c])
				? firstRow[c].Trim()
				: LocalizationManager.FormatText(AppStrings.Preview_CsvColumnFallbackFormat, c + 1);
			headers.Add(h);
		}

		List<IReadOnlyList<string>> bodyRows = new(Math.Max(0, rawRows.Count - 1));
		for (int r = 1; r < rawRows.Count; r++) {
			List<string> src = rawRows[r];
			string[] padded = new string[colCount];
			for (int c = 0; c < colCount; c++) {
				padded[c] = c < src.Count ? src[c].Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal) : string.Empty;
			}
			bodyRows.Add(padded);
		}

		return new TabularPreviewData(headers, bodyRows, bodyRows.Count, outerTruncated || hitRowLimit);
	}

	internal static IReadOnlyList<MarkdownPreviewBlock> ParseMarkdownBlocks(string markdownText) {
		List<MarkdownPreviewBlock> blocks = [];
		List<string> allLines = SplitLines(markdownText);

		bool inFence = false;
		string? fenceLang = null;
		StringBuilder codeBuilder = new();
		StringBuilder paragraphBuilder = new();

		void FlushParagraph() {
			if (paragraphBuilder.Length > 0) {
				blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.Paragraph, StripInlineMarkdownNoise(paragraphBuilder.ToString())));
				_ = paragraphBuilder.Clear();
			}
		}

		for (int i = 0; i < allLines.Count; i++) {
			string line = allLines[i];
			string trimmed = line.TrimStart();
			if (trimmed.StartsWith("```", StringComparison.Ordinal)) {
				FlushParagraph();
				if (!inFence) {
					inFence = true;
					fenceLang = trimmed[3..].Trim();
					_ = codeBuilder.Clear();
				} else {
					blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.CodeBlock, codeBuilder.ToString().TrimEnd('\r', '\n'), fenceLang));
					inFence = false;
					fenceLang = null;
					_ = codeBuilder.Clear();
				}
				continue;
			}

			if (inFence) {
				if (codeBuilder.Length > 0) {
					_ = codeBuilder.AppendLine();
				}
				_ = codeBuilder.Append(line.Replace("\t", "    ", StringComparison.Ordinal));
				continue;
			}

			if (string.IsNullOrWhiteSpace(trimmed)) {
				FlushParagraph();
				continue;
			}

			// GFM 管道表格：当前行含 '|' 且下一行为对齐分隔线（| --- | :---: | ---: |）
			if (i + 1 < allLines.Count
				&& trimmed.Contains('|')
				&& TryParseMarkdownTableDelimiter(allLines[i + 1], out List<MarkdownTableAlignment> alignments)) {
				List<string> headers = ParseMarkdownTableRowCells(trimmed);
				if (headers.Count > 0 && alignments.Count > 0) {
					FlushParagraph();
					int colCount = Math.Max(headers.Count, alignments.Count);
					NormalizeTableRowInPlace(headers, colCount);
					while (alignments.Count < colCount) {
						alignments.Add(MarkdownTableAlignment.Left);
					}

					List<IReadOnlyList<string>> rows = [];
					int rowIdx = i + 2;
					while (rowIdx < allLines.Count) {
						string rowLine = allLines[rowIdx].Trim();
						if (string.IsNullOrEmpty(rowLine) || !rowLine.Contains('|') || rowLine.StartsWith("```", StringComparison.Ordinal)) {
							break;
						}
						List<string> cells = ParseMarkdownTableRowCells(rowLine);
						NormalizeTableRowInPlace(cells, colCount);
						rows.Add(cells);
						rowIdx++;
					}

					blocks.Add(new MarkdownPreviewBlock(
						MarkdownBlockKind.Table,
						string.Join(" | ", headers),
						LanguageTag: null,
						TableHeaders: headers,
						TableRows: rows,
						TableAlignments: alignments
					));
					i = rowIdx - 1;
					continue;
				}
			}

			if (trimmed.StartsWith("# ", StringComparison.Ordinal)) {
				FlushParagraph();
				blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.Heading1, StripInlineMarkdownNoise(trimmed[2..].Trim())));
				continue;
			}
			if (trimmed.StartsWith("## ", StringComparison.Ordinal)) {
				FlushParagraph();
				blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.Heading2, StripInlineMarkdownNoise(trimmed[3..].Trim())));
				continue;
			}
			if (trimmed.StartsWith("### ", StringComparison.Ordinal) || trimmed.StartsWith("#### ", StringComparison.Ordinal)) {
				FlushParagraph();
				int hashEnd = trimmed.IndexOf(' ');
				string headingBody = hashEnd > 0 ? trimmed[(hashEnd + 1)..].Trim() : trimmed.TrimStart('#').Trim();
				blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.Heading3, StripInlineMarkdownNoise(headingBody)));
				continue;
			}
			if (trimmed.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">") {
				FlushParagraph();
				string quoteText = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
				if (quoteText.Length > 0) {
					blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.Quote, StripInlineMarkdownNoise(quoteText)));
				}
				continue;
			}
			if (trimmed.StartsWith("- ", StringComparison.Ordinal)
				|| trimmed.StartsWith("* ", StringComparison.Ordinal)
				|| trimmed.StartsWith("+ ", StringComparison.Ordinal)) {
				FlushParagraph();
				blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.BulletItem, "•  " + StripInlineMarkdownNoise(trimmed[2..].Trim())));
				continue;
			}

			if (paragraphBuilder.Length > 0) {
				_ = paragraphBuilder.Append(' ');
			}
			_ = paragraphBuilder.Append(trimmed);
		}

		if (inFence && codeBuilder.Length > 0) {
			blocks.Add(new MarkdownPreviewBlock(MarkdownBlockKind.CodeBlock, codeBuilder.ToString().TrimEnd('\r', '\n'), fenceLang));
		}
		FlushParagraph();
		return blocks;
	}

	private static List<string> SplitLines(string text) {
		List<string> lines = [];
		using StringReader reader = new(text);
		string? line;
		while ((line = reader.ReadLine()) is not null) {
			lines.Add(line);
		}
		return lines;
	}

	private static bool TryParseMarkdownTableDelimiter(string rawLine, out List<MarkdownTableAlignment> alignments) {
		alignments = [];
		string trimmed = rawLine.Trim();
		if (string.IsNullOrEmpty(trimmed) || !trimmed.Contains('|') || !trimmed.Contains('-')) {
			return false;
		}

		List<string> rawCells = SplitPipeCellsRaw(trimmed);
		if (rawCells.Count == 0) {
			return false;
		}

		foreach (string rawCell in rawCells) {
			string c = rawCell.Trim();
			if (c.Length < 1) {
				return false;
			}
			bool leftColon = c.StartsWith(':');
			bool rightColon = c.EndsWith(':');
			int dashStart = leftColon ? 1 : 0;
			int dashEnd = rightColon ? c.Length - 1 : c.Length;
			int dashCount = dashEnd - dashStart;
			if (dashCount < 1) {
				return false;
			}
			for (int k = dashStart; k < dashEnd; k++) {
				if (c[k] != '-') {
					return false;
				}
			}
			MarkdownTableAlignment align = (leftColon, rightColon) switch {
				(true, true) => MarkdownTableAlignment.Center,
				(false, true) => MarkdownTableAlignment.Right,
				_ => MarkdownTableAlignment.Left,
			};
			alignments.Add(align);
		}
		return alignments.Count > 0;
	}

	private static List<string> ParseMarkdownTableRowCells(string rawLine) {
		List<string> rawCells = SplitPipeCellsRaw(rawLine.Trim());
		List<string> cleaned = new(rawCells.Count);
		foreach (string cell in rawCells) {
			cleaned.Add(StripInlineMarkdownNoise(cell.Trim().Replace("\\|", "|", StringComparison.Ordinal)));
		}
		return cleaned;
	}

	private static List<string> SplitPipeCellsRaw(string trimmed) {
		int start = trimmed.StartsWith('|') ? 1 : 0;
		int end = trimmed.EndsWith('|') && !(trimmed.Length >= 2 && trimmed[^2] == '\\')
			? trimmed.Length - 1
			: trimmed.Length;
		if (end < start) {
			return [];
		}

		List<string> result = [];
		StringBuilder sb = new();
		for (int i = start; i < end; i++) {
			char ch = trimmed[i];
			if (ch == '\\' && i + 1 < end && trimmed[i + 1] == '|') {
				_ = sb.Append("\\|");
				i++;
				continue;
			}
			if (ch == '|') {
				result.Add(sb.ToString());
				_ = sb.Clear();
				continue;
			}
			_ = sb.Append(ch);
		}
		result.Add(sb.ToString());
		return result;
	}

	private static void NormalizeTableRowInPlace(List<string> cells, int colCount) {
		while (cells.Count < colCount) {
			cells.Add(string.Empty);
		}
		if (cells.Count > colCount) {
			cells.RemoveRange(colCount, cells.Count - colCount);
		}
	}

	private static string StripInlineMarkdownNoise(string raw) {
		if (string.IsNullOrEmpty(raw)) {
			return string.Empty;
		}
		return raw
			.Replace("**", string.Empty, StringComparison.Ordinal)
			.Replace("__", string.Empty, StringComparison.Ordinal)
			.Replace("`", string.Empty, StringComparison.Ordinal);
	}

	private static FilePreviewSnapshot BuildLocalArchivePreview(
		string normPath,
		string extPath,
		int requestedHexBytes,
		in FileEntry entry,
		CancellationToken cancellationToken
	) {
		byte[] headBuffer;
		long totalFileBytes;
		int clampedHexLimit = Math.Clamp(requestedHexBytes, MinBinaryHexPreviewBytes, MaxCumulativeBinaryHexBytes);

		using (FileStream fs = new(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
			totalFileBytes = fs.Length;
			int toRead = (int)Math.Min(totalFileBytes, clampedHexLimit);
			headBuffer = toRead > 0 ? new byte[toRead] : [];
			int offset = 0;
			while (offset < toRead) {
				cancellationToken.ThrowIfCancellationRequested();
				int read = fs.Read(headBuffer, offset, toRead - offset);
				if (read <= 0) {
					break;
				}
				offset += read;
			}
			if (offset < headBuffer.Length) {
				Array.Resize(ref headBuffer, offset);
			}
		}

		ArchiveManifestPreviewData manifest = ArchiveFileSystemProvider.Instance.BuildArchiveManifestPreviewFromDisk(
			normPath,
			totalFileBytes,
			maxPreviewEntries: 200,
			cancellationToken
		);
		FilePreviewSnapshot hexSlice = BuildBinaryHexPreview(normPath, in entry, headBuffer, totalFileBytes, clampedHexLimit);
		return CombineArchiveManifestAndHexSnapshot(normPath, entry.Name, manifest, hexSlice);
	}

	private static FilePreviewSnapshot CombineArchiveManifestAndHexSnapshot(
		string fullPath,
		string fileName,
		ArchiveManifestPreviewData manifest,
		FilePreviewSnapshot hexSlice
	) {
		List<string> metaParts = [manifest.FormatLabel];
		if (string.IsNullOrEmpty(manifest.WarningMessage)) {
			string countPart = manifest.TotalDirectoryCount > 0
				? LocalizationManager.FormatText(AppStrings.Preview_ArchiveFilesAndDirsFormat, manifest.TotalFileCount.ToString("N0"), manifest.TotalDirectoryCount.ToString("N0"))
				: LocalizationManager.FormatText(AppStrings.Preview_ArchiveFilesOnlyFormat, manifest.TotalFileCount.ToString("N0"));
			metaParts.Add(countPart);
			metaParts.Add($"{FileFormatHelper.FormatSize(manifest.UncompressedBytes)} → {FileFormatHelper.FormatSize(manifest.CompressedBytes)}");
		} else {
			metaParts.Add(FileFormatHelper.FormatSize(manifest.CompressedBytes));
		}
		if (manifest.HasEncryptedEntries) {
			metaParts.Add(AppStrings.Preview_ArchiveEncryptedTag);
		}

		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.ArchiveManifest,
			FullPath = fullPath,
			FileName = fileName,
			SubtitleMeta = string.Join("  ·  ", metaParts),
			ArchiveData = manifest,
			IsTruncated = hexSlice.IsTruncated,
			CanLoadMore = hexSlice.CanLoadMore,
			LoadedBytes = hexSlice.LoadedBytes,
			TotalFileBytes = hexSlice.TotalFileBytes,
			LoadedLineCount = hexSlice.LoadedLineCount,
			RequestedHexBytes = hexSlice.RequestedHexBytes,
			RequestedTextBytes = hexSlice.RequestedTextBytes,
			RequestedTextLines = hexSlice.RequestedTextLines,
			LineNumbersGutter = hexSlice.LineNumbersGutter,
			RawTextContent = hexSlice.RawTextContent,
			BinaryBytes = hexSlice.BinaryBytes,
		};
	}

	private static FilePreviewSnapshot BuildBinaryHexPreview(
		string normPath,
		in FileEntry entry,
		byte[] buffer,
		long totalBytes,
		int requestedHexBytes
	) {
		int clampedLimit = Math.Clamp(requestedHexBytes, MinBinaryHexPreviewBytes, MaxCumulativeBinaryHexBytes);
		int len = Math.Min(buffer.Length, clampedLimit);
		string offsetFmt = len > 0x10000 ? "X6" : "X4";
		StringBuilder hexSb = new(len * 4);
		StringBuilder gutterSb = new(Math.Max(256, ((len / 16) + 1) * 8));

		for (int offset = 0; offset < len; offset += 16) {
			if (offset > 0) {
				_ = hexSb.AppendLine();
				_ = gutterSb.AppendLine();
			}
			_ = gutterSb.Append(offset.ToString(offsetFmt, CultureInfo.InvariantCulture));

			int rowCount = Math.Min(16, len - offset);
			for (int b = 0; b < 16; b++) {
				if (b < rowCount) {
					_ = hexSb.Append(buffer[offset + b].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
				} else {
					_ = hexSb.Append("   ");
				}
				if (b == 7) {
					_ = hexSb.Append(' ');
				}
			}

			_ = hexSb.Append("  ");
			for (int b = 0; b < rowCount; b++) {
				byte val = buffer[offset + b];
				_ = hexSb.Append(val is >= 32 and <= 126 ? (char)val : '.');
			}
		}

		bool isTruncated = totalBytes > len;
		bool canLoadMore = isTruncated && len < MaxCumulativeBinaryHexBytes;
		byte[] binarySlice = len == buffer.Length ? buffer : buffer[..len];

		return new FilePreviewSnapshot {
			Kind = FilePreviewKind.BinaryHex,
			FullPath = normPath,
			FileName = entry.Name,
			SubtitleMeta = LocalizationManager.FormatText(AppStrings.Preview_BinarySubtitleFormat, FileFormatHelper.FormatSize(totalBytes)),
			IsTruncated = isTruncated,
			CanLoadMore = canLoadMore,
			LoadedBytes = len,
			TotalFileBytes = totalBytes,
			LoadedLineCount = (len + 15) / 16,
			RequestedHexBytes = len,
			RequestedTextBytes = DefaultTextPreviewBytes,
			RequestedTextLines = DefaultTextPreviewLines,
			LineNumbersGutter = gutterSb.ToString(),
			RawTextContent = hexSb.ToString(),
			BinaryBytes = binarySlice,
		};
	}

	private static string FormatFileAttributes(FileAttributes attrs) {
		List<string> flags = [];
		if ((attrs & FileAttributes.ReadOnly) != 0) {
			flags.Add(AppStrings.ColorFilter_Attr_ReadOnly);
		}
		if ((attrs & FileAttributes.Hidden) != 0) {
			flags.Add(AppStrings.ColorFilter_Attr_Hidden);
		}
		if ((attrs & FileAttributes.System) != 0) {
			flags.Add(AppStrings.ColorFilter_Attr_System);
		}
		if ((attrs & FileAttributes.ReparsePoint) != 0) {
			flags.Add(AppStrings.Preview_Attr_SymlinkJunction);
		}
		if ((attrs & FileAttributes.Compressed) != 0) {
			flags.Add(AppStrings.Preview_Attr_NtfsCompressed);
		}
		if ((attrs & FileAttributes.Encrypted) != 0) {
			flags.Add(AppStrings.Preview_Attr_EfsEncrypted);
		}
		return flags.Count > 0 ? string.Join(" / ", flags) : AppStrings.Preview_Attr_Normal;
	}
}
