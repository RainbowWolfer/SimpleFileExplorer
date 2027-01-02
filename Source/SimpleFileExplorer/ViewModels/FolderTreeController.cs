using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SimpleFileExplorer.ViewModels;

public enum FolderTreeNodeKind : byte {
	QuickAccessRoot = 0,
	QuickAccessPin = 1,
	ThisPcRoot = 2,
	Drive = 3,
	Directory = 4,
	SystemSpecialFolder = 5,
	RecycleBinRoot = 6,
}

public sealed record FolderTreeStateSnapshot(
	bool IsQuickAccessExpanded,
	bool IsThisPcExpanded,
	IReadOnlyList<string> ExpandedLocalPaths,
	ExplorerLocation? SelectedLocation,
	FolderTreeNodeKind? SelectedKind,
	double VerticalScrollOffset,
	IReadOnlyList<string>? ExpandedQuickAccessPaths = null,
	bool IsSelectedInQuickAccess = false
);

public sealed class FolderTreeNode {
	public required FolderTreeNodeKind Kind { get; init; }

	public required string Title { get; set; }

	public required ExplorerLocation Location { get; init; }

	public required IconNameEnum Icon { get; set; }

	public required FileIconTintKind TintKind { get; set; }

	public FolderTreeNode? Parent { get; init; }

	public int Depth { get; init; }

	public SystemTreeFolderKind? SpecialFolderKind { get; init; }

	public FileAttributes Attributes { get; set; } = FileAttributes.Directory;

	public DateTime ModifiedTime { get; set; }

	public DateTime CreatedTime { get; set; }

	public bool CanExpand { get; set; }

	public bool IsExpanded { get; set; }

	public bool IsLoading { get; set; }

	public bool ChildrenLoaded { get; set; }

	public List<FolderTreeNode> Children { get; } = [];
}

/// <summary>
/// 扁平虚拟化目录树状态与异步懒加载控制器：
/// 1. 维护“快速访问（可选显隐）”“此电脑（可配置系统目录 + 驱动器 -> 多级子目录）”“回收站（可选显隐）”三棵顶层节点；
/// 2. 将当前展开分支实时拍平为连续列表 <see cref="VisibleNodes"/>，供自绘视口 O(1) 索引渲染；
/// 3. 支持跟随主列表目标路径自动按需逐级加载并定位高亮节点。
/// </summary>
public sealed class FolderTreeController : IDisposable {
	private const int MaxExportedExpandedPaths = 48;
	private static volatile int cachedRecycleBinIconState;

	private readonly object treeGate = new();
	private readonly List<FolderTreeNode> rootNodes = [];
	private volatile FolderTreeNode[] visibleNodesSnapshot = [];
	private CancellationTokenSource? syncCts;

	private bool lastShowQuickAccess;
	private bool lastShowRecycleBin;
	private string lastSystemFoldersSignature = string.Empty;

	public FolderTreeNode QuickAccessRoot { get; }

	public FolderTreeNode ThisPcRoot { get; }

	public FolderTreeNode RecycleBinRoot { get; }

	public IReadOnlyList<FolderTreeNode> VisibleNodes => visibleNodesSnapshot;

	public FolderTreeNode? SelectedNode { get; private set; }

	public double VerticalScrollOffset { get; set; }

	public double HorizontalScrollOffset { get; set; }

	public FolderTreeNode? PendingScrollIntoViewNode { get; set; }

	public event Action? TreeInvalidated;

	public event Action<FolderTreeNode>? ScrollNodeIntoViewRequested;

	public FolderTreeController() {
		QuickAccessRoot = new FolderTreeNode {
			Kind = FolderTreeNodeKind.QuickAccessRoot,
			Title = AppStrings.Location_QuickAccess,
			Location = ExplorerLocation.QuickAccess,
			Icon = IconNameEnum.StarEmphasis_Regular,
			TintKind = FileIconTintKind.Drive,
			Depth = 0,
			CanExpand = true,
			IsExpanded = true,
			ChildrenLoaded = true,
		};

		ThisPcRoot = new FolderTreeNode {
			Kind = FolderTreeNodeKind.ThisPcRoot,
			Title = AppStrings.Location_ThisPc,
			Location = ExplorerLocation.ThisPc,
			Icon = IconNameEnum.Desktop_Regular,
			TintKind = FileIconTintKind.Drive,
			Depth = 0,
			CanExpand = true,
			IsExpanded = true,
			ChildrenLoaded = false,
		};

		RecycleBinRoot = new FolderTreeNode {
			Kind = FolderTreeNodeKind.RecycleBinRoot,
			Title = AppStrings.Location_RecycleBin,
			Location = ExplorerLocation.RecycleBin,
			Icon = IconNameEnum.BinRecycle_Regular,
			TintKind = FileIconTintKind.Drive,
			Depth = 0,
			CanExpand = false,
			IsExpanded = false,
			ChildrenLoaded = true,
		};

		AppSettingsModel settings = AppSettingsService.Instance.Model;
		lastShowQuickAccess = settings.ShowQuickAccessInTree;
		lastShowRecycleBin = settings.ShowRecycleBinInTree;
		lastSystemFoldersSignature = BuildSystemFoldersSignature(settings.ThisPcSystemFolders);

		int knownBinState = cachedRecycleBinIconState;
		if (knownBinState != 0) {
			RecycleBinRoot.Icon = knownBinState == 2 ? IconNameEnum.BinRecycleFull_Regular : IconNameEnum.BinRecycle_Regular;
		}

		RebuildRootListLocked(settings);
		RebuildQuickAccessPinsCore();
		RebuildVisibleNodes();

		if (knownBinState == 0) {
			_ = RefreshRecycleBinBadgeAsync();
		}

		QuickAccessService.Instance.Changed += OnQuickAccessChanged;
		AppSettingsService.Instance.SettingsChanged += OnAppSettingsChanged;
		RecycleBinService.Instance.Changed += OnRecycleBinChanged;
	}

