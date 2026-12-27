using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.Services;

public readonly record struct ThumbnailVisualSnapshot(
	BitmapSource? Thumbnail,
	int NaturalWidth,
	int NaturalHeight,
	bool IsImageCandidate,
	bool IsPending
) {
	public bool HasDimensions => NaturalWidth > 0 && NaturalHeight > 0;

	public string DimensionsBadgeText => HasDimensions ? $"{NaturalWidth}×{NaturalHeight}" : string.Empty;
}

public interface IThumbnailCacheService {
	bool IsThumbnailSupportedExtension(string? extension);

	bool IsRasterImageExtension(string? extension);

	ThumbnailVisualSnapshot ResolveThumbnail(
		in FileEntry entry,
		int requestedDecodePixelEdge,
		bool autoQueue = true
	);

	bool TryReadImageDimensionsFast(string fullPath, string? extension, out int width, out int height);

	void ClearCache();

	event Action<IReadOnlyList<string>>? ThumbnailsUpdated;
}

/// <summary>
/// 零文件锁高帧率缩略图异步解码与内存 LRU 缓存服务（M10）：
/// 1. 所有图像文件一律以 <c>FileShare.ReadWrite | FileShare.Delete</c> 打开，头部尺寸毫秒级嗅探，解码入内存并 <c>Freeze()</c> 后立即释放文件句柄；
/// 2. 按 <c>(FullPath, ModifiedTime.Ticks, SizeBytes)</c> 自动校验缓存有效性，文件被外部改写后自动重解码；
/// 3. 支持按卡片缩放档位（<c>256px / 384px / 512px</c>）渐进升级解码分辨率，视频等非位图格式自动回退至 STA <c>IShellItemImageFactory (SIIGBF_THUMBNAILONLY)</c>。
/// </summary>
public sealed class ThumbnailCacheService : IThumbnailCacheService {
	private const int MaxCacheEntries = 512;
	private const long MaxMemoryBufferedImageBytes = 20L * 1024L * 1024L;
	private const long MaxDecodableImageBytes = 128L * 1024L * 1024L;

	private static readonly FrozenSet<string> RasterImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".heic", ".jfif",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenSet<string> ShellThumbnailFallbackExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	public static ThumbnailCacheService Instance { get; } = new();

	private readonly record struct ThumbnailRequest(
		string FullPath,
		string Extension,
		long ModifiedTicks,
		long SizeBytes,
		int DecodeBucketPx
	);

	private sealed class CachedThumbnailRecord {
		public required string FullPath { get; init; }
		public required long ModifiedTicks { get; set; }
		public required long SizeBytes { get; set; }
		public required int DecodedEdgePx { get; set; }
		public required BitmapSource? Bitmap { get; set; }
		public required int NaturalWidth { get; set; }
		public required int NaturalHeight { get; set; }
	}

	private readonly object lruGate = new();
	private readonly Dictionary<string, LinkedListNode<CachedThumbnailRecord>> lruMap =
		new(MaxCacheEntries, StringComparer.OrdinalIgnoreCase);
	private readonly LinkedList<CachedThumbnailRecord> lruOrder = new();

	private readonly ConcurrentDictionary<string, int> pendingDecodeBuckets = new(StringComparer.OrdinalIgnoreCase);
	private readonly Channel<ThumbnailRequest> decodeChannel;

	private readonly object notifyGate = new();
	private readonly List<string> pendingUiNotifications = [];
	private int uiFlushScheduled;

	public event Action<IReadOnlyList<string>>? ThumbnailsUpdated;

	private ThumbnailCacheService() {
		decodeChannel = Channel.CreateBounded<ThumbnailRequest>(new BoundedChannelOptions(256) {
			SingleReader = false,
			SingleWriter = false,
			FullMode = BoundedChannelFullMode.DropOldest,
		});

		// 启动 2 条 STA 解码线程（兼容 WIC BitmapDecoder 与 IShellItemImageFactory Shell 视频帧提取）
		for (int i = 0; i < 2; i++) {
			Thread worker = new(RunDecodeWorkerLoop) {
				Name = $"SFE-ThumbnailWorker-{i + 1}",
				IsBackground = true,
			};
			worker.SetApartmentState(ApartmentState.STA);
			worker.Start();
		}
	}

