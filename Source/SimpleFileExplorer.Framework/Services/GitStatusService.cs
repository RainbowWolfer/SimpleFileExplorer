using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Services;

public enum GitEntryBadgeKind : byte {
	None = 0,
	Untracked = 1,
	Added = 2,
	Deleted = 3,
	Modified = 4,
	Conflicted = 5,
}

public sealed class GitRepositorySnapshot {
	public static GitRepositorySnapshot NotARepository { get; } = new(
		isRepository: false,
		repositoryRoot: string.Empty,
		branchName: string.Empty,
		isDetachedHead: false,
		modifiedCount: 0,
		addedCount: 0,
		deletedCount: 0,
		untrackedCount: 0,
		conflictedCount: 0,
		badgesByPath: []
	);

	private readonly Dictionary<string, GitEntryBadgeKind> badgesByPath;

	public bool IsRepository { get; }

	public string RepositoryRoot { get; }

	public string BranchName { get; }

	public bool IsDetachedHead { get; }

	public int ModifiedCount { get; }

	public int AddedCount { get; }

	public int DeletedCount { get; }

	public int UntrackedCount { get; }

	public int ConflictedCount { get; }

	public int TotalChangedCount => ModifiedCount + AddedCount + DeletedCount + UntrackedCount + ConflictedCount;

	public string StatusBarText {
		get {
			if (!IsRepository) {
				return string.Empty;
			}
			return TotalChangedCount > 0
				? LocalizationManager.Format(nameof(AppStrings.Git_BranchStatusChangesFormat), "{0} ({1} changes)", BranchName, TotalChangedCount)
				: BranchName;
		}
	}

	public GitRepositorySnapshot(
		bool isRepository,
		string repositoryRoot,
		string branchName,
		bool isDetachedHead,
		int modifiedCount,
		int addedCount,
		int deletedCount,
		int untrackedCount,
		int conflictedCount,
		Dictionary<string, GitEntryBadgeKind> badgesByPath
	) {
		IsRepository = isRepository;
		RepositoryRoot = repositoryRoot;
		BranchName = branchName;
		IsDetachedHead = isDetachedHead;
		ModifiedCount = modifiedCount;
		AddedCount = addedCount;
		DeletedCount = deletedCount;
		UntrackedCount = untrackedCount;
		ConflictedCount = conflictedCount;
		this.badgesByPath = badgesByPath;
	}

	public bool TryGetBadge(string? fullPath, out GitEntryBadgeKind badge) {
		if (!IsRepository || string.IsNullOrEmpty(fullPath) || badgesByPath.Count == 0) {
			badge = GitEntryBadgeKind.None;
			return false;
		}

		if (badgesByPath.TryGetValue(fullPath, out badge) && badge != GitEntryBadgeKind.None) {
			return true;
		}

		string normalized = ExplorerLocation.NormalizeLocalPath(fullPath);
		return badgesByPath.TryGetValue(normalized, out badge) && badge != GitEntryBadgeKind.None;
	}
}

public interface IGitStatusService {
	bool TryDiscoverRepositoryFast(string? directoryPath, out string repoRoot, out string branchName, out bool isDetached);

	Task<GitRepositorySnapshot> QueryRepositoryStatusAsync(
		string? directoryPath,
		CancellationToken cancellationToken = default
	);
}

internal static class GitExecutableLocator {
	private static readonly string[] VsEditions = ["Enterprise", "Professional", "Community", "BuildTools", "Preview"];
	private static readonly object SyncRoot = new();
	private static string? cachedExecutablePath;

	public static string ResolveGitExecutable() {
		lock (SyncRoot) {
			if (!string.IsNullOrEmpty(cachedExecutablePath) && File.Exists(cachedExecutablePath)) {
				return cachedExecutablePath;
			}

			string? detected = ProbeGitExecutable();
			cachedExecutablePath = detected;
			return detected ?? "git";
		}
	}

