using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace SimpleFileExplorer.Framework.Services;

public interface IFileNameColorFilterService {
	event Action? StructureCacheUpdated;

	void InvalidateCompiledRules();

	bool HasActiveFolderStructureRule(AppSettingsModel settings);

	ResolvedColorFilterStyle ResolveEntryStyle(
		in FileEntry entry,
		AppSettingsModel settings,
		bool isDarkSurface,
		DateTime nowLocal,
		FolderStructureState? knownStructureOverride = null
	);

	SolidColorBrush GetFrozenBrush(Color color);

	bool TryGetCachedFolderState(string folderPath, out FolderStructureState state);

	Task ProbeDirectoryChildFoldersAsync(
		IReadOnlyList<FileEntry> entries,
		CancellationToken cancellationToken = default
	);

	void InvalidateAffectedPathsAndAncestors(IEnumerable<string> modifiedPaths);

	void ClearCache();

	Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600);
}

/// <summary>
/// 有序自定义规则驱动的颜色过滤器与后台微秒级子目录结构探测服务：
/// 1. 一次预编译全部启用规则的表达式 AST，配合 <c>uint ARGB</c> 预冻结画刷池实现 <c>OnRender</c> 零分配高速匹配；
/// 2. 支持自顶向下第一条命中即生效（First-Match-Wins）、文本色/背景色分离、圆角胶囊与深浅色主题对比度自动保护；
/// 3. 对含 <c>folder:empty / folder:leaf / folder:branch</c> 规则的场景，后台用零分配 <c>FindFirstFileExW</c> 短路探测本地子目录。
/// </summary>
public sealed class FileNameColorFilterService : IFileNameColorFilterService {
	private const int MaxCachedFolderEntries = 10000;
	private const int MaxAutoProbeFoldersPerDirectory = 2048;
	private const int MaxFileScanBeforeLeafConfirm = 2048;

	private sealed record CompiledRuleEntry(
		CompiledColorFilterExpression Expression,
		bool HasTextColor,
		Color RawTextColor,
		bool HasBackColor,
		Color RawBackColor,
		bool IsBold
	);

	private sealed record CompiledRuleSetSnapshot(
		AppSettingsModel SourceSettings,
		CompiledRuleEntry[] ActiveRules,
		bool AnyNeedsFolderProbe
	);

	private sealed class ActiveProbeScope {
		public required CancellationTokenSource QuiesceCts { get; init; }
		public required IReadOnlyList<string> PendingFolders { get; init; }
		public readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	public static FileNameColorFilterService Instance { get; } = new();

	private readonly ConcurrentDictionary<ActiveProbeScope, byte> activeProbeScopes = new();

	private readonly ConcurrentDictionary<string, FolderStructureState> folderStateCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<uint, SolidColorBrush> frozenBrushPool = new();
	private volatile CompiledRuleSetSnapshot? cachedSnapshot;

	public event Action? StructureCacheUpdated;

	private FileNameColorFilterService() => AppSettingsService.Instance.SettingsChanged += InvalidateCompiledRules;

	public void InvalidateCompiledRules() => cachedSnapshot = null;

	public bool HasActiveFolderStructureRule(AppSettingsModel settings) {
		if (settings is null || !settings.EnableColorFilters) {
			return false;
		}
		CompiledRuleSetSnapshot snap = GetOrCompileSnapshot(settings);
		return snap.AnyNeedsFolderProbe;
	}

