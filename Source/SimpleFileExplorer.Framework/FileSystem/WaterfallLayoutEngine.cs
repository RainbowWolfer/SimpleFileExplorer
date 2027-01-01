using SimpleFileExplorer.Framework.Enums;
using System;
using System.Collections.Generic;
using System.Windows;

namespace SimpleFileExplorer.Framework.FileSystem;

public enum WaterfallNavDirection : byte {
	Left = 0,
	Right = 1,
	Up = 2,
	Down = 3,
	PageUp = 4,
	PageDown = 5,
	Home = 6,
	End = 7,
}

public readonly record struct WaterfallLayoutParameters(
	double ViewportWidth,
	double OuterPadding,
	double Gap,
	double BaseSize,
	WaterfallOrientation Orientation,
	double FooterHeight,
	double GroupHeaderHeight = 32.0
);

public readonly record struct WaterfallTileLayout(
	int ItemIndex,
	Rect Bounds,
	Rect ImageBounds,
	int GroupIndex,
	int LaneIndex,
	int OrderInLane,
	bool IsVisible
) {
	public double CenterX => Bounds.X + (Bounds.Width * 0.5);

	public double CenterY => Bounds.Y + (Bounds.Height * 0.5);
}

public readonly record struct WaterfallGroupMetric(
	int GroupIndex,
	double HeaderTop,
	double HeaderBottom,
	double CardsTop,
	double CardsBottom,
	int StartIndex,
	int Count,
	bool IsCollapsed
);

public enum WaterfallAnchorKind : byte {
	None = 0,
	Top = 1,
	GroupHeader = 2,
	TileRatio = 3,
	TileLeadGap = 4,
}

/// <summary>
/// 瀑布流视口可逆逻辑滚动锚点：
/// 记录用户主动停靠的顶边分组标题或阅读序首卡及卡片内纵向比例，保证窗口任意拖拽缩放、普通↔最大化往返切换零漂移。
/// </summary>
public readonly record struct WaterfallScrollAnchor(
	WaterfallAnchorKind Kind,
	int TargetIndex,
	double OffsetOrRatio,
	double ReferenceLayoutWidth,
	double ReferenceVerticalOffset
) {
	public bool IsValid => Kind != WaterfallAnchorKind.None;

	public static WaterfallScrollAnchor None => default;

	public static WaterfallScrollAnchor AtTop { get; } = new(WaterfallAnchorKind.Top, 0, 0.0, -1.0, 0.0);

	public WaterfallScrollAnchor InvalidateExactWidthMatch() =>
		ReferenceLayoutWidth > 0.0 ? (this with { ReferenceLayoutWidth = -1.0 }) : this;
}

/// <summary>
/// 纯托管、零 WPF 控件依赖的瀑布流布局计算结果与空间索引快照：
/// 1. 统一承载「横向等高齐边（Justified Gallery）」与「纵向等宽错落（Column Masonry / Skyline）」两种算法；
/// 2. 内置按 256 DIP 纵向分带的扁平 CSR 双数组 O(1) 视口裁剪、命中测试与二维框选求交索引（36 万项仅 2 次数组分配）；
/// 3. 内置跨分组无缝衔接的二维空间键盘导航与窗口缩放/重排可逆滚动锚点保活。
/// </summary>
public sealed class WaterfallLayoutSnapshot {
	public const double BandHeight = 256.0;

	public static WaterfallLayoutSnapshot Empty { get; } = new(
		tiles: [],
		groupMetrics: [],
		bandOffsets: [0],
		bandItems: [],
		totalExtentHeight: 0.0,
		columnCount: 1,
		orientation: WaterfallOrientation.Horizontal
	);

	private readonly int[] bandOffsets;
	private readonly int[] bandItems;

	public WaterfallTileLayout[] Tiles { get; }

	public WaterfallGroupMetric[] GroupMetrics { get; }

	public double TotalExtentHeight { get; }

	public int ColumnCount { get; }

	public WaterfallOrientation Orientation { get; }

	public bool HasGroups => GroupMetrics.Length > 0;

	public int BandCount => Math.Max(0, bandOffsets.Length - 1);

	internal WaterfallLayoutSnapshot(
		WaterfallTileLayout[] tiles,
		WaterfallGroupMetric[] groupMetrics,
		int[] bandOffsets,
		int[] bandItems,
		double totalExtentHeight,
		int columnCount,
		WaterfallOrientation orientation
	) {
		Tiles = tiles;
		GroupMetrics = groupMetrics;
		this.bandOffsets = bandOffsets;
		this.bandItems = bandItems;
		TotalExtentHeight = totalExtentHeight;
		ColumnCount = Math.Max(1, columnCount);
		Orientation = orientation;
	}

	private ReadOnlySpan<int> GetBandSpan(int bandIndex) {
		int start = bandOffsets[bandIndex];
		int end = bandOffsets[bandIndex + 1];
		return end > start ? bandItems.AsSpan(start, end - start) : ReadOnlySpan<int>.Empty;
	}

	public int HitTestGroupHeader(double docY) {
		if (GroupMetrics.Length == 0) {
			return -1;
		}
		int lo = 0;
		int hi = GroupMetrics.Length - 1;
		while (lo <= hi) {
			int mid = (lo + hi) >> 1;
			ref readonly WaterfallGroupMetric m = ref GroupMetrics[mid];
			if (docY < m.HeaderTop) {
				hi = mid - 1;
			} else if (docY > m.HeaderBottom) {
				lo = mid + 1;
			} else {
				return mid;
			}
		}
		return -1;
	}