	private static string? ProbeGitExecutable() {
		string? envOverride = Environment.GetEnvironmentVariable("SFE_GIT_EXE");
		if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride)) {
			return envOverride;
		}

		string baseDir = AppContext.BaseDirectory;
		string[] adjacentCandidates = [
			Path.Combine(baseDir, "MinGit", "cmd", "git.exe"),
			Path.Combine(baseDir, "MinGit", "bin", "git.exe"),
		];
		foreach (string candidate in adjacentCandidates) {
			if (File.Exists(candidate)) {
				return candidate;
			}
		}

		string? pathEnv = Environment.GetEnvironmentVariable("PATH");
		if (!string.IsNullOrWhiteSpace(pathEnv)) {
			foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
				try {
					string dir = rawDir.Trim().Trim('"');
					if (dir.Length == 0) {
						continue;
					}
					string candidate = Path.Combine(dir, "git.exe");
					if (File.Exists(candidate)) {
						return candidate;
					}
				} catch {
				}
			}
		}

		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		string[] standardCandidates = [
			@"C:\Program Files\Git\cmd\git.exe",
			Path.Combine(localAppData, "Programs", "Git", "cmd", "git.exe"),
			@"C:\Program Files (x86)\Git\cmd\git.exe",
			Path.Combine(userProfile, "scoop", "apps", "git", "current", "cmd", "git.exe"),
		];
		foreach (string candidate in standardCandidates) {
			if (File.Exists(candidate)) {
				return candidate;
			}
		}

		string[] vsYears = ["18", "2022"];
		foreach (string year in vsYears) {
			foreach (string edition in VsEditions) {
				string candidate = Path.Combine(
					@"C:\Program Files\Microsoft Visual Studio",
					year,
					edition,
					"Common7",
					"IDE",
					"CommonExtensions",
					"Microsoft",
					"TeamFoundation",
					"Team Explorer",
					"Git",
					"cmd",
					"git.exe"
				);
				if (File.Exists(candidate)) {
					return candidate;
				}
			}
		}

		return null;
	}
}

/// <summary>
/// 零阻塞 Git 仓库原生感知服务：
/// 1. 先走纯 C# 父级 <c>.git</c> 与 <c>HEAD</c> 毫秒内无进程嗅探，非仓库目录 0 子进程开销秒退；
/// 2. 仓库目录后台静默执行 <c>git status --porcelain=v1 -z -uall</c>，将文件级 <c>M / + / ? / D / !</c> 状态自动向上聚合至各级父文件夹。
/// </summary>
public sealed class GitStatusService : IGitStatusService {
	private const int GitCommandTimeoutMs = 3500;

	public static GitStatusService Instance { get; } = new();

	private GitStatusService() {
	}

	public bool TryDiscoverRepositoryFast(
		string? directoryPath,
		out string repoRoot,
		out string branchName,
		out bool isDetached
	) {
		repoRoot = string.Empty;
		branchName = string.Empty;
		isDetached = false;

		if (string.IsNullOrWhiteSpace(directoryPath) || directoryPath.StartsWith(@"\\", StringComparison.Ordinal)) {
			return false;
		}

		string? walk = ExplorerLocation.NormalizeLocalPath(directoryPath);
		int depth = 0;
		while (!string.IsNullOrEmpty(walk) && depth < 32) {
			depth++;
			string dotGitDir = Path.Combine(walk, ".git");
			if (Directory.Exists(dotGitDir)) {
				repoRoot = walk;
				ReadHeadBranchFast(dotGitDir, out branchName, out isDetached);
				return true;
			}

			if (File.Exists(dotGitDir)) {
				// Git Worktree 或 Submodule：.git 文件包含 "gitdir: <path>"
				string? resolvedGitDir = TryResolveGitFileTarget(walk, dotGitDir);
				if (!string.IsNullOrEmpty(resolvedGitDir)) {
					repoRoot = walk;
					ReadHeadBranchFast(resolvedGitDir, out branchName, out isDetached);
					return true;
				}
			}

			string? parent = Path.GetDirectoryName(walk);
			if (string.IsNullOrEmpty(parent) || string.Equals(parent, walk, StringComparison.OrdinalIgnoreCase)) {
				break;
			}
			walk = parent;
		}

		return false;
	}

