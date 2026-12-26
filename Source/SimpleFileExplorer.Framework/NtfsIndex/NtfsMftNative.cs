using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SimpleFileExplorer.Framework.NtfsIndex;

internal readonly record struct NtfsDataRun(long StartingVcn, long ClusterCount, long PhysicalLcn);

internal readonly record struct ParsedFileNameLink(int ParentRecordIndex, byte Namespace, string Name);

internal sealed class ParsedMftRecord {
	public int RecordIndex { get; set; }

	public int BaseRecordIndex { get; set; }

	public ushort SequenceNumber { get; set; }

	public bool IsInUse { get; set; }

	public bool IsDirectory { get; set; }

	public bool HasStandardInfo { get; set; }

	public uint FileAttributes { get; set; }

	public long CreationFileTime { get; set; }

	public long ModificationFileTime { get; set; }

	public bool HasPrimaryDataStreamSize { get; set; }

	public long PrimaryDataSizeBytes { get; set; }

	public long FallbackFileNameSizeBytes { get; set; }

	public List<ParsedFileNameLink> NameLinks { get; } = new(2);

	public void Reset(int recordIndex) {
		RecordIndex = recordIndex;
		BaseRecordIndex = recordIndex;
		SequenceNumber = 0;
		IsInUse = false;
		IsDirectory = false;
		HasStandardInfo = false;
		FileAttributes = 0;
		CreationFileTime = 0;
		ModificationFileTime = 0;
		HasPrimaryDataStreamSize = false;
		PrimaryDataSizeBytes = 0;
		FallbackFileNameSizeBytes = 0;
		NameLinks.Clear();
	}
}

/// <summary>
/// Windows NTFS 底层卷设备 IOCTL（<c>FSCTL_GET_NTFS_VOLUME_DATA</c> / <c>FSCTL_GET_NTFS_FILE_RECORD</c> /
/// <c>FSCTL_QUERY_USN_JOURNAL</c> / <c>FSCTL_READ_USN_JOURNAL</c>）与纯托管 MFT 1KB 记录无损解析器。
/// </summary>
internal static class NtfsMftNative {
	public const int RootDirectoryRecordIndex = 5;
	public const int FirstUserRecordIndex = 24;
	public const ulong FrnIndexMask = 0x0000FFFFFFFFFFFFUL;

	public const uint GenericRead = 0x80000000U;
	public const uint FileShareReadWriteDelete = 0x00000001U | 0x00000002U | 0x00000004U;
	public const uint OpenExisting = 3U;

	public const uint FsctlGetNtfsVolumeData = 0x00090064U;
	public const uint FsctlGetNtfsFileRecord = 0x00090068U;
	public const uint FsctlQueryUsnJournal = 0x000900F4U;
	public const uint FsctlReadUsnJournal = 0x000900BBU;

	public const int ErrorHandleEof = 38;
	public const int ErrorJournalEntryDeleted = 1181;
	public const int ErrorJournalNotActive = 1179;

	public const uint UsnReasonDataOverwrite = 0x00000001U;
	public const uint UsnReasonDataExtend = 0x00000002U;
	public const uint UsnReasonDataTruncation = 0x00000004U;
	public const uint UsnReasonFileCreate = 0x00000100U;
	public const uint UsnReasonFileDelete = 0x00000200U;
	public const uint UsnReasonRenameOldName = 0x00001000U;
	public const uint UsnReasonRenameNewName = 0x00002000U;
	public const uint UsnReasonBasicInfoChange = 0x00008000U;
	public const uint UsnReasonClose = 0x80000000U;

	public const uint UsnWatchReasonMask =
		UsnReasonDataOverwrite
		| UsnReasonDataExtend
		| UsnReasonDataTruncation
		| UsnReasonFileCreate
		| UsnReasonFileDelete
		| UsnReasonRenameOldName
		| UsnReasonRenameNewName
		| UsnReasonBasicInfoChange
		| UsnReasonClose;

	private const uint FileRecordMagic = 0x454C4946U; // "FILE"
	private const uint AttrStandardInformation = 0x10U;
	private const uint AttrAttributeList = 0x20U;
	private const uint AttrFileName = 0x30U;
	private const uint AttrData = 0x80U;
	private const uint AttrEndMarker = 0xFFFFFFFFU;