	private void OnQuickAccessChanged() {
		System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			_ = uiDispatcher.BeginInvoke(RebuildQuickAccessPins);
			return;
		}
		RebuildQuickAccessPins();
	}

	private void OnAppSettingsChanged() {
		System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			_ = uiDispatcher.BeginInvoke(ApplyTreeStructureSettingsIfChanged);
			return;
		}
		ApplyTreeStructureSettingsIfChanged();
	}

	private void OnRecycleBinChanged() => _ = RefreshRecycleBinBadgeAsync();

	public async Task RefreshRecycleBinBadgeAsync() {
		RecycleBinSummary summary = await Task.Run(RecycleBinService.Instance.QuerySummary).ConfigureAwait(false);
		cachedRecycleBinIconState = summary.HasItems ? 2 : 1;
		IconNameEnum targetIcon = summary.HasItems ? IconNameEnum.BinRecycleFull_Regular : IconNameEnum.BinRecycle_Regular;

		System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			_ = uiDispatcher.BeginInvoke(() => {
				if (RecycleBinRoot.Icon != targetIcon) {
					RecycleBinRoot.Icon = targetIcon;
					TreeInvalidated?.Invoke();
				}
			});
			return;
		}

		if (RecycleBinRoot.Icon != targetIcon) {
			RecycleBinRoot.Icon = targetIcon;
			TreeInvalidated?.Invoke();
		}
	}

	private void ApplyTreeStructureSettingsIfChanged() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		string nextSig = BuildSystemFoldersSignature(settings.ThisPcSystemFolders);
		bool rootsChanged = settings.ShowQuickAccessInTree != lastShowQuickAccess
			|| settings.ShowRecycleBinInTree != lastShowRecycleBin;
		bool sysFoldersChanged = !string.Equals(nextSig, lastSystemFoldersSignature, StringComparison.Ordinal);

		if (!rootsChanged && !sysFoldersChanged) {
			return;
		}

		lastShowQuickAccess = settings.ShowQuickAccessInTree;
		lastShowRecycleBin = settings.ShowRecycleBinInTree;
		lastSystemFoldersSignature = nextSig;

		lock (treeGate) {
			RebuildRootListLocked(settings);
			if (sysFoldersChanged && ThisPcRoot.ChildrenLoaded) {
				RefreshThisPcSystemFolderPrefixLocked(settings);
			}
		}

		RebuildVisibleNodes();
	}

	private void RebuildRootListLocked(AppSettingsModel settings) {
		rootNodes.Clear();
		if (settings.ShowQuickAccessInTree) {
			rootNodes.Add(QuickAccessRoot);
		}
		rootNodes.Add(ThisPcRoot);
		if (settings.ShowRecycleBinInTree) {
			rootNodes.Add(RecycleBinRoot);
		}
	}

	private static string BuildSystemFoldersSignature(IReadOnlyList<SystemTreeEntryConfigModel>? items) {
		if (items is null || items.Count == 0) {
			return string.Empty;
		}
		Span<char> buf = stackalloc char[items.Count * 3];
		int pos = 0;
		for (int i = 0; i < items.Count; i++) {
			SystemTreeEntryConfigModel item = items[i];
			buf[pos++] = (char)('A' + (int)item.Kind);
			buf[pos++] = item.IsEnabled ? '1' : '0';
			buf[pos++] = ';';
		}
		return new string(buf[..pos]);
	}

	public void Dispose() {
		QuickAccessService.Instance.Changed -= OnQuickAccessChanged;
		AppSettingsService.Instance.SettingsChanged -= OnAppSettingsChanged;
		RecycleBinService.Instance.Changed -= OnRecycleBinChanged;
		CancellationTokenSource? prev = Interlocked.Exchange(ref syncCts, null);
		if (prev is not null) {
			try {
				prev.Cancel();
			} catch {
			}
		}
	}

	public static bool IsInQuickAccessSubtree(FolderTreeNode? node) {
		FolderTreeNode? walk = node;
		while (walk is not null) {
			if (walk.Kind == FolderTreeNodeKind.QuickAccessRoot) {
				return true;
			}
			walk = walk.Parent;
		}
		return false;
	}

	public static FolderTreeNode? GetQuickAccessPinAncestor(FolderTreeNode? node) {
		FolderTreeNode? walk = node;
		while (walk is not null) {
			if (walk.Kind == FolderTreeNodeKind.QuickAccessPin) {
				return walk;
			}
			walk = walk.Parent;
		}
		return null;
	}

	private static bool IsNodeDescendantOfOrSelf(FolderTreeNode? node, FolderTreeNode ancestor) {
		FolderTreeNode? walk = node;
		while (walk is not null) {
			if (ReferenceEquals(walk, ancestor)) {
				return true;
			}
			walk = walk.Parent;
		}
		return false;
	}

	public void RebuildQuickAccessPins() {
		RebuildQuickAccessPinsCore();
		RebuildVisibleNodes();
	}

	private void RebuildQuickAccessPinsCore() {
		IReadOnlyList<QuickAccessItemModel> pins = QuickAccessService.Instance.GetItems();
		AppSettingsModel settings = AppSettingsService.Instance.Model;

		lock (treeGate) {
			Dictionary<string, FolderTreeNode> existingByPath = new(QuickAccessRoot.Children.Count, StringComparer.OrdinalIgnoreCase);
			foreach (FolderTreeNode oldPin in QuickAccessRoot.Children) {
				if (oldPin.Kind == FolderTreeNodeKind.QuickAccessPin
					&& oldPin.Location.Kind == LocationKind.LocalPath
					&& !string.IsNullOrEmpty(oldPin.Location.Path)) {
					existingByPath[oldPin.Location.Path] = oldPin;
				}
			}

			List<FolderTreeNode> nextPins = new(pins.Count);
			bool selectedStillAttached = !IsInQuickAccessSubtree(SelectedNode) || ReferenceEquals(SelectedNode, QuickAccessRoot);

			foreach (QuickAccessItemModel pin in pins) {
				string normalizedPath = ExplorerLocation.NormalizeLocalPath(pin.Path);
				IconNameEnum effectiveIcon = pin.Icon == IconNameEnum.Folder_Regular
					? QuickAccessService.ResolveSemanticPinIcon(normalizedPath)
					: pin.Icon;
				FileIconTintKind effectiveTint = QuickAccessService.ResolvePinTintKind(effectiveIcon);

				if (normalizedPath.Length > 0 && existingByPath.TryGetValue(normalizedPath, out FolderTreeNode? reusedPin)) {
					reusedPin.Title = pin.Title;
					reusedPin.Icon = effectiveIcon;
					reusedPin.TintKind = effectiveTint;
					nextPins.Add(reusedPin);
					if (!selectedStillAttached && IsNodeDescendantOfOrSelf(SelectedNode, reusedPin)) {
						selectedStillAttached = true;
					}
					continue;
				}

				bool hasSubDirs = normalizedPath.Length > 0
					&& Directory.Exists(normalizedPath)
					&& ProbeHasSubdirectoriesFast(normalizedPath, settings.ShowHiddenItems, settings.ShowProtectedSystemFiles);

				nextPins.Add(new FolderTreeNode {
					Kind = FolderTreeNodeKind.QuickAccessPin,
					Title = pin.Title,
					Location = ExplorerLocation.FromLocalPath(normalizedPath.Length > 0 ? normalizedPath : pin.Path),
					Icon = effectiveIcon,
					TintKind = effectiveTint,
					Parent = QuickAccessRoot,
					Depth = 1,
					CanExpand = hasSubDirs,
					IsExpanded = false,
					ChildrenLoaded = !hasSubDirs,
				});
			}

			QuickAccessRoot.Children.Clear();
			QuickAccessRoot.Children.AddRange(nextPins);
			QuickAccessRoot.CanExpand = QuickAccessRoot.Children.Count > 0;

			if (!selectedStillAttached) {
				SelectedNode = null;
			}
		}
	}

	public async Task InitializeDrivesAsync(CancellationToken cancellationToken = default) => await LoadNodeChildrenAsync(ThisPcRoot, forceReload: true, cancellationToken);

	public void SelectNode(FolderTreeNode? node, bool scrollIntoView = false) {
		bool selectionChanged = !ReferenceEquals(SelectedNode, node);
		if (selectionChanged) {
			SelectedNode = node;
			TreeInvalidated?.Invoke();
		}
		if (scrollIntoView && node is not null) {
			Action<FolderTreeNode>? scrollHandler = ScrollNodeIntoViewRequested;
			if (scrollHandler is not null) {
				scrollHandler.Invoke(node);
			} else {
				PendingScrollIntoViewNode = node;
			}
		}
	}

	/// <summary>
	/// 从已加载驱动器的目录树零磁盘 IO 复制顶层“此电脑”节点（所有子级保持折叠未展开），供新开标签页秒级就绪。
	/// </summary>
	public void SeedTopLevelFrom(FolderTreeController? donor) {
		if (donor is null || ReferenceEquals(this, donor) || ThisPcRoot.ChildrenLoaded || !donor.ThisPcRoot.ChildrenLoaded) {
			return;
		}

		List<FolderTreeNode> clonedTop = new(donor.ThisPcRoot.Children.Count);
		lock (donor.treeGate) {
			foreach (FolderTreeNode src in donor.ThisPcRoot.Children) {
				clonedTop.Add(new FolderTreeNode {
					Kind = src.Kind,
					SpecialFolderKind = src.SpecialFolderKind,
					Title = src.Title,
					Location = src.Location,
					Icon = src.Icon,
					TintKind = src.TintKind,
					Parent = ThisPcRoot,
					Depth = 1,
					Attributes = src.Attributes,
					ModifiedTime = src.ModifiedTime,
					CreatedTime = src.CreatedTime,
					CanExpand = src.CanExpand,
					IsExpanded = false,
					ChildrenLoaded = src.ChildrenLoaded && !src.CanExpand,
				});
			}
		}

		lock (treeGate) {
			ThisPcRoot.Children.Clear();
			ThisPcRoot.Children.AddRange(clonedTop);
			ThisPcRoot.ChildrenLoaded = true;
			ThisPcRoot.CanExpand = ThisPcRoot.Children.Count > 0;
			ThisPcRoot.IsExpanded = true;
		}

		RecycleBinRoot.Icon = donor.RecycleBinRoot.Icon;
		RebuildVisibleNodes();
	}

	/// <summary>
	/// 完整深拷贝另一标签页的已加载目录树展开分支、当前选中项与纵向滚动像素偏移（零磁盘 IO，专供“复制标签页”与模式切换）。
	/// </summary>
	public void CloneFullStateFrom(FolderTreeController? donor) {
		if (donor is null || ReferenceEquals(this, donor)) {
			return;
		}

		syncCts?.Cancel();
		syncCts?.Dispose();
		syncCts = null;

		FolderTreeNode? mappedSelected = null;

		QuickAccessRoot.IsExpanded = donor.QuickAccessRoot.IsExpanded;
		ThisPcRoot.IsExpanded = donor.ThisPcRoot.IsExpanded;
		RecycleBinRoot.Icon = donor.RecycleBinRoot.Icon;

		if (ReferenceEquals(donor.SelectedNode, donor.QuickAccessRoot)) {
			mappedSelected = QuickAccessRoot;
		} else if (ReferenceEquals(donor.SelectedNode, donor.ThisPcRoot)) {
			mappedSelected = ThisPcRoot;
		} else if (ReferenceEquals(donor.SelectedNode, donor.RecycleBinRoot)) {
			mappedSelected = RecycleBinRoot;
		}

		List<FolderTreeNode> clonedQuickAccessPins = [];
		List<FolderTreeNode> clonedThisPcChildren = [];
		bool donorLoaded;
		lock (donor.treeGate) {
			foreach (FolderTreeNode srcPin in donor.QuickAccessRoot.Children) {
				clonedQuickAccessPins.Add(CloneSubtreeRecursive(srcPin, QuickAccessRoot, donor.SelectedNode, ref mappedSelected));
			}

			donorLoaded = donor.ThisPcRoot.ChildrenLoaded;
			if (donorLoaded) {
				foreach (FolderTreeNode srcChild in donor.ThisPcRoot.Children) {
					clonedThisPcChildren.Add(CloneSubtreeRecursive(srcChild, ThisPcRoot, donor.SelectedNode, ref mappedSelected));
				}
			}
		}

		lock (treeGate) {
			QuickAccessRoot.Children.Clear();
			QuickAccessRoot.Children.AddRange(clonedQuickAccessPins);
			QuickAccessRoot.CanExpand = QuickAccessRoot.Children.Count > 0;

			ThisPcRoot.Children.Clear();
			ThisPcRoot.Children.AddRange(clonedThisPcChildren);
			ThisPcRoot.ChildrenLoaded = donorLoaded;
			ThisPcRoot.CanExpand = !donorLoaded || ThisPcRoot.Children.Count > 0;
		}

		SelectedNode = mappedSelected;
		VerticalScrollOffset = donor.VerticalScrollOffset;
		HorizontalScrollOffset = donor.HorizontalScrollOffset;
		PendingScrollIntoViewNode = null;
		RebuildVisibleNodes();
	}

	private static FolderTreeNode CloneSubtreeRecursive(
		FolderTreeNode src,
		FolderTreeNode clonedParent,
		FolderTreeNode? donorSelected,
		ref FolderTreeNode? mappedSelected
	) {
		FolderTreeNode copy = new() {
			Kind = src.Kind,
			SpecialFolderKind = src.SpecialFolderKind,
			Title = src.Title,
			Location = src.Location,
			Icon = src.Icon,
			TintKind = src.TintKind,
			Parent = clonedParent,
			Depth = clonedParent.Depth + 1,
			Attributes = src.Attributes,
			ModifiedTime = src.ModifiedTime,
			CreatedTime = src.CreatedTime,
			CanExpand = src.CanExpand,
			IsExpanded = src.IsExpanded && !src.IsLoading,
			ChildrenLoaded = src.ChildrenLoaded && !src.IsLoading,
		};

		if (ReferenceEquals(src, donorSelected)) {
			mappedSelected = copy;
		}

		if (copy.ChildrenLoaded && src.Children.Count > 0) {
			foreach (FolderTreeNode child in src.Children) {
				copy.Children.Add(CloneSubtreeRecursive(child, copy, donorSelected, ref mappedSelected));
			}
		}

		return copy;
	}

	public void ResetToThisPcClean(FolderTreeController? driveDonor = null) {
		syncCts?.Cancel();
		syncCts?.Dispose();
		syncCts = null;

		if (!ThisPcRoot.ChildrenLoaded && driveDonor is not null) {
			SeedTopLevelFrom(driveDonor);
		}

		lock (treeGate) {
			QuickAccessRoot.IsExpanded = true;
			ThisPcRoot.IsExpanded = true;
			foreach (FolderTreeNode qaChild in QuickAccessRoot.Children) {
				CollapseSubtreeRecursive(qaChild);
			}
			foreach (FolderTreeNode child in ThisPcRoot.Children) {
				CollapseSubtreeRecursive(child);
			}
		}

		SelectedNode = ThisPcRoot;
		VerticalScrollOffset = 0.0;
		HorizontalScrollOffset = 0.0;
		PendingScrollIntoViewNode = null;
		RebuildVisibleNodes();
	}

	private static void CollapseSubtreeRecursive(FolderTreeNode node) {
		node.IsExpanded = false;
		foreach (FolderTreeNode child in node.Children) {
			CollapseSubtreeRecursive(child);
		}
	}

	public FolderTreeStateSnapshot ExportStateSnapshot() {
		List<string> expandedPaths = [];
		List<string> expandedQaPaths = [];
		lock (treeGate) {
			foreach (FolderTreeNode qaPin in QuickAccessRoot.Children) {
				CollectExpandedPathsPreOrder(qaPin, expandedQaPaths);
				if (expandedQaPaths.Count >= MaxExportedExpandedPaths) {
					break;
				}
			}
			if (ThisPcRoot.ChildrenLoaded) {
				foreach (FolderTreeNode top in ThisPcRoot.Children) {
					CollectExpandedPathsPreOrder(top, expandedPaths);
					if (expandedPaths.Count >= MaxExportedExpandedPaths) {
						break;
					}
				}
			}
		}

		return new FolderTreeStateSnapshot(
			IsQuickAccessExpanded: QuickAccessRoot.IsExpanded,
			IsThisPcExpanded: ThisPcRoot.IsExpanded,
			ExpandedLocalPaths: expandedPaths,
			SelectedLocation: SelectedNode?.Location,
			SelectedKind: SelectedNode?.Kind,
			VerticalScrollOffset: VerticalScrollOffset,
			ExpandedQuickAccessPaths: expandedQaPaths,
			IsSelectedInQuickAccess: IsInQuickAccessSubtree(SelectedNode)
		);
	}

	private static void CollectExpandedPathsPreOrder(FolderTreeNode node, List<string> target) {
		if (!node.IsExpanded || target.Count >= MaxExportedExpandedPaths) {
			return;
		}
		if (node.Location.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(node.Location.Path)) {
			target.Add(node.Location.Path);
		}
		foreach (FolderTreeNode child in node.Children) {
			CollectExpandedPathsPreOrder(child, target);
			if (target.Count >= MaxExportedExpandedPaths) {
				break;
			}
		}
	}

	public async Task RestoreStateSnapshotAsync(FolderTreeStateSnapshot snapshot, FolderTreeController? driveDonor = null) {
		if (snapshot is null) {
			return;
		}

		CancellationTokenSource nextCts = new();
		CancellationToken token = nextCts.Token;
		CancellationTokenSource? prev = Interlocked.Exchange(ref syncCts, nextCts);
		if (prev is not null) {
			try {
				await prev.CancelAsync();
			} catch {
			}
		}

		try {
			QuickAccessRoot.IsExpanded = snapshot.IsQuickAccessExpanded;
			ThisPcRoot.IsExpanded = snapshot.IsThisPcExpanded;

			if (!ThisPcRoot.ChildrenLoaded && driveDonor is not null && driveDonor.ThisPcRoot.ChildrenLoaded) {
				SeedTopLevelFrom(driveDonor);
			}
			if (!ThisPcRoot.ChildrenLoaded) {
				await LoadNodeChildrenAsync(ThisPcRoot, forceReload: false, token);
			}
			if (token.IsCancellationRequested) {
				return;
			}

			ThisPcRoot.IsExpanded = snapshot.IsThisPcExpanded;

			if (snapshot.ExpandedQuickAccessPaths is { Count: > 0 }) {
				foreach (string qaExpPath in snapshot.ExpandedQuickAccessPaths) {
					if (token.IsCancellationRequested) {
						return;
					}
					if (string.IsNullOrWhiteSpace(qaExpPath)) {
						continue;
					}
					string normalizedQa = ExplorerLocation.NormalizeLocalPath(qaExpPath);
					FolderTreeNode? qaPinRoot = ResolvePreferredQuickAccessPinRoot(normalizedQa);
					if (qaPinRoot is null) {
						continue;
					}
					FolderTreeNode qaTarget = await ExpandAlongPathFromBranchAsync(qaPinRoot, normalizedQa, token);
					if (qaTarget.CanExpand) {
						qaTarget.IsExpanded = true;
						if (!qaTarget.ChildrenLoaded) {
							await LoadNodeChildrenAsync(qaTarget, forceReload: false, token);
						}
					}
				}
			}

			if (snapshot.ExpandedLocalPaths is { Count: > 0 }) {
				foreach (string expPath in snapshot.ExpandedLocalPaths) {
					if (token.IsCancellationRequested) {
						return;
					}
					if (string.IsNullOrWhiteSpace(expPath)) {
						continue;
					}
					string normalizedExp = ExplorerLocation.NormalizeLocalPath(expPath);
					FolderTreeNode? branchRoot = ResolvePreferredThisPcBranchRoot(normalizedExp);
					if (branchRoot is null) {
						continue;
					}
					FolderTreeNode targetNode = await ExpandAlongPathFromBranchAsync(branchRoot, normalizedExp, token);
					if (targetNode.CanExpand) {
						targetNode.IsExpanded = true;
						if (!targetNode.ChildrenLoaded) {
							await LoadNodeChildrenAsync(targetNode, forceReload: false, token);
						}
					}
				}
			}

			FolderTreeNode? restoredSelection = null;
			if (snapshot.IsSelectedInQuickAccess && snapshot.SelectedLocation is ExplorerLocation qaSelLoc) {
				if (qaSelLoc.Kind == LocationKind.QuickAccess) {
					restoredSelection = QuickAccessRoot;
				} else if (qaSelLoc.Kind == LocationKind.LocalPath && !string.IsNullOrWhiteSpace(qaSelLoc.Path)) {
					List<FolderTreeNode> qaLoadedMatches = FindAllLoadedMatchingNodes(QuickAccessRoot, qaSelLoc);
					if (qaLoadedMatches.Count > 0) {
						restoredSelection = qaLoadedMatches[0];
					} else {
						restoredSelection = ResolveBestVisibleQuickAccessNode(qaSelLoc, preferredPin: null);
					}
				}
			}

			if (restoredSelection is null && !snapshot.IsSelectedInQuickAccess) {
				restoredSelection = ResolveNodeForSnapshotSelection(snapshot.SelectedLocation, snapshot.SelectedKind);
				if (restoredSelection is null
					&& snapshot.SelectedLocation is { Kind: LocationKind.LocalPath } selLoc
					&& !string.IsNullOrWhiteSpace(selLoc.Path)) {
					FolderTreeNode? branchRoot = ResolvePreferredThisPcBranchRoot(selLoc.Path);
					if (branchRoot is not null) {
						restoredSelection = await ExpandAlongPathFromBranchAsync(branchRoot, selLoc.Path, token);
					}
				}
			}

			SelectedNode = restoredSelection;
			VerticalScrollOffset = Math.Max(0.0, snapshot.VerticalScrollOffset);
			PendingScrollIntoViewNode = null;
			RebuildVisibleNodes();
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private FolderTreeNode? ResolveNodeForSnapshotSelection(ExplorerLocation? location, FolderTreeNodeKind? kind) {
		if (location is null) {
			return null;
		}
		ExplorerLocation loc = location.Value;
		if (loc.Kind == LocationKind.ThisPc) {
			return ThisPcRoot;
		}
		if (loc.Kind == LocationKind.QuickAccess) {
			return QuickAccessRoot;
		}
		if (loc.Kind == LocationKind.RecycleBin) {
			return RecycleBinRoot;
		}
		if (kind == FolderTreeNodeKind.QuickAccessPin) {
			foreach (FolderTreeNode pin in QuickAccessRoot.Children) {
				if (pin.Location == loc) {
					return pin;
				}
			}
		}
		if (loc.Kind == LocationKind.LocalPath && !string.IsNullOrEmpty(loc.Path)) {
			List<FolderTreeNode> loadedMatches = FindAllLoadedMatchingNodes(ThisPcRoot, loc);
			if (loadedMatches.Count > 0) {
				if (kind is FolderTreeNodeKind preferredKind) {
					foreach (FolderTreeNode candidate in loadedMatches) {
						if (candidate.Kind == preferredKind) {
							return candidate;
						}
					}
				}
				return loadedMatches[0];
			}
		}
		return null;
	}

	public async Task ToggleExpandAsync(FolderTreeNode node, CancellationToken cancellationToken = default) {
		if (!node.CanExpand) {
			return;
		}

		if (node.IsExpanded) {
			node.IsExpanded = false;
			RebuildVisibleNodes();
			return;
		}

		node.IsExpanded = true;
		if (!node.ChildrenLoaded) {
			if (node.IsLoading) {
				RebuildVisibleNodes();
				return;
			}
			await LoadNodeChildrenAsync(node, forceReload: false, cancellationToken);
		} else {
			RebuildVisibleNodes();
		}
	}

	public async Task ExpandNodeAsync(FolderTreeNode node, CancellationToken cancellationToken = default) {
		if (!node.CanExpand) {
			return;
		}
		if (!node.IsExpanded || !node.ChildrenLoaded) {
			node.IsExpanded = true;
			if (!node.ChildrenLoaded) {
				await LoadNodeChildrenAsync(node, forceReload: false, cancellationToken);
			} else {
				RebuildVisibleNodes();
			}
		}
	}

	public void CollapseNode(FolderTreeNode node) {
		if (node.IsExpanded) {
			node.IsExpanded = false;
			RebuildVisibleNodes();
		}
	}

	/// <summary>
	/// 收起「快速访问」与「此电脑」下方所有不在 <paramref name="keepTarget"/> 祖先链上的已展开分支。
	/// 永不折叠「快速访问 / 此电脑」两个顶层根头；当 <paramref name="collapseTargetSelf"/> 为 false 时保留当前节点自身已展开态，仅收起更深子分支与旁支。
	/// </summary>
	public void CollapseUnrelatedBranches(FolderTreeNode? keepTarget, bool collapseTargetSelf = false) {
		HashSet<FolderTreeNode> protectedNodes = [];
		FolderTreeNode? walk = collapseTargetSelf ? keepTarget?.Parent : keepTarget;
		while (walk is not null) {
			_ = protectedNodes.Add(walk);
			walk = walk.Parent;
		}

		bool changed = false;
		lock (treeGate) {
			foreach (FolderTreeNode qaChild in QuickAccessRoot.Children) {
				CollapseNonProtectedSubtreeLocked(qaChild, protectedNodes, ref changed);
			}
			foreach (FolderTreeNode pcChild in ThisPcRoot.Children) {
				CollapseNonProtectedSubtreeLocked(pcChild, protectedNodes, ref changed);
			}
		}

		if (changed) {
			RebuildVisibleNodes();
		}
	}

	public void TryAutoCollapseAfterNavigation(FolderTreeNode? activeNode) {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		if (!settings.AutoSyncTreeOnNavigation || !settings.AutoCollapseUnrelatedTreeNodes) {
			return;
		}
		CollapseUnrelatedBranches(activeNode, collapseTargetSelf: settings.AutoCollapseCurrentTreeNodeChildren);
	}

	private static void CollapseNonProtectedSubtreeLocked(
		FolderTreeNode node,
		HashSet<FolderTreeNode> protectedNodes,
		ref bool changed
	) {
		if (!protectedNodes.Contains(node) && node.IsExpanded) {
			node.IsExpanded = false;
			changed = true;
		}
		for (int i = 0; i < node.Children.Count; i++) {
			CollapseNonProtectedSubtreeLocked(node.Children[i], protectedNodes, ref changed);
		}
	}

	public async Task RefreshDrivesAndExpandedAsync(CancellationToken cancellationToken = default) {
		ExplorerLocation? prevSelectedLoc = SelectedNode?.Location;
		bool wasInQuickAccess = IsInQuickAccessSubtree(SelectedNode);
		RebuildQuickAccessPinsCore();
		foreach (FolderTreeNode qaPin in QuickAccessRoot.Children.ToArray()) {
			if (qaPin.ChildrenLoaded && qaPin.IsExpanded) {
				await RefreshLoadedSubtreeRecursiveAsync(qaPin, cancellationToken);
			}
		}
		await LoadNodeChildrenAsync(ThisPcRoot, forceReload: true, cancellationToken);
		_ = RefreshRecycleBinBadgeAsync();
		if (prevSelectedLoc is not null) {
			if (wasInQuickAccess) {
				_ = TrySelectQuickAccessPinOrLoadedDescendant(prevSelectedLoc.Value);
			} else {
				await SyncToLocationAsync(prevSelectedLoc.Value, scrollIntoView: false);
			}
		}
	}

	private async Task RefreshLoadedSubtreeRecursiveAsync(FolderTreeNode loadedParent, CancellationToken cancellationToken) {
		if (cancellationToken.IsCancellationRequested || !loadedParent.ChildrenLoaded) {
			return;
		}
		await RefreshSingleLoadedDirectoryNodeAsync(loadedParent, cancellationToken);
		foreach (FolderTreeNode child in loadedParent.Children.ToArray()) {
			if (child.ChildrenLoaded && child.IsExpanded) {
				await RefreshLoadedSubtreeRecursiveAsync(child, cancellationToken);
			}
		}
	}

	/// <summary>
	/// 增量合并更新某个已加载目录节点的直接子目录（同时覆盖“快速访问”与“此电脑”已展开子树，专供 FileSystemWatcher 实时无感同步）。
	/// </summary>
	public async Task RefreshDirectoryNodeIfLoadedAsync(string localDirectoryPath, CancellationToken cancellationToken = default) {
		if (string.IsNullOrWhiteSpace(localDirectoryPath)) {
			return;
		}

		ExplorerLocation targetLoc = ExplorerLocation.FromLocalPath(localDirectoryPath);
		List<FolderTreeNode> matchedLoadedNodes = FindAllLoadedMatchingNodes(QuickAccessRoot, targetLoc);
		if (ThisPcRoot.ChildrenLoaded) {
			matchedLoadedNodes.AddRange(FindAllLoadedMatchingNodes(ThisPcRoot, targetLoc));
		}
		if (matchedLoadedNodes.Count == 0) {
			return;
		}

		foreach (FolderTreeNode current in matchedLoadedNodes) {
			if (!current.ChildrenLoaded) {
				if (!current.CanExpand) {
					current.CanExpand = true;
					RebuildVisibleNodes();
				}
				continue;
			}

			await RefreshSingleLoadedDirectoryNodeAsync(current, cancellationToken);
		}
	}

	private static List<FolderTreeNode> FindAllLoadedMatchingNodes(FolderTreeNode root, ExplorerLocation targetLoc) {
		List<FolderTreeNode> results = [];
		string targetPath = targetLoc.Path;
		if (string.IsNullOrEmpty(targetPath)) {
			return results;
		}

		foreach (FolderTreeNode topChild in root.Children) {
			if (topChild.Location.Kind != LocationKind.LocalPath) {
				continue;
			}
			FolderTreeNode? found = WalkLoadedBranchByPrefix(topChild, targetPath);
			if (found is not null) {
				results.Add(found);
			}
		}

		return results;
	}

	private static FolderTreeNode? WalkLoadedBranchByPrefix(FolderTreeNode branchRoot, string targetPath) {
		string rootPath = branchRoot.Location.Path;
		if (string.Equals(rootPath, targetPath, StringComparison.OrdinalIgnoreCase)) {
			return branchRoot;
		}

		string prefix = rootPath.EndsWith('\\') ? rootPath : rootPath + '\\';
		if (!targetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !branchRoot.ChildrenLoaded) {
			return null;
		}

		string remaining = targetPath[prefix.Length..];
		string[] segments = remaining.Split('\\', StringSplitOptions.RemoveEmptyEntries);
		FolderTreeNode current = branchRoot;
		string running = rootPath.TrimEnd('\\');

		foreach (string seg in segments) {
			running = $"{running}\\{seg}";
			ExplorerLocation nextLoc = ExplorerLocation.FromLocalPath(running);
			FolderTreeNode? next = FindChildByLocation(current, nextLoc);
			if (next is null) {
				return null;
			}
			if (!string.Equals(running, targetPath, StringComparison.OrdinalIgnoreCase) && !next.ChildrenLoaded) {
				return null;
			}
			current = next;
		}

		return current;
	}

	private async Task RefreshSingleLoadedDirectoryNodeAsync(FolderTreeNode current, CancellationToken cancellationToken) {
		try {
			AppSettingsModel settings = AppSettingsService.Instance.Model;
			IReadOnlyList<FileEntry> latestSubDirs = await FileSystemService.Instance.LoadChildDirectoriesAsync(
				current.Location,
				includeHidden: settings.ShowHiddenItems,
				includeProtectedSystem: settings.ShowProtectedSystemFiles,
				cancellationToken: cancellationToken
			);

			if (cancellationToken.IsCancellationRequested) {
				return;
			}

			Dictionary<string, FolderTreeNode> existingByPath = new(current.Children.Count, StringComparer.OrdinalIgnoreCase);
			foreach (FolderTreeNode existingChild in current.Children) {
				if (existingChild.Location.Kind == LocationKind.LocalPath) {
					existingByPath[existingChild.Location.Path] = existingChild;
				}
			}

			List<FolderTreeNode> merged = new(latestSubDirs.Count);
			foreach (FileEntry dir in latestSubDirs) {
				if (existingByPath.TryGetValue(dir.FullPath, out FolderTreeNode? reused)) {
					reused.Title = dir.Name;
					reused.Attributes = dir.Attributes;
					reused.ModifiedTime = dir.ModifiedTime;
					reused.CreatedTime = dir.CreatedTime;
					merged.Add(reused);
				} else {
					FileIconVisual visual = FileIconService.Instance.ResolveVisual(in dir, autoQueueNativeIcon: false);
					merged.Add(new FolderTreeNode {
						Kind = FolderTreeNodeKind.Directory,
						Title = dir.Name,
						Location = dir.ToLocation(),
						Icon = visual.FallbackIcon,
						TintKind = visual.TintKind,
						Parent = current,
						Depth = current.Depth + 1,
						Attributes = dir.Attributes,
						ModifiedTime = dir.ModifiedTime,
						CreatedTime = dir.CreatedTime,
						CanExpand = true,
						ChildrenLoaded = false,
					});
				}
			}

			if (settings.EnableColorFilters
				&& settings.ApplyColorFilterToFolderTree
				&& FileNameColorFilterService.Instance.HasActiveFolderStructureRule(settings)) {
				_ = FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(latestSubDirs, cancellationToken);
			}

			current.Children.Clear();
			current.Children.AddRange(merged);
			current.CanExpand = current.Children.Count > 0;
			if (!current.CanExpand) {
				current.IsExpanded = false;
			}
			RebuildVisibleNodes();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	/// <summary>
	/// 将目录树选中状态与指定路径同步，自动在“此电脑”下按层级懒加载并展开祖先节点。
	/// </summary>
	public async Task SyncToLocationAsync(ExplorerLocation targetLocation, bool scrollIntoView = true) {
		CancellationTokenSource nextCts = new();
		CancellationToken token = nextCts.Token;
		CancellationTokenSource? prev = Interlocked.Exchange(ref syncCts, nextCts);
		if (prev is not null) {
			try {
				await prev.CancelAsync();
			} catch {
			}
		}

		try {
			if (targetLocation.Kind == LocationKind.ThisPc) {
				TryAutoCollapseAfterNavigation(ThisPcRoot);
				SelectNode(ThisPcRoot, scrollIntoView);
				return;
			}

			if (targetLocation.Kind == LocationKind.QuickAccess) {
				TryAutoCollapseAfterNavigation(QuickAccessRoot);
				SelectNode(QuickAccessRoot, scrollIntoView);
				return;
			}

			if (targetLocation.Kind == LocationKind.RecycleBin) {
				TryAutoCollapseAfterNavigation(RecycleBinRoot);
				SelectNode(RecycleBinRoot, scrollIntoView);
				return;
			}

			if (targetLocation.IsArchiveLocation && !string.IsNullOrWhiteSpace(targetLocation.Path)) {
				string? hostDir = Directory.Exists(targetLocation.Path)
					? targetLocation.Path
					: Path.GetDirectoryName(targetLocation.Path);
				if (string.IsNullOrWhiteSpace(hostDir)) {
					return;
				}
				targetLocation = ExplorerLocation.FromLocalPath(hostDir);
			}

			if (targetLocation.IsMtpLocation) {
				if (!ThisPcRoot.ChildrenLoaded) {
					await LoadNodeChildrenAsync(ThisPcRoot, forceReload: false, token);
				}
				if (token.IsCancellationRequested) {
					return;
				}
				FolderTreeNode? mtpMatch = FindLoadedMtpNodeRecursive(ThisPcRoot, targetLocation)
					?? FindChildByLocation(ThisPcRoot, ExplorerLocation.CreateMtp(targetLocation.Path, string.Empty));
				if (mtpMatch is not null) {
					ThisPcRoot.IsExpanded = true;
					RebuildVisibleNodes();
					SelectNode(mtpMatch, scrollIntoView);
				}
				return;
			}

			if (targetLocation.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(targetLocation.Path)) {
				return;
			}

			// 1. 若当前目录树驻留在“快速访问”分支内，保持在“快速访问”原位不自动跳转到“此电脑”真实深层路径
			if (IsInQuickAccessSubtree(SelectedNode)) {
				FolderTreeNode? activePin = GetQuickAccessPinAncestor(SelectedNode);
				FolderTreeNode? matchedInQa = ResolveBestVisibleQuickAccessNode(targetLocation, activePin);
				if (matchedInQa is not null) {
					SelectNode(matchedInQa, scrollIntoView: false);
				}
				TryAutoCollapseAfterNavigation(matchedInQa ?? SelectedNode);
				return;
			}

			// 若当前选中的正好是匹配的节点，保留当前高亮即可，避免跳走用户视线
			if (SelectedNode is not null
				&& SelectedNode.Location == targetLocation) {
				TryAutoCollapseAfterNavigation(SelectedNode);
				return;
			}

			// 2. 若用户关闭了目录树自动跟随，仅在已展开可见节点中静默高亮匹配项，不自动展开或滚动
			if (!AppSettingsService.Instance.Model.AutoSyncTreeOnNavigation) {
				if (ThisPcRoot.ChildrenLoaded && ThisPcRoot.IsExpanded) {
					FolderTreeNode? visibleMatch = FindVisibleMatchingNode(ThisPcRoot, targetLocation);
					if (visibleMatch is not null) {
						SelectNode(visibleMatch, scrollIntoView: false);
					}
				}
				return;
			}

			if (!ThisPcRoot.ChildrenLoaded) {
				await LoadNodeChildrenAsync(ThisPcRoot, forceReload: false, token);
			}
			if (token.IsCancellationRequested) {
				return;
			}

			ThisPcRoot.IsExpanded = true;

			// 优先复用用户当前正在浏览的分支（例如用户正在 C:\Users\... 分支内下钻，就继续在盘符分支下展开；
			// 否则优先命中“此电脑”上方最长前缀匹配的系统目录，如“下载”“用户主目录”）
			FolderTreeNode? chosenBranchRoot = ResolvePreferredThisPcBranchRoot(targetLocation.Path);
			if (chosenBranchRoot is null) {
				return;
			}

			FolderTreeNode deepest = await ExpandAlongPathFromBranchAsync(chosenBranchRoot, targetLocation.Path, token);
			TryAutoCollapseAfterNavigation(deepest);
			RebuildVisibleNodes();
			SelectNode(deepest, scrollIntoView);
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	/// <summary>
	/// 显式“在目录树中定位”：脱离快速访问驻留状态，直接在“此电脑”真实物理磁盘目录层级下逐级展开、选中并滚动居中目标节点。
	/// </summary>
	public async Task<FolderTreeNode?> LocateInRealTreeAsync(ExplorerLocation targetLocation) {
		CancellationTokenSource nextCts = new();
		CancellationToken token = nextCts.Token;
		CancellationTokenSource? prev = Interlocked.Exchange(ref syncCts, nextCts);
		if (prev is not null) {
			try {
				await prev.CancelAsync();
			} catch {
			}
		}

		try {
			if (targetLocation.Kind == LocationKind.ThisPc) {
				ForceSelectAndScrollNode(ThisPcRoot);
				return ThisPcRoot;
			}

			if (targetLocation.Kind == LocationKind.QuickAccess) {
				ForceSelectAndScrollNode(QuickAccessRoot);
				return QuickAccessRoot;
			}

			if (targetLocation.Kind == LocationKind.RecycleBin) {
				ForceSelectAndScrollNode(RecycleBinRoot);
				return RecycleBinRoot;
			}

			if (targetLocation.IsArchiveLocation && !string.IsNullOrWhiteSpace(targetLocation.Path)) {
				string? hostDir = Directory.Exists(targetLocation.Path)
					? targetLocation.Path
					: Path.GetDirectoryName(targetLocation.Path);
				if (string.IsNullOrWhiteSpace(hostDir)) {
					return null;
				}
				targetLocation = ExplorerLocation.FromLocalPath(hostDir);
			}

			if (targetLocation.IsMtpLocation) {
				if (!ThisPcRoot.ChildrenLoaded) {
					await LoadNodeChildrenAsync(ThisPcRoot, forceReload: false, token);
				}
				if (token.IsCancellationRequested) {
					return null;
				}
				FolderTreeNode? mtpMatch = FindLoadedMtpNodeRecursive(ThisPcRoot, targetLocation)
					?? FindChildByLocation(ThisPcRoot, ExplorerLocation.CreateMtp(targetLocation.Path, string.Empty));
				if (mtpMatch is not null) {
					ThisPcRoot.IsExpanded = true;
					RebuildVisibleNodes();
					ForceSelectAndScrollNode(mtpMatch);
				}
				return mtpMatch;
			}

			if (targetLocation.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(targetLocation.Path)) {
				return null;
			}

			if (!ThisPcRoot.ChildrenLoaded) {
				await LoadNodeChildrenAsync(ThisPcRoot, forceReload: false, token);
			}
			if (token.IsCancellationRequested) {
				return null;
			}

			ThisPcRoot.IsExpanded = true;

			string normalizedPath = ExplorerLocation.NormalizeLocalPath(targetLocation.Path);
			FolderTreeNode? driveRoot = ResolvePhysicalDriveBranchRoot(normalizedPath)
				?? ResolvePreferredThisPcBranchRoot(normalizedPath);
			if (driveRoot is null) {
				return null;
			}

			FolderTreeNode deepest = await ExpandAlongPathFromBranchAsync(driveRoot, normalizedPath, token);
			TryAutoCollapseAfterNavigation(deepest);
			RebuildVisibleNodes();
			ForceSelectAndScrollNode(deepest);
			return deepest;
		} catch (OperationCanceledException) {
			return null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private void ForceSelectAndScrollNode(FolderTreeNode node) {
		SelectedNode = node;
		TreeInvalidated?.Invoke();
		Action<FolderTreeNode>? scrollHandler = ScrollNodeIntoViewRequested;
		if (scrollHandler is not null) {
			scrollHandler.Invoke(node);
		} else {
			PendingScrollIntoViewNode = node;
		}
	}

	public bool TrySelectQuickAccessPinOrLoadedDescendant(ExplorerLocation targetLocation) {
		FolderTreeNode? matched = ResolveBestVisibleQuickAccessNode(targetLocation, GetQuickAccessPinAncestor(SelectedNode));
		if (matched is null) {
			return false;
		}
		SelectNode(matched, scrollIntoView: false);
		return true;
	}

	private FolderTreeNode? ResolvePreferredQuickAccessPinRoot(string targetPath) {
		FolderTreeNode? bestPin = null;
		int bestLen = -1;
		foreach (FolderTreeNode pin in QuickAccessRoot.Children) {
			if (pin.Kind == FolderTreeNodeKind.QuickAccessPin
				&& pin.Location.Kind == LocationKind.LocalPath
				&& !string.IsNullOrEmpty(pin.Location.Path)
				&& IsSameOrSubPath(pin.Location.Path, targetPath)
				&& pin.Location.Path.Length > bestLen) {
				bestPin = pin;
				bestLen = pin.Location.Path.Length;
			}
		}
		return bestPin;
	}

	private FolderTreeNode? ResolveBestVisibleQuickAccessNode(ExplorerLocation targetLocation, FolderTreeNode? preferredPin) {
		if (targetLocation.Kind == LocationKind.QuickAccess) {
			return QuickAccessRoot;
		}
		if (targetLocation.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(targetLocation.Path)) {
			return null;
		}

		string targetPath = ExplorerLocation.NormalizeLocalPath(targetLocation.Path);
		if (preferredPin is not null
			&& preferredPin.Location.Kind == LocationKind.LocalPath
			&& IsSameOrSubPath(preferredPin.Location.Path, targetPath)) {
			return WalkDeepestVisibleDescendant(preferredPin, targetPath);
		}

		FolderTreeNode? bestMatch = null;
		int bestPinLen = -1;
		foreach (FolderTreeNode pin in QuickAccessRoot.Children) {
			if (pin.Kind == FolderTreeNodeKind.QuickAccessPin
				&& pin.Location.Kind == LocationKind.LocalPath
				&& !string.IsNullOrEmpty(pin.Location.Path)
				&& IsSameOrSubPath(pin.Location.Path, targetPath)
				&& pin.Location.Path.Length > bestPinLen) {
				bestPinLen = pin.Location.Path.Length;
				bestMatch = WalkDeepestVisibleDescendant(pin, targetPath);
			}
		}
		return bestMatch;
	}

	private static FolderTreeNode WalkDeepestVisibleDescendant(FolderTreeNode branchRoot, string targetPath) {
		string rootPath = branchRoot.Location.Path;
		if (string.Equals(rootPath, targetPath, StringComparison.OrdinalIgnoreCase)
			|| !branchRoot.IsExpanded
			|| !branchRoot.ChildrenLoaded) {
			return branchRoot;
		}

		string prefix = rootPath.EndsWith('\\') ? rootPath : rootPath + '\\';
		if (!targetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
			return branchRoot;
		}

		string[] parts = targetPath[prefix.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
		string running = rootPath.TrimEnd('\\');
		FolderTreeNode current = branchRoot;

		foreach (string part in parts) {
			if (!current.IsExpanded || !current.ChildrenLoaded) {
				break;
			}
			running = $"{running}\\{part}";
			FolderTreeNode? child = FindChildByLocation(current, ExplorerLocation.FromLocalPath(running));
			if (child is null) {
				break;
			}
			current = child;
		}
		return current;
	}

	private static FolderTreeNode? FindVisibleMatchingNode(FolderTreeNode root, ExplorerLocation targetLoc) {
		if (!root.IsExpanded) {
			return null;
		}
		foreach (FolderTreeNode child in root.Children) {
			if (child.Location == targetLoc) {
				return child;
			}
			if (child.IsExpanded && child.ChildrenLoaded && targetLoc.Kind == LocationKind.LocalPath
				&& child.Location.Kind == LocationKind.LocalPath
				&& IsSameOrSubPath(child.Location.Path, targetLoc.Path)) {
				FolderTreeNode deepest = WalkDeepestVisibleDescendant(child, targetLoc.Path);
				if (deepest.Location == targetLoc) {
					return deepest;
				}
			}
		}
		return null;
	}

	private FolderTreeNode? ResolvePhysicalDriveBranchRoot(string targetPath) {
		foreach (FolderTreeNode child in ThisPcRoot.Children) {
			if (child.Kind == FolderTreeNodeKind.Drive
				&& child.Location.Kind == LocationKind.LocalPath
				&& !string.IsNullOrEmpty(child.Location.Path)
				&& IsSameOrSubPath(child.Location.Path, targetPath)) {
				return child;
			}
		}
		return null;
	}

	private FolderTreeNode? ResolvePreferredThisPcBranchRoot(string targetPath) {
		FolderTreeNode? currentTopAncestor = GetThisPcTopChildAncestor(SelectedNode);
		if (currentTopAncestor is not null && IsSameOrSubPath(currentTopAncestor.Location.Path, targetPath)) {
			return currentTopAncestor;
		}

		// 先查找精确或最长前缀匹配的此电脑系统目录（如 下载、文档、用户目录）
		FolderTreeNode? bestSpecial = null;
		int bestSpecialLen = -1;
		FolderTreeNode? matchingDrive = null;

		foreach (FolderTreeNode child in ThisPcRoot.Children) {
			if (child.Location.Kind != LocationKind.LocalPath || string.IsNullOrEmpty(child.Location.Path)) {
				continue;
			}

			if (child.Kind == FolderTreeNodeKind.SystemSpecialFolder) {
				if (IsSameOrSubPath(child.Location.Path, targetPath) && child.Location.Path.Length > bestSpecialLen) {
					bestSpecial = child;
					bestSpecialLen = child.Location.Path.Length;
				}
			} else if (child.Kind == FolderTreeNodeKind.Drive) {
				if (IsSameOrSubPath(child.Location.Path, targetPath)) {
					matchingDrive = child;
				}
			}
		}

		return bestSpecial ?? matchingDrive;
	}

	private FolderTreeNode? GetThisPcTopChildAncestor(FolderTreeNode? node) {
		FolderTreeNode? walk = node;
		while (walk is not null) {
			if (ReferenceEquals(walk.Parent, ThisPcRoot)) {
				return walk;
			}
			walk = walk.Parent;
		}
		return null;
	}

	private static bool IsSameOrSubPath(string rootPath, string candidatePath) {
		if (string.IsNullOrEmpty(rootPath) || string.IsNullOrEmpty(candidatePath)) {
			return false;
		}
		if (string.Equals(rootPath, candidatePath, StringComparison.OrdinalIgnoreCase)) {
			return true;
		}
		string prefix = rootPath.EndsWith('\\') ? rootPath : rootPath + '\\';
		return candidatePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
	}

	private async Task<FolderTreeNode> ExpandAlongPathFromBranchAsync(
		FolderTreeNode branchRoot,
		string targetPath,
		CancellationToken token
	) {
		string rootPath = branchRoot.Location.Path;
		if (string.Equals(rootPath, targetPath, StringComparison.OrdinalIgnoreCase)) {
			return branchRoot;
		}

		string prefix = rootPath.EndsWith('\\') ? rootPath : rootPath + '\\';
		if (!targetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
			return branchRoot;
		}

		string[] relativeParts = targetPath[prefix.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
		string running = rootPath.TrimEnd('\\');
		FolderTreeNode current = branchRoot;

		foreach (string part in relativeParts) {
			token.ThrowIfCancellationRequested();
			running = $"{running}\\{part}";
			ExplorerLocation segLoc = ExplorerLocation.FromLocalPath(running);

			if (!current.ChildrenLoaded) {
				await LoadNodeChildrenAsync(current, forceReload: false, token);
			}

			FolderTreeNode? match = FindChildByLocation(current, segLoc);
			if (match is null && Directory.Exists(running)) {
				match = InsertOrGetSynthesizedChild(current, segLoc);
			}
			if (match is null) {
				break;
			}

			current.IsExpanded = true;
			current = match;
		}

		return current;
	}

	private async Task LoadNodeChildrenAsync(FolderTreeNode node, bool forceReload, CancellationToken cancellationToken) {
		if (node.IsLoading) {
			return;
		}
		if (node.ChildrenLoaded && !forceReload) {
			return;
		}

		node.IsLoading = true;
		RebuildVisibleNodes();

		try {
			AppSettingsModel settings = AppSettingsService.Instance.Model;

			if (node.Kind == FolderTreeNodeKind.ThisPcRoot) {
				DirectoryLoadResult drivesResult = await FileSystemService.Instance.LoadDirectoryAsync(
					ExplorerLocation.ThisPc,
					cancellationToken: cancellationToken
				);

				if (cancellationToken.IsCancellationRequested) {
					return;
				}

				Dictionary<string, FolderTreeNode> previousExpandedSpecials = new(StringComparer.OrdinalIgnoreCase);
				Dictionary<string, FolderTreeNode> previousExpandedDrives = new(StringComparer.OrdinalIgnoreCase);
				foreach (FolderTreeNode oldChild in node.Children) {
					if (!oldChild.ChildrenLoaded) {
						continue;
					}
					if (oldChild.Kind == FolderTreeNodeKind.SystemSpecialFolder && oldChild.Location.Kind == LocationKind.LocalPath) {
						previousExpandedSpecials[oldChild.Location.Path] = oldChild;
					} else if (oldChild.Kind == FolderTreeNodeKind.Drive) {
						string reuseKey = oldChild.Location.IsMtpLocation ? oldChild.Location.AddressText : oldChild.Location.Path;
						if (!string.IsNullOrEmpty(reuseKey)) {
							previousExpandedDrives[reuseKey] = oldChild;
						}
					}
				}

				List<FolderTreeNode> nextChildren = BuildThisPcSystemFolderNodes(node, settings, previousExpandedSpecials);

				foreach (FileEntry drive in drivesResult.Entries) {
					if (drive.Kind != FileEntryKind.Drive) {
						continue;
					}
					ExplorerLocation driveLoc = drive.ToLocation();
					string driveKey = driveLoc.IsMtpLocation ? driveLoc.AddressText : driveLoc.Path;
					if (previousExpandedDrives.TryGetValue(driveKey, out FolderTreeNode? reusedDrive)) {
						reusedDrive.Title = drive.Name;
						reusedDrive.CanExpand = drive.IsDriveOnline && (!reusedDrive.ChildrenLoaded || reusedDrive.Children.Count > 0);
						nextChildren.Add(reusedDrive);
						continue;
					}

					FileIconVisual visual = FileIconService.Instance.ResolveVisual(in drive, autoQueueNativeIcon: false);
					nextChildren.Add(new FolderTreeNode {
						Kind = FolderTreeNodeKind.Drive,
						Title = drive.Name,
						Location = driveLoc,
						Icon = visual.FallbackIcon,
						TintKind = visual.TintKind,
						Parent = node,
						Depth = node.Depth + 1,
						CanExpand = drive.IsDriveOnline,
						ChildrenLoaded = false,
					});
				}

				lock (treeGate) {
					node.Children.Clear();
					node.Children.AddRange(nextChildren);
					node.ChildrenLoaded = true;
					node.CanExpand = node.Children.Count > 0;
				}
			} else if (node.Kind is FolderTreeNodeKind.Drive or FolderTreeNodeKind.Directory or FolderTreeNodeKind.SystemSpecialFolder or FolderTreeNodeKind.QuickAccessPin) {
				IReadOnlyList<FileEntry> subDirs = await FileSystemService.Instance.LoadChildDirectoriesAsync(
					node.Location,
					includeHidden: settings.ShowHiddenItems,
					includeProtectedSystem: settings.ShowProtectedSystemFiles,
					cancellationToken: cancellationToken
				);

				if (cancellationToken.IsCancellationRequested) {
					return;
				}

				node.Children.Clear();
				foreach (FileEntry dir in subDirs) {
					FileIconVisual visual = FileIconService.Instance.ResolveVisual(in dir, autoQueueNativeIcon: false);
					node.Children.Add(new FolderTreeNode {
						Kind = FolderTreeNodeKind.Directory,
						Title = dir.Name,
						Location = dir.ToLocation(),
						Icon = visual.FallbackIcon,
						TintKind = visual.TintKind,
						Parent = node,
						Depth = node.Depth + 1,
						Attributes = dir.Attributes,
						ModifiedTime = dir.ModifiedTime,
						CreatedTime = dir.CreatedTime,
						CanExpand = true,
						ChildrenLoaded = false,
					});
				}
				node.ChildrenLoaded = true;
				node.CanExpand = node.Children.Count > 0;
				if (!node.CanExpand) {
					node.IsExpanded = false;
				}

				if (settings.EnableColorFilters
					&& settings.ApplyColorFilterToFolderTree
					&& FileNameColorFilterService.Instance.HasActiveFolderStructureRule(settings)) {
					_ = FileNameColorFilterService.Instance.ProbeDirectoryChildFoldersAsync(subDirs, cancellationToken);
				}
			}
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		} finally {
			node.IsLoading = false;
			RebuildVisibleNodes();
		}
	}

	private void RefreshThisPcSystemFolderPrefixLocked(AppSettingsModel settings) {
		Dictionary<string, FolderTreeNode> previousSpecials = new(StringComparer.OrdinalIgnoreCase);
		List<FolderTreeNode> driveNodes = [];
		foreach (FolderTreeNode child in ThisPcRoot.Children) {
			if (child.Kind == FolderTreeNodeKind.SystemSpecialFolder && child.Location.Kind == LocationKind.LocalPath) {
				previousSpecials[child.Location.Path] = child;
			} else if (child.Kind == FolderTreeNodeKind.Drive) {
				driveNodes.Add(child);
			}
		}

		List<FolderTreeNode> updatedSpecials = BuildThisPcSystemFolderNodes(ThisPcRoot, settings, previousSpecials);
		ThisPcRoot.Children.Clear();
		ThisPcRoot.Children.AddRange(updatedSpecials);
		ThisPcRoot.Children.AddRange(driveNodes);
		ThisPcRoot.CanExpand = ThisPcRoot.Children.Count > 0;
	}

	private static List<FolderTreeNode> BuildThisPcSystemFolderNodes(
		FolderTreeNode parentNode,
		AppSettingsModel settings,
		Dictionary<string, FolderTreeNode> reusableByPath
	) {
		List<SystemTreeEntryConfigModel> configured = SystemTreeEntryConfigModel.NormalizeEntries(settings.ThisPcSystemFolders);
		List<FolderTreeNode> built = new(configured.Count);
		HashSet<string> addedPaths = new(StringComparer.OrdinalIgnoreCase);

		foreach (SystemTreeEntryConfigModel entry in configured) {
			if (!entry.IsEnabled) {
				continue;
			}
			string? physicalPath = SystemTreeEntryConfigModel.TryResolvePhysicalPath(entry.Kind);
			if (string.IsNullOrEmpty(physicalPath) || !addedPaths.Add(physicalPath)) {
				continue;
			}

			if (reusableByPath.TryGetValue(physicalPath, out FolderTreeNode? reused)) {
				reused.Title = SystemTreeEntryConfigModel.GetTreeDisplayTitle(entry.Kind);
				reused.Icon = SystemTreeEntryConfigModel.GetIcon(entry.Kind);
				built.Add(reused);
				continue;
			}

			FileIconTintKind tint = entry.Kind is SystemTreeFolderKind.Desktop
				or SystemTreeFolderKind.Downloads
				or SystemTreeFolderKind.OneDrive
				? FileIconTintKind.Drive
				: FileIconTintKind.Folder;

			bool hasSubDirs = ProbeHasSubdirectoriesFast(physicalPath, settings.ShowHiddenItems, settings.ShowProtectedSystemFiles);

			built.Add(new FolderTreeNode {
				Kind = FolderTreeNodeKind.SystemSpecialFolder,
				SpecialFolderKind = entry.Kind,
				Title = SystemTreeEntryConfigModel.GetTreeDisplayTitle(entry.Kind),
				Location = ExplorerLocation.FromLocalPath(physicalPath),
				Icon = SystemTreeEntryConfigModel.GetIcon(entry.Kind),
				TintKind = tint,
				Parent = parentNode,
				Depth = parentNode.Depth + 1,
				CanExpand = hasSubDirs,
				ChildrenLoaded = !hasSubDirs,
			});
		}

		return built;
	}

	private static bool ProbeHasSubdirectoriesFast(string directoryPath, bool includeHidden, bool includeProtectedSystem) {
		try {
			foreach (string sub in Directory.EnumerateDirectories(directoryPath)) {
				try {
					FileAttributes attrs = File.GetAttributes(sub);
					bool isProtSys = (attrs & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System);
					if (isProtSys && !includeProtectedSystem) {
						continue;
					}
					if ((attrs & FileAttributes.Hidden) != 0 && !includeHidden) {
						continue;
					}
					return true;
				} catch {
					return true;
				}
			}
			return false;
		} catch {
			return false;
		}
	}

	private static FolderTreeNode? FindLoadedMtpNodeRecursive(FolderTreeNode parent, ExplorerLocation target) {
		foreach (FolderTreeNode child in parent.Children) {
			if (child.Location == target) {
				return child;
			}
			if (child.Location.IsMtpLocation
				&& string.Equals(child.Location.Path, target.Path, StringComparison.OrdinalIgnoreCase)
				&& child.ChildrenLoaded) {
				FolderTreeNode? nested = FindLoadedMtpNodeRecursive(child, target);
				if (nested is not null) {
					return nested;
				}
			}
		}
		return null;
	}

	private static FolderTreeNode? FindChildByLocation(FolderTreeNode parent, ExplorerLocation location) {
		foreach (FolderTreeNode child in parent.Children) {
			if (child.Location == location) {
				return child;
			}
		}
		return null;
	}

	private static FolderTreeNode InsertOrGetSynthesizedChild(FolderTreeNode parent, ExplorerLocation childLocation) {
		FolderTreeNode? existing = FindChildByLocation(parent, childLocation);
		if (existing is not null) {
			return existing;
		}

		FolderTreeNode created = new() {
			Kind = FolderTreeNodeKind.Directory,
			Title = childLocation.DisplayName,
			Location = childLocation,
			Icon = IconNameEnum.Folder_Regular,
			TintKind = FileIconTintKind.Folder,
			Parent = parent,
			Depth = parent.Depth + 1,
			CanExpand = true,
			ChildrenLoaded = false,
		};

		int insertIndex = parent.Children.Count;
		for (int i = 0; i < parent.Children.Count; i++) {
			if (NaturalSortComparer.CompareNatural(created.Title.AsSpan(), parent.Children[i].Title.AsSpan()) < 0) {
				insertIndex = i;
				break;
			}
		}

		parent.Children.Insert(insertIndex, created);
		parent.CanExpand = true;
		return created;
	}

	public void RebuildVisibleNodes() {
		FolderTreeNode[] snapshot;
		lock (treeGate) {
			List<FolderTreeNode> builder = new(visibleNodesSnapshot.Length + 16);
			foreach (FolderTreeNode root in rootNodes) {
				AppendVisibleRecursive(root, builder);
			}
			snapshot = builder.ToArray();
			visibleNodesSnapshot = snapshot;
		}
		TreeInvalidated?.Invoke();
	}

	private static void AppendVisibleRecursive(FolderTreeNode node, List<FolderTreeNode> target) {
		target.Add(node);
		if (node.IsExpanded && node.Children.Count > 0) {
			FolderTreeNode[] childrenCopy = node.Children.ToArray();
			for (int i = 0; i < childrenCopy.Length; i++) {
				AppendVisibleRecursive(childrenCopy[i], target);
			}
		}
	}
}