	public int FindFirstVisibleGroupIndex(double docTop) {
		if (GroupMetrics.Length == 0) {
			return 0;
		}
		int lo = 0;
		int hi = GroupMetrics.Length - 1;
		int result = GroupMetrics.Length;
		while (lo <= hi) {
			int mid = (lo + hi) >> 1;
			ref readonly WaterfallGroupMetric m = ref GroupMetrics[mid];
			if (Math.Max(m.CardsBottom, m.HeaderBottom) >= docTop) {
				result = mid;
				hi = mid - 1;
			} else {
				lo = mid + 1;
			}
		}
		return result;
	}

	public int HitTestTile(Point docPoint) {
		int bandCount = BandCount;
		if (Tiles.Length == 0 || bandCount == 0 || docPoint.Y < 0.0 || docPoint.X < 0.0) {
			return -1;
		}
		int band = (int)Math.Floor(docPoint.Y / BandHeight);
		if ((uint)band >= (uint)bandCount) {
			return -1;
		}
		ReadOnlySpan<int> bucket = GetBandSpan(band);
		for (int i = 0; i < bucket.Length; i++) {
			int idx = bucket[i];
			ref readonly WaterfallTileLayout tile = ref Tiles[idx];
			if (tile.IsVisible && tile.Bounds.Contains(docPoint)) {
				return idx;
			}
		}
		return -1;
	}

	public void CollectVisibleTiles(double docTop, double docBottom, List<int> destination, HashSet<int> dedupScratch) {
		destination.Clear();
		dedupScratch.Clear();
		int bandCount = BandCount;
		if (Tiles.Length == 0 || bandCount == 0 || docBottom < 0.0) {
			return;
		}

		int firstBand = Math.Max(0, (int)Math.Floor(docTop / BandHeight));
		int lastBand = Math.Min(bandCount - 1, (int)Math.Floor(docBottom / BandHeight));
		for (int b = firstBand; b <= lastBand; b++) {
			ReadOnlySpan<int> bucket = GetBandSpan(b);
			for (int i = 0; i < bucket.Length; i++) {
				int idx = bucket[i];
				if (!dedupScratch.Add(idx)) {
					continue;
				}
				ref readonly WaterfallTileLayout tile = ref Tiles[idx];
				if (tile.IsVisible && tile.Bounds.Bottom >= docTop && tile.Bounds.Top <= docBottom) {
					destination.Add(idx);
				}
			}
		}
		destination.Sort();
	}

	public void CollectIntersectingTiles(Rect docRect, bool[] hitMask) =>
		CollectIntersectingTiles(docRect, hitMask, out _, out _);

	public void CollectIntersectingTiles(Rect docRect, bool[] hitMask, out int hitMinIndex, out int hitMaxIndex) {
		hitMinIndex = -1;
		hitMaxIndex = -1;
		int bandCount = BandCount;
		if (Tiles.Length == 0 || bandCount == 0 || hitMask.Length < Tiles.Length) {
			return;
		}
		if (docRect.Width <= 0.0 && docRect.Height <= 0.0) {
			return;
		}

		int firstBand = Math.Max(0, (int)Math.Floor(docRect.Top / BandHeight));
		int lastBand = Math.Min(bandCount - 1, (int)Math.Floor(docRect.Bottom / BandHeight));
		for (int b = firstBand; b <= lastBand; b++) {
			ReadOnlySpan<int> bucket = GetBandSpan(b);
			for (int i = 0; i < bucket.Length; i++) {
				int idx = bucket[i];
				if (hitMask[idx]) {
					continue;
				}
				ref readonly WaterfallTileLayout tile = ref Tiles[idx];
				if (tile.IsVisible && tile.Bounds.IntersectsWith(docRect)) {
					hitMask[idx] = true;
					if (hitMinIndex < 0 || idx < hitMinIndex) {
						hitMinIndex = idx;
					}
					if (idx > hitMaxIndex) {
						hitMaxIndex = idx;
					}
				}
			}
		}
	}

	/// <summary>
	/// 查找视口顶边附近的首个可见卡片索引，供图片异步解码触发布局重排时保持视口滚动锚点不跳动。
	/// </summary>
	public int FindTopVisibleAnchorIndex(double docTop) {
		int bandCount = BandCount;
		if (Tiles.Length == 0 || bandCount == 0) {
			return -1;
		}
		int startBand = Math.Clamp((int)Math.Floor(Math.Max(0.0, docTop) / BandHeight), 0, bandCount - 1);
		int bestIdx = -1;
		double bestDist = double.MaxValue;
		for (int b = startBand; b < bandCount; b++) {
			ReadOnlySpan<int> bucket = GetBandSpan(b);
			for (int i = 0; i < bucket.Length; i++) {
				int idx = bucket[i];
				ref readonly WaterfallTileLayout tile = ref Tiles[idx];
				if (!tile.IsVisible || tile.Bounds.Bottom < docTop) {
					continue;
				}
				double dist = Math.Abs(tile.Bounds.Top - docTop);
				if (dist < bestDist || (Math.Abs(dist - bestDist) < 0.5 && (bestIdx < 0 || idx < bestIdx))) {
					bestDist = dist;
					bestIdx = idx;
				}
			}
			if (bestIdx >= 0) {
				break;
			}
		}
		return bestIdx;
	}

