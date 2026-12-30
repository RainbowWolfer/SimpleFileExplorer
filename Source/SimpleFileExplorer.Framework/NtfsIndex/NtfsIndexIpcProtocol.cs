using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.NtfsIndex;

internal enum NtfsIndexOpCode : byte {
	GetStatus = 1,
	QueryDirectoryChildSizes = 2,
	QuerySpecificFolderSizes = 3,
	SearchSubtree = 4,
	RebuildAllVolumes = 5,
	ShutdownDaemon = 6,
}

public sealed class NtfsIndexerStatusSnapshot {
	public static NtfsIndexerStatusSnapshot Disconnected { get; } = new() {
		IsConnected = false,
		DaemonPid = 0,
		MemoryWorkingSetBytes = 0,
		MutationVersion = 0,
		Volumes = [],
	};

	public required bool IsConnected { get; init; }

	public bool IsWindowsService { get; init; }

	public required int DaemonPid { get; init; }

	public required long MemoryWorkingSetBytes { get; init; }

	public required long MutationVersion { get; init; }

	public required IReadOnlyList<NtfsVolumeStatusItem> Volumes { get; init; }

	public int ReadyVolumeCount {
		get {
			int cnt = 0;
			for (int i = 0; i < Volumes.Count; i++) {
				if (Volumes[i].IsReady) {
					cnt++;
				}
			}
			return cnt;
		}
	}

	public long TotalIndexedFiles {
		get {
			long sum = 0;
			for (int i = 0; i < Volumes.Count; i++) {
				sum += Volumes[i].FileCount;
			}
			return sum;
		}
	}

	public long TotalIndexedDirectories {
		get {
			long sum = 0;
			for (int i = 0; i < Volumes.Count; i++) {
				sum += Volumes[i].DirectoryCount;
			}
			return sum;
		}
	}

	public bool IsDriveReady(string? localPath) {
		if (!IsConnected || string.IsNullOrWhiteSpace(localPath) || localPath.Length < 2 || localPath[1] != ':') {
			return false;
		}
		char letter = char.ToUpperInvariant(localPath[0]);
		for (int i = 0; i < Volumes.Count; i++) {
			string root = Volumes[i].DriveRoot;
			if (root.Length >= 1 && char.ToUpperInvariant(root[0]) == letter && Volumes[i].IsReady) {
				return true;
			}
		}
		return false;
	}
}

public sealed class NtfsInstantSearchResult {
	public static NtfsInstantSearchResult NotHandled { get; } = new() {
		Handled = false,
		ReachedResultCap = false,
		ScannedDirectoryCount = 0,
		ElapsedMilliseconds = 0,
		Matches = [],
	};

	public required bool Handled { get; init; }

	public required bool ReachedResultCap { get; init; }

	public required int ScannedDirectoryCount { get; init; }

	public required double ElapsedMilliseconds { get; init; }

	public required FileEntry[] Matches { get; init; }
}

/// <summary>
/// UIPI 安全的本地双进程索引器二进制帧协议（长度前缀帧，零反射序列化开销）。
/// </summary>
internal static class NtfsIndexIpcProtocol {
	public const string DaemonArgFlag = "--ntfs-indexer-daemon";
	public const string WindowsServiceArgFlag = "--ntfs-indexer-service";
	public const string ServiceInstallArgFlag = "--ntfs-service-install";
	public const string ServiceUninstallArgFlag = "--ntfs-service-uninstall";
	public const string ServiceStartArgFlag = "--ntfs-service-start";
	public const string ServiceStopArgFlag = "--ntfs-service-stop";
	public const string ClientSidArgFlag = "--client-sid";
	public const string KeepResidentArgFlag = "--keep-resident";
	public const string PipeNameOverrideArgFlag = "--pipe-name";
	public const string WindowsServicePipeName = "SimpleFileExplorer.NtfsIndex.Service.v1";

