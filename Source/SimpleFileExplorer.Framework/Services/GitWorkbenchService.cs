using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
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

public enum GitChangeStageArea : byte {
	Unstaged = 0,
	Staged = 1,
}

public enum GitRefTagKind : byte {
	HeadBranch = 0,
	LocalBranch = 1,
	RemoteBranch = 2,
	Tag = 3,
	Stash = 4,
}

public sealed record GitRefTag(string Label, GitRefTagKind Kind);

public sealed record GitOperationResult(bool Success, string Message);

public sealed record GitWorkingFileChange(
	string RelativePath,
	string FullPath,
	string? OriginalRelativePath,
	GitChangeStageArea StageArea,
	GitEntryBadgeKind BadgeKind,
	string StatusCodeText
) {
	public string FileName => Path.GetFileName(RelativePath.Replace('/', '\\'));
	public string DirectoryPart {
		get {
			string win = RelativePath.Replace('/', '\\');
			int sep = win.LastIndexOf('\\');
			return sep > 0 ? win[..sep] : string.Empty;
		}
	}
}

public sealed record GitWorkingTreeStatus(
	string RepositoryRoot,
	string BranchName,
	string? UpstreamBranch,
	int AheadCount,
	int BehindCount,
	bool IsDetachedHead,
	bool HasCommits,
	IReadOnlyList<GitWorkingFileChange> StagedChanges,
	IReadOnlyList<GitWorkingFileChange> UnstagedChanges,
	string? ErrorMessage = null
) {
	public int TotalChangedCount => StagedChanges.Count + UnstagedChanges.Count;
}

public sealed record GitBranchInfo(
	string Name,
	string? Upstream,
	bool IsCurrent,
	bool IsRemote
);

public sealed record GitStashEntry(
	int Index,
	string Reference,
	string Message
);

public sealed record GitCommitInfo(
	string Hash,
	string ShortHash,
	IReadOnlyList<string> ParentHashes,
	string AuthorName,
	string AuthorEmail,
	DateTimeOffset AuthorTime,
	IReadOnlyList<GitRefTag> RefTags,
	string Subject,
	GitCommitGraphNodeLayout GraphLayout
);

public sealed record GitCommitFileChange(
	string StatusCode,
	GitEntryBadgeKind BadgeKind,
	string RelativePath,
	string? OriginalRelativePath
) {
	public string FileName => Path.GetFileName(RelativePath.Replace('/', '\\'));
	public string DirectoryPart {
		get {
			string win = RelativePath.Replace('/', '\\');
			int sep = win.LastIndexOf('\\');
			return sep > 0 ? win[..sep] : string.Empty;
		}
	}
}

public sealed record GitCommitDetail(
	string Hash,
	string FullMessage,
	IReadOnlyList<GitCommitFileChange> ChangedFiles
);

public sealed record GitDiffDocument(
	string Title,
	string RelativePath,
	string SyntaxLanguageId,
	bool IsBinaryOrOversized,
	string? InfoMessage,
	int AddedLineCount,
	int DeletedLineCount,
	IReadOnlyList<UnifiedDiffRow> UnifiedRows,
	IReadOnlyList<SideBySideDiffRow> SideBySideRows,
	IReadOnlyList<int> UnifiedDiffBlockStarts,
	IReadOnlyList<int> SideBySideDiffBlockStarts
) {
	public static GitDiffDocument Empty { get; } = new(
		Title: string.Empty,
		RelativePath: string.Empty,
		SyntaxLanguageId: "plaintext",
		IsBinaryOrOversized: false,
		InfoMessage: null,
		AddedLineCount: 0,
		DeletedLineCount: 0,
		UnifiedRows: [],
		SideBySideRows: [],
		UnifiedDiffBlockStarts: [],
		SideBySideDiffBlockStarts: []
	);
}

public interface IGitWorkbenchService {
	event Action<string>? RepositoryMutated;

	Task<GitOperationResult> InitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default);
	Task<GitWorkingTreeStatus> QueryWorkingTreeStatusAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<IReadOnlyList<GitCommitInfo>> QueryCommitLogAsync(string repoRoot, int maxCount = 300, string? filterRelativePath = null, string? searchKeyword = null, CancellationToken cancellationToken = default);
	Task<GitCommitDetail> QueryCommitDetailAsync(string repoRoot, string commitHash, CancellationToken cancellationToken = default);
	Task<GitDiffDocument> BuildWorkingFileDiffAsync(string repoRoot, GitWorkingFileChange change, bool ignoreWhitespace = false, CancellationToken cancellationToken = default);
	Task<GitDiffDocument> BuildCommitFileDiffAsync(string repoRoot, string commitHash, string? parentHash, GitCommitFileChange file, bool ignoreWhitespace = false, CancellationToken cancellationToken = default);
	Task<GitOperationResult> StageFilesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default);
	Task<GitOperationResult> StageAllAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<GitOperationResult> UnstageFilesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default);
	Task<GitOperationResult> UnstageAllAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<GitOperationResult> DiscardUnstagedAsync(string repoRoot, IReadOnlyList<GitWorkingFileChange> items, CancellationToken cancellationToken = default);
	Task<GitOperationResult> CommitAsync(string repoRoot, string commitMessage, CancellationToken cancellationToken = default);
	Task<IReadOnlyList<GitBranchInfo>> QueryBranchesAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<GitOperationResult> CheckoutBranchAsync(string repoRoot, string branchName, bool createNew, CancellationToken cancellationToken = default);
	Task<GitOperationResult> FetchAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<GitOperationResult> PullAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<GitOperationResult> PushAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<IReadOnlyList<GitStashEntry>> QueryStashesAsync(string repoRoot, CancellationToken cancellationToken = default);
	Task<GitOperationResult> StashPushAsync(string repoRoot, string? message, CancellationToken cancellationToken = default);
	Task<GitOperationResult> StashApplyOrPopAsync(string repoRoot, int stashIndex, bool pop, CancellationToken cancellationToken = default);
	Task<GitOperationResult> StashDropAsync(string repoRoot, int stashIndex, CancellationToken cancellationToken = default);
}

