using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.NtfsIndex;

public sealed class NtfsVolumeStatusItem {
	public required string DriveRoot { get; init; }

	public required bool IsReady { get; init; }

	public required bool IsUsnJournalActive { get; init; }

	public required int FileCount { get; init; }

	public required int DirectoryCount { get; init; }

	public required double InitialScanMilliseconds { get; init; }

	public required string StatusDetail { get; init; }
}

/// <summary>
/// 单个本地 NTFS 卷的高密度内存 MFT 目录树、0ms 文件夹大小聚合表与 USN Journal 实时增量引擎。
/// </summary>
internal sealed class NtfsVolumeIndex : IDisposable {
	private const int MaxAncestorDepth = 256;

	private struct NodeSlot {
		public int ParentRecordIndex;
		public string Name;
		public long SizeBytes;
		public long ModifiedFileTime;
		public long CreatedFileTime;
		public uint Attributes;
		public byte Flags; // bit0 = Active, bit1 = IsDirectory, bit2 = ReachableFromRoot

		public readonly bool IsActive => (Flags & 0x01) != 0;
		public readonly bool IsDirectory => (Flags & 0x02) != 0;
		public readonly bool IsReachable => (Flags & 0x04) != 0;
	}

	private struct DirAggregate {
		public long TotalBytes;
		public long FileCount;
		public long SubdirectoryCount;
	}

	private readonly record struct DirChildKey(int ParentRecordIndex, string UpperName);

	private sealed class StagingExtensionInfo {
		public bool HasStandardInfo;
		public uint FileAttributes;
		public long CreationFileTime;
		public long ModificationFileTime;
		public bool HasPrimaryDataSize;
		public long PrimaryDataSizeBytes;
		public long FallbackSizeBytes;
		public List<ParsedFileNameLink> ExtraLinks = [];
	}

	private readonly string drivePrefixNoSlash; // e.g. "C:"
	private readonly ReaderWriterLockSlim rwLock = new(LockRecursionPolicy.NoRecursion);

	private nint liveVolumeHandle = -1;
	private ulong usnJournalId;
	private long nextUsn;
	private bool isUsnActive;
	private bool isReady;
	private double scanElapsedMs;
	private string statusDetail = AppStrings.Ntfs_Vol_Uninitialized;

	private NodeSlot[] slots = [];
	private int maxActiveRecordIndex;
	private int activeFileCount;
	private int activeDirectoryCount;

	private readonly Dictionary<int, DirAggregate> dirAggregates = [];
	private readonly Dictionary<DirChildKey, int> dirChildLookup = [];
	private readonly Dictionary<int, List<int>> childDirectoriesByParent = [];
	private List<(int FileRecordIndex, int ExtraParentRecordIndex, string Name)> extraHardLinks = [];

	public string DriveRoot { get; }

	public char DriveLetter { get; }

	public bool IsReady => Volatile.Read(ref isReady);

	public NtfsVolumeIndex(char driveLetter) {
		DriveLetter = char.ToUpperInvariant(driveLetter);
		drivePrefixNoSlash = $"{DriveLetter}:";
		DriveRoot = $"{DriveLetter}:\\";
	}

	public NtfsVolumeStatusItem GetStatusSnapshot() {
		rwLock.EnterReadLock();
		try {
			return new NtfsVolumeStatusItem {
				DriveRoot = DriveRoot,
				IsReady = isReady,
				IsUsnJournalActive = isUsnActive,
				FileCount = activeFileCount,
				DirectoryCount = activeDirectoryCount,
				InitialScanMilliseconds = scanElapsedMs,
				StatusDetail = statusDetail,
			};
		} finally {
			rwLock.ExitReadLock();
		}
	}

	/// <summary>
	/// 供离线单元测试直接注入解析后的 MFT 记录集合以构建完整树索引与文件夹大小聚合（无需管理员句柄）。
	/// </summary>
	internal void BuildFromSyntheticRecords(IReadOnlyList<ParsedMftRecord> records) {
		Stopwatch sw = Stopwatch.StartNew();
		int maxIdx = NtfsMftNative.RootDirectoryRecordIndex;
		for (int i = 0; i < records.Count; i++) {
			if (records[i].RecordIndex > maxIdx) {
				maxIdx = records[i].RecordIndex;
			}
			if (records[i].BaseRecordIndex > maxIdx) {
				maxIdx = records[i].BaseRecordIndex;
			}
		}

		NodeSlot[] nextSlots = new NodeSlot[maxIdx + 16];
		Dictionary<int, StagingExtensionInfo> extensions = [];
		List<(int FileRecordIndex, int ExtraParentRecordIndex, string Name)> nextHardLinks = [];

		for (int i = 0; i < records.Count; i++) {
			IngestParsedRecordIntoStaging(records[i], ref nextSlots, extensions, nextHardLinks);
		}

		FinalizeStagedIndex(nextSlots, maxIdx, extensions, nextHardLinks, sw.Elapsed.TotalMilliseconds, usnActive: false, detail: AppStrings.Ntfs_Vol_SnapshotReady);
	}