	/// <summary>
	/// 捕获当前滚动视口顶边的可逆逻辑锚点（同时覆盖分组标题头、折叠分组及跨行卡片比例）。
	/// </summary>
	public WaterfallScrollAnchor CaptureScrollAnchor(double verticalOffset, double layoutWidth) {
		double clampedDocTop = Math.Max(0.0, verticalOffset);
		if (clampedDocTop <= 1.0 || Tiles.Length == 0) {
			return WaterfallScrollAnchor.AtTop;
		}

		if (HasGroups) {
			int g = FindFirstVisibleGroupIndex(clampedDocTop);
			if ((uint)g < (uint)GroupMetrics.Length) {
				ref readonly WaterfallGroupMetric gm = ref GroupMetrics[g];
				if (clampedDocTop <= gm.CardsTop + 1.0 || gm.IsCollapsed || gm.Count <= 0) {
					return new WaterfallScrollAnchor(
						Kind: WaterfallAnchorKind.GroupHeader,
						TargetIndex: g,
						OffsetOrRatio: clampedDocTop - gm.HeaderTop,
						ReferenceLayoutWidth: layoutWidth,
						ReferenceVerticalOffset: clampedDocTop
					);
				}
			}
		}

		int bandCount = BandCount;
		if (bandCount > 0) {
			int startBand = Math.Clamp((int)Math.Floor(clampedDocTop / BandHeight), 0, bandCount - 1);
			int bestStraddleIdx = -1;
			double bestStraddleDelta = double.MaxValue;
			int bestUpcomingIdx = -1;
			double bestUpcomingTop = double.MaxValue;

			for (int b = startBand; b < bandCount; b++) {
				ReadOnlySpan<int> bucket = GetBandSpan(b);
				for (int i = 0; i < bucket.Length; i++) {
					int idx = bucket[i];
					ref readonly WaterfallTileLayout tile = ref Tiles[idx];
					if (!tile.IsVisible || tile.Bounds.Bottom <= clampedDocTop + 0.5) {
						continue;
					}

					if (tile.Bounds.Top <= clampedDocTop + 0.5) {
						double delta = Math.Max(0.0, clampedDocTop - tile.Bounds.Top);
						if (delta < bestStraddleDelta - 0.5
							|| (Math.Abs(delta - bestStraddleDelta) <= 0.5 && (bestStraddleIdx < 0 || idx < bestStraddleIdx))) {
							bestStraddleDelta = delta;
							bestStraddleIdx = idx;
						}
					} else if (tile.Bounds.Top < bestUpcomingTop - 0.5
						|| (Math.Abs(tile.Bounds.Top - bestUpcomingTop) <= 0.5 && (bestUpcomingIdx < 0 || idx < bestUpcomingIdx))) {
						bestUpcomingTop = tile.Bounds.Top;
						bestUpcomingIdx = idx;
					}
				}

				if (bestStraddleIdx >= 0) {
					break;
				}
				if (bestUpcomingIdx >= 0 && ((b + 1) * BandHeight) > bestUpcomingTop) {
					break;
				}
			}

			if (bestStraddleIdx >= 0) {
				ref readonly WaterfallTileLayout st = ref Tiles[bestStraddleIdx];
				double ratio = Math.Clamp((clampedDocTop - st.Bounds.Top) / Math.Max(1.0, st.Bounds.Height), 0.0, 1.0);
				return new WaterfallScrollAnchor(
					Kind: WaterfallAnchorKind.TileRatio,
					TargetIndex: bestStraddleIdx,
					OffsetOrRatio: ratio,
					ReferenceLayoutWidth: layoutWidth,
					ReferenceVerticalOffset: clampedDocTop
				);
			}

			if (bestUpcomingIdx >= 0) {
				ref readonly WaterfallTileLayout ut = ref Tiles[bestUpcomingIdx];
				return new WaterfallScrollAnchor(
					Kind: WaterfallAnchorKind.TileLeadGap,
					TargetIndex: bestUpcomingIdx,
					OffsetOrRatio: clampedDocTop - ut.Bounds.Top,
					ReferenceLayoutWidth: layoutWidth,
					ReferenceVerticalOffset: clampedDocTop
				);
			}
		}

		if (HasGroups && GroupMetrics.Length > 0) {
			int lastG = GroupMetrics.Length - 1;
			return new WaterfallScrollAnchor(
				Kind: WaterfallAnchorKind.GroupHeader,
				TargetIndex: lastG,
				OffsetOrRatio: clampedDocTop - GroupMetrics[lastG].HeaderTop,
				ReferenceLayoutWidth: layoutWidth,
				ReferenceVerticalOffset: clampedDocTop
			);
		}

		int lastVis = FindLastVisibleIndex();
		if (lastVis >= 0) {
			ref readonly WaterfallTileLayout lt = ref Tiles[lastVis];
			double ratio = Math.Clamp((clampedDocTop - lt.Bounds.Top) / Math.Max(1.0, lt.Bounds.Height), 0.0, 1.0);
			return new WaterfallScrollAnchor(
				Kind: WaterfallAnchorKind.TileRatio,
				TargetIndex: lastVis,
				OffsetOrRatio: ratio,
				ReferenceLayoutWidth: layoutWidth,
				ReferenceVerticalOffset: clampedDocTop
			);
		}

		return WaterfallScrollAnchor.AtTop;
	}

	/// <summary>
	/// 在新视口宽度下根据逻辑滚动锚点还原纵向偏移；当宽度回到基准宽度且卡片结构未变时，精确还原至 0.00px 原始偏移。
	/// </summary>
	public double ResolveAnchoredVerticalOffset(
		in WaterfallScrollAnchor anchor,
		double newLayoutWidth,
		double viewportHeight,
		bool allowExactWidthShortcut
	) {
		double maxV = Math.Max(0.0, TotalExtentHeight - Math.Max(0.0, viewportHeight));
		if (!anchor.IsValid || anchor.Kind == WaterfallAnchorKind.Top) {
			return 0.0;
		}

		if (allowExactWidthShortcut
			&& anchor.ReferenceLayoutWidth > 0.0
			&& Math.Abs(newLayoutWidth - anchor.ReferenceLayoutWidth) < 0.75) {
			return Math.Clamp(anchor.ReferenceVerticalOffset, 0.0, maxV);
		}

		if (anchor.Kind == WaterfallAnchorKind.GroupHeader && (uint)anchor.TargetIndex < (uint)GroupMetrics.Length) {
			double hdrTarget = GroupMetrics[anchor.TargetIndex].HeaderTop + anchor.OffsetOrRatio;
			return Math.Clamp(hdrTarget, 0.0, maxV);
		}

		if (anchor.Kind is WaterfallAnchorKind.TileRatio or WaterfallAnchorKind.TileLeadGap
			&& (uint)anchor.TargetIndex < (uint)Tiles.Length) {
			ref readonly WaterfallTileLayout tile = ref Tiles[anchor.TargetIndex];
			if (tile.IsVisible) {
				double rawTarget = anchor.Kind == WaterfallAnchorKind.TileRatio
					? (tile.Bounds.Top + (anchor.OffsetOrRatio * tile.Bounds.Height))
					: (tile.Bounds.Top + anchor.OffsetOrRatio);
				return Math.Clamp(rawTarget, 0.0, maxV);
			}
			if (HasGroups && (uint)tile.GroupIndex < (uint)GroupMetrics.Length) {
				return Math.Clamp(GroupMetrics[tile.GroupIndex].HeaderTop, 0.0, maxV);
			}
		}

		return Math.Clamp(anchor.ReferenceVerticalOffset, 0.0, maxV);
	}

