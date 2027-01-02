using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileSystem;

public readonly record struct MtpOperationResult(
	bool IsSuccess,
	int ProcessedCount,
	string? ErrorMessage = null,
	string? CreatedObjectId = null
);

public readonly record struct MtpTransferProgress(
	string CurrentItemName,
	int CompletedCount,
	int TotalCount,
	long CompletedBytes,
	long TotalBytes
);

/// <summary>
/// 原生 Windows Portable Devices (WPD / MTP) 虚拟文件系统提供者（<c>mtp://</c>）：
/// 1. 枚举已连接的 Android 手机 / 平板 / 相机 / VR 头显等便携设备并挂载到「此电脑」与左侧目录树；
/// 2. 支持按设备串行化的 WPD COM 会话池、热插拔缓存失效、面包屑人类可读名称缓存；
/// 3. 支持 PC ↔ 手机双向文件传输（下载/复制出、上传/粘贴入、新建文件夹、重命名、递归删除、按需暂存打开/预览）。
/// </summary>
public sealed class MtpFileSystemProvider : IFileSystemProvider {
	private const int DefaultEnumBatchSize = 32;
	private const int DefaultDeviceProbeTimeoutMs = 1500;
	private const int DefaultBufferBytes = 256 * 1024;

	public static MtpFileSystemProvider Instance { get; } = new();

	private readonly ConcurrentDictionary<string, MtpDeviceSession> sessions = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, MtpDeviceMeta> deviceMetaCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, MtpObjectMeta> objectMetaCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly object tempStagingGate = new();
	private readonly HashSet<string> stagedTempDirectories = new(StringComparer.OrdinalIgnoreCase);

	private MtpFileSystemProvider() {
	}

	public string Scheme => ExplorerLocation.SchemeMtp;

	public bool CanHandle(ExplorerLocation location) => location.IsMtpLocation;

	/// <summary>
	/// 当收到 <c>WM_DEVICECHANGE</c> 热插拔消息时调用，清理可能失效的设备会话。
	/// </summary>
	public void InvalidateDeviceCache() {
		foreach (KeyValuePair<string, MtpDeviceSession> kv in sessions) {
			if (sessions.TryRemove(kv.Key, out MtpDeviceSession? session)) {
				session.Dispose();
			}
		}
	}

	public string GetDeviceDisplayName(string deviceId) {
		if (string.IsNullOrWhiteSpace(deviceId)) {
			return AppStrings.Mtp_PortableDevice;
		}
		if (deviceMetaCache.TryGetValue(deviceId, out MtpDeviceMeta meta) && !string.IsNullOrWhiteSpace(meta.FriendlyName)) {
			return meta.FriendlyName;
		}
		return AppStrings.Mtp_PortableDevice;
	}