	public unsafe bool TryBuildFromLiveVolume(CancellationToken cancellationToken = default) {
		Stopwatch sw = Stopwatch.StartNew();
		CloseVolumeHandle();

		string devicePath = $@"\\.\{DriveLetter}:";
		nint hVol = NtfsMftNative.CreateFileW(
			devicePath,
			NtfsMftNative.GenericRead,
			NtfsMftNative.FileShareReadWriteDelete,
			nint.Zero,
			NtfsMftNative.OpenExisting,
			0,
			nint.Zero
		);

		if (hVol is -1 or 0) {
			int err = Marshal.GetLastWin32Error();
			SetFailedStatus(LocalizationManager.Format(nameof(AppStrings.Ntfs_Vol_OpenHandleFailedFormat), "Failed to open volume handle (Win32={0})", err));
			return false;
		}

		try {
			NtfsMftNative.NtfsVolumeDataBuffer volData = default;
			if (!NtfsMftNative.DeviceIoControl(
				hVol,
				NtfsMftNative.FsctlGetNtfsVolumeData,
				null,
				0,
				&volData,
				(uint)sizeof(NtfsMftNative.NtfsVolumeDataBuffer),
				out _,
				nint.Zero)) {
				SetFailedStatus(LocalizationManager.Format(nameof(AppStrings.Ntfs_Vol_FsctlFailedFormat), "FSCTL_GET_NTFS_VOLUME_DATA failed (Win32={0})", Marshal.GetLastWin32Error()));
				_ = NtfsMftNative.CloseHandle(hVol);
				return false;
			}

			uint recordSize = volData.BytesPerFileRecordSegment;
			uint clusterSize = volData.BytesPerCluster;
			if (recordSize is < 512 or > 16384 || clusterSize < 512 || volData.MftValidDataLength <= 0) {
				SetFailedStatus(AppStrings.Ntfs_Vol_InvalidGeometry);
				_ = NtfsMftNative.CloseHandle(hVol);
				return false;
			}

			// 1. 扫描 $MFT 前先锚定当前 USN Journal 游标，保证扫描窗口期内的磁盘变动零漏帧
			NtfsMftNative.UsnJournalDataV0 journalData = default;
			bool hasUsn = NtfsMftNative.DeviceIoControl(
				hVol,
				NtfsMftNative.FsctlQueryUsnJournal,
				null,
				0,
				&journalData,
				(uint)sizeof(NtfsMftNative.UsnJournalDataV0),
				out _,
				nint.Zero
			);

			// 2. 读取 MFT Record #0 ($MFT 自身) 解出完整物理簇区间 (Data Runs)
			byte[] rec0 = new byte[recordSize];
			if (!NtfsMftNative.TryFetchSingleFileRecordByFsctl(hVol, 0, recordSize, rec0)) {
				SetFailedStatus(AppStrings.Ntfs_Vol_ReadRootMftFailed);
				_ = NtfsMftNative.CloseHandle(hVol);
				return false;
			}

			List<NtfsDataRun> mftRuns = NtfsMftNative.ExtractUnnamedDataRunsFromRecord(
				rec0,
				out List<int> extRecordIndices,
				out List<NtfsDataRun> nonResAttrListRuns
			);

			if (nonResAttrListRuns.Count > 0) {
				byte[] attrListBytes = ReadRunsBytes(hVol, nonResAttrListRuns, clusterSize, maxBytes: 4 * 1024 * 1024);
				NtfsMftNative.ParseAttributeListForDataExtents(attrListBytes, extRecordIndices);
			}

			if (extRecordIndices.Count > 0) {
				byte[] extBuf = new byte[recordSize];
				foreach (int extIdx in extRecordIndices) {
					if (NtfsMftNative.TryFetchSingleFileRecordByFsctl(hVol, extIdx, recordSize, extBuf)) {
						List<NtfsDataRun> more = NtfsMftNative.ExtractUnnamedDataRunsFromRecord(extBuf, out _, out _);
						mftRuns.AddRange(more);
					}
				}
			}

			mftRuns.Sort(static (a, b) => a.StartingVcn.CompareTo(b.StartingVcn));
			if (mftRuns.Count == 0) {
				SetFailedStatus(AppStrings.Ntfs_Vol_EmptyDataRuns);
				_ = NtfsMftNative.CloseHandle(hVol);
				return false;
			}

			long totalValidBytes = volData.MftValidDataLength;
			int estimatedRecords = (int)Math.Min(int.MaxValue - 64, (totalValidBytes / recordSize) + 16);
			NodeSlot[] nextSlots = new NodeSlot[Math.Max(1024, estimatedRecords)];
			Dictionary<int, StagingExtensionInfo> extensions = [];
			List<(int FileRecordIndex, int ExtraParentRecordIndex, string Name)> nextHardLinks = [];
			ParsedMftRecord reusableParsed = new();

			// 3. 按 4 MB 连续大块顺序直读 $MFT 所有物理簇区间
			const int chunkTargetBytes = 4 * 1024 * 1024;
			int alignedChunkBytes = (int)(chunkTargetBytes - (chunkTargetBytes % recordSize));
			byte[] ioBuf = ArrayPool<byte>.Shared.Rent(alignedChunkBytes);
			int maxSeenRecordIdx = NtfsMftNative.RootDirectoryRecordIndex;

			try {
				long remainingValidBytes = totalValidBytes;
				foreach (NtfsDataRun run in mftRuns) {
					cancellationToken.ThrowIfCancellationRequested();
					if (remainingValidBytes <= 0) {
						break;
					}

					long runByteOffset = run.PhysicalLcn * clusterSize;
					long runTotalBytes = Math.Min(remainingValidBytes, run.ClusterCount * clusterSize);
					long baseRecordIndexOfRun = run.StartingVcn * clusterSize / recordSize;

					if (!NtfsMftNative.SetFilePointerEx(hVol, runByteOffset, out _, 0)) {
						continue;
					}

					long consumedInRun = 0;
					while (consumedInRun < runTotalBytes) {
						cancellationToken.ThrowIfCancellationRequested();
						uint toRead = (uint)Math.Min(alignedChunkBytes, runTotalBytes - consumedInRun);
						// 对齐扇区读取长度
						uint sectorAlignedRead = (toRead + volData.BytesPerSector - 1U) & ~(volData.BytesPerSector - 1U);
						if (sectorAlignedRead > (uint)ioBuf.Length) {
							sectorAlignedRead = (uint)alignedChunkBytes;
						}

						uint actualRead;
						fixed (byte* pIo = ioBuf) {
							if (!NtfsMftNative.ReadFile(hVol, pIo, sectorAlignedRead, out actualRead, nint.Zero) || actualRead < recordSize) {
								break;
							}
						}

						uint usableBytes = Math.Min(actualRead, toRead);
						int recordsInChunk = (int)(usableBytes / recordSize);
						int firstRecIdxInChunk = (int)(baseRecordIndexOfRun + (consumedInRun / recordSize));

						for (int r = 0; r < recordsInChunk; r++) {
							int recIdx = firstRecIdxInChunk + r;
							// 跳过系统保留元数据槽位 0..23（仅保留 #5 根目录 "."）
							if (recIdx is < NtfsMftNative.FirstUserRecordIndex and not NtfsMftNative.RootDirectoryRecordIndex) {
								continue;
							}

							Span<byte> recSpan = ioBuf.AsSpan(r * (int)recordSize, (int)recordSize);
							if (!NtfsMftNative.ApplyUsaFixupInPlace(recSpan)) {
								continue;
							}
							if (!NtfsMftNative.TryParseMftRecord(recSpan, recIdx, reusableParsed)) {
								continue;
							}

							if (recIdx > maxSeenRecordIdx) {
								maxSeenRecordIdx = recIdx;
							}
							if (reusableParsed.BaseRecordIndex > maxSeenRecordIdx) {
								maxSeenRecordIdx = reusableParsed.BaseRecordIndex;
							}

							IngestParsedRecordIntoStaging(reusableParsed, ref nextSlots, extensions, nextHardLinks);
						}

						consumedInRun += recordsInChunk * recordSize;
					}

					remainingValidBytes -= runTotalBytes;
				}
			} finally {
				ArrayPool<byte>.Shared.Return(ioBuf);
			}

			FinalizeStagedIndex(
				nextSlots,
				maxSeenRecordIdx,
				extensions,
				nextHardLinks,
				sw.Elapsed.TotalMilliseconds,
				usnActive: hasUsn,
				detail: hasUsn ? AppStrings.Ntfs_Vol_MftUsnLive : AppStrings.Ntfs_Vol_MftReadyNoUsn
			);

			liveVolumeHandle = hVol;
			if (hasUsn) {
				usnJournalId = journalData.UsnJournalID;
				nextUsn = journalData.NextUsn;
				// 立即回放扫描期间产生的增量 USN 事件
				_ = PollAndApplyUsnChanges(out _);
			}
			return true;
		} catch (OperationCanceledException) {
			_ = NtfsMftNative.CloseHandle(hVol);
			throw;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			_ = NtfsMftNative.CloseHandle(hVol);
			SetFailedStatus(LocalizationManager.Format(nameof(AppStrings.Ntfs_Vol_ScanExceptionFormat), "Scan error: {0}", ex.Message));
			return false;
		}
	}