	public int FindNavigationTarget(
		int currentIndex,
		WaterfallNavDirection direction,
		double viewportHeight,
		ref double preferredAnchorX
	) {
		if (Tiles.Length == 0) {
			return -1;
		}

		if (direction == WaterfallNavDirection.Home) {
			int first = FindFirstVisibleIndex();
			if (first >= 0) {
				preferredAnchorX = Tiles[first].CenterX;
			}
			return first;
		}

		if (direction == WaterfallNavDirection.End) {
			int last = FindLastVisibleIndex();
			if (last >= 0) {
				preferredAnchorX = Tiles[last].CenterX;
			}
			return last;
		}

		if ((uint)currentIndex >= (uint)Tiles.Length || !Tiles[currentIndex].IsVisible) {
			int fallback = FindFirstVisibleIndex();
			if (fallback >= 0) {
				preferredAnchorX = Tiles[fallback].CenterX;
			}
			return fallback;
		}

		ref readonly WaterfallTileLayout cur = ref Tiles[currentIndex];
		if (double.IsNaN(preferredAnchorX) || preferredAnchorX <= 0.0) {
			preferredAnchorX = cur.CenterX;
		}

		if (direction is WaterfallNavDirection.PageUp or WaterfallNavDirection.PageDown) {
			double step = Math.Max(120.0, viewportHeight * 0.85);
			double targetY = direction == WaterfallNavDirection.PageDown
				? cur.CenterY + step
				: Math.Max(0.0, cur.CenterY - step);
			int pageTarget = FindClosestTileNearPoint(preferredAnchorX, targetY, direction == WaterfallNavDirection.PageDown ? 1 : -1, currentIndex);
			return pageTarget >= 0 ? pageTarget : currentIndex;
		}

		if (Orientation == WaterfallOrientation.Horizontal) {
			switch (direction) {
				case WaterfallNavDirection.Left: {
					int prev = FindPreviousVisibleIndex(currentIndex);
					if (prev >= 0) {
						preferredAnchorX = Tiles[prev].CenterX;
						return prev;
					}
					return currentIndex;
				}
				case WaterfallNavDirection.Right: {
					int next = FindNextVisibleIndex(currentIndex);
					if (next >= 0) {
						preferredAnchorX = Tiles[next].CenterX;
						return next;
					}
					return currentIndex;
				}
				case WaterfallNavDirection.Up:
					return FindHorizontalAdjacentRowTarget(currentIndex, goingDown: false, preferredAnchorX);
				case WaterfallNavDirection.Down:
					return FindHorizontalAdjacentRowTarget(currentIndex, goingDown: true, preferredAnchorX);
			}
		} else {
			switch (direction) {
				case WaterfallNavDirection.Up: {
					int up = FindVerticalSameColumnTarget(currentIndex, goingDown: false, preferredAnchorX);
					return up >= 0 ? up : currentIndex;
				}
				case WaterfallNavDirection.Down: {
					int down = FindVerticalSameColumnTarget(currentIndex, goingDown: true, preferredAnchorX);
					return down >= 0 ? down : currentIndex;
				}
				case WaterfallNavDirection.Left: {
					int left = FindVerticalAdjacentColumnTarget(currentIndex, goingRight: false);
					if (left >= 0) {
						preferredAnchorX = Tiles[left].CenterX;
						return left;
					}
					return currentIndex;
				}
				case WaterfallNavDirection.Right: {
					int right = FindVerticalAdjacentColumnTarget(currentIndex, goingRight: true);
					if (right >= 0) {
						preferredAnchorX = Tiles[right].CenterX;
						return right;
					}
					return currentIndex;
				}
			}
		}

		return currentIndex;
	}

	private int FindFirstVisibleIndex() {
		for (int i = 0; i < Tiles.Length; i++) {
			if (Tiles[i].IsVisible) {
				return i;
			}
		}
		return -1;
	}

	private int FindLastVisibleIndex() {
		for (int i = Tiles.Length - 1; i >= 0; i--) {
			if (Tiles[i].IsVisible) {
				return i;
			}
		}
		return -1;
	}

	private int FindPreviousVisibleIndex(int fromIndex) {
		for (int i = fromIndex - 1; i >= 0; i--) {
			if (Tiles[i].IsVisible) {
				return i;
			}
		}
		return -1;
	}

	private int FindNextVisibleIndex(int fromIndex) {
		for (int i = fromIndex + 1; i < Tiles.Length; i++) {
			if (Tiles[i].IsVisible) {
				return i;
			}
		}
		return -1;
	}

