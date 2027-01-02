using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public interface IFileSystemService {
	void RegisterProvider(IFileSystemProvider provider);

	IFileSystemProvider? ResolveProvider(ExplorerLocation location);

	Task<DirectoryLoadResult> LoadDirectoryAsync(
		ExplorerLocation location,
		DirectoryLoadOptions? options = null,
		CancellationToken cancellationToken = default
	);

	Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
		ExplorerLocation location,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		int timeoutMilliseconds = 4000,
		CancellationToken cancellationToken = default
	);
}

/// <summary>
/// 统一虚拟文件系统（VFS）路由门面服务。
/// </summary>
public sealed class FileSystemService : IFileSystemService {
	public static FileSystemService Instance { get; } = new();

	private readonly ConcurrentDictionary<string, IFileSystemProvider> providers = new(StringComparer.OrdinalIgnoreCase);

	private FileSystemService() {
		RegisterProvider(LocalFileSystemProvider.Instance);
		RegisterProvider(ArchiveFileSystemProvider.Instance);
		RegisterProvider(MtpFileSystemProvider.Instance);
		RegisterProvider(RecycleBinService.Instance);
	}

	public void RegisterProvider(IFileSystemProvider provider) {
		ArgumentNullException.ThrowIfNull(provider);
		providers[provider.Scheme] = provider;
	}

	public IFileSystemProvider? ResolveProvider(ExplorerLocation location) {
		if (location.Kind is LocationKind.ThisPc or LocationKind.LocalPath) {
			return LocalFileSystemProvider.Instance;
		}
		if (location.Kind == LocationKind.RecycleBin) {
			return RecycleBinService.Instance;
		}
		if (providers.TryGetValue(location.Scheme, out IFileSystemProvider? provider) && provider.CanHandle(location)) {
			return provider;
		}
		IFileSystemProvider? pluginProvider = PluginManagerService.Instance.TryResolveLazyVfsProvider(location.Scheme);
		return pluginProvider is not null && pluginProvider.CanHandle(location) ? pluginProvider : null;
	}

	public async Task<DirectoryLoadResult> LoadDirectoryAsync(
		ExplorerLocation location,
		DirectoryLoadOptions? options = null,
		CancellationToken cancellationToken = default
	) {
		DirectoryLoadOptions effectiveOptions = options ?? BuildDefaultOptionsFromSettings();

		if (location.Kind == LocationKind.QuickAccess) {
			return BuildQuickAccessDirectoryResult(location);
		}

		IFileSystemProvider? provider = ResolveProvider(location);
		if (provider is null) {
			return new DirectoryLoadResult {
				Location = location,
				Status = DirectoryLoadStatus.NotFound,
				ErrorMessage = LocalizationManager.Format(nameof(AppStrings.FileSystem_UnregisteredSchemeFormat), "No provider registered for protocol: {0}", location.Scheme),
			};
		}

		return await provider.LoadDirectoryAsync(location, effectiveOptions, cancellationToken).ConfigureAwait(false);
	}

	public async Task<IReadOnlyList<FileEntry>> LoadChildDirectoriesAsync(
		ExplorerLocation location,
		bool includeHidden = false,
		bool includeProtectedSystem = false,
		int timeoutMilliseconds = 4000,
		CancellationToken cancellationToken = default
	) {
		if (location.Kind == LocationKind.QuickAccess) {
			return BuildQuickAccessDirectoryResult(location).Entries;
		}

		IFileSystemProvider? provider = ResolveProvider(location);
		if (provider is null) {
			return [];
		}

		return await provider.LoadChildDirectoriesAsync(
			location,
			includeHidden,
			includeProtectedSystem,
			timeoutMilliseconds,
			cancellationToken
		).ConfigureAwait(false);
	}

	public static DirectoryLoadOptions BuildDefaultOptionsFromSettings() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		return new DirectoryLoadOptions(
			IncludeHidden: settings.ShowHiddenItems,
			IncludeProtectedSystem: settings.ShowProtectedSystemFiles,
			Sort: FileSortOptions.Default,
			TimeoutMilliseconds: 5000
		);
	}

	private static DirectoryLoadResult BuildQuickAccessDirectoryResult(ExplorerLocation location) {
		Stopwatch sw = Stopwatch.StartNew();
		IReadOnlyList<QuickAccessItemModel> items = QuickAccessService.Instance.GetItems();
		List<FileEntry> entries = new(items.Count);

		foreach (QuickAccessItemModel item in items) {
			entries.Add(new FileEntry(
				Name: item.Title,
				FullPath: item.Path,
				Extension: string.Empty,
				Kind: FileEntryKind.Directory,
				Attributes: FileAttributes.Directory,
				SizeBytes: -1,
				ModifiedTime: default,
				CreatedTime: default
			));
		}

		return new DirectoryLoadResult {
			Location = location,
			Status = DirectoryLoadStatus.Success,
			Entries = entries.ToArray(),
			DirectoryCount = entries.Count,
			FileCount = 0,
			ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds,
		};
	}
}
