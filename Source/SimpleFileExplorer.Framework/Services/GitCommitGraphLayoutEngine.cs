using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.Services;

public sealed record GitGraphEdgeSegment(
	int TopLane,
	int CenterLane,
	int BottomLane,
	int ColorIndex,
	bool HasTop,
	bool HasBottom
);

public sealed record GitCommitGraphNodeLayout(
	int NodeLane,
	int NodeColorIndex,
	int TotalLaneCount,
	bool IsMergeCommit,
	IReadOnlyList<GitGraphEdgeSegment> Edges
);

/// <summary>
/// 轻量拓扑泳道图布局引擎：
/// 将按拓扑序排列的 Git 提交记录映射为每行的泳道列索引、8 色分支配色及上下平滑贝塞尔连线集合。
/// </summary>
public static class GitCommitGraphLayoutEngine {
	public const int PaletteSize = 8;

	public static IReadOnlyList<GitCommitGraphNodeLayout> BuildLayout(
		IReadOnlyList<(string Hash, IReadOnlyList<string> ParentHashes)> commits
	) {
		int count = commits.Count;
		if (count == 0) {
			return [];
		}

		List<string?> activeLanes = [];
		List<int> laneColors = [];
		int nextColor = 0;

		GitCommitGraphNodeLayout[] results = new GitCommitGraphNodeLayout[count];

		int AllocColor() {
			int color = nextColor % PaletteSize;
			nextColor++;
			return color;
		}

		for (int i = 0; i < count; i++) {
			(string hash, IReadOnlyList<string> parents) = commits[i];
			bool isMerge = parents.Count > 1;

			// 1. 查找当前提交所在的所有入边泳道（可能有多条子分支同时指向当前提交）
			List<int> matchingLanes = [];
			for (int l = 0; l < activeLanes.Count; l++) {
				if (string.Equals(activeLanes[l], hash, StringComparison.OrdinalIgnoreCase)) {
					matchingLanes.Add(l);
				}
			}

			int nodeLane;
			int nodeColor;
			if (matchingLanes.Count > 0) {
				nodeLane = matchingLanes[0];
				nodeColor = laneColors[nodeLane];
			} else {
				// 新分支尖端：优先复用空槽，否则新增泳道
				nodeLane = FindFirstEmptyLane(activeLanes);
				nodeColor = AllocColor();
				if (nodeLane < 0) {
					nodeLane = activeLanes.Count;
					activeLanes.Add(hash);
					laneColors.Add(nodeColor);
				} else {
					activeLanes[nodeLane] = hash;
					laneColors[nodeLane] = nodeColor;
				}
			}

			// 记录进入当前行顶部的泳道快照（用于上半段连线）
			int prevLaneCount = activeLanes.Count;
			List<GitGraphEdgeSegment> edges = new(prevLaneCount + 2);

			// 2. 先画出所有直接穿过或汇入当前节点的入边
			for (int l = 0; l < prevLaneCount; l++) {
				string? laneHash = activeLanes[l];
				if (laneHash is null) {
					continue;
				}
				if (string.Equals(laneHash, hash, StringComparison.OrdinalIgnoreCase)) {
					if (matchingLanes.Count > 0 && l != nodeLane) {
						// 多余的汇聚支线弯折进入 nodeLane 后释放
						edges.Add(new GitGraphEdgeSegment(
							TopLane: l,
							CenterLane: nodeLane,
							BottomLane: nodeLane,
							ColorIndex: laneColors[l],
							HasTop: true,
							HasBottom: false
						));
						activeLanes[l] = null;
					} else if (matchingLanes.Count > 0) {
						// 主泳道从顶部直通到节点圆心
						edges.Add(new GitGraphEdgeSegment(
							TopLane: l,
							CenterLane: nodeLane,
							BottomLane: nodeLane,
							ColorIndex: laneColors[l],
							HasTop: true,
							HasBottom: false
						));
					}
				} else {
					// 与当前提交无关的旁路泳道：上下直通
					edges.Add(new GitGraphEdgeSegment(
						TopLane: l,
						CenterLane: l,
						BottomLane: l,
						ColorIndex: laneColors[l],
						HasTop: true,
						HasBottom: true
					));
				}
			}

			// 3. 为父提交分配出口泳道（生成下半段连线）
			if (parents.Count == 0) {
				// 根提交，释放自身泳道
				activeLanes[nodeLane] = null;
			} else {
				string firstParent = parents[0];
				// 检查第一父提交是否已存在于其他泳道中
				int existingFirstParentLane = FindHashLaneExcluding(activeLanes, firstParent, nodeLane);
				if (existingFirstParentLane >= 0) {
					// 第一父提交已有专属泳道，当前节点向其合流后释放 nodeLane
					edges.Add(new GitGraphEdgeSegment(
						TopLane: nodeLane,
						CenterLane: nodeLane,
						BottomLane: existingFirstParentLane,
						ColorIndex: nodeColor,
						HasTop: false,
						HasBottom: true
					));
					activeLanes[nodeLane] = null;
				} else {
					// 延续当前主泳道
					activeLanes[nodeLane] = firstParent;
					edges.Add(new GitGraphEdgeSegment(
						TopLane: nodeLane,
						CenterLane: nodeLane,
						BottomLane: nodeLane,
						ColorIndex: nodeColor,
						HasTop: false,
						HasBottom: true
					));
				}

				// 额外父提交（Merge 提交的第二/第三父分支）
				for (int p = 1; p < parents.Count; p++) {
					string extraParent = parents[p];
					int existingLane = FindHashLaneExcluding(activeLanes, extraParent, -1);
					if (existingLane >= 0) {
						edges.Add(new GitGraphEdgeSegment(
							TopLane: nodeLane,
							CenterLane: nodeLane,
							BottomLane: existingLane,
							ColorIndex: laneColors[existingLane],
							HasTop: false,
							HasBottom: true
						));
					} else {
						int newLane = FindFirstEmptyLane(activeLanes);
						int branchColor = AllocColor();
						if (newLane < 0) {
							newLane = activeLanes.Count;
							activeLanes.Add(extraParent);
							laneColors.Add(branchColor);
						} else {
							activeLanes[newLane] = extraParent;
							laneColors[newLane] = branchColor;
						}
						edges.Add(new GitGraphEdgeSegment(
							TopLane: nodeLane,
							CenterLane: nodeLane,
							BottomLane: newLane,
							ColorIndex: branchColor,
							HasTop: false,
							HasBottom: true
						));
					}
				}
			}

			int maxLaneCount = Math.Max(prevLaneCount, activeLanes.Count);
			// 修剪尾部连续空泳道避免无限变宽
			while (activeLanes.Count > 0 && activeLanes[^1] is null) {
				activeLanes.RemoveAt(activeLanes.Count - 1);
				laneColors.RemoveAt(laneColors.Count - 1);
			}

			results[i] = new GitCommitGraphNodeLayout(
				NodeLane: nodeLane,
				NodeColorIndex: nodeColor,
				TotalLaneCount: Math.Max(1, Math.Max(nodeLane + 1, maxLaneCount)),
				IsMergeCommit: isMerge,
				Edges: edges
			);
		}

		return results;
	}

	private static int FindFirstEmptyLane(List<string?> lanes) {
		for (int i = 0; i < lanes.Count; i++) {
			if (lanes[i] is null) {
				return i;
			}
		}
		return -1;
	}

	private static int FindHashLaneExcluding(List<string?> lanes, string targetHash, int excludeIndex) {
		for (int i = 0; i < lanes.Count; i++) {
			if (i == excludeIndex) {
				continue;
			}
			if (string.Equals(lanes[i], targetHash, StringComparison.OrdinalIgnoreCase)) {
				return i;
			}
		}
		return -1;
	}
}