	public string GetObjectDisplayName(string deviceId, string? objectId) {
		if (string.IsNullOrWhiteSpace(objectId) || string.Equals(objectId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
			return GetDeviceDisplayName(deviceId);
		}
		if (objectMetaCache.TryGetValue(BuildObjectCacheKey(deviceId, objectId), out MtpObjectMeta meta) && !string.IsNullOrWhiteSpace(meta.DisplayName)) {
			return meta.DisplayName;
		}
		return objectId;
	}

	public bool TryGetParentObjectId(string deviceId, string? objectId, out string parentObjectId) {
		parentObjectId = string.Empty;
		if (string.IsNullOrWhiteSpace(objectId) || string.Equals(objectId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
			return false;
		}
		if (objectMetaCache.TryGetValue(BuildObjectCacheKey(deviceId, objectId), out MtpObjectMeta meta)) {
			string rawParent = meta.ParentObjectId;
			if (string.IsNullOrWhiteSpace(rawParent) || string.Equals(rawParent, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
				parentObjectId = string.Empty;
				return true;
			}
			parentObjectId = rawParent;
			return true;
		}
		return false;
	}

	public IReadOnlyList<ExplorerBreadcrumbSegment> GetBreadcrumbChain(string deviceId, string? objectId) {
		List<ExplorerBreadcrumbSegment> segments = [
			new ExplorerBreadcrumbSegment(AppStrings.Location_ThisPc, ExplorerLocation.ThisPc),
			new ExplorerBreadcrumbSegment(GetDeviceDisplayName(deviceId), ExplorerLocation.CreateMtp(deviceId, string.Empty)),
		];

		if (string.IsNullOrWhiteSpace(objectId) || string.Equals(objectId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
			return segments;
		}

		List<(string Id, string Name)> reverseChain = [];
		HashSet<string> visited = new(StringComparer.Ordinal);
		string currentId = objectId;
		int guard = 0;
		while (!string.IsNullOrWhiteSpace(currentId)
			&& !string.Equals(currentId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)
			&& visited.Add(currentId)
			&& guard++ < 64) {
			if (objectMetaCache.TryGetValue(BuildObjectCacheKey(deviceId, currentId), out MtpObjectMeta meta)) {
				reverseChain.Add((currentId, string.IsNullOrWhiteSpace(meta.DisplayName) ? currentId : meta.DisplayName));
				currentId = meta.ParentObjectId;
			} else {
				reverseChain.Add((currentId, currentId));
				break;
			}
		}

		for (int i = reverseChain.Count - 1; i >= 0; i--) {
			(string id, string name) = reverseChain[i];
			segments.Add(new ExplorerBreadcrumbSegment(name, ExplorerLocation.CreateMtp(deviceId, id)));
		}

		return segments;
	}

	/// <summary>
	/// 注册单元测试或热缓存用的设备与对象元数据（不访问真实 WPD）。
	/// </summary>
	internal void SeedMetadataForTest(string deviceId, string friendlyName, string? objectId = null, string? objectName = null, string? parentObjectId = null) {
		deviceMetaCache[deviceId] = new MtpDeviceMeta(friendlyName, AppStrings.Mtp_MobilePhone);
		if (!string.IsNullOrWhiteSpace(objectId)) {
			objectMetaCache[BuildObjectCacheKey(deviceId, objectId)] = new MtpObjectMeta(
				objectName ?? objectId,
				parentObjectId ?? WpdComNative.DeviceObjectId,
				IsDirectoryLike: true,
				IsStorage: string.Equals(parentObjectId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)
			);
		}
	}

	public async Task<IReadOnlyList<FileEntry>> EnumerateConnectedDevicesAsync(
		int timeoutMilliseconds = DefaultDeviceProbeTimeoutMs,
		CancellationToken cancellationToken = default
	) {
		int effectiveTimeout = timeoutMilliseconds > 0 ? timeoutMilliseconds : DefaultDeviceProbeTimeoutMs;
		try {
			Task<IReadOnlyList<FileEntry>> worker = Task.Run(() => EnumerateConnectedDevicesCore(cancellationToken), cancellationToken);
			return await worker.WaitAsync(TimeSpan.FromMilliseconds(effectiveTimeout), cancellationToken).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			return [];
		} catch (TimeoutException) {
			AppLogger.Warn(AppLogCategory.FileSystem, $"Enumerating portable devices timed out ({effectiveTimeout} ms)");
			return [];
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			AppLogger.Warn(AppLogCategory.FileSystem, $"Failed to enumerate portable devices: {ex.Message}");
			return [];
		}
	}

	private IReadOnlyList<FileEntry> EnumerateConnectedDevicesCore(CancellationToken cancellationToken) {
		WpdComNative.IPortableDeviceManager? manager = null;
		try {
			manager = WpdComNative.CreateDeviceManager();
			_ = manager.RefreshDeviceList();

			uint count = 0;
			int hr = manager.GetDevices(0, ref count);
			if (hr < 0 || count == 0) {
				return [];
			}

			int ptrSize = IntPtr.Size;
			nint arrayBuf = Marshal.AllocCoTaskMem(checked((int)count * ptrSize));
			try {
				for (int i = 0; i < count; i++) {
					Marshal.WriteIntPtr(arrayBuf, i * ptrSize, 0);
				}

				uint fetched = count;
				hr = manager.GetDevices(arrayBuf, ref fetched);
				if (hr < 0 || fetched == 0) {
					return [];
				}

				List<FileEntry> entries = new((int)fetched);
				HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);
				for (int i = 0; i < fetched; i++) {
					nint strPtr = Marshal.ReadIntPtr(arrayBuf, i * ptrSize);
					if (strPtr == 0) {
						continue;
					}
					string? deviceId = null;
					try {
						deviceId = Marshal.PtrToStringUni(strPtr);
					} finally {
						Marshal.FreeCoTaskMem(strPtr);
					}

					if (string.IsNullOrWhiteSpace(deviceId) || !seenIds.Add(deviceId)) {
						continue;
					}
					if (cancellationToken.IsCancellationRequested) {
						break;
					}

					// 跳过普通磁盘卷在 WPD 中暴露的盘符镜像（避免把 C:/D:/U 盘重复显示一遍）
					if (IsVolumeStorageShadowDevice(deviceId)) {
						continue;
					}

					string friendly = ReadManagerDeviceString(manager, deviceId, isFriendlyName: true);
					string description = ReadManagerDeviceString(manager, deviceId, isFriendlyName: false);
					string displayName = !string.IsNullOrWhiteSpace(friendly)
						? friendly
						: (!string.IsNullOrWhiteSpace(description) ? description : AppStrings.Mtp_PortableDevice);

					string deviceTypeLabel = ResolveDeviceTypeLabel(deviceId, description);
					deviceMetaCache[deviceId] = new MtpDeviceMeta(displayName, deviceTypeLabel);

					entries.Add(new FileEntry(
						Name: displayName,
						FullPath: ExplorerLocation.FormatMtpVirtualPath(deviceId, string.Empty),
						Extension: string.Empty,
						Kind: FileEntryKind.Drive,
						Attributes: FileAttributes.Directory,
						SizeBytes: -1,
						ModifiedTime: default,
						CreatedTime: default,
						DriveFreeBytes: -1,
						DriveKind: DriveKind.PortableDevice,
						DriveFormat: deviceTypeLabel,
						IsDriveOnline: true
					));
				}

				return entries;
			} finally {
				Marshal.FreeCoTaskMem(arrayBuf);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return [];
		} finally {
			WpdComNative.SafeRelease(manager);
		}
	}

	private static bool IsVolumeStorageShadowDevice(string pnpDeviceId) {
		// Windows WPD 会把常规卷以 \\?\storage#volume... 或 \\?\wpdbusenumroot#umb#... 暴露为 WPD 设备；
		// 真正的 MTP 手机/相机/平板通常是 \\?\usb#vid_... 或 \\?\swd#wpdbusenum#...（不含 storage#volume）
		return pnpDeviceId.Contains("storage#volume", StringComparison.OrdinalIgnoreCase)
			|| pnpDeviceId.Contains("wpdbusenumroot#umb#2&37c186b&0&storage#volume", StringComparison.OrdinalIgnoreCase);
	}

	private static string ReadManagerDeviceString(
		WpdComNative.IPortableDeviceManager manager,
		string deviceId,
		bool isFriendlyName
	) {
		uint chars = 0;
		int hr = isFriendlyName
			? manager.GetDeviceFriendlyName(deviceId, 0, ref chars)
			: manager.GetDeviceDescription(deviceId, 0, ref chars);
		if (hr < 0 || chars == 0 || chars > 1024) {
			return string.Empty;
		}

		nint buf = Marshal.AllocCoTaskMem(checked((int)chars * sizeof(char)));
		try {
			hr = isFriendlyName
				? manager.GetDeviceFriendlyName(deviceId, buf, ref chars)
				: manager.GetDeviceDescription(deviceId, buf, ref chars);
			if (hr < 0) {
				return string.Empty;
			}
			return (Marshal.PtrToStringUni(buf) ?? string.Empty).Trim();
		} finally {
			Marshal.FreeCoTaskMem(buf);
		}
	}

	private string ResolveDeviceTypeLabel(string deviceId, string description) {
		if (deviceMetaCache.TryGetValue(deviceId, out MtpDeviceMeta cached) && !string.IsNullOrWhiteSpace(cached.TypeLabel)) {
			return cached.TypeLabel;
		}

		if (description.Contains("phone", StringComparison.OrdinalIgnoreCase)
			|| description.Contains("pixel", StringComparison.OrdinalIgnoreCase)
			|| description.Contains("galaxy", StringComparison.OrdinalIgnoreCase)
			|| description.Contains("iphone", StringComparison.OrdinalIgnoreCase)
			|| description.Contains("android", StringComparison.OrdinalIgnoreCase)
			|| description.Contains("手机", StringComparison.OrdinalIgnoreCase)) {
			return AppStrings.Mtp_MobilePhone;
		}
		if (description.Contains("camera", StringComparison.OrdinalIgnoreCase)
			|| description.Contains("相机", StringComparison.OrdinalIgnoreCase)) {
			return AppStrings.Mtp_DigitalCamera;
		}
		if (description.Contains("quest", StringComparison.OrdinalIgnoreCase)
			|| description.Contains("vr", StringComparison.OrdinalIgnoreCase)) {
			return AppStrings.Mtp_PortableDevice;
		}
		return AppStrings.Mtp_PortableDevice;
	}

	public async Task<DirectoryLoadResult> LoadDirectoryAsync(
		ExplorerLocation location,
		DirectoryLoadOptions options,
		CancellationToken cancellationToken = default
	) {
		Stopwatch sw = Stopwatch.StartNew();
		if (!location.IsMtpLocation || string.IsNullOrWhiteSpace(location.Path)) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.NotFound,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				ErrorMessage = AppStrings.Mtp_InvalidPath,
			};
		}

		string deviceId = location.Path;
		string parentObjectId = string.IsNullOrWhiteSpace(location.Query) ? WpdComNative.DeviceObjectId : location.Query;
		int timeoutMs = options.TimeoutMilliseconds > 0 ? Math.Max(options.TimeoutMilliseconds, 8000) : 10000;

		try {
			Task<DirectoryLoadResult> worker = Task.Run(
				() => LoadDirectoryCoreAsync(location, deviceId, parentObjectId, options, sw, cancellationToken),
				cancellationToken
			);
			return await worker.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Cancelled,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		} catch (TimeoutException) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.TimedOut,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				ErrorMessage = AppStrings.Mtp_Timeout,
			};
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Error,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
				ErrorMessage = ex.Message,
			};
		}
	}

	public async Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
		ExplorerLocation location,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		int timeoutMilliseconds = 4000,
		CancellationToken cancellationToken = default
	) {
		DirectoryLoadResult result = await LoadDirectoryAsync(
			location,
			new DirectoryLoadOptions(
				IncludeHidden: includeHidden,
				IncludeProtectedSystem: includeProtectedSystem,
				Sort: FileSortOptions.Default,
				TimeoutMilliseconds: timeoutMilliseconds > 0 ? timeoutMilliseconds : 6000
			),
			cancellationToken
		).ConfigureAwait(false);

		if (!result.IsSuccess || result.Entries.Length == 0) {
			return [];
		}

		List<FileEntry> dirs = new(result.Entries.Length);
		for (int i = 0; i < result.Entries.Length; i++) {
			if (result.Entries[i].IsDirectoryLike) {
				dirs.Add(result.Entries[i]);
			}
		}
		return dirs;
	}

	private async Task<DirectoryLoadResult> LoadDirectoryCoreAsync(
		ExplorerLocation location,
		string deviceId,
		string parentObjectId,
		DirectoryLoadOptions options,
		Stopwatch sw,
		CancellationToken cancellationToken
	) {
		MtpDeviceSession session = GetOrCreateSession(deviceId);
		await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			if (!session.EnsureOpen(out string? openError)) {
				return new DirectoryLoadResult {
					Location = location,
					Status = DirectoryLoadStatus.NotFound,
					ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
					ErrorMessage = openError ?? AppStrings.Mtp_ConnectFailedVerify,
				};
			}

			// 更新设备友好名称与类型标签（打开一次设备即可读取精确的 WPD_DEVICE_TYPE）
			if (string.Equals(parentObjectId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)) {
				RefreshDeviceMetadataLocked(session, deviceId);
			}

			List<FileEntry> entries = EnumerateChildrenLocked(
				session,
				deviceId,
				parentObjectId,
				options.IncludeHidden,
				options.IncludeProtectedSystem,
				cancellationToken
			);

			FileEntry[] entryArray = entries.ToArray();
			Array.Sort(entryArray, new FileEntryComparer(options.Sort));

			int dirCount = 0;
			int fileCount = 0;
			long totalFileBytes = 0;
			for (int i = 0; i < entryArray.Length; i++) {
				if (entryArray[i].IsDirectoryLike) {
					dirCount++;
				} else {
					fileCount++;
					if (entryArray[i].SizeBytes > 0) {
						totalFileBytes += entryArray[i].SizeBytes;
					}
				}
			}

			// 若当前在存储卷或子目录内，查出所属存储卷容量用于状态栏显示
			long? volTotal = null;
			long? volFree = null;
			if (!string.Equals(parentObjectId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase)
				&& objectMetaCache.TryGetValue(BuildObjectCacheKey(deviceId, parentObjectId), out MtpObjectMeta currentMeta)
				&& currentMeta.StorageTotalBytes > 0) {
				volTotal = currentMeta.StorageTotalBytes;
				volFree = currentMeta.StorageFreeBytes >= 0 ? currentMeta.StorageFreeBytes : null;
			}

			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.Success,
				Entries = entryArray,
				DirectoryCount = dirCount,
				FileCount = fileCount,
				TotalFileBytes = totalFileBytes,
				VolumeTotalBytes = volTotal,
				VolumeFreeBytes = volFree,
				ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
			};
		} finally {
			session.Gate.Release();
		}
	}

	private void RefreshDeviceMetadataLocked(MtpDeviceSession session, string deviceId) {
		WpdComNative.IPortableDeviceKeyCollection? keys = null;
		WpdComNative.IPortableDeviceValues? values = null;
		try {
			if (session.Properties is null) {
				return;
			}
			keys = WpdComNative.CreateKeyCollection();
			_ = keys.Add(in WpdComNative.DeviceFriendlyName);
			_ = keys.Add(in WpdComNative.DeviceModel);
			_ = keys.Add(in WpdComNative.DeviceType);

			int hr = session.Properties.GetValues(WpdComNative.DeviceObjectId, keys, out values);
			if (hr < 0 || values is null) {
				return;
			}

			string? friendly = WpdComNative.TryGetString(values, in WpdComNative.DeviceFriendlyName);
			string? model = WpdComNative.TryGetString(values, in WpdComNative.DeviceModel);
			uint? devType = WpdComNative.TryGetUInt32(values, in WpdComNative.DeviceType);

			string typeLabel = devType switch {
				WpdComNative.WpdDeviceTypePhone => AppStrings.Mtp_MobilePhone,
				WpdComNative.WpdDeviceTypeCamera => AppStrings.Mtp_DigitalCamera,
				WpdComNative.WpdDeviceTypeMediaPlayer => AppStrings.Mtp_MediaPlayer,
				WpdComNative.WpdDeviceTypeVideo => AppStrings.Mtp_PortableVideoDevice,
				WpdComNative.WpdDeviceTypeAudioRecorder => AppStrings.Mtp_AudioRecorder,
				_ => deviceMetaCache.TryGetValue(deviceId, out MtpDeviceMeta existing) ? existing.TypeLabel : AppStrings.Mtp_PortableDevice,
			};

			string displayName = !string.IsNullOrWhiteSpace(friendly)
				? friendly.Trim()
				: (!string.IsNullOrWhiteSpace(model) ? model.Trim() : GetDeviceDisplayName(deviceId));

			deviceMetaCache[deviceId] = new MtpDeviceMeta(displayName, typeLabel);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			WpdComNative.SafeRelease(values);
			WpdComNative.SafeRelease(keys);
		}
	}

	private List<FileEntry> EnumerateChildrenLocked(
		MtpDeviceSession session,
		string deviceId,
		string parentObjectId,
		bool includeHidden,
		bool includeProtectedSystem,
		CancellationToken cancellationToken
	) {
		List<FileEntry> result = [];
		if (session.Content is null || session.Properties is null) {
			return result;
		}

		WpdComNative.IEnumPortableDeviceObjectIDs? enumerator = null;
		WpdComNative.IPortableDeviceKeyCollection? keys = null;
		try {
			int hr = session.Content.EnumObjects(0, parentObjectId, null, out enumerator);
			if (hr < 0 || enumerator is null) {
				// 设备可能刚断线重连，清空会话以便下次自动重开
				session.Close();
				return result;
			}

			keys = BuildObjectPropertyKeyCollection();
			nint[] batch = new nint[DefaultEnumBatchSize];
			bool isDeviceRoot = string.Equals(parentObjectId, WpdComNative.DeviceObjectId, StringComparison.OrdinalIgnoreCase);

			while (!cancellationToken.IsCancellationRequested) {
				Array.Clear(batch, 0, batch.Length);
				int nextHr = enumerator.Next((uint)batch.Length, batch, out uint fetched);
				if (fetched == 0) {
					break;
				}

				for (int i = 0; i < fetched; i++) {
					nint ptr = batch[i];
					if (ptr == 0) {
						continue;
					}
					string? childId;
					try {
						childId = Marshal.PtrToStringUni(ptr);
					} finally {
						Marshal.FreeCoTaskMem(ptr);
					}

					if (string.IsNullOrWhiteSpace(childId)) {
						continue;
					}

					FileEntry? entry = ReadObjectEntryLocked(
						session.Properties,
						deviceId,
						parentObjectId,
						childId,
						isDeviceRoot,
						keys,
						includeHidden,
						includeProtectedSystem
					);
					if (entry is not null) {
						result.Add(entry.Value);
					}
				}

				if (nextHr != 0) {
					break;
				}
			}
		} finally {
			WpdComNative.SafeRelease(keys);
			WpdComNative.SafeRelease(enumerator);
		}

		return result;
	}

	private static WpdComNative.IPortableDeviceKeyCollection BuildObjectPropertyKeyCollection() {
		WpdComNative.IPortableDeviceKeyCollection keys = WpdComNative.CreateKeyCollection();
		_ = keys.Add(in WpdComNative.ObjectName);
		_ = keys.Add(in WpdComNative.ObjectOriginalFileName);
		_ = keys.Add(in WpdComNative.ObjectContentType);
		_ = keys.Add(in WpdComNative.ObjectSize);
		_ = keys.Add(in WpdComNative.ObjectDateModified);
		_ = keys.Add(in WpdComNative.ObjectDateCreated);
		_ = keys.Add(in WpdComNative.ObjectIsHidden);
		_ = keys.Add(in WpdComNative.ObjectIsSystem);
		_ = keys.Add(in WpdComNative.FunctionalObjectCategory);
		_ = keys.Add(in WpdComNative.StorageCapacity);
		_ = keys.Add(in WpdComNative.StorageFreeSpaceInBytes);
		_ = keys.Add(in WpdComNative.StorageFileSystemType);
		_ = keys.Add(in WpdComNative.StorageDescription);
		return keys;
	}

	private FileEntry? ReadObjectEntryLocked(
		WpdComNative.IPortableDeviceProperties properties,
		string deviceId,
		string parentObjectId,
		string objectId,
		bool isDeviceRoot,
		WpdComNative.IPortableDeviceKeyCollection keys,
		bool includeHidden,
		bool includeProtectedSystem
	) {
		WpdComNative.IPortableDeviceValues? values = null;
		try {
			int hr = properties.GetValues(objectId, keys, out values);
			if (hr < 0 || values is null) {
				return null;
			}

			Guid contentType = WpdComNative.TryGetGuid(values, in WpdComNative.ObjectContentType) ?? Guid.Empty;
			Guid functionalCategory = WpdComNative.TryGetGuid(values, in WpdComNative.FunctionalObjectCategory) ?? Guid.Empty;
			bool isFunctional = contentType == WpdComNative.ContentTypeFunctionalObject;
			bool isStorage = isFunctional && (functionalCategory == WpdComNative.FunctionalCategoryStorage || isDeviceRoot);

			// 在设备根下只展示存储功能对象（过滤掉无关的联系人/短信/渲染能力等功能对象）
			if (isDeviceRoot && isFunctional && functionalCategory != Guid.Empty && functionalCategory != WpdComNative.FunctionalCategoryStorage) {
				return null;
			}

			bool isFolder = contentType == WpdComNative.ContentTypeFolder;
			bool isDirectoryLike = isStorage || isFolder;

			string? originalName = WpdComNative.TryGetString(values, in WpdComNative.ObjectOriginalFileName);
			string? objName = WpdComNative.TryGetString(values, in WpdComNative.ObjectName);
			string? storageDesc = isStorage ? WpdComNative.TryGetString(values, in WpdComNative.StorageDescription) : null;

			string displayName;
			if (isStorage) {
				displayName = !string.IsNullOrWhiteSpace(storageDesc)
					? storageDesc.Trim()
					: (!string.IsNullOrWhiteSpace(objName) ? objName.Trim() : (!string.IsNullOrWhiteSpace(originalName) ? originalName.Trim() : AppStrings.Mtp_StorageFallback));
			} else {
				displayName = !string.IsNullOrWhiteSpace(originalName)
					? originalName.Trim()
					: (!string.IsNullOrWhiteSpace(objName) ? objName.Trim() : objectId);
			}

			bool isHidden = WpdComNative.TryGetBool(values, in WpdComNative.ObjectIsHidden) ?? displayName.StartsWith('.');
			bool isSystem = WpdComNative.TryGetBool(values, in WpdComNative.ObjectIsSystem) ?? false;

			if (!isStorage) {
				if (!includeHidden && isHidden) {
					return null;
				}
				if (!includeProtectedSystem && isHidden && isSystem) {
					return null;
				}
			}

			FileAttributes attrs = isDirectoryLike ? FileAttributes.Directory : FileAttributes.Normal;
			if (isHidden) {
				attrs |= FileAttributes.Hidden;
			}
			if (isSystem) {
				attrs |= FileAttributes.System;
			}

			DateTime modified = WpdComNative.TryGetDateTime(values, in WpdComNative.ObjectDateModified);
			DateTime created = WpdComNative.TryGetDateTime(values, in WpdComNative.ObjectDateCreated);

			long sizeBytes = -1;
			long freeBytes = -1;
			string fsFormat = string.Empty;
			if (isStorage) {
				ulong? cap = WpdComNative.TryGetUInt64(values, in WpdComNative.StorageCapacity);
				ulong? free = WpdComNative.TryGetUInt64(values, in WpdComNative.StorageFreeSpaceInBytes);
				sizeBytes = cap.HasValue ? (long)Math.Min(cap.Value, (ulong)long.MaxValue) : -1;
				freeBytes = free.HasValue ? (long)Math.Min(free.Value, (ulong)long.MaxValue) : -1;
				fsFormat = (WpdComNative.TryGetString(values, in WpdComNative.StorageFileSystemType) ?? string.Empty).Trim();
			} else if (!isDirectoryLike) {
				ulong? objSize = WpdComNative.TryGetUInt64(values, in WpdComNative.ObjectSize);
				sizeBytes = objSize.HasValue ? (long)Math.Min(objSize.Value, (ulong)long.MaxValue) : 0;
			}

			objectMetaCache[BuildObjectCacheKey(deviceId, objectId)] = new MtpObjectMeta(
				DisplayName: displayName,
				ParentObjectId: parentObjectId,
				IsDirectoryLike: isDirectoryLike,
				IsStorage: isStorage,
				StorageTotalBytes: isStorage ? sizeBytes : -1,
				StorageFreeBytes: isStorage ? freeBytes : -1
			);

			string virtualPath = ExplorerLocation.FormatMtpVirtualPath(deviceId, objectId);
			if (isStorage) {
				return new FileEntry(
					Name: displayName,
					FullPath: virtualPath,
					Extension: string.Empty,
					Kind: FileEntryKind.Drive,
					Attributes: attrs,
					SizeBytes: sizeBytes,
					ModifiedTime: modified,
					CreatedTime: created,
					DriveFreeBytes: freeBytes,
					DriveKind: DriveKind.Removable,
					DriveFormat: fsFormat,
					IsDriveOnline: true
				);
			}

			return new FileEntry(
				Name: displayName,
				FullPath: virtualPath,
				Extension: isDirectoryLike ? string.Empty : FileEntry.ExtractNormalizedExtension(displayName),
				Kind: isDirectoryLike ? FileEntryKind.Directory : FileEntryKind.File,
				Attributes: attrs,
				SizeBytes: sizeBytes,
				ModifiedTime: modified,
				CreatedTime: created
			);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		} finally {
			WpdComNative.SafeRelease(values);
		}
	}

	/// <summary>
	/// 将单个 MTP 文件流式暂存到本地临时目录（用于双击打开、右侧预览、QuickLook 与拖出）。
	/// </summary>
	public async Task<string?> StageEntryToTempFileAsync(
		string mtpVirtualPath,
		string? preferredFileName = null,
		CancellationToken cancellationToken = default
	) {
		if (!ExplorerLocation.TryParseMtpVirtualPath(mtpVirtualPath, out string deviceId, out string objectId)
			|| string.IsNullOrWhiteSpace(objectId)) {
			return null;
		}

		string fileName = SanitizeFileName(
			!string.IsNullOrWhiteSpace(preferredFileName)
				? preferredFileName
				: GetObjectDisplayName(deviceId, objectId)
		);
		string stageDir = Path.Combine(
			Path.GetTempPath(),
			"SimpleFileExplorer",
			"MtpStage",
			Guid.NewGuid().ToString("N")[..12]
		);
		Directory.CreateDirectory(stageDir);
		lock (tempStagingGate) {
			stagedTempDirectories.Add(stageDir);
		}

		string localTarget = Path.Combine(stageDir, fileName);
		bool ok = await DownloadSingleFileAsync(deviceId, objectId, localTarget, cancellationToken).ConfigureAwait(false);
		return ok && File.Exists(localTarget) ? localTarget : null;
	}

	/// <summary>
	/// 从 MTP 批量下载文件或文件夹到本地目标目录（递归支持）。
	/// </summary>
	public async Task<MtpOperationResult> DownloadEntriesToDirectoryAsync(
		IReadOnlyList<FileEntry> sourceEntries,
		string destinationLocalDirectory,
		IProgress<MtpTransferProgress>? progress = null,
		CancellationToken cancellationToken = default
	) {
		if (sourceEntries.Count == 0 || string.IsNullOrWhiteSpace(destinationLocalDirectory)) {
			return new MtpOperationResult(false, 0, AppStrings.Mtp_DownloadMissingArgs);
		}

		return await Task.Run(async () => {
			int processed = 0;
			try {
				Directory.CreateDirectory(destinationLocalDirectory);
				for (int i = 0; i < sourceEntries.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested();
					FileEntry entry = sourceEntries[i];
					if (!ExplorerLocation.TryParseMtpVirtualPath(entry.FullPath, out string deviceId, out string objectId)
						|| string.IsNullOrWhiteSpace(objectId)) {
						continue;
					}

					string safeName = SanitizeFileName(entry.Name);
					progress?.Report(new MtpTransferProgress(safeName, i, sourceEntries.Count, 0, Math.Max(0, entry.SizeBytes)));

					if (entry.IsDirectoryLike) {
						string targetDir = ResolveUniqueLocalPath(destinationLocalDirectory, safeName, isDirectory: true);
						processed += await DownloadDirectoryRecursiveAsync(deviceId, objectId, targetDir, progress, cancellationToken).ConfigureAwait(false);
					} else {
						string targetFile = ResolveUniqueLocalPath(destinationLocalDirectory, safeName, isDirectory: false);
						bool ok = await DownloadSingleFileAsync(deviceId, objectId, targetFile, cancellationToken).ConfigureAwait(false);
						if (ok) {
							processed++;
						}
					}
				}
				return new MtpOperationResult(true, processed);
			} catch (OperationCanceledException) {
				return new MtpOperationResult(false, processed, AppStrings.Mtp_DownloadCancelled);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return new MtpOperationResult(false, processed, ex.Message);
			}
		}, cancellationToken).ConfigureAwait(false);
	}

	private async Task<int> DownloadDirectoryRecursiveAsync(
		string deviceId,
		string folderObjectId,
		string localFolderPath,
		IProgress<MtpTransferProgress>? progress,
		CancellationToken cancellationToken
	) {
		Directory.CreateDirectory(localFolderPath);
		int count = 0;
		DirectoryLoadResult children = await LoadDirectoryAsync(
			ExplorerLocation.CreateMtp(deviceId, folderObjectId),
			new DirectoryLoadOptions(IncludeHidden: true, IncludeProtectedSystem: true, Sort: FileSortOptions.Default, TimeoutMilliseconds: 15000),
			cancellationToken
		).ConfigureAwait(false);

		if (!children.IsSuccess) {
			return count;
		}

		for (int i = 0; i < children.Entries.Length; i++) {
			cancellationToken.ThrowIfCancellationRequested();
			FileEntry child = children.Entries[i];
			if (!ExplorerLocation.TryParseMtpVirtualPath(child.FullPath, out _, out string childId)
				|| string.IsNullOrWhiteSpace(childId)) {
				continue;
			}

			string safeName = SanitizeFileName(child.Name);
			if (child.IsDirectoryLike) {
				string subDir = Path.Combine(localFolderPath, safeName);
				count += await DownloadDirectoryRecursiveAsync(deviceId, childId, subDir, progress, cancellationToken).ConfigureAwait(false);
			} else {
				string subFile = Path.Combine(localFolderPath, safeName);
				progress?.Report(new MtpTransferProgress(safeName, i, children.Entries.Length, 0, Math.Max(0, child.SizeBytes)));
				if (await DownloadSingleFileAsync(deviceId, childId, subFile, cancellationToken).ConfigureAwait(false)) {
					count++;
				}
			}
		}

		return count;
	}

	private async Task<bool> DownloadSingleFileAsync(
		string deviceId,
		string objectId,
		string destinationLocalFile,
		CancellationToken cancellationToken
	) {
		MtpDeviceSession session = GetOrCreateSession(deviceId);
		await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			if (!session.EnsureOpen(out _) || session.Resources is null) {
				return false;
			}

			uint optimalBuffer = DefaultBufferBytes;
			int hr = session.Resources.GetStream(
				objectId,
				in WpdComNative.ResourceDefault,
				WpdComNative.StgmRead,
				ref optimalBuffer,
				out IStream? sourceStream
			);
			if (hr < 0 || sourceStream is null) {
				return false;
			}

			try {
				int bufSize = (int)Math.Clamp(optimalBuffer, 16 * 1024, 1024 * 1024);
				byte[] buffer = new byte[bufSize];
				nint readCountPtr = Marshal.AllocCoTaskMem(sizeof(int));
				try {
					using FileStream output = new(destinationLocalFile, FileMode.Create, FileAccess.Write, FileShare.None, bufSize);
					while (true) {
						cancellationToken.ThrowIfCancellationRequested();
						Marshal.WriteInt32(readCountPtr, 0);
						sourceStream.Read(buffer, bufSize, readCountPtr);
						int bytesRead = Marshal.ReadInt32(readCountPtr);
						if (bytesRead <= 0) {
							break;
						}
						output.Write(buffer, 0, bytesRead);
					}
					return true;
				} finally {
					Marshal.FreeCoTaskMem(readCountPtr);
				}
			} finally {
				WpdComNative.SafeRelease(sourceStream);
			}
		} finally {
			session.Gate.Release();
		}
	}

	/// <summary>
	/// 将本地文件/文件夹递归上传到 MTP 目标目录。
	/// </summary>
	public async Task<MtpOperationResult> UploadLocalPathsToMtpAsync(
		IReadOnlyList<string> sourceLocalPaths,
		ExplorerLocation destinationMtpLocation,
		IProgress<MtpTransferProgress>? progress = null,
		CancellationToken cancellationToken = default
	) {
		if (!destinationMtpLocation.IsMtpLocation
			|| string.IsNullOrWhiteSpace(destinationMtpLocation.Path)
			|| string.IsNullOrWhiteSpace(destinationMtpLocation.Query)) {
			return new MtpOperationResult(false, 0, AppStrings.Mtp_UploadEnterStorageFirst);
		}

		string deviceId = destinationMtpLocation.Path;
		string parentObjectId = destinationMtpLocation.Query;

		return await Task.Run(async () => {
			int processed = 0;
			try {
				for (int i = 0; i < sourceLocalPaths.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested();
					string localPath = sourceLocalPaths[i];
					if (File.Exists(localPath)) {
						string name = Path.GetFileName(localPath);
						progress?.Report(new MtpTransferProgress(name, i, sourceLocalPaths.Count, 0, new FileInfo(localPath).Length));
						MtpOperationResult single = await UploadSingleFileAsync(deviceId, parentObjectId, localPath, cancellationToken).ConfigureAwait(false);
						if (!single.IsSuccess) {
							return new MtpOperationResult(false, processed, single.ErrorMessage);
						}
						processed++;
					} else if (Directory.Exists(localPath)) {
						processed += await UploadDirectoryRecursiveAsync(deviceId, parentObjectId, localPath, progress, cancellationToken).ConfigureAwait(false);
					}
				}
				return new MtpOperationResult(true, processed);
			} catch (OperationCanceledException) {
				return new MtpOperationResult(false, processed, AppStrings.Mtp_UploadCancelled);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return new MtpOperationResult(false, processed, ex.Message);
			}
		}, cancellationToken).ConfigureAwait(false);
	}

	private async Task<int> UploadDirectoryRecursiveAsync(
		string deviceId,
		string parentObjectId,
		string localDirectory,
		IProgress<MtpTransferProgress>? progress,
		CancellationToken cancellationToken
	) {
		string folderName = Path.GetFileName(localDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
		if (string.IsNullOrWhiteSpace(folderName)) {
			folderName = AppStrings.Mtp_NewFolderDefaultName;
		}

		MtpOperationResult folderResult = await CreateFolderAsync(
			ExplorerLocation.CreateMtp(deviceId, parentObjectId),
			folderName,
			cancellationToken
		).ConfigureAwait(false);

		if (!folderResult.IsSuccess || string.IsNullOrWhiteSpace(folderResult.CreatedObjectId)) {
			throw new IOException(folderResult.ErrorMessage ?? LocalizationManager.Format(nameof(AppStrings.Mtp_CreateFolderFailedNameFormat), "Unable to create folder \"{0}\" on the portable device.", folderName));
		}

		int count = 1;
		string newParentId = folderResult.CreatedObjectId;

		foreach (string file in Directory.EnumerateFiles(localDirectory)) {
			cancellationToken.ThrowIfCancellationRequested();
			progress?.Report(new MtpTransferProgress(Path.GetFileName(file), count, count + 1, 0, new FileInfo(file).Length));
			MtpOperationResult fileRes = await UploadSingleFileAsync(deviceId, newParentId, file, cancellationToken).ConfigureAwait(false);
			if (!fileRes.IsSuccess) {
				throw new IOException(fileRes.ErrorMessage ?? LocalizationManager.Format(nameof(AppStrings.Mtp_UploadFileFailedFormat), "Failed to upload \"{0}\".", Path.GetFileName(file)));
			}
			count++;
		}

		foreach (string subDir in Directory.EnumerateDirectories(localDirectory)) {
			cancellationToken.ThrowIfCancellationRequested();
			count += await UploadDirectoryRecursiveAsync(deviceId, newParentId, subDir, progress, cancellationToken).ConfigureAwait(false);
		}

		return count;
	}

	private async Task<MtpOperationResult> UploadSingleFileAsync(
		string deviceId,
		string parentObjectId,
		string localFilePath,
		CancellationToken cancellationToken
	) {
		FileInfo info = new(localFilePath);
		if (!info.Exists) {
			return new MtpOperationResult(false, 0, LocalizationManager.Format(nameof(AppStrings.Mtp_LocalFileNotFoundFormat), "Local file not found: {0}", localFilePath));
		}

		MtpDeviceSession session = GetOrCreateSession(deviceId);
		await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			if (!session.EnsureOpen(out string? err) || session.Content is null) {
				return new MtpOperationResult(false, 0, err ?? AppStrings.Mtp_OpenSessionFailed);
			}

			WpdComNative.IPortableDeviceValues? values = null;
			IStream? destStream = null;
			nint cookiePtr = 0;
			try {
				values = WpdComNative.CreateValues();
				_ = values.SetStringValue(in WpdComNative.ObjectParentId, parentObjectId);
				_ = values.SetUnsignedLargeIntegerValue(in WpdComNative.ObjectSize, (ulong)Math.Max(0, info.Length));
				_ = values.SetStringValue(in WpdComNative.ObjectOriginalFileName, info.Name);
				_ = values.SetStringValue(in WpdComNative.ObjectName, Path.GetFileNameWithoutExtension(info.Name));
				_ = values.SetGuidValue(in WpdComNative.ObjectContentType, in WpdComNative.ContentTypeGenericFile);
				_ = values.SetGuidValue(in WpdComNative.ObjectFormat, in WpdComNative.ObjectFormatUnspecified);

				uint optimalWriteSize = DefaultBufferBytes;
				int hr = session.Content.CreateObjectWithPropertiesAndData(values, out destStream, ref optimalWriteSize, ref cookiePtr);
				if (hr < 0 || destStream is null) {
					return new MtpOperationResult(false, 0, LocalizationManager.Format(nameof(AppStrings.Mtp_WriteRejectedFormat), "Device rejected writing \"{0}\" (0x{1}).", info.Name, hr.ToString("X8")));
				}

				int bufSize = (int)Math.Clamp(optimalWriteSize, 16 * 1024, 1024 * 1024);
				byte[] buffer = new byte[bufSize];
				nint writtenPtr = Marshal.AllocCoTaskMem(sizeof(int));
				try {
					using FileStream input = new(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufSize);
					while (true) {
						cancellationToken.ThrowIfCancellationRequested();
						int bytesRead = input.Read(buffer, 0, bufSize);
						if (bytesRead <= 0) {
							break;
						}
						destStream.Write(buffer, bytesRead, writtenPtr);
					}
					destStream.Commit(0);
				} finally {
					Marshal.FreeCoTaskMem(writtenPtr);
				}

				string? createdId = null;
				if (destStream is WpdComNative.IPortableDeviceDataStream dataStream) {
					if (dataStream.GetObjectID(out nint objIdPtr) >= 0 && objIdPtr != 0) {
						try {
							createdId = Marshal.PtrToStringUni(objIdPtr);
						} finally {
							Marshal.FreeCoTaskMem(objIdPtr);
						}
					}
				}

				return new MtpOperationResult(true, 1, CreatedObjectId: createdId);
			} finally {
				if (cookiePtr != 0) {
					Marshal.FreeCoTaskMem(cookiePtr);
				}
				WpdComNative.SafeRelease(destStream);
				WpdComNative.SafeRelease(values);
			}
		} finally {
			session.Gate.Release();
		}
	}

	/// <summary>
	/// 在便携设备当前目录创建新文件夹。
	/// </summary>
	public async Task<MtpOperationResult> CreateFolderAsync(
		ExplorerLocation parentMtpLocation,
		string folderName,
		CancellationToken cancellationToken = default
	) {
		if (!parentMtpLocation.IsMtpLocation
			|| string.IsNullOrWhiteSpace(parentMtpLocation.Path)
			|| string.IsNullOrWhiteSpace(parentMtpLocation.Query)) {
			return new MtpOperationResult(false, 0, AppStrings.Mtp_CreateFolderEnterStorageFirst);
		}

		string cleanName = SanitizeFileName(folderName);
		if (string.IsNullOrWhiteSpace(cleanName)) {
			return new MtpOperationResult(false, 0, AppStrings.Mtp_FolderNameEmpty);
		}

		string deviceId = parentMtpLocation.Path;
		string parentObjectId = parentMtpLocation.Query;

		return await Task.Run(async () => {
			MtpDeviceSession session = GetOrCreateSession(deviceId);
			await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				if (!session.EnsureOpen(out string? err) || session.Content is null) {
					return new MtpOperationResult(false, 0, err ?? AppStrings.Mtp_ConnectFailed);
				}

				WpdComNative.IPortableDeviceValues? values = null;
				nint newIdPtr = 0;
				try {
					values = WpdComNative.CreateValues();
					_ = values.SetStringValue(in WpdComNative.ObjectParentId, parentObjectId);
					_ = values.SetStringValue(in WpdComNative.ObjectName, cleanName);
					_ = values.SetStringValue(in WpdComNative.ObjectOriginalFileName, cleanName);
					_ = values.SetGuidValue(in WpdComNative.ObjectContentType, in WpdComNative.ContentTypeFolder);

					int hr = session.Content.CreateObjectWithPropertiesOnly(values, ref newIdPtr);
					if (hr < 0) {
						return new MtpOperationResult(false, 0, LocalizationManager.Format(nameof(AppStrings.Mtp_CreateFolderFailedFormat), "Failed to create folder (0x{0}).", hr.ToString("X8")));
					}

					string? createdId = newIdPtr != 0 ? Marshal.PtrToStringUni(newIdPtr) : null;
					if (!string.IsNullOrWhiteSpace(createdId)) {
						objectMetaCache[BuildObjectCacheKey(deviceId, createdId)] = new MtpObjectMeta(cleanName, parentObjectId, IsDirectoryLike: true, IsStorage: false);
					}
					return new MtpOperationResult(true, 1, CreatedObjectId: createdId);
				} finally {
					if (newIdPtr != 0) {
						Marshal.FreeCoTaskMem(newIdPtr);
					}
					WpdComNative.SafeRelease(values);
				}
			} finally {
				session.Gate.Release();
			}
		}, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// 重命名便携设备上的文件或文件夹。
	/// </summary>
	public async Task<MtpOperationResult> RenameObjectAsync(
		string mtpVirtualPath,
		string newName,
		CancellationToken cancellationToken = default
	) {
		if (!ExplorerLocation.TryParseMtpVirtualPath(mtpVirtualPath, out string deviceId, out string objectId)
			|| string.IsNullOrWhiteSpace(objectId)) {
			return new MtpOperationResult(false, 0, AppStrings.Mtp_RenameRootUnsupported);
		}

		string cleanName = SanitizeFileName(newName);
		if (string.IsNullOrWhiteSpace(cleanName)) {
			return new MtpOperationResult(false, 0, AppStrings.Mtp_NewNameEmpty);
		}

		return await Task.Run(async () => {
			MtpDeviceSession session = GetOrCreateSession(deviceId);
			await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				if (!session.EnsureOpen(out string? err) || session.Properties is null) {
					return new MtpOperationResult(false, 0, err ?? AppStrings.Mtp_ConnectFailed);
				}

				WpdComNative.IPortableDeviceValues? toSet = null;
				WpdComNative.IPortableDeviceValues? results = null;
				try {
					toSet = WpdComNative.CreateValues();
					_ = toSet.SetStringValue(in WpdComNative.ObjectOriginalFileName, cleanName);
					int hr = session.Properties.SetValues(objectId, toSet, out results);
					if (hr < 0) {
						WpdComNative.SafeRelease(results);
						results = null;
						WpdComNative.SafeRelease(toSet);
						toSet = WpdComNative.CreateValues();
						_ = toSet.SetStringValue(in WpdComNative.ObjectName, cleanName);
						hr = session.Properties.SetValues(objectId, toSet, out results);
					}

					if (hr < 0) {
						return new MtpOperationResult(false, 0, LocalizationManager.Format(nameof(AppStrings.Mtp_RenameFailedFormat), "Rename failed (0x{0}). The device may not support renaming this item.", hr.ToString("X8")));
					}

					string cacheKey = BuildObjectCacheKey(deviceId, objectId);
					if (objectMetaCache.TryGetValue(cacheKey, out MtpObjectMeta oldMeta)) {
						objectMetaCache[cacheKey] = oldMeta with { DisplayName = cleanName };
					}

					return new MtpOperationResult(true, 1);
				} finally {
					WpdComNative.SafeRelease(results);
					WpdComNative.SafeRelease(toSet);
				}
			} finally {
				session.Gate.Release();
			}
		}, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// 永久删除便携设备上的一个或多个文件/文件夹（递归删除）。
	/// </summary>
	public async Task<MtpOperationResult> DeleteObjectsAsync(
		IReadOnlyList<string> mtpVirtualPaths,
		CancellationToken cancellationToken = default
	) {
		if (mtpVirtualPaths.Count == 0) {
			return new MtpOperationResult(false, 0, AppStrings.Mtp_DeleteNoSelection);
		}

		return await Task.Run(async () => {
			Dictionary<string, List<string>> byDevice = new(StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < mtpVirtualPaths.Count; i++) {
				if (ExplorerLocation.TryParseMtpVirtualPath(mtpVirtualPaths[i], out string deviceId, out string objectId)
					&& !string.IsNullOrWhiteSpace(objectId)) {
					if (!byDevice.TryGetValue(deviceId, out List<string>? list)) {
						list = [];
						byDevice[deviceId] = list;
					}
					list.Add(objectId);
				}
			}

			int deleted = 0;
			foreach (KeyValuePair<string, List<string>> kv in byDevice) {
				MtpDeviceSession session = GetOrCreateSession(kv.Key);
				await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
				try {
					if (!session.EnsureOpen(out string? err) || session.Content is null) {
						return new MtpOperationResult(false, deleted, err ?? AppStrings.Mtp_ConnectFailed);
					}

					WpdComNative.IPortableDevicePropVariantCollection? idCollection = null;
					try {
						idCollection = WpdComNative.CreatePropVariantCollection();
						for (int i = 0; i < kv.Value.Count; i++) {
							WpdComNative.PropVariant pv = new() {
								Vt = WpdComNative.VtLpwstr,
								PtrVal = Marshal.StringToCoTaskMemUni(kv.Value[i]),
							};
							try {
								_ = idCollection.Add(in pv);
							} finally {
								_ = WpdComNative.PropVariantClear(ref pv);
							}
						}

						int hr = session.Content.Delete(WpdComNative.PortableDeviceDeleteWithRecursion, idCollection, 0);
						if (hr < 0) {
							return new MtpOperationResult(false, deleted, LocalizationManager.Format(nameof(AppStrings.Mtp_DeleteFailedFormat), "Delete failed (0x{0}). Confirm the device is unlocked and the item is not in use.", hr.ToString("X8")));
						}

						for (int i = 0; i < kv.Value.Count; i++) {
							_ = objectMetaCache.TryRemove(BuildObjectCacheKey(kv.Key, kv.Value[i]), out _);
						}
						deleted += kv.Value.Count;
					} finally {
						WpdComNative.SafeRelease(idCollection);
					}
				} finally {
					session.Gate.Release();
				}
			}

			return new MtpOperationResult(true, deleted);
		}, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// 退出程序时清理已暂存的 MTP 临时文件目录并关闭打开的设备会话。
	/// </summary>
	public void CleanupStagedTempDirectories() {
		InvalidateDeviceCache();

		string[] dirs;
		lock (tempStagingGate) {
			dirs = [.. stagedTempDirectories];
			stagedTempDirectories.Clear();
		}

		for (int i = 0; i < dirs.Length; i++) {
			try {
				if (Directory.Exists(dirs[i])) {
					Directory.Delete(dirs[i], recursive: true);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private MtpDeviceSession GetOrCreateSession(string deviceId) =>
		sessions.GetOrAdd(deviceId, static id => new MtpDeviceSession(id));

	private static string BuildObjectCacheKey(string deviceId, string objectId) => $"{deviceId}\0{objectId}";

	private static string SanitizeFileName(string rawName) {
		string trimmed = (rawName ?? string.Empty).Trim();
		if (trimmed.Length == 0) {
			return "unnamed";
		}

		char[] invalid = Path.GetInvalidFileNameChars();
		char[] chars = trimmed.ToCharArray();
		for (int i = 0; i < chars.Length; i++) {
			if (Array.IndexOf(invalid, chars[i]) >= 0) {
				chars[i] = '_';
			}
		}
		return new string(chars);
	}

	private static string ResolveUniqueLocalPath(string directory, string name, bool isDirectory) {
		string candidate = Path.Combine(directory, name);
		if (!File.Exists(candidate) && !Directory.Exists(candidate)) {
			return candidate;
		}

		string stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
		string ext = isDirectory ? string.Empty : Path.GetExtension(name);
		for (int i = 2; i <= 999; i++) {
			string next = Path.Combine(directory, $"{stem} ({i}){ext}");
			if (!File.Exists(next) && !Directory.Exists(next)) {
				return next;
			}
		}
		return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}{ext}");
	}

	private readonly record struct MtpDeviceMeta(string FriendlyName, string TypeLabel);

	private readonly record struct MtpObjectMeta(
		string DisplayName,
		string ParentObjectId,
		bool IsDirectoryLike,
		bool IsStorage,
		long StorageTotalBytes = -1,
		long StorageFreeBytes = -1
	);

	private sealed class MtpDeviceSession : IDisposable {
		private readonly string deviceId;

		public SemaphoreSlim Gate { get; } = new(1, 1);

		public WpdComNative.IPortableDevice? Device { get; private set; }

		public WpdComNative.IPortableDeviceContent? Content { get; private set; }

		public WpdComNative.IPortableDeviceProperties? Properties { get; private set; }

		public WpdComNative.IPortableDeviceResources? Resources { get; private set; }

		public MtpDeviceSession(string deviceId) {
			this.deviceId = deviceId;
		}

		public bool EnsureOpen(out string? errorMessage) {
			errorMessage = null;
			if (Device is not null && Content is not null && Properties is not null && Resources is not null) {
				return true;
			}

			Close();

			WpdComNative.IPortableDevice? device = null;
			WpdComNative.IPortableDeviceValues? clientInfo = null;
			WpdComNative.IPortableDeviceContent? content = null;
			WpdComNative.IPortableDeviceProperties? properties = null;
			WpdComNative.IPortableDeviceResources? resources = null;
			try {
				device = WpdComNative.CreatePortableDevice();
				clientInfo = WpdComNative.CreateValues();
				_ = clientInfo.SetStringValue(in WpdComNative.ClientName, "SimpleFileExplorer");
				_ = clientInfo.SetUnsignedIntegerValue(in WpdComNative.ClientMajorVersion, 1);
				_ = clientInfo.SetUnsignedIntegerValue(in WpdComNative.ClientMinorVersion, 0);
				_ = clientInfo.SetUnsignedIntegerValue(in WpdComNative.ClientRevision, 0);

				int hr = device.Open(deviceId, clientInfo);
				if (hr < 0) {
					errorMessage = LocalizationManager.Format(nameof(AppStrings.Mtp_OpenDeviceFailedFormat), "Failed to open portable device (0x{0}). Confirm it is unlocked and allows file transfer.", hr.ToString("X8"));
					WpdComNative.SafeRelease(device);
					return false;
				}

				if (device.Content(out content) < 0 || content is null) {
					errorMessage = AppStrings.Mtp_ReadContentFailed;
					_ = device.Close();
					WpdComNative.SafeRelease(device);
					return false;
				}

				if (content.Properties(out properties) < 0 || properties is null) {
					errorMessage = AppStrings.Mtp_ReadPropsFailed;
					WpdComNative.SafeRelease(content);
					_ = device.Close();
					WpdComNative.SafeRelease(device);
					return false;
				}

				if (content.Transfer(out resources) < 0 || resources is null) {
					errorMessage = AppStrings.Mtp_InitTransferFailed;
					WpdComNative.SafeRelease(properties);
					WpdComNative.SafeRelease(content);
					_ = device.Close();
					WpdComNative.SafeRelease(device);
					return false;
				}

				Device = device;
				Content = content;
				Properties = properties;
				Resources = resources;
				return true;
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				errorMessage = ex.Message;
				WpdComNative.SafeRelease(resources);
				WpdComNative.SafeRelease(properties);
				WpdComNative.SafeRelease(content);
				if (device is not null) {
					try {
						_ = device.Close();
					} catch {
						// 忽略
					}
					WpdComNative.SafeRelease(device);
				}
				return false;
			} finally {
				WpdComNative.SafeRelease(clientInfo);
			}
		}

		public void Close() {
			WpdComNative.SafeRelease(Resources);
			Resources = null;
			WpdComNative.SafeRelease(Properties);
			Properties = null;
			WpdComNative.SafeRelease(Content);
			Content = null;
			if (Device is not null) {
				try {
					_ = Device.Close();
				} catch {
					// 忽略关闭异常
				}
				WpdComNative.SafeRelease(Device);
				Device = null;
			}
		}

		public void Dispose() {
			Close();
			Gate.Dispose();
		}
	}
}