	private static unsafe byte[] ReadRunsBytes(nint hVol, IReadOnlyList<NtfsDataRun> runs, uint clusterSize, int maxBytes) {
		using MemoryStream ms = new();
		byte[] buf = new byte[65536];
		foreach (NtfsDataRun run in runs) {
			long offset = run.PhysicalLcn * clusterSize;
			long remain = Math.Min(maxBytes - ms.Length, run.ClusterCount * clusterSize);
			if (remain <= 0 || !NtfsMftNative.SetFilePointerEx(hVol, offset, out _, 0)) {
				break;
			}
			while (remain > 0) {
				uint ask = (uint)Math.Min(buf.Length, remain);
				uint got;
				fixed (byte* p = buf) {
					if (!NtfsMftNative.ReadFile(hVol, p, ask, out got, nint.Zero) || got == 0) {
						remain = 0;
						break;
					}
				}
				ms.Write(buf, 0, (int)got);
				remain -= got;
			}
		}
		return ms.ToArray();
	}

	private static void IngestParsedRecordIntoStaging(
		ParsedMftRecord parsed,
		ref NodeSlot[] nextSlots,
		Dictionary<int, StagingExtensionInfo> extensions,
		List<(int FileRecordIndex, int ExtraParentRecordIndex, string Name)> nextHardLinks
	) {
		int targetBase = parsed.BaseRecordIndex;
		if (targetBase is < NtfsMftNative.FirstUserRecordIndex and not NtfsMftNative.RootDirectoryRecordIndex) {
			return;
		}

		if (targetBase >= nextSlots.Length) {
			Array.Resize(ref nextSlots, Math.Max(targetBase + 1024, (int)(nextSlots.Length * 1.25)));
		}

		if (parsed.RecordIndex != targetBase) {
			// 扩展 MFT 记录（Extension Record）：暂存以在收尾阶段合并回 Base 记录
			if (!extensions.TryGetValue(targetBase, out StagingExtensionInfo? extInfo)) {
				extInfo = new StagingExtensionInfo();
				extensions[targetBase] = extInfo;
			}
			if (parsed.HasStandardInfo) {
				extInfo.HasStandardInfo = true;
				extInfo.FileAttributes |= parsed.FileAttributes;
				extInfo.CreationFileTime = parsed.CreationFileTime;
				extInfo.ModificationFileTime = parsed.ModificationFileTime;
			}
			if (parsed.HasPrimaryDataStreamSize) {
				extInfo.HasPrimaryDataSize = true;
				extInfo.PrimaryDataSizeBytes = parsed.PrimaryDataSizeBytes;
			}
			if (parsed.FallbackFileNameSizeBytes > extInfo.FallbackSizeBytes) {
				extInfo.FallbackSizeBytes = parsed.FallbackFileNameSizeBytes;
			}
			for (int k = 0; k < parsed.NameLinks.Count; k++) {
				NtfsMftNative.UpsertNameLinkForParent(extInfo.ExtraLinks, parsed.NameLinks[k]);
			}
			return;
		}

		ref NodeSlot slot = ref nextSlots[targetBase];
		byte flags = 0x01;
		if (parsed.IsDirectory || targetBase == NtfsMftNative.RootDirectoryRecordIndex) {
			flags |= 0x02;
		}

		slot.Flags = flags;
		slot.Attributes = parsed.FileAttributes;
		slot.CreatedFileTime = parsed.CreationFileTime;
		slot.ModifiedFileTime = parsed.ModificationFileTime;
		slot.SizeBytes = parsed.IsDirectory
			? 0
			: (parsed.HasPrimaryDataStreamSize ? parsed.PrimaryDataSizeBytes : parsed.FallbackFileNameSizeBytes);

		if (targetBase == NtfsMftNative.RootDirectoryRecordIndex) {
			slot.ParentRecordIndex = NtfsMftNative.RootDirectoryRecordIndex;
			slot.Name = string.Empty;
			return;
		}

		if (parsed.NameLinks.Count > 0) {
			slot.ParentRecordIndex = parsed.NameLinks[0].ParentRecordIndex;
			slot.Name = parsed.NameLinks[0].Name;

			if (!parsed.IsDirectory && parsed.NameLinks.Count > 1) {
				for (int k = 1; k < parsed.NameLinks.Count; k++) {
					nextHardLinks.Add((targetBase, parsed.NameLinks[k].ParentRecordIndex, parsed.NameLinks[k].Name));
				}
			}
		}
	}