	private int FindHorizontalAdjacentRowTarget(int currentIndex, bool goingDown, double anchorX) {
		ref readonly WaterfallTileLayout cur = ref Tiles[currentIndex];
		int targetRowLane = -1;
		int bestIdx = currentIndex;
		double bestDx = double.MaxValue;

		if (goingDown) {
			for (int i = currentIndex + 1; i < Tiles.Length; i++) {
				ref readonly WaterfallTileLayout t = ref Tiles[i];
				if (!t.IsVisible || (t.GroupIndex == cur.GroupIndex && t.LaneIndex == cur.LaneIndex)) {
					continue;
				}
				if (targetRowLane < 0) {
					targetRowLane = t.LaneIndex;
				} else if (t.LaneIndex != targetRowLane) {
					break;
				}
				double dx = Math.Abs(t.CenterX - anchorX);
				if (dx < bestDx) {
					bestDx = dx;
					bestIdx = i;
				}
			}
		} else {
			for (int i = currentIndex - 1; i >= 0; i--) {
				ref readonly WaterfallTileLayout t = ref Tiles[i];
				if (!t.IsVisible || (t.GroupIndex == cur.GroupIndex && t.LaneIndex == cur.LaneIndex)) {
					continue;
				}
				if (targetRowLane < 0) {
					targetRowLane = t.LaneIndex;
				} else if (t.LaneIndex != targetRowLane) {
					break;
				}
				double dx = Math.Abs(t.CenterX - anchorX);
				if (dx < bestDx) {
					bestDx = dx;
					bestIdx = i;
				}
			}
		}

		return bestIdx;
	}

	private int FindVerticalSameColumnTarget(int currentIndex, bool goingDown, double anchorX) {
		ref readonly WaterfallTileLayout cur = ref Tiles[currentIndex];
		// 1. 优先在同分组、同列中查找紧邻的下一张或上一张
		int bestSameCol = -1;
		double bestSameColDist = double.MaxValue;
		if (goingDown) {
			for (int i = currentIndex + 1; i < Tiles.Length; i++) {
				ref readonly WaterfallTileLayout t = ref Tiles[i];
				if (!t.IsVisible) {
					continue;
				}
				if (t.GroupIndex != cur.GroupIndex) {
					break;
				}
				if (t.LaneIndex == cur.LaneIndex && t.Bounds.Top >= cur.Bounds.Bottom - 0.5) {
					double d = t.Bounds.Top - cur.Bounds.Bottom;
					if (d < bestSameColDist) {
						bestSameColDist = d;
						bestSameCol = i;
						break;
					}
				}
			}
		} else {
			for (int i = currentIndex - 1; i >= 0; i--) {
				ref readonly WaterfallTileLayout t = ref Tiles[i];
				if (!t.IsVisible) {
					continue;
				}
				if (t.GroupIndex != cur.GroupIndex) {
					break;
				}
				if (t.LaneIndex == cur.LaneIndex && t.Bounds.Bottom <= cur.Bounds.Top + 0.5) {
					double d = cur.Bounds.Top - t.Bounds.Bottom;
					if (d < bestSameColDist) {
						bestSameColDist = d;
						bestSameCol = i;
						break;
					}
				}
			}
		}

		if (bestSameCol >= 0) {
			return bestSameCol;
		}

		// 2. 跨分组时寻找相邻可见分组中最靠近当前列 X 的顶/底卡片
		int bestCrossGroup = -1;
		double bestScore = double.MaxValue;
		if (goingDown) {
			int nextGroup = -1;
			for (int i = currentIndex + 1; i < Tiles.Length; i++) {
				ref readonly WaterfallTileLayout t = ref Tiles[i];
				if (!t.IsVisible || t.GroupIndex == cur.GroupIndex) {
					continue;
				}
				if (nextGroup < 0) {
					nextGroup = t.GroupIndex;
				} else if (t.GroupIndex != nextGroup) {
					break;
				}
				if (t.OrderInLane == 0) {
					double score = Math.Abs(t.CenterX - anchorX);
					if (score < bestScore) {
						bestScore = score;
						bestCrossGroup = i;
					}
				}
			}
		} else {
			int prevGroup = -1;
			for (int i = currentIndex - 1; i >= 0; i--) {
				ref readonly WaterfallTileLayout t = ref Tiles[i];
				if (!t.IsVisible || t.GroupIndex == cur.GroupIndex) {
					continue;
				}
				if (prevGroup < 0) {
					prevGroup = t.GroupIndex;
				} else if (t.GroupIndex != prevGroup) {
					break;
				}
				double score = Math.Abs(t.CenterX - anchorX) + (Math.Max(0.0, cur.Bounds.Top - t.Bounds.Bottom) * 0.15);
				if (score < bestScore) {
					bestScore = score;
					bestCrossGroup = i;
				}
			}
		}

		return bestCrossGroup;
	}

	private int FindVerticalAdjacentColumnTarget(int currentIndex, bool goingRight) {
		ref readonly WaterfallTileLayout cur = ref Tiles[currentIndex];
		int targetCol = goingRight ? (cur.LaneIndex + 1) : (cur.LaneIndex - 1);
		if (targetCol < 0 || targetCol >= ColumnCount) {
			return -1;
		}

		int searchStart = 0;
		int searchEnd = Tiles.Length - 1;
		if (HasGroups && (uint)cur.GroupIndex < (uint)GroupMetrics.Length) {
			ref readonly WaterfallGroupMetric gm = ref GroupMetrics[cur.GroupIndex];
			searchStart = gm.StartIndex;
			searchEnd = Math.Min(Tiles.Length - 1, gm.StartIndex + gm.Count - 1);
		}

		int bestIdx = -1;
		double bestDy = double.MaxValue;
		double curCy = cur.CenterY;
		for (int i = searchStart; i <= searchEnd; i++) {
			ref readonly WaterfallTileLayout t = ref Tiles[i];
			if (!t.IsVisible || t.LaneIndex != targetCol) {
				continue;
			}
			double dy = Math.Abs(t.CenterY - curCy);
			if (dy < bestDy) {
				bestDy = dy;
				bestIdx = i;
			}
		}
		return bestIdx;
	}