	public ResolvedColorFilterStyle ResolveEntryStyle(
		in FileEntry entry,
		AppSettingsModel settings,
		bool isDarkSurface,
		DateTime nowLocal,
		FolderStructureState? knownStructureOverride = null
	) {
		if (settings is null || !settings.EnableColorFilters || entry.Kind == FileEntryKind.Drive) {
			return ResolvedColorFilterStyle.None;
		}

		CompiledRuleSetSnapshot snap = GetOrCompileSnapshot(settings);
		CompiledRuleEntry[] rules = snap.ActiveRules;
		if (rules.Length == 0) {
			return ResolvedColorFilterStyle.None;
		}

		FolderStructureState? overrideState = knownStructureOverride;
		ColorFilterEvaluationContext evalContext = new(
			NowLocal: nowLocal,
			FolderStateResolver: path => overrideState ?? ResolveKnownFolderState(path),
			DirectorySizeResolver: static path => FolderSizeService.Instance.TryGetCachedMetrics(path, out FolderSizeMetrics m) ? m.TotalBytes : -1L
		);

		for (int i = 0; i < rules.Length; i++) {
			CompiledRuleEntry rule = rules[i];
			if (!rule.Expression.IsMatch(in entry, in evalContext)) {
				continue;
			}

			SolidColorBrush? fgBrush = null;
			if (rule.HasTextColor) {
				// 无自带背景胶囊时，自动保护深浅色主题底板下的文本对比度，防止文字隐身
				Color effectiveFg = !rule.HasBackColor
					? ColorHexHelper.EnsureReadableOnThemeSurface(rule.RawTextColor, isDarkSurface)
					: rule.RawTextColor;
				fgBrush = GetFrozenBrush(effectiveFg);
			}

			SolidColorBrush? bgBrush = rule.HasBackColor
				? GetFrozenBrush(rule.RawBackColor)
				: null;

			return new ResolvedColorFilterStyle(
				IsMatched: true,
				ForegroundBrush: fgBrush,
				BackgroundBrush: bgBrush,
				IsBold: rule.IsBold
			);
		}

		return ResolvedColorFilterStyle.None;
	}

	public SolidColorBrush GetFrozenBrush(Color color) {
		uint key = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
		return frozenBrushPool.GetOrAdd(key, static packed => {
			byte a = (byte)((packed >> 24) & 0xFF);
			byte r = (byte)((packed >> 16) & 0xFF);
			byte g = (byte)((packed >> 8) & 0xFF);
			byte b = (byte)(packed & 0xFF);
			SolidColorBrush brush = new(Color.FromArgb(a, r, g, b));
			brush.Freeze();
			return brush;
		});
	}

	private CompiledRuleSetSnapshot GetOrCompileSnapshot(AppSettingsModel settings) {
		CompiledRuleSetSnapshot? existing = cachedSnapshot;
		if (existing is not null && ReferenceEquals(existing.SourceSettings, settings)) {
			return existing;
		}

		List<ColorFilterRuleModel> rawList = settings.ColorFilterRules;
		if (rawList is null || rawList.Count == 0) {
			CompiledRuleSetSnapshot emptySnap = new(settings, [], AnyNeedsFolderProbe: false);
			cachedSnapshot = emptySnap;
			return emptySnap;
		}

		List<CompiledRuleEntry> compiledList = new(rawList.Count);
		bool anyFolderProbe = false;

		for (int i = 0; i < rawList.Count; i++) {
			ColorFilterRuleModel item = rawList[i];
			if (item is null || !item.IsEnabled || string.IsNullOrWhiteSpace(item.Expression)) {
				continue;
			}

			CompiledColorFilterExpression expr = ColorFilterExpressionCompiler.Compile(item.Expression);
			if (!expr.IsValid) {
				continue;
			}

			bool hasFg = ColorHexHelper.TryParseHexColor(item.TextColorHex, out Color fg);
			bool hasBg = ColorHexHelper.TryParseHexColor(item.BackColorHex, out Color bg);
			if (!hasFg && !hasBg && !item.IsBold) {
				continue;
			}

			if (expr.NeedsFolderStructureProbe) {
				anyFolderProbe = true;
			}

			compiledList.Add(new CompiledRuleEntry(
				Expression: expr,
				HasTextColor: hasFg,
				RawTextColor: fg,
				HasBackColor: hasBg,
				RawBackColor: bg,
				IsBold: item.IsBold
			));
		}

		CompiledRuleSetSnapshot built = new(settings, compiledList.ToArray(), anyFolderProbe);
		cachedSnapshot = built;
		return built;
	}