	private void FinalizeStagedIndex(
		NodeSlot[] nextSlots,
		int maxIdx,
		Dictionary<int, StagingExtensionInfo> extensions,
		List<(int FileRecordIndex, int ExtraParentRecordIndex, string Name)> nextHardLinks,
		double elapsedMs,
		bool usnActive,
		string detail
	) {
		// 确保 #5 根目录始终激活
		nextSlots[NtfsMftNative.RootDirectoryRecordIndex].Flags = 0x01 | 0x02 | 0x04;
		nextSlots[NtfsMftNative.RootDirectoryRecordIndex].ParentRecordIndex = NtfsMftNative.RootDirectoryRecordIndex;
		nextSlots[NtfsMftNative.RootDirectoryRecordIndex].Name = string.Empty;
		nextSlots[NtfsMftNative.RootDirectoryRecordIndex].Attributes |= (uint)FileAttributes.Directory;

		// 1. 合并所有扩展记录属性至 Base 记录
		foreach (KeyValuePair<int, StagingExtensionInfo> kv in extensions) {
			int baseIdx = kv.Key;
			if ((uint)baseIdx >= (uint)nextSlots.Length || !nextSlots[baseIdx].IsActive) {
				continue;
			}
			ref NodeSlot baseSlot = ref nextSlots[baseIdx];
			StagingExtensionInfo ext = kv.Value;

			if (ext.HasStandardInfo) {
				baseSlot.Attributes |= ext.FileAttributes;
				if (baseSlot.CreatedFileTime == 0) {
					baseSlot.CreatedFileTime = ext.CreationFileTime;
				}
				if (baseSlot.ModifiedFileTime == 0) {
					baseSlot.ModifiedFileTime = ext.ModificationFileTime;
				}
			}
			if (!baseSlot.IsDirectory && ext.HasPrimaryDataSize) {
				baseSlot.SizeBytes = ext.PrimaryDataSizeBytes;
			} else if (!baseSlot.IsDirectory && baseSlot.SizeBytes == 0 && ext.FallbackSizeBytes > 0) {
				baseSlot.SizeBytes = ext.FallbackSizeBytes;
			}

			for (int k = 0; k < ext.ExtraLinks.Count; k++) {
				ParsedFileNameLink link = ext.ExtraLinks[k];
				if (string.IsNullOrEmpty(baseSlot.Name)) {
					baseSlot.ParentRecordIndex = link.ParentRecordIndex;
					baseSlot.Name = link.Name;
				} else if (baseSlot.ParentRecordIndex == link.ParentRecordIndex) {
					// 若原名是 8.3 短名则升级为长名
					if (link.Namespace != 2) {
						baseSlot.Name = link.Name;
					}
				} else if (!baseSlot.IsDirectory) {
					nextHardLinks.Add((baseIdx, link.ParentRecordIndex, link.Name));
				}
			}
		}

		// 2. 标记所有可追溯至根目录 #5（且不经过 $Extend #11 等孤儿元数据分支）的有效节点，构建目录查找表并完成自底向上大小汇总
		Dictionary<int, DirAggregate> nextAggs = [];
		Dictionary<DirChildKey, int> nextDirLookup = [];
		Dictionary<int, List<int>> nextChildrenByParent = [];

		// 0 = 未检查, 1 = 正在遍历（环路检测）, 2 = 可达 #5, 3 = 不可达
		byte[] reachState = new byte[maxIdx + 1];
		reachState[NtfsMftNative.RootDirectoryRecordIndex] = 2;

		bool IsReachableFromRoot(int idx) {
			if ((uint)idx > (uint)maxIdx || !nextSlots[idx].IsActive) {
				return false;
			}
			if (idx != NtfsMftNative.RootDirectoryRecordIndex
				&& (idx < NtfsMftNative.FirstUserRecordIndex || string.IsNullOrEmpty(nextSlots[idx].Name))) {
				return false;
			}

			byte st = reachState[idx];
			if (st == 2) {
				return true;
			}
			if (st is 1 or 3) {
				return false;
			}

			reachState[idx] = 1;
			int p = nextSlots[idx].ParentRecordIndex;
			bool ok = p != idx && IsReachableFromRoot(p) && nextSlots[p].IsDirectory;
			reachState[idx] = ok ? (byte)2 : (byte)3;
			return ok;
		}

		int fileCnt = 0;
		int dirCnt = 0;
		nextAggs[NtfsMftNative.RootDirectoryRecordIndex] = default;

		for (int i = NtfsMftNative.RootDirectoryRecordIndex; i <= maxIdx; i++) {
			if (!nextSlots[i].IsActive) {
				continue;
			}
			if (i != NtfsMftNative.RootDirectoryRecordIndex && !IsReachableFromRoot(i)) {
				nextSlots[i].Flags = 0;
				continue;
			}

			nextSlots[i].Flags |= 0x04;
			if (i == NtfsMftNative.RootDirectoryRecordIndex) {
				continue;
			}

			int parentIdx = nextSlots[i].ParentRecordIndex;
			if (nextSlots[i].IsDirectory) {
				dirCnt++;
				if (!nextAggs.ContainsKey(i)) {
					nextAggs[i] = default;
				}
				nextDirLookup[new DirChildKey(parentIdx, nextSlots[i].Name.ToUpperInvariant())] = i;
				if (!nextChildrenByParent.TryGetValue(parentIdx, out List<int>? siblings)) {
					siblings = [];
					nextChildrenByParent[parentIdx] = siblings;
				}
				siblings.Add(i);

				PropagateDeltaToAncestorsCore(nextSlots, nextAggs, parentIdx, deltaBytes: 0, deltaFiles: 0, deltaDirs: 1);
			} else {
				fileCnt++;
				PropagateDeltaToAncestorsCore(nextSlots, nextAggs, parentIdx, deltaBytes: nextSlots[i].SizeBytes, deltaFiles: 1, deltaDirs: 0);
			}
		}

		// 3. 过滤并汇总跨目录额外硬链接
		List<(int FileRecordIndex, int ExtraParentRecordIndex, string Name)> validHardLinks = new(nextHardLinks.Count);
		for (int h = 0; h < nextHardLinks.Count; h++) {
			(int fileIdx, int extraParentIdx, string extraName) = nextHardLinks[h];
			if ((uint)fileIdx <= (uint)maxIdx
				&& (uint)extraParentIdx <= (uint)maxIdx
				&& nextSlots[fileIdx].IsReachable
				&& nextSlots[extraParentIdx].IsReachable
				&& nextSlots[extraParentIdx].IsDirectory
				&& !string.IsNullOrEmpty(extraName)) {
				validHardLinks.Add((fileIdx, extraParentIdx, extraName));
				PropagateDeltaToAncestorsCore(
					nextSlots,
					nextAggs,
					extraParentIdx,
					deltaBytes: nextSlots[fileIdx].SizeBytes,
					deltaFiles: 1,
					deltaDirs: 0
				);
			}
		}

		rwLock.EnterWriteLock();
		try {
			slots = nextSlots;
			maxActiveRecordIndex = maxIdx;
			activeFileCount = fileCnt;
			activeDirectoryCount = dirCnt;

			dirAggregates.Clear();
			foreach (KeyValuePair<int, DirAggregate> kv in nextAggs) {
				dirAggregates[kv.Key] = kv.Value;
			}

			dirChildLookup.Clear();
			foreach (KeyValuePair<DirChildKey, int> kv in nextDirLookup) {
				dirChildLookup[kv.Key] = kv.Value;
			}

			childDirectoriesByParent.Clear();
			foreach (KeyValuePair<int, List<int>> kv in nextChildrenByParent) {
				childDirectoriesByParent[kv.Key] = kv.Value;
			}

			extraHardLinks = validHardLinks;
			scanElapsedMs = elapsedMs;
			isUsnActive = usnActive;
			statusDetail = detail;
			Volatile.Write(ref isReady, true);
		} finally {
			rwLock.ExitWriteLock();
		}
	}

