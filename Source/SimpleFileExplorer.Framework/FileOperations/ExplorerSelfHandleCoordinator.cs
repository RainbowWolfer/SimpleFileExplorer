using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileOperations;

/// <summary>
/// 进程内自持有文件/目录句柄协调与操作前主动解锁中心：
/// 1. 维护正在执行移动/重命名/删除的路径作用域，通知缩略图、图标、扩展元数据、目录大小与颜色探测后台线程立即跳过并排空目标子树；
/// 2. 联动所有打开的主窗口释放匹配的内联媒体预览流（<c>FileStream</c>）并在操作期间临时挂起冲突的 <c>FileSystemWatcher</c>；
/// 3. 守护进程工作目录（<c>Environment.CurrentDirectory</c>）始终锚定在程序基目录，杜绝外壳扩展或系统文件对话框将 PEB 当前目录锁在用户文件夹上。
/// </summary>
public static class ExplorerSelfHandleCoordinator {
	private static readonly object Gate = new();
	private static readonly Dictionary<string, int> BlockedPrefixRefCounts = new(StringComparer.OrdinalIgnoreCase);
	private static readonly List<Func<IReadOnlyList<string>, bool, Task<Action?>>> TransientReleaseHooks = [];
	private static volatile string[] blockedPrefixesSnapshot = [];
	private static Func<IReadOnlyList<string>, bool, Task<Action?>>? uiReleaseHandler;

	public static void RegisterUiReleaseHandler(Func<IReadOnlyList<string>, bool, Task<Action?>>? handler) {
		lock (Gate) {
			uiReleaseHandler = handler;
		}
	}

	public static IDisposable RegisterTransientReleaseHook(Func<IReadOnlyList<string>, bool, Task<Action?>> hook) {
		ArgumentNullException.ThrowIfNull(hook);
		lock (Gate) {
			TransientReleaseHooks.Add(hook);
		}
		return new TransientHookToken(hook);
	}