	private int FindClosestTileNearPoint(double targetX, double targetY, int directionSign, int currentIndex) {
		int bandCount = BandCount;
		if (bandCount == 0) {
			return currentIndex;
		}
		int centerBand = Math.Clamp((int)Math.Floor(targetY / BandHeight), 0, bandCount - 1);
		int minBand = Math.Max(0, centerBand - 2);
		int maxBand = Math.Min(bandCount - 1, centerBand + 2);

		int bestIdx = -1;
		double bestDist = double.MaxValue;
		double curY = Tiles[currentIndex].CenterY;
		for (int b = minBand; b <= maxBand; b++) {
			ReadOnlySpan<int> bucket = GetBandSpan(b);
			for (int i = 0; i < bucket.Length; i++) {
				int idx = bucket[i];
				ref readonly WaterfallTileLayout t = ref Tiles[idx];
				if (!t.IsVisible) {
					continue;
				}
				if (directionSign > 0 && t.CenterY <= curY + 1.0) {
					continue;
				}
				if (directionSign < 0 && t.CenterY >= curY - 1.0) {
					continue;
				}
				double dx = t.CenterX - targetX;
				double dy = t.CenterY - targetY;
				double dist = (dy * dy) + (dx * dx * 0.65);
				if (dist < bestDist) {
					bestDist = dist;
					bestIdx = idx;
				}
			}
		}
		if (bestIdx >= 0) {
			return bestIdx;
		}
		return directionSign > 0 ? FindLastVisibleIndex() : FindFirstVisibleIndex();
	}
}

/// <summary>
/// 瀑布流双模式（横向等高齐边 Justified + 纵向等宽错落 Masonry）布局求解器。
/// </summary>
public static class WaterfallLayoutEngine {
	public const double MinHorizontalAspectRatio = 0.35;
	public const double MaxHorizontalAspectRatio = 3.20;
	public const double MinVerticalAspectRatio = 0.32;
	public const double MaxVerticalAspectRatio = 2.80;

	public static double ClampAspectRatio(double rawRatio, WaterfallOrientation orientation) {
		if (!double.IsFinite(rawRatio) || rawRatio <= 0.0) {
			return 1.0;
		}
		return orientation == WaterfallOrientation.Horizontal
			? Math.Clamp(rawRatio, MinHorizontalAspectRatio, MaxHorizontalAspectRatio)
			: Math.Clamp(rawRatio, MinVerticalAspectRatio, MaxVerticalAspectRatio);
	}

	public static WaterfallLayoutSnapshot Build(
		int itemCount,
		ReadOnlySpan<double> aspectRatios,
		FileEntryGroupSection[]? groupSections,
		in WaterfallLayoutParameters p
	) {
		if (itemCount <= 0) {
			return WaterfallLayoutSnapshot.Empty;
		}

		double outer = Math.Max(0.0, p.OuterPadding);
		double gap = Math.Max(2.0, p.Gap);
		double baseSize = Math.Clamp(p.BaseSize, WaterfallViewLimits.MinBaseSize, WaterfallViewLimits.MaxBaseSize);
		double availW = Math.Max(96.0, p.ViewportWidth - (outer * 2.0));
		double footerH = Math.Max(0.0, p.FooterHeight);
		double groupHeaderH = Math.Max(20.0, p.GroupHeaderHeight);

		WaterfallTileLayout[] tiles = new WaterfallTileLayout[itemCount];
		bool hasGroups = groupSections is { Length: > 0 };
		WaterfallGroupMetric[] groupMetrics = hasGroups ? new WaterfallGroupMetric[groupSections!.Length] : [];

		int globalRowLane = 0;
		int colCount = p.Orientation == WaterfallOrientation.Vertical
			? Math.Max(1, (int)Math.Floor((availW + gap) / (baseSize + gap)))
			: 1;
		double verticalColW = p.Orientation == WaterfallOrientation.Vertical
			? Math.Max(64.0, (availW - ((colCount - 1) * gap)) / colCount)
			: baseSize;

		double cursorY = hasGroups ? 6.0 : outer;

		if (!hasGroups) {
			if (p.Orientation == WaterfallOrientation.Horizontal) {
				cursorY = LayoutHorizontalRange(
					tiles,
					aspectRatios,
					startIndex: 0,
					count: itemCount,
					groupIndex: -1,
					startY: cursorY,
					outer: outer,
					availW: availW,
					gap: gap,
					targetRowImageH: baseSize,
					footerH: footerH,
					ref globalRowLane
				);
			} else {
				cursorY = LayoutVerticalRange(
					tiles,
					aspectRatios,
					startIndex: 0,
					count: itemCount,
					groupIndex: -1,
					startY: cursorY,
					outer: outer,
					colCount: colCount,
					colW: verticalColW,
					gap: gap,
					footerH: footerH
				);
			}
			cursorY += outer;
		} else {
			for (int g = 0; g < groupSections!.Length; g++) {
				ref readonly FileEntryGroupSection sec = ref groupSections[g];
				double hdrTop = cursorY;
				double hdrBottom = hdrTop + groupHeaderH;
				int safeStart = Math.Clamp(sec.StartIndex, 0, itemCount);
				int safeCount = Math.Clamp(sec.Count, 0, itemCount - safeStart);

				double cardsTop = (!sec.IsCollapsed && safeCount > 0) ? (hdrBottom + 4.0) : hdrBottom;
				double cardsBottom = cardsTop;

				if (!sec.IsCollapsed && safeCount > 0) {
					if (p.Orientation == WaterfallOrientation.Horizontal) {
						cardsBottom = LayoutHorizontalRange(
							tiles,
							aspectRatios,
							startIndex: safeStart,
							count: safeCount,
							groupIndex: g,
							startY: cardsTop,
							outer: outer,
							availW: availW,
							gap: gap,
							targetRowImageH: baseSize,
							footerH: footerH,
							ref globalRowLane
						);
					} else {
						cardsBottom = LayoutVerticalRange(
							tiles,
							aspectRatios,
							startIndex: safeStart,
							count: safeCount,
							groupIndex: g,
							startY: cardsTop,
							outer: outer,
							colCount: colCount,
							colW: verticalColW,
							gap: gap,
							footerH: footerH
						);
					}
				} else {
					for (int k = 0; k < safeCount; k++) {
						int idx = safeStart + k;
						tiles[idx] = new WaterfallTileLayout(
							ItemIndex: idx,
							Bounds: new Rect(outer, hdrTop, 0.0, 0.0),
							ImageBounds: default,
							GroupIndex: g,
							LaneIndex: -1,
							OrderInLane: 0,
							IsVisible: false
						);
					}
				}

				groupMetrics[g] = new WaterfallGroupMetric(
					GroupIndex: g,
					HeaderTop: hdrTop,
					HeaderBottom: hdrBottom,
					CardsTop: cardsTop,
					CardsBottom: cardsBottom,
					StartIndex: safeStart,
					Count: safeCount,
					IsCollapsed: sec.IsCollapsed
				);

				cursorY = cardsBottom + (sec.IsCollapsed ? 4.0 : 12.0);
			}
			cursorY += outer;
		}

		(int[] bandOffsets, int[] bandItems) = BuildSpatialBands(tiles, cursorY);
		return new WaterfallLayoutSnapshot(
			tiles: tiles,
			groupMetrics: groupMetrics,
			bandOffsets: bandOffsets,
			bandItems: bandItems,
			totalExtentHeight: cursorY,
			columnCount: colCount,
			orientation: p.Orientation
		);
	}