	private static void PropagateDeltaToAncestorsCore(
		NodeSlot[] nodeArray,
		Dictionary<int, DirAggregate> aggs,
		int startParentIdx,
		long deltaBytes,
		long deltaFiles,
		long deltaDirs
	) {
		int cur = startParentIdx;
		int depth = 0;
		while ((uint)cur < (uint)nodeArray.Length && nodeArray[cur].IsActive && depth++ < MaxAncestorDepth) {
			aggs.TryGetValue(cur, out DirAggregate agg);
			agg.TotalBytes = Math.Max(0, agg.TotalBytes + deltaBytes);
			agg.FileCount = Math.Max(0, agg.FileCount + deltaFiles);
			agg.SubdirectoryCount = Math.Max(0, agg.SubdirectoryCount + deltaDirs);
			aggs[cur] = agg;

			// 若某级父目录本身是重解析点（Junction / Symlink）或已到达卷根 #5，停止继续向上冒泡防重计
			if (cur == NtfsMftNative.RootDirectoryRecordIndex) {
				break;
			}
			if ((nodeArray[cur].Attributes & (uint)FileAttributes.ReparsePoint) != 0) {
				break;
			}

			int next = nodeArray[cur].ParentRecordIndex;
			if (next == cur) {
				break;
			}
			cur = next;
		}
	}

	private readonly object usnPollGate = new();

	/// <summary>
	/// 轮询并增量消费 USN Journal，返回是否发生了任何索引变更；若 Journal 溢出失效则设置 <paramref name="requiresFullRebuild"/>。
	/// </summary>
	public bool PollAndApplyUsnChanges(out bool requiresFullRebuild) {
		lock (usnPollGate) {
			return PollAndApplyUsnChangesLocked(out requiresFullRebuild);
		}
	}