	public static void ResetProcessCurrentDirectoryToBase() {
		try {
			string baseDir = AppDomain.CurrentDomain.BaseDirectory;
			if (!string.IsNullOrWhiteSpace(baseDir)) {
				string normBase = ExplorerLocation.NormalizeLocalPath(baseDir);
				string curDir = ExplorerLocation.NormalizeLocalPath(Environment.CurrentDirectory);
				if (!string.Equals(curDir, normBase, StringComparison.OrdinalIgnoreCase) && Directory.Exists(normBase)) {
					Environment.CurrentDirectory = normBase;
					AppLogger.Debug(AppLogCategory.FileOps, $"Restored externally modified process CWD: \"{curDir}\" -> \"{normBase}\"");
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public static bool DirectoryExistsLocal(string? localPath) {
		if (string.IsNullOrWhiteSpace(localPath)) {
			return false;
		}
		string norm = ExplorerLocation.NormalizeLocalPath(localPath);
		return norm.Length > 0 && Directory.Exists(Win32FileSystemNative.ToExtendedLengthPath(norm));
	}

	public static string ExtractLocalBackingPath(string? rawPath) {
		if (string.IsNullOrWhiteSpace(rawPath)) {
			return string.Empty;
		}
		if (ExplorerLocation.TryParseArchiveVirtualPath(rawPath, out string archiveLocalPath, out _)) {
			return ExplorerLocation.NormalizeLocalPath(archiveLocalPath);
		}
		if (rawPath.StartsWith("::", StringComparison.Ordinal)) {
			return string.Empty;
		}
		return ExplorerLocation.NormalizeLocalPath(rawPath);
	}

	public static List<string> NormalizeTargetPaths(IReadOnlyList<string>? targetPaths) {
		if (targetPaths is null || targetPaths.Count == 0) {
			return [];
		}

		List<string> result = new(targetPaths.Count);
		HashSet<string> dedup = new(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < targetPaths.Count; i++) {
			string local = ExtractLocalBackingPath(targetPaths[i]);
			if (!string.IsNullOrEmpty(local) && dedup.Add(local)) {
				result.Add(local);
			}
		}
		return result;
	}

	public static bool IsSameOrDescendantPath(string? candidatePath, string normalizedRootOrFile) {
		if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(normalizedRootOrFile)) {
			return false;
		}

		string normCandidate = ExtractLocalBackingPath(candidatePath);
		if (normCandidate.Length == 0) {
			return false;
		}

		if (string.Equals(normCandidate, normalizedRootOrFile, StringComparison.OrdinalIgnoreCase)) {
			return true;
		}

		if (normCandidate.Length > normalizedRootOrFile.Length
			&& normCandidate.StartsWith(normalizedRootOrFile, StringComparison.OrdinalIgnoreCase)) {
			char boundary = normalizedRootOrFile[^1];
			if (boundary is '\\' or '/') {
				return true;
			}
			char next = normCandidate[normalizedRootOrFile.Length];
			return next is '\\' or '/';
		}

		return false;
	}

	public static bool IsSameOrDescendantOfAny(string? candidatePath, IReadOnlyList<string>? normalizedTargets) {
		if (string.IsNullOrWhiteSpace(candidatePath) || normalizedTargets is null || normalizedTargets.Count == 0) {
			return false;
		}

		string normCandidate = ExtractLocalBackingPath(candidatePath);
		if (normCandidate.Length == 0) {
			return false;
		}

		for (int i = 0; i < normalizedTargets.Count; i++) {
			string target = normalizedTargets[i];
			if (string.IsNullOrEmpty(target)) {
				continue;
			}
			if (string.Equals(normCandidate, target, StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
			if (normCandidate.Length > target.Length
				&& normCandidate.StartsWith(target, StringComparison.OrdinalIgnoreCase)) {
				char boundary = target[^1];
				if (boundary is '\\' or '/' || normCandidate[target.Length] is '\\' or '/') {
					return true;
				}
			}
		}

		return false;
	}

	public static bool PathsOverlapHierarchy(string? pathA, IReadOnlyList<string>? normalizedTargets) {
		if (string.IsNullOrWhiteSpace(pathA) || normalizedTargets is null || normalizedTargets.Count == 0) {
			return false;
		}

		string normA = ExtractLocalBackingPath(pathA);
		if (normA.Length == 0) {
			return false;
		}

		for (int i = 0; i < normalizedTargets.Count; i++) {
			string target = normalizedTargets[i];
			if (IsSameOrDescendantPath(normA, target) || IsSameOrDescendantPath(target, normA)) {
				return true;
			}
		}
		return false;
	}

	public static bool IsPathBlocked(string? candidatePath) {
		string[] snapshot = blockedPrefixesSnapshot;
		if (snapshot.Length == 0 || string.IsNullOrWhiteSpace(candidatePath)) {
			return false;
		}
		return IsSameOrDescendantOfAny(candidatePath, snapshot);
	}

	/// <summary>
	/// 轻量释放并排空指定路径下的本进程后台读取器与媒体预览流（用于移动/删除前预检与“查看文件占用”自检前消噪）。
	/// </summary>
	public static async Task ReleaseAndQuiesceAsync(IReadOnlyList<string>? targetPaths, int timeoutMilliseconds = 600) {
		ResetProcessCurrentDirectoryToBase();
		List<string> normalized = NormalizeTargetPaths(targetPaths);
		if (normalized.Count == 0) {
			return;
		}

		Stopwatch sw = Stopwatch.StartNew();
		using IDisposable blockedScope = AddBlockedPrefixes(normalized);
		Action? transientResume = await InvokeReleaseHandlersAsync(normalized, suspendWatchers: false).ConfigureAwait(false);
		try {
			transientResume?.Invoke();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		await QuiesceBackgroundServicesAsync(normalized, timeoutMilliseconds).ConfigureAwait(false);
		AppLogger.Debug(
			AppLogCategory.FileOps,
			$"ReleaseAndQuiesce completed: targets={normalized.Count} (first=\"{normalized[0]}\"), elapsed={sw.Elapsed.TotalMilliseconds:F1} ms"
		);
	}

	/// <summary>
	/// 获取文件变更操作（Move / Rename / BatchRename / Delete）独占自解锁作用域：
	/// 作用域存活期间持续拦截针对目标路径的新后台任务，挂起相关目录监听器，并在退出时自动恢复监听。
	/// </summary>
	public static async Task<IDisposable> AcquireMutationScopeAsync(
		IReadOnlyList<string>? targetPaths,
		int timeoutMilliseconds = 600
	) {
		ResetProcessCurrentDirectoryToBase();
		List<string> normalized = NormalizeTargetPaths(targetPaths);
		if (normalized.Count == 0) {
			return EmptyDisposable.Instance;
		}

		Stopwatch sw = Stopwatch.StartNew();
		IDisposable blockedScope = AddBlockedPrefixes(normalized);
		Action? uiResumeAction = null;

		try {
			uiResumeAction = await InvokeReleaseHandlersAsync(normalized, suspendWatchers: true).ConfigureAwait(false);
			await QuiesceBackgroundServicesAsync(normalized, timeoutMilliseconds).ConfigureAwait(false);
			ResetProcessCurrentDirectoryToBase();
			AppLogger.Debug(
				AppLogCategory.FileOps,
				$"Acquired file mutation self-unlock scope: targets={normalized.Count} (first=\"{normalized[0]}\"), quiesce={sw.Elapsed.TotalMilliseconds:F1} ms"
			);
			return new MutationScope(blockedScope, uiResumeAction);
		} catch {
			try {
				uiResumeAction?.Invoke();
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
			blockedScope.Dispose();
			throw;
		}
	}

	private static async Task<Action?> InvokeReleaseHandlersAsync(
		IReadOnlyList<string> normalizedTargets,
		bool suspendWatchers
	) {
		Func<IReadOnlyList<string>, bool, Task<Action?>>? primary;
		Func<IReadOnlyList<string>, bool, Task<Action?>>[] extras;
		lock (Gate) {
			primary = uiReleaseHandler;
			extras = TransientReleaseHooks.Count > 0 ? TransientReleaseHooks.ToArray() : [];
		}

		List<Action> resumes = [];
		if (primary is not null) {
			try {
				Action? r = await primary(normalizedTargets, suspendWatchers).ConfigureAwait(false);
				if (r is not null) {
					resumes.Add(r);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		for (int i = 0; i < extras.Length; i++) {
			try {
				Action? r = await extras[i](normalizedTargets, suspendWatchers).ConfigureAwait(false);
				if (r is not null) {
					resumes.Add(r);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}

		if (resumes.Count == 0) {
			return null;
		}
		return () => {
			for (int i = 0; i < resumes.Count; i++) {
				try {
					resumes[i]();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		};
	}

	private static Task QuiesceBackgroundServicesAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds) => Task.WhenAll(
			ThumbnailCacheService.Instance.QuiescePathsAsync(normalizedTargets, timeoutMilliseconds),
			FileExtendedMetadataService.Instance.QuiescePathsAsync(normalizedTargets, timeoutMilliseconds),
			FileIconService.Instance.QuiescePathsAsync(normalizedTargets, timeoutMilliseconds),
			FolderSizeService.Instance.QuiescePathsAsync(normalizedTargets, timeoutMilliseconds),
			FileNameColorFilterService.Instance.QuiescePathsAsync(normalizedTargets, timeoutMilliseconds)
		);

	private static IDisposable AddBlockedPrefixes(IReadOnlyList<string> normalizedTargets) {
		lock (Gate) {
			for (int i = 0; i < normalizedTargets.Count; i++) {
				string p = normalizedTargets[i];
				_ = BlockedPrefixRefCounts.TryGetValue(p, out int count);
				BlockedPrefixRefCounts[p] = count + 1;
			}
			RebuildBlockedSnapshotNoLock();
		}
		return new BlockedPrefixesToken(normalizedTargets);
	}

	private static void RemoveBlockedPrefixes(IReadOnlyList<string> normalizedTargets) {
		lock (Gate) {
			for (int i = 0; i < normalizedTargets.Count; i++) {
				string p = normalizedTargets[i];
				if (BlockedPrefixRefCounts.TryGetValue(p, out int count)) {
					if (count <= 1) {
						_ = BlockedPrefixRefCounts.Remove(p);
					} else {
						BlockedPrefixRefCounts[p] = count - 1;
					}
				}
			}
			RebuildBlockedSnapshotNoLock();
		}
	}

	private static void RebuildBlockedSnapshotNoLock() {
		if (BlockedPrefixRefCounts.Count == 0) {
			blockedPrefixesSnapshot = [];
			return;
		}

		string[] arr = new string[BlockedPrefixRefCounts.Count];
		int idx = 0;
		foreach (string key in BlockedPrefixRefCounts.Keys) {
			arr[idx++] = key;
		}
		blockedPrefixesSnapshot = arr;
	}

	private sealed class EmptyDisposable : IDisposable {
		public static readonly EmptyDisposable Instance = new();

		public void Dispose() {
		}
	}

	private sealed class BlockedPrefixesToken : IDisposable {
		private IReadOnlyList<string>? targets;

		public BlockedPrefixesToken(IReadOnlyList<string> targets) => this.targets = targets;

		public void Dispose() {
			IReadOnlyList<string>? captured = Interlocked.Exchange(ref targets, null);
			if (captured is not null) {
				RemoveBlockedPrefixes(captured);
			}
		}
	}

	private sealed class TransientHookToken : IDisposable {
		private Func<IReadOnlyList<string>, bool, Task<Action?>>? hook;

		public TransientHookToken(Func<IReadOnlyList<string>, bool, Task<Action?>> hook) => this.hook = hook;

		public void Dispose() {
			Func<IReadOnlyList<string>, bool, Task<Action?>>? captured = Interlocked.Exchange(ref hook, null);
			if (captured is not null) {
				lock (Gate) {
					_ = TransientReleaseHooks.Remove(captured);
				}
			}
		}
	}

	private sealed class MutationScope : IDisposable {
		private IDisposable? blockedToken;
		private Action? uiResumeAction;

		public MutationScope(IDisposable blockedToken, Action? uiResumeAction) {
			this.blockedToken = blockedToken;
			this.uiResumeAction = uiResumeAction;
		}

		public void Dispose() {
			ResetProcessCurrentDirectoryToBase();
			IDisposable? token = Interlocked.Exchange(ref blockedToken, null);
			token?.Dispose();

			Action? resume = Interlocked.Exchange(ref uiResumeAction, null);
			if (resume is not null) {
				try {
					resume();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
			}
		}
	}
}
