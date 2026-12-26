using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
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
}

public sealed class FolderTreeNode {
	public required FolderTreeNodeKind Kind { get; init; }

	public required string Title { get; set; }

	public required ExplorerLocation Location { get; init; }

	public required IconNameEnum Icon { get; set; }

	public required FileIconTintKind TintKind { get; set; }

	public FolderTreeNode? Parent { get; init; }

	public int Depth { get; init; }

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
/// 1. 维护“快速访问”与“此电脑（驱动器 -> 多级子目录）”两棵子树；
/// 2. 将当前展开分支实时拍平为连续列表 <see cref="VisibleNodes"/>，供自绘视口 O(1) 索引渲染；
/// 3. 支持跟随主列表目标路径自动按需逐级加载并定位高亮节点。
/// </summary>
public sealed class FolderTreeController : IDisposable {
	private readonly object treeGate = new();
	private readonly List<FolderTreeNode> rootNodes = [];
	private volatile FolderTreeNode[] visibleNodesSnapshot = [];
	private CancellationTokenSource? syncCts;

	public FolderTreeNode QuickAccessRoot { get; }

	public FolderTreeNode ThisPcRoot { get; }

	public IReadOnlyList<FolderTreeNode> VisibleNodes => visibleNodesSnapshot;

	public FolderTreeNode? SelectedNode { get; private set; }

	public event Action? TreeInvalidated;

	public event Action<FolderTreeNode>? ScrollNodeIntoViewRequested;

	public FolderTreeController() {
		QuickAccessRoot = new FolderTreeNode {
			Kind = FolderTreeNodeKind.QuickAccessRoot,
			Title = "快速访问",
			Location = ExplorerLocation.QuickAccess,
			Icon = IconNameEnum.Star_Regular,
			TintKind = FileIconTintKind.Folder,
			Depth = 0,
			CanExpand = true,
			IsExpanded = true,
			ChildrenLoaded = true,
		};

		ThisPcRoot = new FolderTreeNode {
			Kind = FolderTreeNodeKind.ThisPcRoot,
			Title = "此电脑",
			Location = ExplorerLocation.ThisPc,
			Icon = IconNameEnum.Desktop_Regular,
			TintKind = FileIconTintKind.Drive,
			Depth = 0,
			CanExpand = true,
			IsExpanded = true,
			ChildrenLoaded = false,
		};

		rootNodes.Add(QuickAccessRoot);
		rootNodes.Add(ThisPcRoot);
		RebuildQuickAccessPins();
		RebuildVisibleNodes();

		QuickAccessService.Instance.Changed += OnQuickAccessChanged;
	}

	private void OnQuickAccessChanged() {
		System.Windows.Threading.Dispatcher? uiDispatcher = Application.Current?.Dispatcher;
		if (uiDispatcher is not null && !uiDispatcher.CheckAccess()) {
			_ = uiDispatcher.BeginInvoke(RebuildQuickAccessPins);
			return;
		}
		RebuildQuickAccessPins();
	}

	public void Dispose() {
		QuickAccessService.Instance.Changed -= OnQuickAccessChanged;
		syncCts?.Cancel();
		syncCts?.Dispose();
		syncCts = null;
	}

	public void RebuildQuickAccessPins() {
		IReadOnlyList<QuickAccessItemModel> pins = QuickAccessService.Instance.GetItems();
		lock (treeGate) {
			QuickAccessRoot.Children.Clear();
			foreach (QuickAccessItemModel pin in pins) {
				QuickAccessRoot.Children.Add(new FolderTreeNode {
					Kind = FolderTreeNodeKind.QuickAccessPin,
					Title = pin.Title,
					Location = ExplorerLocation.FromLocalPath(pin.Path),
					Icon = pin.Icon,
					TintKind = FileIconTintKind.Folder,
					Parent = QuickAccessRoot,
					Depth = 1,
					CanExpand = false,
					ChildrenLoaded = true,
				});
			}
			QuickAccessRoot.CanExpand = QuickAccessRoot.Children.Count > 0;
		}
		RebuildVisibleNodes();
	}

	public async Task InitializeDrivesAsync(CancellationToken cancellationToken = default) {
		await LoadNodeChildrenAsync(ThisPcRoot, forceReload: true, cancellationToken);
	}

	public void SelectNode(FolderTreeNode? node, bool scrollIntoView = false) {
		if (ReferenceEquals(SelectedNode, node)) {
			return;
		}
		SelectedNode = node;
		TreeInvalidated?.Invoke();
		if (scrollIntoView && node is not null) {
			ScrollNodeIntoViewRequested?.Invoke(node);
		}
	}