	private unsafe bool PollAndApplyUsnChangesLocked(out bool requiresFullRebuild) {
		requiresFullRebuild = false;
		if (!IsReady || !isUsnActive || liveVolumeHandle is -1 or 0) {
			return false;
		}

		const int bufSize = 65536;
		byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
		bool anyMutated = false;

		try {
			for (int round = 0; round < 32; round++) {
				NtfsMftNative.ReadUsnJournalDataV0 readReq = new() {
					StartUsn = nextUsn,
					ReasonMask = NtfsMftNative.UsnWatchReasonMask,
					ReturnOnlyOnClose = 0,
					Timeout = 0,
					BytesToWaitFor = 0,
					UsnJournalID = usnJournalId,
				};

				uint bytesReturned;
				bool ok;
				fixed (byte* pOut = buffer) {
					ok = NtfsMftNative.DeviceIoControl(
						liveVolumeHandle,
						NtfsMftNative.FsctlReadUsnJournal,
						&readReq,
						(uint)sizeof(NtfsMftNative.ReadUsnJournalDataV0),
						pOut,
						bufSize,
						out bytesReturned,
						nint.Zero
					);
				}

				if (!ok) {
					int err = Marshal.GetLastWin32Error();
					if (err is NtfsMftNative.ErrorJournalEntryDeleted or NtfsMftNative.ErrorJournalNotActive) {
						requiresFullRebuild = true;
					}
					break;
				}

				if (bytesReturned <= 8) {
					break;
				}

				long nextCursor = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(0, 8));
				if (nextCursor == nextUsn && bytesReturned == 8) {
					break;
				}
				nextUsn = nextCursor;

				int pos = 8;
				while (pos + 60 <= (int)bytesReturned) {
					ReadOnlySpan<byte> span = buffer.AsSpan(pos);
					uint recLen = BinaryPrimitives.ReadUInt32LittleEndian(span[..4]);
					if (recLen < 60 || (pos + (int)recLen) > (int)bytesReturned) {
						break;
					}

					ushort majorVer = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
					int recIdx;
					int parentIdx;
					uint reason;
					uint fileAttrs;
					ushort nameLenBytes;
					ushort nameOffset;

					if (majorVer == 2) {
						recIdx = (int)(BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(8, 8)) & NtfsMftNative.FrnIndexMask);
						parentIdx = (int)(BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(16, 8)) & NtfsMftNative.FrnIndexMask);
						reason = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(40, 4));
						fileAttrs = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(52, 4));
						nameLenBytes = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(56, 2));
						nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(58, 2));
					} else if (majorVer == 3 && recLen >= 76) {
						recIdx = (int)(BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(8, 8)) & NtfsMftNative.FrnIndexMask);
						parentIdx = (int)(BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(24, 8)) & NtfsMftNative.FrnIndexMask);
						reason = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(56, 4));
						fileAttrs = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(68, 4));
						nameLenBytes = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(72, 2));
						nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(74, 2));
					} else {
						pos += (int)recLen;
						continue;
					}

					if (recIdx >= NtfsMftNative.FirstUserRecordIndex
						&& nameLenBytes > 0
						&& (nameOffset + nameLenBytes) <= recLen) {
						string fileName = Encoding.Unicode.GetString(span.Slice(nameOffset, nameLenBytes));
						if (ApplySingleUsnEvent(recIdx, parentIdx, reason, fileAttrs, fileName)) {
							anyMutated = true;
						}
					}

					pos += (int)recLen;
				}
			}
		} finally {
			ArrayPool<byte>.Shared.Return(buffer);
		}

		return anyMutated;
	}

	internal bool ApplySingleUsnEvent(
		int recIdx,
		int parentIdx,
		uint reason,
		uint usnAttributes,
		string fileName,
		long? overrideLiveSizeBytes = null,
		long? overrideModifiedFileTime = null
	) {
		if ((reason & NtfsMftNative.UsnReasonRenameOldName) != 0 && (reason & NtfsMftNative.UsnReasonFileDelete) == 0) {
			// 重命名紧接着必然伴随 RenameNewName，待新名称到达时一次性原子迁移
			return false;
		}

		bool isDelete = (reason & NtfsMftNative.UsnReasonFileDelete) != 0;
		bool isDir = (usnAttributes & (uint)FileAttributes.Directory) != 0;

		// 若非删除，先在写锁外获取最新磁盘属性与文件字节大小（8 微秒，零锁）
		long liveSize = 0;
		long liveModTime = DateTime.UtcNow.ToFileTimeUtc();
		long liveCreateTime = liveModTime;
		uint liveAttrs = usnAttributes;

		if (!isDelete) {
			if (overrideLiveSizeBytes is long ovSize) {
				liveSize = ovSize;
				if (overrideModifiedFileTime is long ovMod) {
					liveModTime = ovMod;
				}
			} else {
				string? parentFullPath = null;
				rwLock.EnterReadLock();
				try {
					parentFullPath = ReconstructFullPathLocked(parentIdx);
				} finally {
					rwLock.ExitReadLock();
				}

				if (string.IsNullOrEmpty(parentFullPath)) {
					return false;
				}

				string candidatePath = Path.Combine(parentFullPath, fileName);
				string extPath = Win32FileSystemNative.ToExtendedLengthPath(candidatePath);
				if (NtfsMftNative.GetFileAttributesExW(extPath, 0, out NtfsMftNative.Win32FileAttributeData data)) {
					liveAttrs = data.FileAttributes;
					isDir = (liveAttrs & (uint)FileAttributes.Directory) != 0;
					liveSize = isDir ? 0 : data.FileSize;
					liveModTime = data.LastWriteFileTime;
					liveCreateTime = data.CreationFileTime;
				} else {
					// 临时文件创建后瞬间又被删除
					isDelete = true;
				}
			}
		}

		rwLock.EnterWriteLock();
		try {
			if (isDelete) {
				return RemoveNodeLocked(recIdx);
			}
			return UpsertNodeLocked(recIdx, parentIdx, fileName, isDir, liveAttrs, liveSize, liveModTime, liveCreateTime);
		} finally {
			rwLock.ExitWriteLock();
		}
	}

	private bool RemoveNodeLocked(int recIdx) {
		if ((uint)recIdx >= (uint)slots.Length || !slots[recIdx].IsReachable || recIdx == NtfsMftNative.RootDirectoryRecordIndex) {
			return false;
		}

		ref NodeSlot victim = ref slots[recIdx];
		int oldParent = victim.ParentRecordIndex;
		string oldName = victim.Name;

		if (victim.IsDirectory) {
			_ = dirChildLookup.Remove(new DirChildKey(oldParent, oldName.ToUpperInvariant()));
			if (childDirectoriesByParent.TryGetValue(oldParent, out List<int>? list)) {
				_ = list.Remove(recIdx);
			}
			dirAggregates.TryGetValue(recIdx, out DirAggregate subAgg);
			_ = dirAggregates.Remove(recIdx);
			activeDirectoryCount = Math.Max(0, activeDirectoryCount - 1);

			PropagateDeltaToAncestorsCore(
				slots,
				dirAggregates,
				oldParent,
				deltaBytes: -subAgg.TotalBytes,
				deltaFiles: -subAgg.FileCount,
				deltaDirs: -(1 + subAgg.SubdirectoryCount)
			);
		} else {
			activeFileCount = Math.Max(0, activeFileCount - 1);
			PropagateDeltaToAncestorsCore(
				slots,
				dirAggregates,
				oldParent,
				deltaBytes: -victim.SizeBytes,
				deltaFiles: -1,
				deltaDirs: 0
			);
		}

		victim = default;
		return true;
	}

	private bool UpsertNodeLocked(
		int recIdx,
		int parentIdx,
		string name,
		bool isDir,
		uint attrs,
		long sizeBytes,
		long modFileTime,
		long createFileTime
	) {
		if ((uint)parentIdx >= (uint)slots.Length || !slots[parentIdx].IsReachable || !slots[parentIdx].IsDirectory) {
			return false;
		}

		if (recIdx >= slots.Length) {
			Array.Resize(ref slots, Math.Max(recIdx + 1024, (int)(slots.Length * 1.25)));
		}
		if (recIdx > maxActiveRecordIndex) {
			maxActiveRecordIndex = recIdx;
		}

		ref NodeSlot slot = ref slots[recIdx];
		if (!slot.IsReachable) {
			// 全新节点插入
			slot.ParentRecordIndex = parentIdx;
			slot.Name = name;
			slot.SizeBytes = isDir ? 0 : sizeBytes;
			slot.ModifiedFileTime = modFileTime;
			slot.CreatedFileTime = createFileTime;
			slot.Attributes = isDir ? (attrs | (uint)FileAttributes.Directory) : attrs;
			slot.Flags = (byte)(0x01 | 0x04 | (isDir ? 0x02 : 0x00));

			if (isDir) {
				activeDirectoryCount++;
				if (!dirAggregates.ContainsKey(recIdx)) {
					dirAggregates[recIdx] = default;
				}
				dirChildLookup[new DirChildKey(parentIdx, name.ToUpperInvariant())] = recIdx;
				if (!childDirectoriesByParent.TryGetValue(parentIdx, out List<int>? siblings)) {
					siblings = [];
					childDirectoriesByParent[parentIdx] = siblings;
				}
				if (!siblings.Contains(recIdx)) {
					siblings.Add(recIdx);
				}
				PropagateDeltaToAncestorsCore(slots, dirAggregates, parentIdx, 0, 0, 1);
			} else {
				activeFileCount++;
				PropagateDeltaToAncestorsCore(slots, dirAggregates, parentIdx, sizeBytes, 1, 0);
			}
			return true;
		}

		// 既有节点重命名、跨目录移动或文件大小变更
		int oldParent = slot.ParentRecordIndex;
		string oldName = slot.Name;
		long oldSize = slot.SizeBytes;

		if (slot.IsDirectory) {
			if (oldParent != parentIdx || !string.Equals(oldName, name, StringComparison.OrdinalIgnoreCase)) {
				_ = dirChildLookup.Remove(new DirChildKey(oldParent, oldName.ToUpperInvariant()));
				dirChildLookup[new DirChildKey(parentIdx, name.ToUpperInvariant())] = recIdx;
			}

			if (oldParent != parentIdx) {
				if (childDirectoriesByParent.TryGetValue(oldParent, out List<int>? oldSibs)) {
					_ = oldSibs.Remove(recIdx);
				}
				if (!childDirectoriesByParent.TryGetValue(parentIdx, out List<int>? newSibs)) {
					newSibs = [];
					childDirectoriesByParent[parentIdx] = newSibs;
				}
				if (!newSibs.Contains(recIdx)) {
					newSibs.Add(recIdx);
				}

				dirAggregates.TryGetValue(recIdx, out DirAggregate subAgg);
				PropagateDeltaToAncestorsCore(slots, dirAggregates, oldParent, -subAgg.TotalBytes, -subAgg.FileCount, -(1 + subAgg.SubdirectoryCount));
				slot.ParentRecordIndex = parentIdx;
				slot.Name = name;
				slot.ModifiedFileTime = modFileTime;
				slot.Attributes = attrs | (uint)FileAttributes.Directory;
				PropagateDeltaToAncestorsCore(slots, dirAggregates, parentIdx, subAgg.TotalBytes, subAgg.FileCount, 1 + subAgg.SubdirectoryCount);
				return true;
			}

			slot.Name = name;
			slot.ModifiedFileTime = modFileTime;
			slot.Attributes = attrs | (uint)FileAttributes.Directory;
			return true;
		}

		// 普通文件
		if (oldParent != parentIdx) {
			PropagateDeltaToAncestorsCore(slots, dirAggregates, oldParent, -oldSize, -1, 0);
			slot.ParentRecordIndex = parentIdx;
			slot.Name = name;
			slot.SizeBytes = sizeBytes;
			slot.ModifiedFileTime = modFileTime;
			slot.Attributes = attrs;
			PropagateDeltaToAncestorsCore(slots, dirAggregates, parentIdx, sizeBytes, 1, 0);
			return true;
		}

		long deltaBytes = sizeBytes - oldSize;
		bool changed = deltaBytes != 0
			|| !string.Equals(oldName, name, StringComparison.Ordinal)
			|| slot.Attributes != attrs;

		slot.Name = name;
		slot.SizeBytes = sizeBytes;
		slot.ModifiedFileTime = modFileTime;
		slot.Attributes = attrs;

		if (deltaBytes != 0) {
			PropagateDeltaToAncestorsCore(slots, dirAggregates, parentIdx, deltaBytes, 0, 0);
		}
		return changed;
	}

	/// <summary>
	/// 0ms 查询某父目录自身及其所有直接子文件夹的递归大小与文件数。
	/// </summary>
	public bool TryQueryDirectoryAndChildFolderSizes(
		string directoryPath,
		Dictionary<string, FolderSizeMetrics> output
	) {
		if (!IsReady) {
			return false;
		}

		long nowTicks = DateTime.UtcNow.Ticks;
		rwLock.EnterReadLock();
		try {
			if (!TryResolveDirectoryRecordIndexLocked(directoryPath, out int dirIdx)) {
				return false;
			}

			string normalizedParent = ExplorerLocation.NormalizeLocalPath(directoryPath);
			if (dirAggregates.TryGetValue(dirIdx, out DirAggregate selfAgg)) {
				output[normalizedParent] = new FolderSizeMetrics(
					TotalBytes: selfAgg.TotalBytes,
					FileCount: selfAgg.FileCount,
					SubdirectoryCount: selfAgg.SubdirectoryCount,
					ComputedUtcTicks: nowTicks,
					IsPartialInProgress: false
				);
			}

			if (childDirectoriesByParent.TryGetValue(dirIdx, out List<int>? children)) {
				string prefix = normalizedParent.EndsWith('\\') ? normalizedParent : normalizedParent + "\\";
				for (int i = 0; i < children.Count; i++) {
					int childIdx = children[i];
					if ((uint)childIdx < (uint)slots.Length && slots[childIdx].IsReachable) {
						dirAggregates.TryGetValue(childIdx, out DirAggregate cAgg);
						string childFullPath = string.Concat(prefix, slots[childIdx].Name);
						output[childFullPath] = new FolderSizeMetrics(
							TotalBytes: cAgg.TotalBytes,
							FileCount: cAgg.FileCount,
							SubdirectoryCount: cAgg.SubdirectoryCount,
							ComputedUtcTicks: nowTicks,
							IsPartialInProgress: false
						);
					}
				}
			}

			return true;
		} finally {
			rwLock.ExitReadLock();
		}
	}

	public bool TryQuerySingleFolderSize(string folderPath, out FolderSizeMetrics metrics) {
		metrics = default;
		if (!IsReady) {
			return false;
		}

		rwLock.EnterReadLock();
		try {
			if (!TryResolveDirectoryRecordIndexLocked(folderPath, out int dirIdx)) {
				return false;
			}
			dirAggregates.TryGetValue(dirIdx, out DirAggregate agg);
			metrics = new FolderSizeMetrics(
				TotalBytes: agg.TotalBytes,
				FileCount: agg.FileCount,
				SubdirectoryCount: agg.SubdirectoryCount,
				ComputedUtcTicks: DateTime.UtcNow.Ticks,
				IsPartialInProgress: false
			);
			return true;
		} finally {
			rwLock.ExitReadLock();
		}
	}

	/// <summary>
	/// 毫秒级内存并行全盘/子树搜索：先对连续数组做零分配名称匹配，仅对命中项校验祖先归属与重建完整路径。
	/// </summary>
	public bool TrySearchSubtree(
		string rootDirectoryPath,
		FileQueryMatcher matcher,
		bool includeHidden,
		bool includeProtectedSystem,
		int maxResults,
		out FileEntry[] matches,
		out bool reachedCap,
		out int totalDirectoryCount
	) {
		matches = [];
		reachedCap = false;
		totalDirectoryCount = 0;

		if (!IsReady || matcher.IsEmpty) {
			return false;
		}

		int cap = maxResults > 0 ? maxResults : 50000;
		rwLock.EnterReadLock();
		try {
			if (!TryResolveDirectoryRecordIndexLocked(rootDirectoryPath, out int rootIdx)) {
				return false;
			}

			totalDirectoryCount = activeDirectoryCount;
			bool isVolumeRootSearch = rootIdx == NtfsMftNative.RootDirectoryRecordIndex;
			int upperBound = Math.Min(maxActiveRecordIndex, slots.Length - 1);

			List<FileEntry> collected = new(Math.Min(cap, 512));
			object collectGate = new();
			int hitCounter = 0;
			int capHitFlag = 0;

			Parallel.For(
				NtfsMftNative.FirstUserRecordIndex,
				upperBound + 1,
				new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
				() => new List<FileEntry>(32),
				(idx, loopState, localBatch) => {
					if (Volatile.Read(ref capHitFlag) != 0) {
						loopState.Stop();
						return localBatch;
					}

					ref readonly NodeSlot node = ref slots[idx];
					if (!node.IsReachable || string.IsNullOrEmpty(node.Name)) {
						return localBatch;
					}

					// 1. 先执行极低成本文件名匹配，99.9% 不匹配节点在此直接跳过，零路径拼接与祖先指针追逐
					if (!matcher.IsMatch(node.Name.AsSpan())) {
						return localBatch;
					}

					FileAttributes attrs = (FileAttributes)node.Attributes;
					if (!IsUnderSubtreeWithVisibilityFilterLocked(idx, rootIdx, isVolumeRootSearch, includeHidden, includeProtectedSystem)) {
						return localBatch;
					}

					string? fullPath = ReconstructFullPathLocked(idx);
					if (string.IsNullOrEmpty(fullPath)) {
						return localBatch;
					}

					int curCount = Interlocked.Increment(ref hitCounter);
					if (curCount > cap) {
						_ = Interlocked.Exchange(ref capHitFlag, 1);
						loopState.Stop();
						return localBatch;
					}

					bool isDir = node.IsDirectory;
					long sizeBytes = isDir
						? (dirAggregates.TryGetValue(idx, out DirAggregate dAgg) ? dAgg.TotalBytes : -1L)
						: node.SizeBytes;

					localBatch.Add(new FileEntry(
						Name: node.Name,
						FullPath: fullPath,
						Extension: isDir ? string.Empty : FileEntry.ExtractNormalizedExtension(node.Name),
						Kind: isDir ? FileEntryKind.Directory : FileEntryKind.File,
						Attributes: attrs,
						SizeBytes: sizeBytes,
						ModifiedTime: ToSafeLocalDateTime(node.ModifiedFileTime),
						CreatedTime: ToSafeLocalDateTime(node.CreatedFileTime)
					));
					return localBatch;
				},
				localBatch => {
					if (localBatch.Count > 0) {
						lock (collectGate) {
							int room = cap - collected.Count;
							if (room > 0) {
								if (localBatch.Count <= room) {
									collected.AddRange(localBatch);
								} else {
									for (int k = 0; k < room; k++) {
										collected.Add(localBatch[k]);
									}
								}
							}
						}
					}
				}
			);

			// 补充扫描少量跨目录硬链接别名
			if (Volatile.Read(ref capHitFlag) == 0 && extraHardLinks.Count > 0) {
				for (int h = 0; h < extraHardLinks.Count; h++) {
					(int fileIdx, int extraParentIdx, string extraName) = extraHardLinks[h];
					if ((uint)fileIdx >= (uint)slots.Length || !slots[fileIdx].IsReachable) {
						continue;
					}
					if (!matcher.IsMatch(extraName.AsSpan())) {
						continue;
					}
					ref readonly NodeSlot target = ref slots[fileIdx];
					if (!LocalFileSystemProvider.ShouldIncludeAttributes((FileAttributes)target.Attributes, includeHidden, includeProtectedSystem)) {
						continue;
					}
					if (!isVolumeRootSearch && extraParentIdx != rootIdx
						&& !IsUnderSubtreeWithVisibilityFilterLocked(extraParentIdx, rootIdx, isVolumeRootSearch: false, includeHidden, includeProtectedSystem)) {
						continue;
					}
					if (isVolumeRootSearch && !IsUnderSubtreeWithVisibilityFilterLocked(extraParentIdx, rootIdx, isVolumeRootSearch: true, includeHidden, includeProtectedSystem)) {
						continue;
					}

					string? parentPath = ReconstructFullPathLocked(extraParentIdx);
					if (string.IsNullOrEmpty(parentPath)) {
						continue;
					}

					if (collected.Count >= cap) {
						capHitFlag = 1;
						break;
					}

					collected.Add(new FileEntry(
						Name: extraName,
						FullPath: Path.Combine(parentPath, extraName),
						Extension: FileEntry.ExtractNormalizedExtension(extraName),
						Kind: FileEntryKind.File,
						Attributes: (FileAttributes)target.Attributes,
						SizeBytes: target.SizeBytes,
						ModifiedTime: ToSafeLocalDateTime(target.ModifiedFileTime),
						CreatedTime: ToSafeLocalDateTime(target.CreatedFileTime)
					));
				}
			}

			matches = collected.ToArray();
			reachedCap = Volatile.Read(ref capHitFlag) != 0;
			return true;
		} finally {
			rwLock.ExitReadLock();
		}
	}

	private bool IsUnderSubtreeWithVisibilityFilterLocked(
		int nodeIdx,
		int targetAncestorIdx,
		bool isVolumeRootSearch,
		bool includeHidden,
		bool includeProtectedSystem
	) {
		if (nodeIdx == targetAncestorIdx) {
			return false;
		}
		int cur = nodeIdx;
		int depth = 0;
		bool reachedTarget = isVolumeRootSearch && cur == NtfsMftNative.RootDirectoryRecordIndex;

		while ((uint)cur < (uint)slots.Length && slots[cur].IsReachable && depth++ < MaxAncestorDepth) {
			if (cur == targetAncestorIdx) {
				return true;
			}
			if (cur == NtfsMftNative.RootDirectoryRecordIndex) {
				return reachedTarget;
			}

			FileAttributes attrs = (FileAttributes)slots[cur].Attributes;
			if (!LocalFileSystemProvider.ShouldIncludeAttributes(attrs, includeHidden, includeProtectedSystem)) {
				return false;
			}

			int next = slots[cur].ParentRecordIndex;
			if (next == cur) {
				break;
			}
			cur = next;
		}

		return false;
	}

	private bool TryResolveDirectoryRecordIndexLocked(string rawPath, out int recordIdx) {
		recordIdx = -1;
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return false;
		}

		string norm = ExplorerLocation.NormalizeLocalPath(rawPath);
		if (norm.Length < 2 || char.ToUpperInvariant(norm[0]) != DriveLetter || norm[1] != ':') {
			return false;
		}

		if (norm.Length <= 3) {
			recordIdx = NtfsMftNative.RootDirectoryRecordIndex;
			return true;
		}

		int cur = NtfsMftNative.RootDirectoryRecordIndex;
		ReadOnlySpan<char> rel = norm.AsSpan(3);
		while (!rel.IsEmpty) {
			int slash = rel.IndexOf('\\');
			ReadOnlySpan<char> seg;
			if (slash < 0) {
				seg = rel;
				rel = ReadOnlySpan<char>.Empty;
			} else {
				seg = rel[..slash];
				rel = rel[(slash + 1)..];
			}

			if (seg.IsEmpty) {
				continue;
			}

			if (!dirChildLookup.TryGetValue(new DirChildKey(cur, seg.ToString().ToUpperInvariant()), out int childIdx)) {
				return false;
			}
			cur = childIdx;
		}

		recordIdx = cur;
		return true;
	}

	private string? ReconstructFullPathLocked(int recordIdx) {
		if (recordIdx == NtfsMftNative.RootDirectoryRecordIndex) {
			return DriveRoot;
		}
		if ((uint)recordIdx >= (uint)slots.Length || !slots[recordIdx].IsReachable) {
			return null;
		}

		// 反向压入各段名称，一次分配拼出完整路径
		Span<int> chain = stackalloc int[MaxAncestorDepth];
		int count = 0;
		int totalChars = 2; // "C:"
		int cur = recordIdx;

		while (cur != NtfsMftNative.RootDirectoryRecordIndex && count < MaxAncestorDepth) {
			if ((uint)cur >= (uint)slots.Length || !slots[cur].IsReachable || string.IsNullOrEmpty(slots[cur].Name)) {
				return null;
			}
			chain[count++] = cur;
			totalChars += 1 + slots[cur].Name.Length;
			int next = slots[cur].ParentRecordIndex;
			if (next == cur) {
				return null;
			}
			cur = next;
		}

		if (cur != NtfsMftNative.RootDirectoryRecordIndex) {
			return null;
		}

		StringBuilder sb = new(totalChars);
		_ = sb.Append(drivePrefixNoSlash);
		for (int i = count - 1; i >= 0; i--) {
			_ = sb.Append('\\').Append(slots[chain[i]].Name);
		}
		return sb.ToString();
	}

	private static DateTime ToSafeLocalDateTime(long fileTimeUtc) {
		if (fileTimeUtc is <= 0 or > 2650467743999999999L) {
			return default;
		}
		try {
			return DateTime.FromFileTime(fileTimeUtc);
		} catch {
			return default;
		}
	}

	private void SetFailedStatus(string reason) {
		rwLock.EnterWriteLock();
		try {
			Volatile.Write(ref isReady, false);
			statusDetail = reason;
		} finally {
			rwLock.ExitWriteLock();
		}
	}

	private void CloseVolumeHandle() {
		nint h = Interlocked.Exchange(ref liveVolumeHandle, -1);
		if (h is not (-1 or 0)) {
			_ = NtfsMftNative.CloseHandle(h);
		}
	}

	public void Dispose() {
		CloseVolumeHandle();
		rwLock.Dispose();
	}
}