	[StructLayout(LayoutKind.Sequential)]
	public struct NtfsVolumeDataBuffer {
		public long VolumeSerialNumber;
		public long NumberSectors;
		public long TotalClusters;
		public long FreeClusters;
		public long TotalReserved;
		public uint BytesPerSector;
		public uint BytesPerCluster;
		public uint BytesPerFileRecordSegment;
		public uint ClustersPerFileRecordSegment;
		public long MftValidDataLength;
		public long MftStartLcn;
		public long Mft2StartLcn;
		public long MftZoneStart;
		public long MftZoneEnd;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct UsnJournalDataV0 {
		public ulong UsnJournalID;
		public long FirstUsn;
		public long NextUsn;
		public long LowestValidUsn;
		public long MaxUsn;
		public ulong MaximumSize;
		public ulong AllocationDelta;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct ReadUsnJournalDataV0 {
		public long StartUsn;
		public uint ReasonMask;
		public uint ReturnOnlyOnClose;
		public ulong Timeout;
		public ulong BytesToWaitFor;
		public ulong UsnJournalID;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct Win32FileAttributeData {
		public uint FileAttributes;
		public uint CreationTimeLow;
		public uint CreationTimeHigh;
		public uint LastAccessTimeLow;
		public uint LastAccessTimeHigh;
		public uint LastWriteTimeLow;
		public uint LastWriteTimeHigh;
		public uint FileSizeHigh;
		public uint FileSizeLow;

		public readonly long FileSize => ((long)FileSizeHigh << 32) | FileSizeLow;

		public readonly long LastWriteFileTime => ((long)LastWriteTimeHigh << 32) | LastWriteTimeLow;

		public readonly long CreationFileTime => ((long)CreationTimeHigh << 32) | CreationTimeLow;
	}

	[DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	public static extern nint CreateFileW(
		string lpFileName,
		uint dwDesiredAccess,
		uint dwShareMode,
		nint lpSecurityAttributes,
		uint dwCreationDisposition,
		uint dwFlagsAndAttributes,
		nint hTemplateFile
	);

	[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool CloseHandle(nint hObject);

	[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern unsafe bool DeviceIoControl(
		nint hDevice,
		uint dwIoControlCode,
		void* lpInBuffer,
		uint nInBufferSize,
		void* lpOutBuffer,
		uint nOutBufferSize,
		out uint lpBytesReturned,
		nint lpOverlapped
	);

	[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool SetFilePointerEx(
		nint hFile,
		long liDistanceToMove,
		out long lpNewFilePointer,
		uint dwMoveMethod
	);

	[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern unsafe bool ReadFile(
		nint hFile,
		byte* lpBuffer,
		uint nNumberOfBytesToRead,
		out uint lpNumberOfBytesRead,
		nint lpOverlapped
	);

	[DllImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool GetFileAttributesExW(
		string lpFileName,
		int fInfoLevelId,
		out Win32FileAttributeData lpFileInformation
	);

	/// <summary>
	/// 对直接从裸卷簇读取的原始 MFT 记录执行多扇区更新序列数组（USA Fixup）还原。
	/// 注意：<c>FSCTL_GET_NTFS_FILE_RECORD</c> 由内核驱动已做完还原，不可重复调用本方法。
	/// </summary>
	public static bool ApplyUsaFixupInPlace(Span<byte> record) {
		if (record.Length < 48) {
			return false;
		}
		if (BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(0, 4)) != FileRecordMagic) {
			return false;
		}

		ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(4, 2));
		ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(6, 2));
		if (usaCount < 2 || usaOffset < 42 || (usaOffset + (usaCount * 2)) > record.Length) {
			return false;
		}

		int sectorCount = usaCount - 1;
		if (record.Length % sectorCount != 0) {
			return false;
		}
		int sectorStride = record.Length / sectorCount;
		ushort seqNum = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset, 2));

		for (int s = 0; s < sectorCount; s++) {
			int tailPos = ((s + 1) * sectorStride) - 2;
			ushort onDiskCheck = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(tailPos, 2));
			if (onDiskCheck != seqNum) {
				// 撕裂写入或未格式化槽位，安全跳过
				return false;
			}
			ushort originalWord = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset + ((s + 1) * 2), 2));
			BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(tailPos, 2), originalWord);
		}

		return true;
	}