	public bool IsRasterImageExtension(string? extension) {
		return !string.IsNullOrEmpty(extension) && RasterImageExtensions.Contains(extension);
	}

	public bool IsThumbnailSupportedExtension(string? extension) {
		return !string.IsNullOrEmpty(extension)
			&& (RasterImageExtensions.Contains(extension) || ShellThumbnailFallbackExtensions.Contains(extension));
	}

	public ThumbnailVisualSnapshot ResolveThumbnail(
		in FileEntry entry,
		int requestedDecodePixelEdge,
		bool autoQueue = true
	) {
		if (entry.Kind != FileEntryKind.File || entry.SizeBytes <= 0 || string.IsNullOrEmpty(entry.FullPath)) {
			return default;
		}

		string ext = entry.Extension;
		bool isRaster = IsRasterImageExtension(ext);
		bool isShellThumb = !isRaster && ShellThumbnailFallbackExtensions.Contains(ext);
		if (!isRaster && !isShellThumb) {
			return default;
		}

		int bucketPx = QuantizeDecodeBucket(requestedDecodePixelEdge);
		long modTicks = entry.ModifiedTime.Ticks;
		long sizeBytes = entry.SizeBytes;

		BitmapSource? existingBitmap = null;
		int natW = 0;
		int natH = 0;
		bool foundExactOrHigher = false;

		lock (lruGate) {
			if (lruMap.TryGetValue(entry.FullPath, out LinkedListNode<CachedThumbnailRecord>? node)) {
				CachedThumbnailRecord rec = node.Value;
				if (rec.ModifiedTicks == modTicks && rec.SizeBytes == sizeBytes) {
					lruOrder.Remove(node);
					lruOrder.AddFirst(node);
					existingBitmap = rec.Bitmap;
					natW = rec.NaturalWidth;
					natH = rec.NaturalHeight;
					bool alreadyFullRes = natW > 0 && natH > 0 && rec.DecodedEdgePx >= Math.Max(natW, natH);
					foundExactOrHigher = rec.DecodedEdgePx >= bucketPx || alreadyFullRes || (rec.Bitmap is null && rec.DecodedEdgePx > 0);
				} else {
					lruOrder.Remove(node);
					_ = lruMap.Remove(entry.FullPath);
				}
			}
		}

		if (foundExactOrHigher) {
			return new ThumbnailVisualSnapshot(existingBitmap, natW, natH, isRaster, IsPending: false);
		}

		if (autoQueue) {
			QueueThumbnailDecode(entry.FullPath, ext, modTicks, sizeBytes, bucketPx);
		}

		return new ThumbnailVisualSnapshot(existingBitmap, natW, natH, isRaster, IsPending: true);
	}

	private static int QuantizeDecodeBucket(int requestedPx) {
		if (requestedPx <= 256) {
			return 256;
		}
		if (requestedPx <= 384) {
			return 384;
		}
		return 512;
	}

	private void QueueThumbnailDecode(string fullPath, string ext, long modTicks, long sizeBytes, int bucketPx) {
		while (true) {
			if (pendingDecodeBuckets.TryGetValue(fullPath, out int queuedBucket)) {
				if (queuedBucket >= bucketPx) {
					return;
				}
				if (pendingDecodeBuckets.TryUpdate(fullPath, bucketPx, queuedBucket)) {
					break;
				}
			} else if (pendingDecodeBuckets.TryAdd(fullPath, bucketPx)) {
				break;
			}
		}

		_ = decodeChannel.Writer.TryWrite(new ThumbnailRequest(fullPath, ext, modTicks, sizeBytes, bucketPx));
	}

	public void ClearCache() {
		lock (lruGate) {
			lruMap.Clear();
			lruOrder.Clear();
		}
		pendingDecodeBuckets.Clear();
	}