/// <summary>
/// 轻量 Git CLI 工作台服务（零 LibGit2Sharp 依赖，完整继承本机 SSH/代理/凭据管理器/Worktree 配置）。
/// 所有写入操作均通过 RepositoryMutated 广播，驱动状态栏、列表徽章、副面板与 git:// 工作台同步刷新。
/// </summary>
public sealed class GitWorkbenchService : IGitWorkbenchService {
	public const int LocalTimeoutMs = 8000;
	public const int NetworkTimeoutMs = 30000;
	public const long MaxDiffTextBytes = 2L * 1024L * 1024L;

	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
	private static readonly Lazy<Encoding> Gb18030Fallback = new(() => {
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		return Encoding.GetEncoding(54936);
	});

	public static GitWorkbenchService Instance { get; } = new();

	public event Action<string>? RepositoryMutated;

	private GitWorkbenchService() {
	}

	private readonly record struct GitProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, bool GitMissing) {
		public bool Success => ExitCode == 0 && !TimedOut && !GitMissing;
	}

	private void NotifyMutated(string repoRoot) {
		string normalized = ExplorerLocation.NormalizeLocalPath(repoRoot);
		RepositoryMutated?.Invoke(normalized);
	}

	public async Task<GitOperationResult> InitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default) {
		if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) {
			return new GitOperationResult(false, AppStrings.Git_Err_TargetDirMissing);
		}
		string normDir = ExplorerLocation.NormalizeLocalPath(directoryPath);
		GitProcessResult res = await RunGitAsync(normDir, ["init"], LocalTimeoutMs, stdinText: null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_InitRepo, res));
		}
		NotifyMutated(normDir);
		return new GitOperationResult(true, AppStrings.Git_InitRepoSuccess);
	}

	public async Task<GitWorkingTreeStatus> QueryWorkingTreeStatusAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(
			normRoot,
			["--no-optional-locks", "status", "--branch", "--porcelain=v1", "-z", "-uall"],
			LocalTimeoutMs,
			stdinText: null,
			cancellationToken
		).ConfigureAwait(false);

		if (res.GitMissing) {
			return new GitWorkingTreeStatus(normRoot, "HEAD", null, 0, 0, false, false, [], [], AppStrings.Git_Err_GitNotFound);
		}
		if (!res.Success) {
			return new GitWorkingTreeStatus(normRoot, "HEAD", null, 0, 0, false, false, [], [], FormatError(AppStrings.Git_Err_ReadStatus, res));
		}

		bool hasCommits = await HasHeadCommitAsync(normRoot, cancellationToken).ConfigureAwait(false);
		ParseWorkingTreeStatusNul(
			res.StdOut,
			normRoot,
			out string branchName,
			out string? upstream,
			out int ahead,
			out int behind,
			out bool isDetached,
			out List<GitWorkingFileChange> staged,
			out List<GitWorkingFileChange> unstaged
		);

		return new GitWorkingTreeStatus(normRoot, branchName, upstream, ahead, behind, isDetached, hasCommits, staged, unstaged);
	}

	internal static void ParseWorkingTreeStatusNul(
		string rawOut,
		string repoRoot,
		out string branchName,
		out string? upstream,
		out int ahead,
		out int behind,
		out bool isDetached,
		out List<GitWorkingFileChange> staged,
		out List<GitWorkingFileChange> unstaged
	) {
		branchName = "HEAD";
		upstream = null;
		ahead = 0;
		behind = 0;
		isDetached = false;
		staged = [];
		unstaged = [];

		if (string.IsNullOrEmpty(rawOut)) {
			return;
		}

		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		string[] records = rawOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
		for (int i = 0; i < records.Length; i++) {
			string rec = records[i];
			if (rec.StartsWith("## ", StringComparison.Ordinal)) {
				ParseBranchHeader(rec[3..], out branchName, out upstream, out ahead, out behind, out isDetached);
				continue;
			}
			if (rec.Length < 4 || rec[2] != ' ') {
				continue;
			}

			char x = rec[0];
			char y = rec[1];
			string relPath = rec[3..];
			string? origPath = null;
			if (x is 'R' or 'C' && i + 1 < records.Length) {
				origPath = records[++i];
			}

			string fullPath = ExplorerLocation.NormalizeLocalPath(Path.Combine(normRoot, relPath.TrimEnd('/').Replace('/', '\\')));

			// 未跟踪
			if (x == '?' && y == '?') {
				unstaged.Add(new GitWorkingFileChange(relPath, fullPath, null, GitChangeStageArea.Unstaged, GitEntryBadgeKind.Untracked, "?"));
				continue;
			}
			if (x == '!' && y == '!') {
				continue;
			}

			// 冲突
			if (x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D')) {
				unstaged.Add(new GitWorkingFileChange(relPath, fullPath, origPath, GitChangeStageArea.Unstaged, GitEntryBadgeKind.Conflicted, "!"));
				continue;
			}

			// 已暂存区 (Index column X)
			if (x != ' ' && x != '?') {
				GitEntryBadgeKind sk = x switch {
					'A' => GitEntryBadgeKind.Added,
					'D' => GitEntryBadgeKind.Deleted,
					_ => GitEntryBadgeKind.Modified,
				};
				staged.Add(new GitWorkingFileChange(relPath, fullPath, origPath, GitChangeStageArea.Staged, sk, x.ToString()));
			}

			// 工作区未暂存 (Worktree column Y)
			if (y != ' ' && y != '?') {
				GitEntryBadgeKind uk = y switch {
					'D' => GitEntryBadgeKind.Deleted,
					'A' => GitEntryBadgeKind.Added,
					_ => GitEntryBadgeKind.Modified,
				};
				unstaged.Add(new GitWorkingFileChange(relPath, fullPath, origPath, GitChangeStageArea.Unstaged, uk, y.ToString()));
			}
		}
	}

	private static void ParseBranchHeader(
		string header,
		out string branchName,
		out string? upstream,
		out int ahead,
		out int behind,
		out bool isDetached
	) {
		branchName = "HEAD";
		upstream = null;
		ahead = 0;
		behind = 0;
		isDetached = false;

		string text = header.Trim();
		if (text.StartsWith("No commits yet on ", StringComparison.Ordinal)) {
			branchName = text["No commits yet on ".Length..].Trim();
			return;
		}
		if (text.StartsWith("HEAD (no branch)", StringComparison.Ordinal)) {
			isDetached = true;
			branchName = "HEAD";
			return;
		}

		int bracketStart = text.IndexOf(" [", StringComparison.Ordinal);
		string refPart = bracketStart >= 0 ? text[..bracketStart] : text;
		string trackPart = bracketStart >= 0 ? text[(bracketStart + 2)..].TrimEnd(']') : string.Empty;

		int dots = refPart.IndexOf("...", StringComparison.Ordinal);
		if (dots >= 0) {
			branchName = refPart[..dots].Trim();
			upstream = refPart[(dots + 3)..].Trim();
		} else {
			branchName = refPart.Trim();
		}

		if (trackPart.Length > 0) {
			string[] parts = trackPart.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
			foreach (string part in parts) {
				if (part.StartsWith("ahead ", StringComparison.Ordinal) && int.TryParse(part[6..], out int a)) {
					ahead = a;
				} else if (part.StartsWith("behind ", StringComparison.Ordinal) && int.TryParse(part[7..], out int b)) {
					behind = b;
				}
			}
		}
	}

	public async Task<IReadOnlyList<GitCommitInfo>> QueryCommitLogAsync(
		string repoRoot,
		int maxCount = 300,
		string? filterRelativePath = null,
		string? searchKeyword = null,
		CancellationToken cancellationToken = default
	) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		int clampedCount = Math.Clamp(maxCount, 1, 2000);
		List<string> args = [
			"log",
			string.IsNullOrWhiteSpace(filterRelativePath) ? "--all" : "HEAD",
			"--topo-order",
			"-n",
			clampedCount.ToString(),
			"--format=%H%x1f%h%x1f%P%x1f%an%x1f%ae%x1f%at%x1f%D%x1f%s%x1e",
		];

		if (!string.IsNullOrWhiteSpace(searchKeyword)) {
			args.Add("--grep=" + searchKeyword.Trim());
			args.Add("-i");
		}
		if (!string.IsNullOrWhiteSpace(filterRelativePath)) {
			args.Add("--follow");
			args.Add("--");
			args.Add(filterRelativePath.Trim().Replace('\\', '/'));
		}

		GitProcessResult res = await RunGitAsync(normRoot, args, LocalTimeoutMs, stdinText: null, cancellationToken).ConfigureAwait(false);
		if (!res.Success || string.IsNullOrEmpty(res.StdOut)) {
			return [];
		}

		string[] rawRecords = res.StdOut.Split('\x1e', StringSplitOptions.RemoveEmptyEntries);
		List<(string Hash, string ShortHash, IReadOnlyList<string> Parents, string Author, string Email, DateTimeOffset Time, IReadOnlyList<GitRefTag> Refs, string Subject)> parsed = new(rawRecords.Length);
		List<(string Hash, IReadOnlyList<string> ParentHashes)> graphInput = new(rawRecords.Length);

		foreach (string rawRec in rawRecords) {
			string rec = rawRec.Trim('\r', '\n');
			if (rec.Length == 0) {
				continue;
			}
			string[] fields = rec.Split('\x1f');
			if (fields.Length < 8) {
				continue;
			}
			string hash = fields[0].Trim();
			if (hash.Length == 0) {
				continue;
			}
			string shortHash = fields[1].Trim();
			string[] parents = string.IsNullOrWhiteSpace(fields[2])
				? []
				: fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			string author = fields[3].Trim();
			string email = fields[4].Trim();
			DateTimeOffset time = long.TryParse(fields[5].Trim(), out long unixSec)
				? DateTimeOffset.FromUnixTimeSeconds(unixSec).ToLocalTime()
				: DateTimeOffset.MinValue;
			IReadOnlyList<GitRefTag> refs = ParseRefDecorations(fields[6]);
			string subject = fields[7].Trim();

			parsed.Add((hash, shortHash, parents, author, email, time, refs, subject));
			graphInput.Add((hash, parents));
		}

		IReadOnlyList<GitCommitGraphNodeLayout> layouts = GitCommitGraphLayoutEngine.BuildLayout(graphInput);
		List<GitCommitInfo> commits = new(parsed.Count);
		for (int i = 0; i < parsed.Count; i++) {
			(string hash, string shortHash, IReadOnlyList<string> parents, string author, string email, DateTimeOffset time, IReadOnlyList<GitRefTag> refs, string subject) = parsed[i];
			commits.Add(new GitCommitInfo(hash, shortHash, parents, author, email, time, refs, subject, layouts[i]));
		}
		return commits;
	}

	private static IReadOnlyList<GitRefTag> ParseRefDecorations(string rawDecorations) {
		if (string.IsNullOrWhiteSpace(rawDecorations)) {
			return [];
		}
		string[] tokens = rawDecorations.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		List<GitRefTag> tags = new(tokens.Length);
		foreach (string token in tokens) {
			if (token.StartsWith("HEAD -> ", StringComparison.Ordinal)) {
				tags.Add(new GitRefTag(token["HEAD -> ".Length..].Trim(), GitRefTagKind.HeadBranch));
			} else if (token.Equals("HEAD", StringComparison.Ordinal)) {
				tags.Add(new GitRefTag("HEAD", GitRefTagKind.HeadBranch));
			} else if (token.StartsWith("tag: ", StringComparison.Ordinal)) {
				tags.Add(new GitRefTag(token[5..].Trim(), GitRefTagKind.Tag));
			} else if (token.Equals("refs/stash", StringComparison.Ordinal)) {
				tags.Add(new GitRefTag("stash", GitRefTagKind.Stash));
			} else if (token.Contains('/', StringComparison.Ordinal) && !token.Contains(" -> ", StringComparison.Ordinal)) {
				tags.Add(new GitRefTag(token, GitRefTagKind.RemoteBranch));
			} else if (!token.Contains(" -> ", StringComparison.Ordinal)) {
				tags.Add(new GitRefTag(token, GitRefTagKind.LocalBranch));
			}
		}
		return tags;
	}

	public async Task<GitCommitDetail> QueryCommitDetailAsync(string repoRoot, string commitHash, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		Task<GitProcessResult> msgTask = RunGitAsync(normRoot, ["show", "-s", "--format=%B", commitHash], LocalTimeoutMs, null, cancellationToken);
		Task<GitProcessResult> filesTask = RunGitAsync(normRoot, ["diff-tree", "--no-commit-id", "--name-status", "-r", "-z", "-m", "--first-parent", "--root", commitHash], LocalTimeoutMs, null, cancellationToken);
		await Task.WhenAll(msgTask, filesTask).ConfigureAwait(false);

		GitProcessResult msgRes = msgTask.Result;
		GitProcessResult filesRes = filesTask.Result;

		string fullMsg = msgRes.Success ? msgRes.StdOut.Trim() : string.Empty;
		List<GitCommitFileChange> changes = [];

		if (filesRes.Success && !string.IsNullOrEmpty(filesRes.StdOut)) {
			string[] tokens = filesRes.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
			int i = 0;
			while (i < tokens.Length) {
				string code = tokens[i++];
				if (code.Length == 0 || i >= tokens.Length) {
					break;
				}
				char lead = code[0];
				string? origPath = null;
				string relPath;
				if ((lead is 'R' or 'C') && i + 1 < tokens.Length) {
					origPath = tokens[i++];
					relPath = tokens[i++];
				} else {
					relPath = tokens[i++];
				}

				GitEntryBadgeKind badge = lead switch {
					'A' => GitEntryBadgeKind.Added,
					'D' => GitEntryBadgeKind.Deleted,
					'U' => GitEntryBadgeKind.Conflicted,
					_ => GitEntryBadgeKind.Modified,
				};
				changes.Add(new GitCommitFileChange(lead.ToString(), badge, relPath, origPath));
			}
		}

		return new GitCommitDetail(commitHash, fullMsg, changes);
	}

	public async Task<GitDiffDocument> BuildWorkingFileDiffAsync(
		string repoRoot,
		GitWorkingFileChange change,
		bool ignoreWhitespace = false,
		CancellationToken cancellationToken = default
	) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		string gitPath = change.RelativePath.Replace('\\', '/');
		string oldGitPath = (change.OriginalRelativePath ?? change.RelativePath).Replace('\\', '/');

		string oldText = string.Empty;
		string newText = string.Empty;
		bool binary = false;

		if (change.StageArea == GitChangeStageArea.Staged) {
			if (change.BadgeKind != GitEntryBadgeKind.Added) {
				bool hasHead = await HasHeadCommitAsync(normRoot, cancellationToken).ConfigureAwait(false);
				if (hasHead) {
					(oldText, binary) = await ReadGitObjectTextAsync(normRoot, $"HEAD:{oldGitPath}", cancellationToken).ConfigureAwait(false);
				}
			}
			if (!binary && change.BadgeKind != GitEntryBadgeKind.Deleted) {
				(newText, binary) = await ReadGitObjectTextAsync(normRoot, $":{gitPath}", cancellationToken).ConfigureAwait(false);
			}
		} else {
			if (change.BadgeKind != GitEntryBadgeKind.Untracked) {
				(oldText, binary) = await ReadGitObjectTextAsync(normRoot, $":{gitPath}", cancellationToken).ConfigureAwait(false);
			}
			if (!binary && change.BadgeKind != GitEntryBadgeKind.Deleted) {
				(newText, binary) = ReadLocalFileTextZeroLock(change.FullPath);
			}
		}

		if (binary) {
			return CreateBinaryDiffDocument(change.FileName, change.RelativePath, AppStrings.Git_DiffBinaryOrLargeSkipped);
		}

		return BuildTextDiffDocument(change.FileName, change.RelativePath, oldText, newText, ignoreWhitespace);
	}

	public async Task<GitDiffDocument> BuildCommitFileDiffAsync(
		string repoRoot,
		string commitHash,
		string? parentHash,
		GitCommitFileChange file,
		bool ignoreWhitespace = false,
		CancellationToken cancellationToken = default
	) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		string gitPath = file.RelativePath.Replace('\\', '/');
		string oldGitPath = (file.OriginalRelativePath ?? file.RelativePath).Replace('\\', '/');

		string oldText = string.Empty;
		string newText = string.Empty;
		bool binary = false;

		if (file.BadgeKind != GitEntryBadgeKind.Added && !string.IsNullOrEmpty(parentHash)) {
			(oldText, binary) = await ReadGitObjectTextAsync(normRoot, $"{parentHash}:{oldGitPath}", cancellationToken).ConfigureAwait(false);
		}
		if (!binary && file.BadgeKind != GitEntryBadgeKind.Deleted) {
			(newText, binary) = await ReadGitObjectTextAsync(normRoot, $"{commitHash}:{gitPath}", cancellationToken).ConfigureAwait(false);
		}

		if (binary) {
			return CreateBinaryDiffDocument(file.FileName, file.RelativePath, AppStrings.Git_DiffBinaryOrLargeSkipped);
		}

		return BuildTextDiffDocument(file.FileName, file.RelativePath, oldText, newText, ignoreWhitespace);
	}

	private static GitDiffDocument CreateBinaryDiffDocument(string title, string relPath, string message) => new(
		Title: title,
		RelativePath: relPath,
		SyntaxLanguageId: "plaintext",
		IsBinaryOrOversized: true,
		InfoMessage: message,
		AddedLineCount: 0,
		DeletedLineCount: 0,
		UnifiedRows: [],
		SideBySideRows: [],
		UnifiedDiffBlockStarts: [],
		SideBySideDiffBlockStarts: []
	);

	private static GitDiffDocument BuildTextDiffDocument(
		string title,
		string relPath,
		string oldText,
		string newText,
		bool ignoreWhitespace
	) {
		string ext = Path.GetExtension(relPath);
		string sample = newText.Length > 0 ? newText : oldText;
		string langId = SyntaxHighlightingEngine.Instance.DetectLanguage(Path.GetFileName(relPath), ext, sample);

		Differ differ = Differ.Instance;
		InlineDiffBuilder inlineBuilder = new(differ);
		DiffPaneModel inlineModel = inlineBuilder.BuildDiffModel(oldText, newText, ignoreWhitespace);

		SideBySideDiffBuilder sideBuilder = new(differ);
		SideBySideDiffModel sideModel = sideBuilder.BuildDiffModel(oldText, newText, ignoreWhitespace);

		List<UnifiedDiffRow> unifiedRows = new(inlineModel.Lines.Count);
		List<int> unifiedBlocks = [];
		int added = 0;
		int deleted = 0;
		int oldLineNo = 0;
		int newLineNo = 0;
		bool prevUnifiedDiff = false;

		for (int i = 0; i < inlineModel.Lines.Count; i++) {
			DiffPiece piece = inlineModel.Lines[i];
			int? leftNo = null;
			int? rightNo = null;
			string prefix = " ";
			bool isDiff = false;

			switch (piece.Type) {
				case ChangeType.Inserted:
					newLineNo++;
					rightNo = newLineNo;
					prefix = "+";
					added++;
					isDiff = true;
					break;
				case ChangeType.Deleted:
					oldLineNo++;
					leftNo = oldLineNo;
					prefix = "-";
					deleted++;
					isDiff = true;
					break;
				default:
					oldLineNo++;
					newLineNo++;
					leftNo = oldLineNo;
					rightNo = newLineNo;
					break;
			}

			if (isDiff && !prevUnifiedDiff) {
				unifiedBlocks.Add(i);
			}
			prevUnifiedDiff = isDiff;
			unifiedRows.Add(new UnifiedDiffRow(i, leftNo, rightNo, piece.Type, prefix, piece.Text ?? string.Empty, isDiff));
		}

		int sideCount = Math.Max(sideModel.OldText.Lines.Count, sideModel.NewText.Lines.Count);
		List<SideBySideDiffRow> sideRows = new(sideCount);
		List<int> sideBlocks = [];
		bool prevSideDiff = false;

		for (int i = 0; i < sideCount; i++) {
			DiffPiece leftPiece = i < sideModel.OldText.Lines.Count
				? sideModel.OldText.Lines[i]
				: new DiffPiece(string.Empty, ChangeType.Imaginary);
			DiffPiece rightPiece = i < sideModel.NewText.Lines.Count
				? sideModel.NewText.Lines[i]
				: new DiffPiece(string.Empty, ChangeType.Imaginary);

			bool isDiff = leftPiece.Type != ChangeType.Unchanged || rightPiece.Type != ChangeType.Unchanged;
			if (isDiff && !prevSideDiff) {
				sideBlocks.Add(i);
			}
			prevSideDiff = isDiff;

			sideRows.Add(new SideBySideDiffRow(
				RowIndex: i,
				Left: ConvertSidePiece(leftPiece),
				Right: ConvertSidePiece(rightPiece),
				HasDifference: isDiff
			));
		}

		return new GitDiffDocument(
			Title: title,
			RelativePath: relPath,
			SyntaxLanguageId: langId,
			IsBinaryOrOversized: false,
			InfoMessage: null,
			AddedLineCount: added,
			DeletedLineCount: deleted,
			UnifiedRows: unifiedRows,
			SideBySideRows: sideRows,
			UnifiedDiffBlockStarts: unifiedBlocks,
			SideBySideDiffBlockStarts: sideBlocks
		);
	}

	private static DiffLineSide ConvertSidePiece(DiffPiece piece) {
		List<DiffSubSpan> subSpans = [];
		if (piece.SubPieces is { Count: > 0 }) {
			foreach (DiffPiece sub in piece.SubPieces) {
				if (!string.IsNullOrEmpty(sub.Text)) {
					subSpans.Add(new DiffSubSpan(sub.Type, sub.Text));
				}
			}
		}
		return new DiffLineSide(piece.Position, piece.Type, piece.Text ?? string.Empty, subSpans);
	}

	public async Task<GitOperationResult> StageFilesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default) {
		if (relativePaths.Count == 0) {
			return new GitOperationResult(true, string.Empty);
		}
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		List<string> args = ["add", "--"];
		foreach (string p in relativePaths) {
			args.Add(p.Replace('\\', '/'));
		}
		GitProcessResult res = await RunGitAsync(normRoot, args, LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_Stage, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, LocalizationManager.Format(nameof(AppStrings.Git_StageFilesSuccessFormat), "Staged {0} file(s)", relativePaths.Count));
	}

	public async Task<GitOperationResult> StageAllAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(normRoot, ["add", "-A"], LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_StageAll, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, AppStrings.Git_StageAllSuccess);
	}

	public async Task<GitOperationResult> UnstageFilesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default) {
		if (relativePaths.Count == 0) {
			return new GitOperationResult(true, string.Empty);
		}
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		bool hasHead = await HasHeadCommitAsync(normRoot, cancellationToken).ConfigureAwait(false);
		List<string> args = hasHead
			? ["reset", "HEAD", "--"]
			: ["rm", "--cached", "-r", "--"];
		foreach (string p in relativePaths) {
			args.Add(p.Replace('\\', '/'));
		}
		GitProcessResult res = await RunGitAsync(normRoot, args, LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_Unstage, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, LocalizationManager.Format(nameof(AppStrings.Git_UnstageFilesSuccessFormat), "Unstaged {0} file(s)", relativePaths.Count));
	}

	public async Task<GitOperationResult> UnstageAllAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		bool hasHead = await HasHeadCommitAsync(normRoot, cancellationToken).ConfigureAwait(false);
		string[] args = hasHead
			? ["reset", "HEAD"]
			: ["rm", "--cached", "-r", "."];
		GitProcessResult res = await RunGitAsync(normRoot, args, LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_UnstageAll, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, AppStrings.Git_UnstageAllSuccess);
	}

	public async Task<GitOperationResult> DiscardUnstagedAsync(string repoRoot, IReadOnlyList<GitWorkingFileChange> items, CancellationToken cancellationToken = default) {
		if (items.Count == 0) {
			return new GitOperationResult(true, string.Empty);
		}
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		List<string> trackedPaths = [];
		List<string> untrackedFullPaths = [];

		foreach (GitWorkingFileChange item in items) {
			if (item.BadgeKind == GitEntryBadgeKind.Untracked) {
				untrackedFullPaths.Add(item.FullPath);
			} else {
				trackedPaths.Add(item.RelativePath.Replace('\\', '/'));
			}
		}

		if (trackedPaths.Count > 0) {
			List<string> args = ["checkout", "--"];
			args.AddRange(trackedPaths);
			GitProcessResult res = await RunGitAsync(normRoot, args, LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
			if (!res.Success) {
				return new GitOperationResult(false, FormatError(AppStrings.Git_Err_Discard, res));
			}
		}

		foreach (string fullPath in untrackedFullPaths) {
			try {
				if (File.Exists(fullPath)) {
					File.Delete(fullPath);
				} else if (Directory.Exists(fullPath)) {
					Directory.Delete(fullPath, recursive: true);
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				return new GitOperationResult(false, LocalizationManager.Format(nameof(AppStrings.Git_Err_DeleteUntrackedFormat), "Failed to delete untracked file: {0}", ex.Message));
			}
		}

		NotifyMutated(normRoot);
		return new GitOperationResult(true, LocalizationManager.Format(nameof(AppStrings.Git_DiscardCompletedFormat), "Discarded {0} change(s)", items.Count));
	}

	public async Task<GitOperationResult> CommitAsync(string repoRoot, string commitMessage, CancellationToken cancellationToken = default) {
		string trimmed = (commitMessage ?? string.Empty).Trim();
		if (trimmed.Length == 0) {
			return new GitOperationResult(false, AppStrings.Git_CommitMessageRequired);
		}
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(normRoot, ["commit", "-F", "-"], LocalTimeoutMs, stdinText: trimmed + "\n", cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_Commit, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, AppStrings.Git_CommitSuccess);
	}

	public async Task<IReadOnlyList<GitBranchInfo>> QueryBranchesAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(
			normRoot,
			["for-each-ref", "--format=%(HEAD)%09%(refname:short)%09%(upstream:short)%09%(refname)", "refs/heads", "refs/remotes"],
			LocalTimeoutMs,
			null,
			cancellationToken
		).ConfigureAwait(false);
		if (!res.Success || string.IsNullOrEmpty(res.StdOut)) {
			return [];
		}

		List<GitBranchInfo> branches = [];
		string[] lines = res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
		foreach (string line in lines) {
			string[] parts = line.Split('\t');
			if (parts.Length < 4) {
				continue;
			}
			string name = parts[1].Trim();
			if (name.EndsWith("/HEAD", StringComparison.Ordinal)) {
				continue;
			}
			bool isCurrent = parts[0].Trim() == "*";
			string? upstream = string.IsNullOrWhiteSpace(parts[2]) ? null : parts[2].Trim();
			bool isRemote = parts[3].StartsWith("refs/remotes/", StringComparison.Ordinal);
			branches.Add(new GitBranchInfo(name, upstream, isCurrent, isRemote));
		}
		return branches;
	}

	public async Task<GitOperationResult> CheckoutBranchAsync(string repoRoot, string branchName, bool createNew, CancellationToken cancellationToken = default) {
		string trimmed = (branchName ?? string.Empty).Trim();
		if (trimmed.Length == 0) {
			return new GitOperationResult(false, AppStrings.Git_BranchNameEmpty);
		}
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		string[] args = createNew ? ["checkout", "-b", trimmed] : ["checkout", trimmed];
		GitProcessResult res = await RunGitAsync(normRoot, args, LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(createNew ? AppStrings.Git_Err_CreateBranch : AppStrings.Git_Err_CheckoutBranch, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, createNew ? LocalizationManager.Format(nameof(AppStrings.Git_CheckoutCreatedFormat), "Created and switched to {0}", trimmed) : LocalizationManager.Format(nameof(AppStrings.Git_CheckoutSwitchedFormat), "Switched to {0}", trimmed));
	}

	public async Task<GitOperationResult> FetchAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(normRoot, ["fetch", "--all", "--prune"], NetworkTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_Fetch, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, AppStrings.Git_FetchSuccess);
	}

	public async Task<GitOperationResult> PullAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(normRoot, ["pull"], NetworkTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_Pull, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, AppStrings.Git_PullSuccess);
	}

	public async Task<GitOperationResult> PushAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(normRoot, ["push"], NetworkTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_Push, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, AppStrings.Git_PushSuccess);
	}

	public async Task<IReadOnlyList<GitStashEntry>> QueryStashesAsync(string repoRoot, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(normRoot, ["stash", "list", "--format=%gd%x1f%gs"], LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success || string.IsNullOrEmpty(res.StdOut)) {
			return [];
		}

		List<GitStashEntry> list = [];
		string[] lines = res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
		for (int i = 0; i < lines.Length; i++) {
			string[] parts = lines[i].Split('\x1f');
			if (parts.Length >= 2) {
				list.Add(new GitStashEntry(i, parts[0].Trim(), parts[1].Trim()));
			}
		}
		return list;
	}

	public async Task<GitOperationResult> StashPushAsync(string repoRoot, string? message, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		List<string> args = ["stash", "push", "-u"];
		if (!string.IsNullOrWhiteSpace(message)) {
			args.Add("-m");
			args.Add(message.Trim());
		}
		GitProcessResult res = await RunGitAsync(normRoot, args, LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_StashSave, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, AppStrings.Git_StashSaved);
	}

	public async Task<GitOperationResult> StashApplyOrPopAsync(string repoRoot, int stashIndex, bool pop, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		string verb = pop ? "pop" : "apply";
		GitProcessResult res = await RunGitAsync(normRoot, ["stash", verb, $"stash@{{{stashIndex}}}"], LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(pop ? AppStrings.Git_Err_StashPop : AppStrings.Git_Err_StashApply, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, pop ? LocalizationManager.Format(nameof(AppStrings.Git_StashPoppedFormat), "Popped stash@{{{0}}}", stashIndex) : LocalizationManager.Format(nameof(AppStrings.Git_StashAppliedFormat), "Applied stash@{{{0}}}", stashIndex));
	}

	public async Task<GitOperationResult> StashDropAsync(string repoRoot, int stashIndex, CancellationToken cancellationToken = default) {
		string normRoot = ExplorerLocation.NormalizeLocalPath(repoRoot);
		GitProcessResult res = await RunGitAsync(normRoot, ["stash", "drop", $"stash@{{{stashIndex}}}"], LocalTimeoutMs, null, cancellationToken).ConfigureAwait(false);
		if (!res.Success) {
			return new GitOperationResult(false, FormatError(AppStrings.Git_Err_StashDrop, res));
		}
		NotifyMutated(normRoot);
		return new GitOperationResult(true, LocalizationManager.Format(nameof(AppStrings.Git_StashDroppedFormat), "Dropped stash@{{{0}}}", stashIndex));
	}

	private async Task<bool> HasHeadCommitAsync(string repoRoot, CancellationToken cancellationToken) {
		GitProcessResult res = await RunGitAsync(repoRoot, ["rev-parse", "--verify", "HEAD"], 3000, null, cancellationToken).ConfigureAwait(false);
		return res.Success;
	}

	private async Task<(string Text, bool IsBinaryOrTooLarge)> ReadGitObjectTextAsync(string repoRoot, string objectSpec, CancellationToken cancellationToken) {
		byte[]? bytes = await RunGitBinaryAsync(repoRoot, ["show", objectSpec], LocalTimeoutMs, cancellationToken).ConfigureAwait(false);
		if (bytes is null || bytes.Length == 0) {
			return (string.Empty, false);
		}
		if (bytes.Length > MaxDiffTextBytes || LooksBinary(bytes)) {
			return (string.Empty, true);
		}
		return (DecodeBytesSmart(bytes), false);
	}

	private static (string Text, bool IsBinaryOrTooLarge) ReadLocalFileTextZeroLock(string fullPath) {
		try {
			if (!File.Exists(fullPath)) {
				return (string.Empty, false);
			}
			using FileStream fs = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			if (fs.Length > MaxDiffTextBytes) {
				return (string.Empty, true);
			}
			byte[] bytes = new byte[(int)fs.Length];
			int offset = 0;
			while (offset < bytes.Length) {
				int read = fs.Read(bytes, offset, bytes.Length - offset);
				if (read <= 0) {
					break;
				}
				offset += read;
			}
			if (LooksBinary(bytes)) {
				return (string.Empty, true);
			}
			return (DecodeBytesSmart(bytes), false);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return (string.Empty, false);
		}
	}

	private static bool LooksBinary(byte[] bytes) {
		int checkLen = Math.Min(bytes.Length, 8192);
		for (int i = 0; i < checkLen; i++) {
			if (bytes[i] == 0) {
				return true;
			}
		}
		return false;
	}

	private static string DecodeBytesSmart(byte[] bytes) {
		if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) {
			return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
		}
		try {
			UTF8Encoding strict = new(false, throwOnInvalidBytes: true);
			return strict.GetString(bytes);
		} catch (DecoderFallbackException) {
			return Gb18030Fallback.Value.GetString(bytes);
		}
	}

	private static string FormatError(string prefix, GitProcessResult res) {
		if (res.GitMissing) {
			return $"{prefix}: {AppStrings.Git_Err_GitNotFoundShort}";
		}
		if (res.TimedOut) {
			return $"{prefix}: {AppStrings.Git_Err_Timeout}";
		}
		string detail = !string.IsNullOrWhiteSpace(res.StdErr) ? res.StdErr.Trim() : res.StdOut.Trim();
		return string.IsNullOrEmpty(detail) ? prefix : $"{prefix}：{detail}";
	}

	private static Task<GitProcessResult> RunGitAsync(
		string repoRoot,
		IReadOnlyList<string> args,
		int timeoutMs,
		string? stdinText,
		CancellationToken cancellationToken
	) => Task.Run(() => {
		try {
			ProcessStartInfo psi = new(GitExecutableLocator.ResolveGitExecutable()) {
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				RedirectStandardInput = stdinText is not null,
				StandardOutputEncoding = Utf8NoBom,
				StandardErrorEncoding = Utf8NoBom,
			};
			psi.ArgumentList.Add("-C");
			psi.ArgumentList.Add(repoRoot);
			psi.ArgumentList.Add("-c");
			psi.ArgumentList.Add("core.quotepath=false");
			psi.ArgumentList.Add("-c");
			psi.ArgumentList.Add("i18n.logOutputEncoding=utf-8");
			foreach (string a in args) {
				psi.ArgumentList.Add(a);
			}

			using Process? proc = Process.Start(psi);
			if (proc is null) {
				return new GitProcessResult(-1, string.Empty, AppStrings.Git_Err_StartProcessFailed, false, false);
			}

			using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(timeoutMs);
			using CancellationTokenRegistration reg = timeoutCts.Token.Register(() => {
				try {
					if (!proc.HasExited) {
						proc.Kill();
					}
				} catch {
				}
			});

			if (stdinText is not null) {
				byte[] payload = Utf8NoBom.GetBytes(stdinText);
				proc.StandardInput.BaseStream.Write(payload, 0, payload.Length);
				proc.StandardInput.BaseStream.Flush();
				proc.StandardInput.Close();
			}

			Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
			Task<string> errTask = proc.StandardError.ReadToEndAsync();
			bool exited = proc.WaitForExit(timeoutMs + 500);
			if (!exited) {
				try {
					proc.Kill();
				} catch {
				}
				return new GitProcessResult(-1, string.Empty, string.Empty, true, false);
			}

			string stdOut = outTask.GetAwaiter().GetResult();
			string stdErr = errTask.GetAwaiter().GetResult();
			return new GitProcessResult(proc.ExitCode, stdOut, stdErr, timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested, false);
		} catch (System.ComponentModel.Win32Exception) {
			return new GitProcessResult(-1, string.Empty, AppStrings.Git_Err_GitNotInstalled, false, true);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return new GitProcessResult(-1, string.Empty, ex.Message, false, false);
		}
	}, cancellationToken);

	private static Task<byte[]?> RunGitBinaryAsync(
		string repoRoot,
		IReadOnlyList<string> args,
		int timeoutMs,
		CancellationToken cancellationToken
	) => Task.Run<byte[]?>(() => {
		try {
			ProcessStartInfo psi = new(GitExecutableLocator.ResolveGitExecutable()) {
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			psi.ArgumentList.Add("-C");
			psi.ArgumentList.Add(repoRoot);
			psi.ArgumentList.Add("-c");
			psi.ArgumentList.Add("core.quotepath=false");
			foreach (string a in args) {
				psi.ArgumentList.Add(a);
			}

			using Process? proc = Process.Start(psi);
			if (proc is null) {
				return null;
			}

			using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(timeoutMs);
			using CancellationTokenRegistration reg = timeoutCts.Token.Register(() => {
				try {
					if (!proc.HasExited) {
						proc.Kill();
					}
				} catch {
				}
			});

			using MemoryStream ms = new();
			byte[] buf = new byte[16384];
			long total = 0;
			int read;
			while ((read = proc.StandardOutput.BaseStream.Read(buf, 0, buf.Length)) > 0) {
				total += read;
				if (total > MaxDiffTextBytes + 1024) {
					try {
						proc.Kill();
					} catch {
					}
					return new byte[MaxDiffTextBytes + 1];
				}
				ms.Write(buf, 0, read);
			}

			_ = proc.WaitForExit(timeoutMs);
			return proc.ExitCode == 0 ? ms.ToArray() : null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}, cancellationToken);
}