	/// <summary>
	/// 解析单条已完成 USA 还原的 MFT <c>FILE</c> 记录（兼容 Base 记录与 Extension 扩展记录）。
	/// </summary>
	public static bool TryParseMftRecord(
		ReadOnlySpan<byte> record,
		int recordIndex,
		ParsedMftRecord destination
	) {
		destination.Reset(recordIndex);
		if (record.Length < 48) {
			return false;
		}
		if (BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(0, 4)) != FileRecordMagic) {
			return false;
		}

		ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(22, 2));
		bool inUse = (flags & 0x0001) != 0;
		if (!inUse) {
			return false;
		}

		destination.IsInUse = true;
		destination.IsDirectory = (flags & 0x0002) != 0;
		destination.SequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(16, 2));

		ulong baseFrn = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(32, 8));
		destination.BaseRecordIndex = baseFrn == 0
			? recordIndex
			: (int)(baseFrn & FrnIndexMask);

		ushort firstAttrOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(20, 2));
		uint bytesInUse = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(24, 4));
		int limit = (int)Math.Min((uint)record.Length, bytesInUse);
		if (firstAttrOffset < 42 || firstAttrOffset >= limit) {
			return false;
		}

		int offset = firstAttrOffset;
		while (offset + 16 <= limit) {
			uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(offset, 4));
			if (attrType == AttrEndMarker) {
				break;
			}

			uint attrLen = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(offset + 4, 4));
			if (attrLen < 16 || (offset + (int)attrLen) > limit) {
				break;
			}

			ReadOnlySpan<byte> attr = record.Slice(offset, (int)attrLen);
			byte nonResident = attr[8];
			byte nameLength = attr[9];

			if (attrType == AttrStandardInformation && nonResident == 0) {
				ParseStandardInformation(attr, destination);
			} else if (attrType == AttrFileName && nonResident == 0) {
				ParseFileNameAttribute(attr, destination);
			} else if (attrType == AttrData && nameLength == 0) {
				// 仅提取默认未命名主数据流（NameLength == 0），严格排除 :Zone.Identifier 等 ADS 备用数据流
				ParseUnnamedDataAttribute(attr, nonResident, destination);
			}

			offset += (int)attrLen;
		}

		if (destination.IsDirectory) {
			destination.FileAttributes |= (uint)FileAttributes.Directory;
		}

		return true;
	}

	private static void ParseStandardInformation(ReadOnlySpan<byte> attr, ParsedMftRecord dest) {
		if (attr.Length < 24) {
			return;
		}
		uint valLen = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
		ushort valOff = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
		if (valLen < 36 || (valOff + (int)valLen) > attr.Length) {
			return;
		}

		ReadOnlySpan<byte> payload = attr.Slice(valOff, (int)valLen);
		dest.HasStandardInfo = true;
		dest.CreationFileTime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(0, 8));
		dest.ModificationFileTime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(8, 8));
		dest.FileAttributes |= BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(32, 4));
	}

	private static void ParseFileNameAttribute(ReadOnlySpan<byte> attr, ParsedMftRecord dest) {
		if (attr.Length < 24) {
			return;
		}
		uint valLen = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
		ushort valOff = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
		if (valLen < 66 || (valOff + (int)valLen) > attr.Length) {
			return;
		}

		ReadOnlySpan<byte> payload = attr.Slice(valOff, (int)valLen);
		ulong parentFrn = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8));
		int parentIdx = (int)(parentFrn & FrnIndexMask);

		if (!dest.HasStandardInfo) {
			dest.CreationFileTime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(8, 8));
			dest.ModificationFileTime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(16, 8));
		}

		long fnRealSize = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(48, 8));
		if (fnRealSize > dest.FallbackFileNameSizeBytes) {
			dest.FallbackFileNameSizeBytes = fnRealSize;
		}

		byte charCount = payload[64];
		byte nameSpace = payload[65];
		int byteLen = charCount * 2;
		if (charCount == 0 || (66 + byteLen) > payload.Length) {
			return;
		}

		string name = Encoding.Unicode.GetString(payload.Slice(66, byteLen));
		UpsertNameLinkForParent(dest.NameLinks, new ParsedFileNameLink(parentIdx, nameSpace, name));
	}

	/// <summary>
	/// 同一父目录下若同时存在 DOS 8.3 短名（Namespace == 2）与 Win32 长名（Namespace 1/3/0），自动合并保留长名。
	/// 不同父目录下的硬链接则各自保留独立条目。
	/// </summary>
	public static void UpsertNameLinkForParent(List<ParsedFileNameLink> links, ParsedFileNameLink candidate) {
		for (int i = 0; i < links.Count; i++) {
			if (links[i].ParentRecordIndex == candidate.ParentRecordIndex) {
				if (GetNamespacePriority(candidate.Namespace) >= GetNamespacePriority(links[i].Namespace)) {
					links[i] = candidate;
				}
				return;
			}
		}
		links.Add(candidate);
	}

	private static int GetNamespacePriority(byte ns) {
		return ns switch {
			3 => 4, // Win32 & DOS
			1 => 3, // Win32
			0 => 2, // POSIX
			2 => 1, // DOS 8.3 short alias
			_ => 0,
		};
	}

	private static void ParseUnnamedDataAttribute(ReadOnlySpan<byte> attr, byte nonResident, ParsedMftRecord dest) {
		if (nonResident == 0) {
			if (attr.Length < 24) {
				return;
			}
			uint residentSize = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
			dest.HasPrimaryDataStreamSize = true;
			dest.PrimaryDataSizeBytes = residentSize;
			return;
		}

		if (attr.Length < 64) {
			return;
		}
		// 仅 StartingVcn == 0 的首个非驻留片段头部包含真实文件逻辑总长 RealSize（后续碎片片段该字段为 0）
		ulong startingVcn = BinaryPrimitives.ReadUInt64LittleEndian(attr.Slice(16, 8));
		if (startingVcn == 0) {
			long realSize = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(48, 8));
			if (realSize >= 0) {
				dest.HasPrimaryDataStreamSize = true;
				dest.PrimaryDataSizeBytes = realSize;
			}
		}
	}

	/// <summary>
	/// 解码非驻留属性（如 Record #0 <c>$MFT</c> 的 <c>$DATA</c>）的物理簇区间（Data Runs）。
	/// </summary>
	public static List<NtfsDataRun> ExtractUnnamedDataRunsFromRecord(
		ReadOnlySpan<byte> unfixedOrFixedRecord,
		out List<int> extensionDataRecordIndices,
		out List<NtfsDataRun> nonResidentAttrListRuns
	) {
		List<NtfsDataRun> runs = [];
		extensionDataRecordIndices = [];
		nonResidentAttrListRuns = [];

		if (unfixedOrFixedRecord.Length < 48
			|| BinaryPrimitives.ReadUInt32LittleEndian(unfixedOrFixedRecord.Slice(0, 4)) != FileRecordMagic) {
			return runs;
		}

		ushort firstAttrOffset = BinaryPrimitives.ReadUInt16LittleEndian(unfixedOrFixedRecord.Slice(20, 2));
		uint bytesInUse = BinaryPrimitives.ReadUInt32LittleEndian(unfixedOrFixedRecord.Slice(24, 4));
		int limit = (int)Math.Min((uint)unfixedOrFixedRecord.Length, bytesInUse);
		if (firstAttrOffset < 42 || firstAttrOffset >= limit) {
			return runs;
		}

		int offset = firstAttrOffset;
		while (offset + 16 <= limit) {
			uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(unfixedOrFixedRecord.Slice(offset, 4));
			if (attrType == AttrEndMarker) {
				break;
			}
			uint attrLen = BinaryPrimitives.ReadUInt32LittleEndian(unfixedOrFixedRecord.Slice(offset + 4, 4));
			if (attrLen < 16 || (offset + (int)attrLen) > limit) {
				break;
			}

			ReadOnlySpan<byte> attr = unfixedOrFixedRecord.Slice(offset, (int)attrLen);
			byte nonResident = attr[8];
			byte nameLen = attr[9];

			if (attrType == AttrData && nameLen == 0 && nonResident == 1 && attr.Length >= 64) {
				long startVcn = (long)BinaryPrimitives.ReadUInt64LittleEndian(attr.Slice(16, 8));
				ushort runOff = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(32, 2));
				if (runOff >= 64 && runOff < attr.Length) {
					DecodeDataRunsPayload(attr.Slice(runOff), startVcn, runs);
				}
			} else if (attrType == AttrAttributeList) {
				if (nonResident == 0 && attr.Length >= 24) {
					uint valLen = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
					ushort valOff = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
					if (valOff + valLen <= attr.Length) {
						ParseAttributeListForDataExtents(attr.Slice(valOff, (int)valLen), extensionDataRecordIndices);
					}
				} else if (nonResident == 1 && attr.Length >= 64) {
					long startVcn = (long)BinaryPrimitives.ReadUInt64LittleEndian(attr.Slice(16, 8));
					ushort runOff = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(32, 2));
					if (runOff >= 64 && runOff < attr.Length) {
						DecodeDataRunsPayload(attr.Slice(runOff), startVcn, nonResidentAttrListRuns);
					}
				}
			}

			offset += (int)attrLen;
		}

		return runs;
	}

	public static void ParseAttributeListForDataExtents(ReadOnlySpan<byte> attrListBytes, List<int> extensionRecordIndices) {
		int pos = 0;
		while (pos + 26 <= attrListBytes.Length) {
			uint type = BinaryPrimitives.ReadUInt32LittleEndian(attrListBytes.Slice(pos, 4));
			ushort entryLen = BinaryPrimitives.ReadUInt16LittleEndian(attrListBytes.Slice(pos + 4, 2));
			if (entryLen < 26 || (pos + entryLen) > attrListBytes.Length) {
				break;
			}
			byte nameLen = attrListBytes[pos + 6];
			ulong segRef = BinaryPrimitives.ReadUInt64LittleEndian(attrListBytes.Slice(pos + 16, 8));
			int extRecIdx = (int)(segRef & FrnIndexMask);

			if (type == AttrData && nameLen == 0 && extRecIdx > 0 && !extensionRecordIndices.Contains(extRecIdx)) {
				extensionRecordIndices.Add(extRecIdx);
			}
			pos += entryLen;
		}
	}

	public static void DecodeDataRunsPayload(ReadOnlySpan<byte> runStream, long initialVcn, List<NtfsDataRun> output) {
		int pos = 0;
		long curVcn = initialVcn;
		long curLcn = 0;

		while (pos < runStream.Length) {
			byte header = runStream[pos++];
			if (header == 0) {
				break;
			}

			int lenSize = header & 0x0F;
			int offSize = (header >> 4) & 0x0F;
			if (lenSize == 0 || lenSize > 8 || offSize > 8 || (pos + lenSize + offSize) > runStream.Length) {
				break;
			}

			long clusterCount = 0;
			for (int i = 0; i < lenSize; i++) {
				clusterCount |= (long)runStream[pos + i] << (8 * i);
			}
			pos += lenSize;

			if (offSize > 0) {
				long deltaLcn = 0;
				for (int i = 0; i < offSize; i++) {
					deltaLcn |= (long)runStream[pos + i] << (8 * i);
				}
				// 对最高有效字节的符号位进行有符号扩展
				if (offSize < 8 && (runStream[pos + offSize - 1] & 0x80) != 0) {
					deltaLcn |= -1L << (8 * offSize);
				}
				pos += offSize;

				curLcn += deltaLcn;
				if (clusterCount > 0 && curLcn >= 0) {
					output.Add(new NtfsDataRun(curVcn, clusterCount, curLcn));
				}
			}

			curVcn += clusterCount;
		}
	}

	public static unsafe bool TryFetchSingleFileRecordByFsctl(
		nint volumeHandle,
		int recordIndex,
		uint recordBytes,
		Span<byte> outRecordBuffer
	) {
		if (outRecordBuffer.Length < recordBytes) {
			return false;
		}

		int outTotalLen = 12 + (int)recordBytes;
		byte[] temp = new byte[outTotalLen];
		ulong inputFrn = (ulong)recordIndex;

		fixed (byte* pOut = temp) {
			bool ok = DeviceIoControl(
				volumeHandle,
				FsctlGetNtfsFileRecord,
				&inputFrn,
				sizeof(ulong),
				pOut,
				(uint)outTotalLen,
				out uint returned,
				nint.Zero
			);
			if (!ok || returned < 12 + 48) {
				return false;
			}

			ulong returnedFrn = BinaryPrimitives.ReadUInt64LittleEndian(temp.AsSpan(0, 8));
			if ((int)(returnedFrn & FrnIndexMask) != recordIndex) {
				return false;
			}

			uint copyLen = Math.Min(recordBytes, BinaryPrimitives.ReadUInt32LittleEndian(temp.AsSpan(8, 4)));
			temp.AsSpan(12, (int)copyLen).CopyTo(outRecordBuffer);
			return true;
		}
	}
}