	private static double LayoutHorizontalRange(
		WaterfallTileLayout[] tiles,
		ReadOnlySpan<double> aspectRatios,
		int startIndex,
		int count,
		int groupIndex,
		double startY,
		double outer,
		double availW,
		double gap,
		double targetRowImageH,
		double footerH,
		ref int globalRowLane
	) {
		if (count <= 0) {
			return startY;
		}

		double minRowH = Math.Max(64.0, targetRowImageH * 0.58);
		double maxRowH = targetRowImageH * 1.50;
		double y = startY;
		int rowStart = startIndex;
		int endExclusive = startIndex + count;
		double sumRatio = 0.0;

		for (int i = startIndex; i < endExclusive; i++) {
			double r = ClampAspectRatio(i < aspectRatios.Length ? aspectRatios[i] : 1.0, WaterfallOrientation.Horizontal);
			double prevSum = sumRatio;
			sumRatio += r;
			int n = i - rowStart + 1;
			double rowTotalGap = (n - 1) * gap;
			double naturalRowW = (sumRatio * targetRowImageH) + rowTotalGap;

			if (naturalRowW >= availW) {
				int commitEndExclusive = i + 1;
				double commitSumRatio = sumRatio;

				if (n > 1) {
					double hWith = (availW - rowTotalGap) / sumRatio;
					double hWithout = (availW - ((n - 2) * gap)) / prevSum;
					if (hWithout <= maxRowH && Math.Abs(hWithout - targetRowImageH) < Math.Abs(hWith - targetRowImageH)) {
						commitEndExclusive = i;
						commitSumRatio = prevSum;
					}
				}

				int commitCount = commitEndExclusive - rowStart;
				double usableW = Math.Max(32.0, availW - ((commitCount - 1) * gap));
				double rowImgH = Math.Round(Math.Clamp(usableW / Math.Max(0.1, commitSumRatio), minRowH, maxRowH));
				CommitHorizontalRow(
					tiles,
					aspectRatios,
					rowStart,
					commitCount,
					groupIndex,
					globalRowLane++,
					outer,
					availW,
					gap,
					y,
					rowImgH,
					footerH,
					justifyFullWidth: true
				);

				y += rowImgH + footerH + gap;
				rowStart = commitEndExclusive;
				sumRatio = 0.0;
				if (commitEndExclusive == i) {
					// 当前项留给下一行重新计入
					i--;
				}
			}
		}

		// 末尾不足一整行的尾行：接近满宽时对齐铺满，否则按目标行高自然左对齐，避免单张孤图被强拉变形
		int remCount = endExclusive - rowStart;
		if (remCount > 0) {
			double remGap = (remCount - 1) * gap;
			double remNaturalW = (sumRatio * targetRowImageH) + remGap;
			bool justifyTail = remNaturalW >= (availW * 0.82);
			double rowImgH = justifyTail
				? Math.Round(Math.Clamp((availW - remGap) / Math.Max(0.1, sumRatio), minRowH, maxRowH))
				: Math.Round(targetRowImageH);

			CommitHorizontalRow(
				tiles,
				aspectRatios,
				rowStart,
				remCount,
				groupIndex,
				globalRowLane++,
				outer,
				availW,
				gap,
				y,
				rowImgH,
				footerH,
				justifyFullWidth: justifyTail
			);
			y += rowImgH + footerH;
		} else if (y > startY) {
			y -= gap;
		}

		return y;
	}