	private void RunDecodeWorkerLoop() {
		ChannelReader<ThumbnailRequest> reader = decodeChannel.Reader;
		while (true) {
			try {
				if (!reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) {
					break;
				}

				while (reader.TryRead(out ThumbnailRequest req)) {
					if (pendingDecodeBuckets.TryGetValue(req.FullPath, out int latestBucket) && latestBucket > req.DecodeBucketPx) {
						// 已有更高分辨率请求排队，直接合并到最新档位一次解完
						req = req with { DecodeBucketPx = latestBucket };
					}
					_ = pendingDecodeBuckets.TryRemove(new KeyValuePair<string, int>(req.FullPath, req.DecodeBucketPx));

					DecodeSingleThumbnailSafe(in req);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private void DecodeSingleThumbnailSafe(in ThumbnailRequest req) {
		if (req.SizeBytes <= 0 || req.SizeBytes > MaxDecodableImageBytes) {
			StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, null, 0, 0);
			return;
		}

		int natW = 0;
		int natH = 0;
		BitmapSource? decoded = null;

		if (ExplorerLocation.TryParseArchiveVirtualPath(req.FullPath, out string archFile, out string archInner)) {
			if (IsRasterImageExtension(req.Extension) && req.SizeBytes <= MaxMemoryBufferedImageBytes) {
				byte[]? archBytes = ArchiveFileSystemProvider.Instance.ReadEntryHeadBytes(
					archFile,
					archInner,
					(int)MaxMemoryBufferedImageBytes,
					out _,
					out bool archTruncated,
					out _
				);
				if (archBytes is not null && !archTruncated && archBytes.Length > 0) {
					try {
						using MemoryStream archMs = new(archBytes, writable: false);
						decoded = DecodeBitmapFromStream(archMs, req.DecodeBucketPx, ref natW, ref natH);
					} catch (Exception ex) {
						Debug.WriteLine(ex);
					}
				}
			}

			StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, decoded, natW, natH);
			EnqueueUiNotification(req.FullPath);
			return;
		}

		if (IsRasterImageExtension(req.Extension)) {
			_ = TryReadImageDimensionsFast(req.FullPath, req.Extension, out natW, out natH);
			decoded = TryDecodeWicThumbnailZeroLock(req.FullPath, req.SizeBytes, req.DecodeBucketPx, ref natW, ref natH);
		}

		if (decoded is null && ShellThumbnailFallbackExtensions.Contains(req.Extension)) {
			decoded = TryExtractShellThumbnailOnly(req.FullPath, req.DecodeBucketPx);
		}

		StoreInCache(req.FullPath, req.ModifiedTicks, req.SizeBytes, req.DecodeBucketPx, decoded, natW, natH);
		EnqueueUiNotification(req.FullPath);
	}

	private static BitmapSource? TryDecodeWicThumbnailZeroLock(
		string fullPath,
		long sizeBytes,
		int targetEdgePx,
		ref int naturalWidth,
		ref int naturalHeight
	) {
		try {
			if (sizeBytes <= MaxMemoryBufferedImageBytes) {
				byte[] rawBytes;
				using (FileStream fs = new(
					fullPath,
					FileMode.Open,
					FileAccess.Read,
					FileShare.ReadWrite | FileShare.Delete,
					bufferSize: 32768,
					FileOptions.SequentialScan
				)) {
					int len = (int)Math.Min(fs.Length, MaxMemoryBufferedImageBytes);
					rawBytes = new byte[len];
					int offset = 0;
					while (offset < len) {
						int r = fs.Read(rawBytes, offset, len - offset);
						if (r <= 0) {
							break;
						}
						offset += r;
					}
				}

				using MemoryStream ms = new(rawBytes, writable: false);
				return DecodeBitmapFromStream(ms, targetEdgePx, ref naturalWidth, ref naturalHeight);
			}

			using FileStream largeStream = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 65536,
				FileOptions.SequentialScan
			);
			return DecodeBitmapFromStream(largeStream, targetEdgePx, ref naturalWidth, ref naturalHeight);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static BitmapSource? DecodeBitmapFromStream(
		Stream stream,
		int targetEdgePx,
		ref int naturalWidth,
		ref int naturalHeight
	) {
		if (naturalWidth <= 0 || naturalHeight <= 0) {
			BitmapDecoder headerDecoder = BitmapDecoder.Create(
				stream,
				BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
				BitmapCacheOption.None
			);
			if (headerDecoder.Frames.Count > 0) {
				naturalWidth = headerDecoder.Frames[0].PixelWidth;
				naturalHeight = headerDecoder.Frames[0].PixelHeight;
			}
			stream.Position = 0;
		}

		BitmapImage bmp = new();
		bmp.BeginInit();
		bmp.CacheOption = BitmapCacheOption.OnLoad;
		bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
		bmp.StreamSource = stream;

		if (naturalWidth > 0 && naturalHeight > 0) {
			int maxNatural = Math.Max(naturalWidth, naturalHeight);
			if (maxNatural > targetEdgePx) {
				if (naturalWidth >= naturalHeight) {
					bmp.DecodePixelWidth = targetEdgePx;
				} else {
					bmp.DecodePixelHeight = targetEdgePx;
				}
			}
		} else {
			bmp.DecodePixelWidth = targetEdgePx;
		}

		bmp.EndInit();
		bmp.Freeze();

		if (naturalWidth <= 0 || naturalHeight <= 0) {
			naturalWidth = bmp.PixelWidth;
			naturalHeight = bmp.PixelHeight;
		}

		return bmp;
	}

	private void StoreInCache(
		string fullPath,
		long modTicks,
		long sizeBytes,
		int decodedEdgePx,
		BitmapSource? bitmap,
		int natW,
		int natH
	) {
		lock (lruGate) {
			if (lruMap.TryGetValue(fullPath, out LinkedListNode<CachedThumbnailRecord>? existingNode)) {
				CachedThumbnailRecord existing = existingNode.Value;
				existing.ModifiedTicks = modTicks;
				existing.SizeBytes = sizeBytes;
				if (decodedEdgePx >= existing.DecodedEdgePx || existing.Bitmap is null) {
					existing.DecodedEdgePx = decodedEdgePx;
					existing.Bitmap = bitmap;
				}
				if (natW > 0 && natH > 0) {
					existing.NaturalWidth = natW;
					existing.NaturalHeight = natH;
				}
				lruOrder.Remove(existingNode);
				lruOrder.AddFirst(existingNode);
				return;
			}

			if (lruMap.Count >= MaxCacheEntries && lruOrder.Last is not null) {
				LinkedListNode<CachedThumbnailRecord> evicted = lruOrder.Last;
				lruOrder.RemoveLast();
				_ = lruMap.Remove(evicted.Value.FullPath);
			}

			CachedThumbnailRecord record = new() {
				FullPath = fullPath,
				ModifiedTicks = modTicks,
				SizeBytes = sizeBytes,
				DecodedEdgePx = decodedEdgePx,
				Bitmap = bitmap,
				NaturalWidth = natW,
				NaturalHeight = natH,
			};
			lruMap[fullPath] = lruOrder.AddFirst(record);
		}
	}

	private void EnqueueUiNotification(string fullPath) {
		if (ThumbnailsUpdated is null) {
			return;
		}

		lock (notifyGate) {
			pendingUiNotifications.Add(fullPath);
		}

		if (Interlocked.CompareExchange(ref uiFlushScheduled, 1, 0) == 0) {
			Dispatcher? uiDisp = Application.Current?.Dispatcher;
			if (uiDisp is not null && !uiDisp.HasShutdownStarted) {
				_ = uiDisp.BeginInvoke(FlushUiNotifications, DispatcherPriority.Background);
			} else {
				FlushUiNotifications();
			}
		}
	}

	private void FlushUiNotifications() {
		_ = Interlocked.Exchange(ref uiFlushScheduled, 0);
		string[] batch;
		lock (notifyGate) {
			if (pendingUiNotifications.Count == 0) {
				return;
			}
			batch = pendingUiNotifications.ToArray();
			pendingUiNotifications.Clear();
		}
		ThumbnailsUpdated?.Invoke(batch);
	}

	/// <summary>
	/// 纯二进制文件头微秒级分辨率嗅探（仅读取前 64B ~ 32KB，零像素解码开销，覆盖 PNG / JPEG / GIF / BMP / WebP / ICO）。
	/// </summary>
	public bool TryReadImageDimensionsFast(string fullPath, string? extension, out int width, out int height) {
		width = 0;
		height = 0;

		if (string.IsNullOrWhiteSpace(fullPath)) {
			return false;
		}

		try {
			using FileStream fs = new(
				fullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 4096,
				FileOptions.SequentialScan
			);

			Span<byte> hdr = stackalloc byte[64];
			int read = fs.Read(hdr);
			if (read < 16) {
				return false;
			}

			// 1. PNG: 89 50 4E 47 0D 0A 1A 0A + IHDR (width @ 16..20 BE, height @ 20..24 BE)
			if (read >= 24
				&& hdr[0] == 0x89 && hdr[1] == 0x50 && hdr[2] == 0x4E && hdr[3] == 0x47
				&& hdr[4] == 0x0D && hdr[5] == 0x0A && hdr[6] == 0x1A && hdr[7] == 0x0A) {
				int w = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(16, 4));
				int h = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(20, 4));
				if (w > 0 && h > 0) {
					width = w;
					height = h;
					return true;
				}
			}

			// 2. GIF: "GIF87a" / "GIF89a" (width @ 6..8 LE, height @ 8..10 LE)
			if (hdr[0] == (byte)'G' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'8') {
				int w = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(6, 2));
				int h = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(8, 2));
				if (w > 0 && h > 0) {
					width = w;
					height = h;
					return true;
				}
			}

			// 3. BMP: "BM" + DIB header (width @ 18..22 LE, height @ 22..26 LE)
			if (read >= 26 && hdr[0] == (byte)'B' && hdr[1] == (byte)'M') {
				uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(14, 4));
				if (dibSize >= 40) {
					int w = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(18, 4));
					int h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(22, 4)));
					if (w > 0 && h > 0 && w <= 65536 && h <= 65536) {
						width = w;
						height = h;
						return true;
					}
				}
			}

			// 4. WebP: "RIFF" .... "WEBP" ("VP8 " / "VP8L" / "VP8X")
			if (read >= 30
				&& hdr[0] == (byte)'R' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'F'
				&& hdr[8] == (byte)'W' && hdr[9] == (byte)'E' && hdr[10] == (byte)'B' && hdr[11] == (byte)'P') {
				if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)' ' && hdr[23] == 0x9D && hdr[24] == 0x01 && hdr[25] == 0x2A) {
					width = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(26, 2)) & 0x3FFF;
					height = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(28, 2)) & 0x3FFF;
					return width > 0 && height > 0;
				}
				if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'L' && hdr[20] == 0x2F) {
					uint bits = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(21, 4));
					width = (int)(bits & 0x3FFF) + 1;
					height = (int)((bits >> 14) & 0x3FFF) + 1;
					return width > 0 && height > 0;
				}
				if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'X') {
					width = 1 + (hdr[24] | (hdr[25] << 8) | (hdr[26] << 16));
					height = 1 + (hdr[27] | (hdr[28] << 8) | (hdr[29] << 16));
					return width > 0 && height > 0;
				}
			}

			// 5. ICO: 00 00 01 00 + count (选最大帧尺寸，0 代表 256)
			if (string.Equals(extension, ".ico", StringComparison.OrdinalIgnoreCase)
				&& hdr[0] == 0 && hdr[1] == 0 && hdr[2] == 1 && hdr[3] == 0) {
				int count = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(4, 2));
				if (count > 0 && count <= 64) {
					fs.Position = 6;
					Span<byte> dirEntry = stackalloc byte[16];
					int bestW = 0;
					int bestH = 0;
					for (int i = 0; i < count; i++) {
						if (fs.Read(dirEntry) < 16) {
							break;
						}
						int fw = dirEntry[0] == 0 ? 256 : dirEntry[0];
						int fh = dirEntry[1] == 0 ? 256 : dirEntry[1];
						if (fw * fh > bestW * bestH) {
							bestW = fw;
							bestH = fh;
						}
					}
					if (bestW > 0 && bestH > 0) {
						width = bestW;
						height = bestH;
						return true;
					}
				}
			}

			// 6. JPEG: FF D8 ... 扫描 SOF0..SOF15 段读取帧宽高
			if (hdr[0] == 0xFF && hdr[1] == 0xD8) {
				return TryScanJpegSofDimensions(fs, out width, out height);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return false;
	}

	private static bool TryScanJpegSofDimensions(FileStream fs, out int width, out int height) {
		width = 0;
		height = 0;
		fs.Position = 2;
		Span<byte> markerBuf = stackalloc byte[9];

		for (int guard = 0; guard < 256 && fs.Position < fs.Length - 8; guard++) {
			int b = fs.ReadByte();
			if (b < 0) {
				return false;
			}
			if (b != 0xFF) {
				continue;
			}

			int marker;
			do {
				marker = fs.ReadByte();
			} while (marker == 0xFF);

			if (marker < 0 || marker is 0xD9 or 0xDA) {
				return false;
			}
			if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD8)) {
				continue;
			}

			if (fs.Read(markerBuf.Slice(0, 2)) < 2) {
				return false;
			}
			int segLen = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(0, 2));
			if (segLen < 2) {
				return false;
			}

			bool isSof = (marker >= 0xC0 && marker <= 0xC3)
				|| (marker >= 0xC5 && marker <= 0xC7)
				|| (marker >= 0xC9 && marker <= 0xCB)
				|| (marker >= 0xCD && marker <= 0xCF);

			if (isSof && segLen >= 7) {
				if (fs.Read(markerBuf.Slice(0, 5)) < 5) {
					return false;
				}
				int h = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(1, 2));
				int w = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(3, 2));
				if (w > 0 && h > 0) {
					width = w;
					height = h;
					return true;
				}
				return false;
			}

			fs.Position += segLen - 2;
		}

		return false;
	}

	private static BitmapSource? TryExtractShellThumbnailOnly(string fullPath, int edgePx) {
		nint hBitmap = nint.Zero;
		IShellItemImageFactory? factory = null;
		try {
			Guid iid = typeof(IShellItemImageFactory).GUID;
			int hr = SHCreateItemFromParsingName(fullPath, nint.Zero, ref iid, out factory);
			if (hr != 0 || factory is null) {
				return null;
			}

			NativeSize sz = new() { cx = edgePx, cy = edgePx };
			// 0x08 = SIIGBF_THUMBNAILONLY（仅在系统存在真实视频帧缩略图时返回，绝不拿模糊放大图标冒充缩略图）
			hr = factory.GetImage(sz, 0x08, out hBitmap);
			if (hr != 0 || hBitmap == nint.Zero) {
				return null;
			}

			BitmapSource bmp = Imaging.CreateBitmapSourceFromHBitmap(
				hBitmap,
				nint.Zero,
				Int32Rect.Empty,
				BitmapSizeOptions.FromEmptyOptions()
			);
			bmp.Freeze();
			return bmp;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		} finally {
			if (hBitmap != nint.Zero) {
				_ = DeleteObject(hBitmap);
			}
			if (factory is not null && Marshal.IsComObject(factory)) {
				_ = Marshal.ReleaseComObject(factory);
			}
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeSize {
		public int cx;
		public int cy;
	}

	[ComImport]
	[Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IShellItemImageFactory {
		[PreserveSig]
		int GetImage([In] NativeSize size, [In] int flags, out nint phbm);
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int SHCreateItemFromParsingName(
		[MarshalAs(UnmanagedType.LPWStr)] string pszPath,
		nint pbc,
		ref Guid riid,
		out IShellItemImageFactory? ppv
	);

	[DllImport("gdi32.dll", ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DeleteObject(nint hObject);
}