	public bool TryGetCachedFolderState(string folderPath, out FolderStructureState state) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			state = FolderStructureState.Unknown;
			return false;
		}
		if (folderStateCache.TryGetValue(folderPath, out state)) {
			return true;
		}
		string normalized = ExplorerLocation.NormalizeLocalPath(folderPath);
		return folderStateCache.TryGetValue(normalized, out state);
	}

	private FolderStructureState ResolveKnownFolderState(string folderPath) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			return FolderStructureState.Unknown;
		}

		if (FolderSizeService.Instance.TryGetCachedMetrics(folderPath, out FolderSizeMetrics metrics)
			&& !metrics.IsPartialInProgress) {
			if (metrics.SubdirectoryCount > 0) {
				return FolderStructureState.HasSubfolders;
			}
			return metrics.FileCount > 0 ? FolderStructureState.LeafWithFiles : FolderStructureState.Empty;
		}

		if (folderStateCache.TryGetValue(folderPath, out FolderStructureState cached)) {
			return cached;
		}

		string normalized = ExplorerLocation.NormalizeLocalPath(folderPath);
		return folderStateCache.TryGetValue(normalized, out cached) ? cached : FolderStructureState.Unknown;
	}

	public async Task ProbeDirectoryChildFoldersAsync(
		IReadOnlyList<FileEntry> entries,
		CancellationToken cancellationToken = default
	) {
		if (entries is null || entries.Count == 0) {
			return;
		}

		List<string> pendingFolders = [];
		for (int i = 0; i < entries.Count; i++) {
			FileEntry entry = entries[i];
			if (entry.Kind != FileEntryKind.Directory || string.IsNullOrWhiteSpace(entry.FullPath)) {
				continue;
			}
			if (entry.FullPath.StartsWith(@"\\", StringComparison.Ordinal)) {
				continue;
			}
			if (folderStateCache.ContainsKey(entry.FullPath)) {
				continue;
			}
			if (FolderSizeService.Instance.TryGetCachedMetrics(entry.FullPath, out FolderSizeMetrics m) && !m.IsPartialInProgress) {
				continue;
			}
			pendingFolders.Add(entry.FullPath);
			if (pendingFolders.Count >= MaxAutoProbeFoldersPerDirectory) {
				break;
			}
		}

		if (pendingFolders.Count == 0) {
			return;
		}

		if (folderStateCache.Count > MaxCachedFolderEntries) {
			folderStateCache.Clear();
		}

		int updatedCount = 0;
		long lastNotifyTick = Environment.TickCount64;

		if (cancellationToken.IsCancellationRequested) {
			return;
		}

		using CancellationTokenSource quiesceCts = new();
		CancellationTokenSource? linkedCts = null;
		try {
			linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quiesceCts.Token);
		} catch (ObjectDisposedException) {
			return;
		}
		using CancellationTokenSource ownedLinkedCts = linkedCts;
		ActiveProbeScope probeScope = new() {
			QuiesceCts = quiesceCts,
			PendingFolders = pendingFolders,
		};
		_ = activeProbeScopes.TryAdd(probeScope, 0);

		ParallelOptions parallelOptions = new() {
			MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
			CancellationToken = ownedLinkedCts.Token,
		};

		try {
			await Parallel.ForEachAsync(pendingFolders, parallelOptions, (folderPath, token) => {
				if (token.IsCancellationRequested || ExplorerSelfHandleCoordinator.IsPathBlocked(folderPath)) {
					return ValueTask.CompletedTask;
				}
				FolderStructureState probed = ProbeSingleFolderStructure(folderPath);
				if (probed != FolderStructureState.Unknown && !token.IsCancellationRequested) {
					folderStateCache[ExplorerLocation.NormalizeLocalPath(folderPath)] = probed;
					int cur = Interlocked.Increment(ref updatedCount);
					if ((cur & 31) == 0) {
						long now = Environment.TickCount64;
						long prev = Interlocked.Read(ref lastNotifyTick);
						if (now - prev >= 120 && Interlocked.CompareExchange(ref lastNotifyTick, now, prev) == prev) {
							StructureCacheUpdated?.Invoke();
						}
					}
				}
				return ValueTask.CompletedTask;
			}).ConfigureAwait(false);
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			_ = activeProbeScopes.TryRemove(probeScope, out _);
			_ = probeScope.Completion.TrySetResult();
		}

		if (updatedCount > 0) {
			StructureCacheUpdated?.Invoke();
		}
	}

	internal static unsafe FolderStructureState ProbeSingleFolderStructure(string folderPath) {
		if (string.IsNullOrWhiteSpace(folderPath)) {
			return FolderStructureState.Unknown;
		}

		string searchPattern = Win32FileSystemNative.ToExtendedSearchPattern(folderPath);
		nint handle = Win32FileSystemNative.FindFirstFileExW(
			searchPattern,
			Win32FileSystemNative.FindexInfoLevels.FindExInfoBasic,
			out Win32FileSystemNative.Win32FindDataW findData,
			Win32FileSystemNative.FindexSearchOps.FindExSearchNameMatch,
			0,
			Win32FileSystemNative.FindFirstExLargeFetch
		);

		if (handle == Win32FileSystemNative.InvalidHandleValue) {
			return FolderStructureState.Unknown;
		}

		bool sawAnyFile = false;
		int inspectedFiles = 0;

		try {
			do {
				char c0 = findData.FileName[0];
				if (c0 == '.') {
					char c1 = findData.FileName[1];
					if (c1 == '\0' || (c1 == '.' && findData.FileName[2] == '\0')) {
						continue;
					}
				}

				FileAttributes attrs = (FileAttributes)findData.FileAttributes;
				if ((attrs & FileAttributes.Directory) != 0) {
					return FolderStructureState.HasSubfolders;
				}

				sawAnyFile = true;
				if (++inspectedFiles >= MaxFileScanBeforeLeafConfirm) {
					return FolderStructureState.LeafWithFiles;
				}
			} while (Win32FileSystemNative.FindNextFileW(handle, out findData));
		} finally {
			_ = Win32FileSystemNative.FindClose(handle);
		}

		return sawAnyFile ? FolderStructureState.LeafWithFiles : FolderStructureState.Empty;
	}

	public void InvalidateAffectedPathsAndAncestors(IEnumerable<string> modifiedPaths) {
		if (modifiedPaths is null || folderStateCache.IsEmpty) {
			return;
		}

		bool removedAny = false;
		foreach (string raw in modifiedPaths) {
			if (string.IsNullOrWhiteSpace(raw)) {
				continue;
			}
			string? walk = ExplorerLocation.NormalizeLocalPath(raw);
			while (!string.IsNullOrEmpty(walk)) {
				if (folderStateCache.TryRemove(walk, out _)) {
					removedAny = true;
				}
				string? nextParent = Path.GetDirectoryName(walk);
				if (string.IsNullOrEmpty(nextParent) || string.Equals(nextParent, walk, StringComparison.OrdinalIgnoreCase)) {
					break;
				}
				walk = nextParent;
			}
		}

		if (removedAny) {
			StructureCacheUpdated?.Invoke();
		}
	}

	public async Task QuiescePathsAsync(IReadOnlyList<string> normalizedTargets, int timeoutMilliseconds = 600) {
		if (normalizedTargets is null || normalizedTargets.Count == 0 || activeProbeScopes.IsEmpty) {
			return;
		}

		List<Task> waitTasks = [];
		foreach (ActiveProbeScope scope in activeProbeScopes.Keys) {
			bool overlaps = false;
			for (int i = 0; i < scope.PendingFolders.Count; i++) {
				if (ExplorerSelfHandleCoordinator.PathsOverlapHierarchy(scope.PendingFolders[i], normalizedTargets)) {
					overlaps = true;
					break;
				}
			}
			if (overlaps) {
				try {
					scope.QuiesceCts.Cancel();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
				}
				waitTasks.Add(scope.Completion.Task);
			}
		}

		if (waitTasks.Count > 0) {
			_ = await Task.WhenAny(Task.WhenAll(waitTasks), Task.Delay(Math.Max(50, timeoutMilliseconds))).ConfigureAwait(false);
		}
	}

	public void ClearCache() {
		folderStateCache.Clear();
		StructureCacheUpdated?.Invoke();
	}
}