	private static string? TryResolveGitFileTarget(string worktreeRoot, string dotGitFilePath) {
		try {
			string content = File.ReadAllText(dotGitFilePath, Encoding.UTF8).Trim();
			const string prefix = "gitdir:";
			if (!content.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
				return null;
			}
			string rawTarget = content[prefix.Length..].Trim();
			string full = Path.IsPathRooted(rawTarget)
				? rawTarget
				: Path.GetFullPath(Path.Combine(worktreeRoot, rawTarget));
			return Directory.Exists(full) ? full : null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static void ReadHeadBranchFast(string gitDir, out string branchName, out bool isDetached) {
		branchName = "HEAD";
		isDetached = false;

		try {
			string headFile = Path.Combine(gitDir, "HEAD");
			if (!File.Exists(headFile)) {
				return;
			}

			string headText = File.ReadAllText(headFile, Encoding.UTF8).Trim();
			const string refPrefix = "ref: refs/heads/";
			if (headText.StartsWith(refPrefix, StringComparison.Ordinal)) {
				branchName = headText[refPrefix.Length..].Trim();
				return;
			}

			const string genericRefPrefix = "ref: ";
			if (headText.StartsWith(genericRefPrefix, StringComparison.Ordinal)) {
				string refPath = headText[genericRefPrefix.Length..].Trim();
				int lastSlash = refPath.LastIndexOf('/');
				branchName = lastSlash >= 0 ? refPath[(lastSlash + 1)..] : refPath;
				return;
			}

			if (headText.Length >= 7) {
				isDetached = true;
				branchName = headText[..7];
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	public async Task<GitRepositorySnapshot> QueryRepositoryStatusAsync(
		string? directoryPath,
		CancellationToken cancellationToken = default
	) {
		if (cancellationToken.IsCancellationRequested) {
			return GitRepositorySnapshot.NotARepository;
		}

		if (!TryDiscoverRepositoryFast(directoryPath, out string repoRoot, out string branchName, out bool isDetached)) {
			return GitRepositorySnapshot.NotARepository;
		}

		return await Task.Run(() => RunGitStatusPorcelainCore(repoRoot, branchName, isDetached, cancellationToken)).ConfigureAwait(false);
	}

	private GitRepositorySnapshot RunGitStatusPorcelainCore(
		string repoRoot,
		string branchName,
		bool isDetached,
		CancellationToken cancellationToken
	) {
		if (cancellationToken.IsCancellationRequested) {
			return GitRepositorySnapshot.NotARepository;
		}

		Dictionary<string, GitEntryBadgeKind> badges = new(StringComparer.OrdinalIgnoreCase);
		int modified = 0;
		int added = 0;
		int deleted = 0;
		int untracked = 0;
		int conflicted = 0;

		try {
			ProcessStartInfo psi = new(GitExecutableLocator.ResolveGitExecutable()) {
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				StandardOutputEncoding = Encoding.UTF8,
			};
			psi.ArgumentList.Add("--no-optional-locks");
			psi.ArgumentList.Add("-C");
			psi.ArgumentList.Add(repoRoot);
			psi.ArgumentList.Add("-c");
			psi.ArgumentList.Add("core.quotepath=false");
			psi.ArgumentList.Add("status");
			psi.ArgumentList.Add("--porcelain=v1");
			psi.ArgumentList.Add("-z");
			psi.ArgumentList.Add("-uall");

			using Process? proc = Process.Start(psi);
			if (proc is null) {
				return new GitRepositorySnapshot(true, repoRoot, branchName, isDetached, 0, 0, 0, 0, 0, badges);
			}

			if (cancellationToken.IsCancellationRequested) {
				try {
					if (!proc.HasExited) {
						proc.Kill();
					}
				} catch {
				}
				return GitRepositorySnapshot.NotARepository;
			}

			CancellationTokenSource? rawTimeoutCts = null;
			try {
				rawTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			} catch (ObjectDisposedException) {
				try {
					if (!proc.HasExited) {
						proc.Kill();
					}
				} catch {
				}
				return GitRepositorySnapshot.NotARepository;
			}
			using CancellationTokenSource timeoutCts = rawTimeoutCts;
			timeoutCts.CancelAfter(GitCommandTimeoutMs);

			using CancellationTokenRegistration reg = timeoutCts.Token.Register(() => {
				try {
					if (!proc.HasExited) {
						proc.Kill();
					}
				} catch {
				}
			});

			string rawOut = proc.StandardOutput.ReadToEnd();
			_ = proc.WaitForExit(GitCommandTimeoutMs);
			if (cancellationToken.IsCancellationRequested) {
				return GitRepositorySnapshot.NotARepository;
			}

			ParsePorcelainNulOutput(
				rawOut,
				repoRoot,
				badges,
				out modified,
				out added,
				out deleted,
				out untracked,
				out conflicted
			);
		} catch (OperationCanceledException) {
			return GitRepositorySnapshot.NotARepository;
		} catch (System.ComponentModel.Win32Exception) {
			// 系统未安装 git CLI 时静默降级为仅显示 .git/HEAD 分支名
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		return new GitRepositorySnapshot(
			isRepository: true,
			repositoryRoot: repoRoot,
			branchName: branchName,
			isDetachedHead: isDetached,
			modifiedCount: modified,
			addedCount: added,
			deletedCount: deleted,
			untrackedCount: untracked,
			conflictedCount: conflicted,
			badgesByPath: badges
		);
	}

	internal static void ParsePorcelainNulOutput(
		string rawPorcelain,
		string repoRoot,
		Dictionary<string, GitEntryBadgeKind> badges,
		out int modifiedCount,
		out int addedCount,
		out int deletedCount,
		out int untrackedCount,
		out int conflictedCount
	) {
		modifiedCount = 0;
		addedCount = 0;
		deletedCount = 0;
		untrackedCount = 0;
		conflictedCount = 0;

		if (string.IsNullOrEmpty(rawPorcelain)) {
			return;
		}

		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		string[] records = rawPorcelain.Split('\0', StringSplitOptions.RemoveEmptyEntries);

		for (int i = 0; i < records.Length; i++) {
			string rec = records[i];
			if (rec.Length < 4 || rec[2] != ' ') {
				continue;
			}

			char x = rec[0];
			char y = rec[1];
			string relPath = rec[3..];

			// Rename / Copy 在 porcelain -z 中额外跟随一条原路径记录，跳过该原路径槽位
			if (x is 'R' or 'C') {
				i++;
			}

			GitEntryBadgeKind kind = ClassifyPorcelainPair(x, y);
			if (kind == GitEntryBadgeKind.None) {
				continue;
			}

			switch (kind) {
				case GitEntryBadgeKind.Modified:
					modifiedCount++;
					break;
				case GitEntryBadgeKind.Added:
					addedCount++;
					break;
				case GitEntryBadgeKind.Deleted:
					deletedCount++;
					break;
				case GitEntryBadgeKind.Untracked:
					untrackedCount++;
					break;
				case GitEntryBadgeKind.Conflicted:
					conflictedCount++;
					break;
			}

			string winRel = relPath.TrimEnd('/').Replace('/', '\\');
			if (winRel.Length == 0) {
				continue;
			}

			string fullItemPath = ExplorerLocation.NormalizeLocalPath(Path.Combine(normRoot, winRel));
			UpgradeBadgePriority(badges, fullItemPath, kind);

			// 向上聚合至各级祖先目录（直至仓库根目录），使父文件夹直观反映内部存在未提交改动
			string? parent = Path.GetDirectoryName(fullItemPath);
			while (!string.IsNullOrEmpty(parent)
				&& parent.Length > normRoot.Length
				&& parent.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase)) {
				UpgradeBadgePriority(badges, parent, kind);
				parent = Path.GetDirectoryName(parent);
			}
		}
	}

	private static GitEntryBadgeKind ClassifyPorcelainPair(char x, char y) {
		if (x == '?' && y == '?') {
			return GitEntryBadgeKind.Untracked;
		}
		if (x == '!' && y == '!') {
			return GitEntryBadgeKind.None;
		}
		if (x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D')) {
			return GitEntryBadgeKind.Conflicted;
		}
		if (y == 'D' || x == 'D') {
			return GitEntryBadgeKind.Deleted;
		}
		if (x == 'A' && y is ' ' or '\0') {
			return GitEntryBadgeKind.Added;
		}
		if (x is 'M' or 'R' or 'C' or 'T' || y is 'M' or 'T' or 'A') {
			return GitEntryBadgeKind.Modified;
		}
		return GitEntryBadgeKind.None;
	}

	private static void UpgradeBadgePriority(
		Dictionary<string, GitEntryBadgeKind> map,
		string normalizedPath,
		GitEntryBadgeKind candidate
	) {
		if (!map.TryGetValue(normalizedPath, out GitEntryBadgeKind existing) || candidate > existing) {
			map[normalizedPath] = candidate;
		}
	}
}