	private static void CommitHorizontalRow(
		WaterfallTileLayout[] tiles,
		ReadOnlySpan<double> aspectRatios,
		int rowStart,
		int rowCount,
		int groupIndex,
		int laneIndex,
		double outer,
		double availW,
		double gap,
		double rowTop,
		double rowImageH,
		double footerH,
		bool justifyFullWidth
	) {
		double totalGap = (rowCount - 1) * gap;
		double usableW = Math.Max(32.0, availW - totalGap);
		double sumRatio = 0.0;
		for (int k = 0; k < rowCount; k++) {
			int idx = rowStart + k;
			sumRatio += ClampAspectRatio(idx < aspectRatios.Length ? aspectRatios[idx] : 1.0, WaterfallOrientation.Horizontal);
		}
		sumRatio = Math.Max(0.1, sumRatio);

		double x = outer;
		double rowRightEdge = outer + availW;
		double cardH = rowImageH + footerH;

		for (int k = 0; k < rowCount; k++) {
			int idx = rowStart + k;
			double r = ClampAspectRatio(idx < aspectRatios.Length ? aspectRatios[idx] : 1.0, WaterfallOrientation.Horizontal);
			double w;
			if (justifyFullWidth) {
				w = (k == rowCount - 1)
					? Math.Max(24.0, rowRightEdge - x)
					: Math.Max(24.0, Math.Round((r / sumRatio) * usableW));
			} else {
				w = Math.Max(24.0, Math.Round(r * rowImageH));
				if (x + w > rowRightEdge) {
					w = Math.Max(24.0, rowRightEdge - x);
				}
			}

			Rect bounds = new(x, rowTop, w, cardH);
			Rect imgBounds = new(x, rowTop, w, rowImageH);
			tiles[idx] = new WaterfallTileLayout(
				ItemIndex: idx,
				Bounds: bounds,
				ImageBounds: imgBounds,
				GroupIndex: groupIndex,
				LaneIndex: laneIndex,
				OrderInLane: k,
				IsVisible: true
			);
			x += w + gap;
		}
	}

	private static double LayoutVerticalRange(
		WaterfallTileLayout[] tiles,
		ReadOnlySpan<double> aspectRatios,
		int startIndex,
		int count,
		int groupIndex,
		double startY,
		double outer,
		int colCount,
		double colW,
		double gap,
		double footerH
	) {
		if (count <= 0) {
			return startY;
		}

		double[] colBottom = new double[colCount];
		int[] colOrderCounts = new int[colCount];
		for (int c = 0; c < colCount; c++) {
			colBottom[c] = startY;
		}

		double minTileImgH = Math.Max(60.0, Math.Round(colW * 0.36));
		double maxTileImgH = Math.Round(colW * 2.90);
		int endExclusive = startIndex + count;

		for (int i = startIndex; i < endExclusive; i++) {
			int bestCol = 0;
			double minY = colBottom[0];
			for (int c = 1; c < colCount; c++) {
				if (colBottom[c] < minY - 0.5) {
					minY = colBottom[c];
					bestCol = c;
				}
			}

			double r = ClampAspectRatio(i < aspectRatios.Length ? aspectRatios[i] : 1.0, WaterfallOrientation.Vertical);
			double imgH = Math.Round(Math.Clamp(colW / r, minTileImgH, maxTileImgH));
			double cardH = imgH + footerH;
			double x = outer + (bestCol * (colW + gap));
			double y = colBottom[bestCol];

			Rect bounds = new(x, y, colW, cardH);
			Rect imgBounds = new(x, y, colW, imgH);
			tiles[i] = new WaterfallTileLayout(
				ItemIndex: i,
				Bounds: bounds,
				ImageBounds: imgBounds,
				GroupIndex: groupIndex,
				LaneIndex: bestCol,
				OrderInLane: colOrderCounts[bestCol]++,
				IsVisible: true
			);

			colBottom[bestCol] = y + cardH + gap;
		}

		double maxBottom = startY;
		for (int c = 0; c < colCount; c++) {
			double effective = colOrderCounts[c] > 0 ? (colBottom[c] - gap) : startY;
			if (effective > maxBottom) {
				maxBottom = effective;
			}
		}
		return maxBottom;
	}

	private static (int[] BandOffsets, int[] BandItems) BuildSpatialBands(WaterfallTileLayout[] tiles, double totalExtentHeight) {
		int bandCount = Math.Max(1, (int)Math.Ceiling(Math.Max(1.0, totalExtentHeight) / WaterfallLayoutSnapshot.BandHeight));
		int[] bandOffsets = new int[bandCount + 1];

		for (int i = 0; i < tiles.Length; i++) {
			ref readonly WaterfallTileLayout tile = ref tiles[i];
			if (!tile.IsVisible || tile.Bounds.Height <= 0.0) {
				continue;
			}
			int b0 = Math.Clamp((int)Math.Floor(tile.Bounds.Top / WaterfallLayoutSnapshot.BandHeight), 0, bandCount - 1);
			int b1 = Math.Clamp((int)Math.Floor(tile.Bounds.Bottom / WaterfallLayoutSnapshot.BandHeight), 0, bandCount - 1);
			for (int b = b0; b <= b1; b++) {
				bandOffsets[b + 1]++;
			}
		}

		for (int b = 1; b <= bandCount; b++) {
			bandOffsets[b] += bandOffsets[b - 1];
		}

		int totalRefs = bandOffsets[bandCount];
		if (totalRefs == 0) {
			return (bandOffsets, []);
		}

		int[] bandItems = new int[totalRefs];
		int[] writeCursors = new int[bandCount];
		Array.Copy(bandOffsets, 0, writeCursors, 0, bandCount);

		for (int i = 0; i < tiles.Length; i++) {
			ref readonly WaterfallTileLayout tile = ref tiles[i];
			if (!tile.IsVisible || tile.Bounds.Height <= 0.0) {
				continue;
			}
			int b0 = Math.Clamp((int)Math.Floor(tile.Bounds.Top / WaterfallLayoutSnapshot.BandHeight), 0, bandCount - 1);
			int b1 = Math.Clamp((int)Math.Floor(tile.Bounds.Bottom / WaterfallLayoutSnapshot.BandHeight), 0, bandCount - 1);
			for (int b = b0; b <= b1; b++) {
				bandItems[writeCursors[b]++] = i;
			}
		}

		return (bandOffsets, bandItems);
	}
}