	public async Task ToggleExpandAsync(FolderTreeNode node, CancellationToken cancellationToken = default) {
		if (!node.CanExpand || node.IsLoading) {
			return;
		}

		if (node.IsExpanded) {
			node.IsExpanded = false;
			RebuildVisibleNodes();
			return;
		}

		node.IsExpanded = true;
		if (!node.ChildrenLoaded) {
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

	public async Task RefreshDrivesAndExpandedAsync(CancellationToken cancellationToken = default) {
		ExplorerLocation? prevSelectedLoc = SelectedNode?.Location;
		await LoadNodeChildrenAsync(ThisPcRoot, forceReload: true, cancellationToken);
		if (prevSelectedLoc is not null) {
			await SyncToLocationAsync(prevSelectedLoc.Value, scrollIntoView: false);
		}
	}

	/// <summary>
	/// 增量合并更新某个已加载目录节点的直接子目录（保留已展开的下级兄弟子树不折叠，专供 FileSystemWatcher 实时无感同步）。
	/// </summary>
	public async Task RefreshDirectoryNodeIfLoadedAsync(string localDirectoryPath, CancellationToken cancellationToken = default) {
		if (string.IsNullOrWhiteSpace(localDirectoryPath) || !ThisPcRoot.ChildrenLoaded) {
			return;
		}

		ExplorerLocation targetLoc = ExplorerLocation.FromLocalPath(localDirectoryPath);
		IReadOnlyList<ExplorerBreadcrumbSegment> crumbs = targetLoc.GetBreadcrumbs();
		FolderTreeNode current = ThisPcRoot;

		for (int i = 1; i < crumbs.Count; i++) {
			FolderTreeNode? next = FindChildByLocation(current, crumbs[i].Location);
			if (next is null) {
				return;
			}
			current = next;
		}

		if (!current.ChildrenLoaded) {
			if (!current.CanExpand) {
				current.CanExpand = true;
				RebuildVisibleNodes();
			}
			return;
		}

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
		CancellationTokenSource? prev = Interlocked.Exchange(ref syncCts, new CancellationTokenSource());
		if (prev is not null) {
			await prev.CancelAsync();
			prev.Dispose();
		}

		CancellationToken token = syncCts!.Token;

		try {
			if (targetLocation.Kind == LocationKind.ThisPc) {
				SelectNode(ThisPcRoot, scrollIntoView);
				return;
			}

			if (targetLocation.Kind == LocationKind.QuickAccess) {
				SelectNode(QuickAccessRoot, scrollIntoView);
				return;
			}

			if (targetLocation.Kind != LocationKind.LocalPath || string.IsNullOrWhiteSpace(targetLocation.Path)) {
				return;
			}

			// 若当前选中的正好是匹配的快速访问项，保留快速访问高亮即可，避免强制跳走用户视线
			if (SelectedNode is not null
				&& SelectedNode.Kind == FolderTreeNodeKind.QuickAccessPin
				&& SelectedNode.Location == targetLocation) {
				return;
			}

			if (!ThisPcRoot.ChildrenLoaded) {
				await LoadNodeChildrenAsync(ThisPcRoot, forceReload: false, token);
			}
			if (token.IsCancellationRequested) {
				return;
			}

			ThisPcRoot.IsExpanded = true;

			IReadOnlyList<ExplorerBreadcrumbSegment> crumbs = targetLocation.GetBreadcrumbs();
			// crumbs[0] == 此电脑，crumbs[1] == 盘符或 UNC 根，crumbs[2..] == 各级子目录
			FolderTreeNode current = ThisPcRoot;
			for (int i = 1; i < crumbs.Count; i++) {
				token.ThrowIfCancellationRequested();
				ExplorerLocation segLoc = crumbs[i].Location;

				if (!current.ChildrenLoaded) {
					await LoadNodeChildrenAsync(current, forceReload: false, token);
				}

				FolderTreeNode? match = FindChildByLocation(current, segLoc);
				if (match is null) {
					// 若目录刚刚新建，或属于隐藏目录（如 AppData / .git，在 ShowHiddenItems=false 时未被常规枚举返回），
					// 只要目标目录在磁盘上真实存在，就将其按自然序嫁接进当前父节点，保证导航树始终能精确展开到用户显式访问的路径。
					if (segLoc.Kind == LocationKind.LocalPath && Directory.Exists(segLoc.Path)) {
						match = InsertOrGetSynthesizedChild(current, segLoc);
					}
				}

				if (match is null) {
					break;
				}

				current.IsExpanded = true;
				current = match;
			}

			RebuildVisibleNodes();
			SelectNode(current, scrollIntoView);
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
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

				node.Children.Clear();
				foreach (FileEntry drive in drivesResult.Entries) {
					FileIconVisual visual = FileIconService.Instance.ResolveVisual(in drive, autoQueueNativeIcon: false);
					node.Children.Add(new FolderTreeNode {
						Kind = FolderTreeNodeKind.Drive,
						Title = drive.Name,
						Location = drive.ToLocation(),
						Icon = visual.FallbackIcon,
						TintKind = visual.TintKind,
						Parent = node,
						Depth = node.Depth + 1,
						CanExpand = drive.IsDriveOnline,
						ChildrenLoaded = false,
					});
				}
				node.ChildrenLoaded = true;
				node.CanExpand = node.Children.Count > 0;
			} else if (node.Kind is FolderTreeNodeKind.Drive or FolderTreeNodeKind.Directory) {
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
						// 懒加载前乐观显示展开箭头，点开确认无子目录后自动收起箭头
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