	private const int MaxFramePayloadBytes = 64 * 1024 * 1024;
	private const uint ProtocolMagic = 0x31494653U; // "SFI1"

	public static string GetCurrentUserSidString() {
		try {
			using WindowsIdentity identity = WindowsIdentity.GetCurrent();
			string? sid = identity.User?.Value;
			if (!string.IsNullOrWhiteSpace(sid)) {
				return sid;
			}
		} catch {
		}
		return Environment.UserName;
	}

	public static string BuildDefaultPipeName(string userSidOrName) {
		byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(userSidOrName.ToUpperInvariant()));
		string suffix = Convert.ToHexString(hash.AsSpan(0, 8));
		return $"SimpleFileExplorer.NtfsIndex.v1.{suffix}";
	}

	public static async Task WriteFrameAsync(Stream stream, byte[] payload, int length, CancellationToken cancellationToken) {
		byte[] lenHeader = new byte[8];
		BinaryPrimitives.WriteUInt32LittleEndian(lenHeader.AsSpan(0, 4), ProtocolMagic);
		BinaryPrimitives.WriteInt32LittleEndian(lenHeader.AsSpan(4, 4), length);
		await stream.WriteAsync(lenHeader.AsMemory(0, 8), cancellationToken).ConfigureAwait(false);
		if (length > 0) {
			await stream.WriteAsync(payload.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
		}
		await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
	}

	public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken) {
		byte[] header = new byte[8];
		if (!await ReadExactAsync(stream, header, 8, cancellationToken).ConfigureAwait(false)) {
			return null;
		}

		uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
		int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
		if (magic != ProtocolMagic || length < 0 || length > MaxFramePayloadBytes) {
			throw new InvalidDataException($"NTFS Index IPC frame header invalid (magic=0x{magic:X8}, len={length}).");
		}

		byte[] payload = new byte[length];
		if (length > 0 && !await ReadExactAsync(stream, payload, length, cancellationToken).ConfigureAwait(false)) {
			return null;
		}
		return payload;
	}

	private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken) {
		int offset = 0;
		while (offset < count) {
			int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken).ConfigureAwait(false);
			if (read <= 0) {
				return false;
			}
			offset += read;
		}
		return true;
	}

	public static void WriteStatusSnapshot(BinaryWriter bw, NtfsIndexerStatusSnapshot status) {
		bw.Write(status.DaemonPid);
		bw.Write(status.MemoryWorkingSetBytes);
		bw.Write(status.MutationVersion);
		bw.Write(status.Volumes.Count);
		for (int i = 0; i < status.Volumes.Count; i++) {
			NtfsVolumeStatusItem v = status.Volumes[i];
			bw.Write(v.DriveRoot);
			bw.Write(v.IsReady);
			bw.Write(v.IsUsnJournalActive);
			bw.Write(v.FileCount);
			bw.Write(v.DirectoryCount);
			bw.Write(v.InitialScanMilliseconds);
			bw.Write(v.StatusDetail);
		}
		bw.Write(status.IsWindowsService);
	}

	public static NtfsIndexerStatusSnapshot ReadStatusSnapshot(BinaryReader br) {
		int pid = br.ReadInt32();
		long mem = br.ReadInt64();
		long ver = br.ReadInt64();
		int count = br.ReadInt32();
		List<NtfsVolumeStatusItem> vols = new(Math.Max(0, Math.Min(count, 64)));
		for (int i = 0; i < count; i++) {
			vols.Add(new NtfsVolumeStatusItem {
				DriveRoot = br.ReadString(),
				IsReady = br.ReadBoolean(),
				IsUsnJournalActive = br.ReadBoolean(),
				FileCount = br.ReadInt32(),
				DirectoryCount = br.ReadInt32(),
				InitialScanMilliseconds = br.ReadDouble(),
				StatusDetail = br.ReadString(),
			});
		}

		bool isWindowsService = br.BaseStream.Position < br.BaseStream.Length && br.ReadBoolean();

		return new NtfsIndexerStatusSnapshot {
			IsConnected = true,
			IsWindowsService = isWindowsService,
			DaemonPid = pid,
			MemoryWorkingSetBytes = mem,
			MutationVersion = ver,
			Volumes = vols,
		};
	}

	public static void WriteFolderSizesMap(BinaryWriter bw, bool handled, Dictionary<string, FolderSizeMetrics> map) {
		bw.Write(handled);
		if (!handled) {
			return;
		}
		bw.Write(map.Count);
		foreach (KeyValuePair<string, FolderSizeMetrics> kv in map) {
			bw.Write(kv.Key);
			bw.Write(kv.Value.TotalBytes);
			bw.Write(kv.Value.FileCount);
			bw.Write(kv.Value.SubdirectoryCount);
			bw.Write(kv.Value.ComputedUtcTicks);
		}
	}

	public static bool ReadFolderSizesMap(BinaryReader br, Dictionary<string, FolderSizeMetrics> destination) {
		bool handled = br.ReadBoolean();
		if (!handled) {
			return false;
		}
		int count = br.ReadInt32();
		for (int i = 0; i < count; i++) {
			string path = br.ReadString();
			long bytes = br.ReadInt64();
			long files = br.ReadInt64();
			long dirs = br.ReadInt64();
			long ticks = br.ReadInt64();
			destination[path] = new FolderSizeMetrics(bytes, files, dirs, ticks, IsPartialInProgress: false);
		}
		return true;
	}

	public static void WriteSearchResult(BinaryWriter bw, NtfsInstantSearchResult res) {
		bw.Write(res.Handled);
		if (!res.Handled) {
			return;
		}
		bw.Write(res.ReachedResultCap);
		bw.Write(res.ScannedDirectoryCount);
		bw.Write(res.ElapsedMilliseconds);
		bw.Write(res.Matches.Length);
		for (int i = 0; i < res.Matches.Length; i++) {
			ref readonly FileEntry e = ref res.Matches[i];
			bw.Write(e.Name);
			bw.Write(e.FullPath);
			bw.Write((byte)e.Kind);
			bw.Write((int)e.Attributes);
			bw.Write(e.SizeBytes);
			bw.Write(e.ModifiedTime.Ticks);
			bw.Write(e.CreatedTime.Ticks);
		}
	}

	public static NtfsInstantSearchResult ReadSearchResult(BinaryReader br) {
		bool handled = br.ReadBoolean();
		if (!handled) {
			return NtfsInstantSearchResult.NotHandled;
		}
		bool reachedCap = br.ReadBoolean();
		int scannedDirs = br.ReadInt32();
		double elapsedMs = br.ReadDouble();
		int count = br.ReadInt32();
		FileEntry[] entries = new FileEntry[Math.Max(0, count)];
		for (int i = 0; i < entries.Length; i++) {
			string name = br.ReadString();
			string fullPath = br.ReadString();
			FileEntryKind kind = (FileEntryKind)br.ReadByte();
			FileAttributes attrs = (FileAttributes)br.ReadInt32();
			long size = br.ReadInt64();
			DateTime mod = new(br.ReadInt64());
			DateTime created = new(br.ReadInt64());
			entries[i] = new FileEntry(
				Name: name,
				FullPath: fullPath,
				Extension: kind == FileEntryKind.Directory ? string.Empty : FileEntry.ExtractNormalizedExtension(name),
				Kind: kind,
				Attributes: attrs,
				SizeBytes: size,
				ModifiedTime: mod,
				CreatedTime: created
			);
		}

		return new NtfsInstantSearchResult {
			Handled = true,
			ReachedResultCap = reachedCap,
			ScannedDirectoryCount = scannedDirs,
			ElapsedMilliseconds = elapsedMs,
			Matches = entries,
		};
	}
}
