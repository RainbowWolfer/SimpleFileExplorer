using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SimpleFileExplorer.Framework.FileOperations;

public enum BatchRenameScope : byte {
	StemOnly = 0,
	FullName = 1,
	ExtensionOnly = 2,
}

public enum BatchRenameNumberingMode : byte {
	None = 0,
	SuffixIndex = 1,
	PrefixIndex = 2,
	ReplaceWithBaseAndIndex = 3,
	CustomTemplate = 4,
}

public enum BatchRenameDateMode : byte {
	None = 0,
	PrefixIsoDate = 1,
	SuffixIsoDate = 2,
	PrefixCompactDate = 3,
}

public enum BatchRenameCaseMode : byte {
	None = 0,
	Lowercase = 1,
	Uppercase = 2,
	TitleCase = 3,
	LowercaseExtensionOnly = 4,
}

public enum BatchRenameRowStatus : byte {
	Excluded = 0,
	Unchanged = 1,
	Ready = 2,
	ConflictOrInvalid = 3,
}

public sealed record BatchRenameSourceItem(
	string FullPath,
	string ParentDirectory,
	string OriginalName,
	bool IsDirectory,
	DateTime ModifiedTime,
	bool IsIncluded = true
);

public sealed record BatchRenameOptions(
	BatchRenameScope Scope = BatchRenameScope.StemOnly,
	string FindText = "",
	string ReplaceText = "",
	bool UseRegex = false,
	bool MatchCase = false,
	BatchRenameNumberingMode NumberingMode = BatchRenameNumberingMode.None,
	string CustomBaseOrTemplate = "{name}_{n}",
	int StartNumber = 1,
	int StepNumber = 1,
	int PaddingDigits = 3,
	BatchRenameDateMode DateMode = BatchRenameDateMode.None,
	BatchRenameCaseMode CaseMode = BatchRenameCaseMode.None
);

public sealed record BatchRenamePreviewRow(
	int Index,
	BatchRenameSourceItem Source,
	string ProposedName,
	BatchRenameRowStatus Status,
	string? ErrorMessage,
	bool IsOverlongPath
) {
	public bool WillRename => Status == BatchRenameRowStatus.Ready;
}

public sealed record BatchRenamePlanResult(
	IReadOnlyList<BatchRenamePreviewRow> Rows,
	int TotalIncludedCount,
	int ChangedReadyCount,
	int ErrorCount,
	string? GlobalRegexError
) {
	public bool CanExecute => GlobalRegexError is null && ErrorCount == 0 && ChangedReadyCount > 0;
}

/// <summary>
/// 无副作用批量重命名纯计算与冲突检测引擎：
/// 支持主文件名/扩展名分离变换、普通/正则替换、序号与模板注入、修改日期注入、大小写转换，
/// 并精确识别批次内重名冲突与磁盘存量冲突（自动放行批次内移位编号如 <c>2-&gt;1, 1-&gt;0</c> 及 <c>A&lt;-&gt;B</c> 互换）。
/// </summary>
public static class BatchRenameEngine {
	public static BatchRenamePlanResult ComputePlan(
		IReadOnlyList<BatchRenameSourceItem> items,
		BatchRenameOptions options
	) {
		if (items is null || items.Count == 0) {
			return new BatchRenamePlanResult([], 0, 0, 0, null);
		}

		Regex? compiledFindRegex = null;
		if (!string.IsNullOrEmpty(options.FindText) && options.UseRegex) {
			try {
				RegexOptions rxOpts = RegexOptions.CultureInvariant;
				if (!options.MatchCase) {
					rxOpts |= RegexOptions.IgnoreCase;
				}
				compiledFindRegex = new Regex(options.FindText, rxOpts, TimeSpan.FromMilliseconds(50));
			} catch (ArgumentException ex) {
				List<BatchRenamePreviewRow> fallbackRows = new(items.Count);
				int inc = 0;
				for (int i = 0; i < items.Count; i++) {
					if (items[i].IsIncluded) {
						inc++;
					}
					fallbackRows.Add(new BatchRenamePreviewRow(
						Index: i,
						Source: items[i],
						ProposedName: items[i].OriginalName,
						Status: items[i].IsIncluded ? BatchRenameRowStatus.Unchanged : BatchRenameRowStatus.Excluded,
						ErrorMessage: null,
						IsOverlongPath: false
					));
				}
				return new BatchRenamePlanResult(fallbackRows, inc, 0, 0, LocalizationManager.Format(nameof(AppStrings.BatchRename_InvalidRegexFormat), "Invalid regular expression: {0}", ex.Message));
			}
		}

		int digits = Math.Clamp(options.PaddingDigits, 1, 8);
		int step = options.StepNumber == 0 ? 1 : options.StepNumber;
		string[] proposedNames = new string[items.Count];
		int activeCounterIndex = 0;
		int totalIncluded = 0;

		for (int i = 0; i < items.Count; i++) {
			BatchRenameSourceItem item = items[i];
			if (!item.IsIncluded) {
				proposedNames[i] = item.OriginalName;
				continue;
			}

			totalIncluded++;
			int numberVal = options.StartNumber + (activeCounterIndex * step);
			activeCounterIndex++;
			proposedNames[i] = TransformSingleName(item, options, compiledFindRegex, numberVal, digits);
		}

		// 收集本次批次中所有“即将腾出原文件名”的磁盘路径，使 002->001 / 001->000 或 A<->B 互换不会误判为与磁盘已有文件冲突
		HashSet<string> vacatingSourcePaths = new(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < items.Count; i++) {
			BatchRenameSourceItem item = items[i];
			if (!item.IsIncluded) {
				continue;
			}
			string candidate = proposedNames[i];
			if (!string.Equals(candidate, item.OriginalName, StringComparison.OrdinalIgnoreCase)) {
				_ = vacatingSourcePaths.Add(ExplorerLocation.NormalizeLocalPath(item.FullPath));
			}
		}

		// 统计批次内最终占用的目标路径（含未勾选或名称未变的项目），检测批次内互相撞名
		Dictionary<string, int> finalTargetCounts = new(items.Count, StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < items.Count; i++) {
			BatchRenameSourceItem item = items[i];
			string finalLeaf = item.IsIncluded ? proposedNames[i] : item.OriginalName;
			if (string.IsNullOrWhiteSpace(finalLeaf)) {
				continue;
			}
			string finalPath = ExplorerLocation.NormalizeLocalPath(Path.Combine(item.ParentDirectory, finalLeaf));
			finalTargetCounts.TryGetValue(finalPath, out int existingCount);
			finalTargetCounts[finalPath] = existingCount + 1;
		}

		List<BatchRenamePreviewRow> rows = new(items.Count);
		int readyCount = 0;
		int errorCount = 0;

		for (int i = 0; i < items.Count; i++) {
			BatchRenameSourceItem item = items[i];
			string candidate = proposedNames[i];

			if (!item.IsIncluded) {
				rows.Add(new BatchRenamePreviewRow(i, item, item.OriginalName, BatchRenameRowStatus.Excluded, null, false));
				continue;
			}

			string targetFullPath = string.IsNullOrEmpty(item.ParentDirectory)
				? candidate
				: Path.Combine(item.ParentDirectory, candidate);
			bool isOverlong = targetFullPath.Length >= FileNameValidator.ClassicMaxPathWarningThreshold;

			if (string.Equals(candidate, item.OriginalName, StringComparison.Ordinal)) {
				string normSelf = ExplorerLocation.NormalizeLocalPath(item.FullPath);
				if (finalTargetCounts.TryGetValue(normSelf, out int selfCnt) && selfCnt > 1) {
					errorCount++;
					rows.Add(new BatchRenamePreviewRow(i, item, candidate, BatchRenameRowStatus.ConflictOrInvalid, AppStrings.BatchRename_ConflictTargetInBatch, isOverlong));
				} else {
					rows.Add(new BatchRenamePreviewRow(i, item, candidate, BatchRenameRowStatus.Unchanged, null, isOverlong));
				}
				continue;
			}

			// 校验基本语法合法性（传 parentDirectory="" 跳过磁盘存在性检查，由下方感知批次移位的逻辑统一判断）
			FileNameValidationResult syntaxValidation = FileNameValidator.ValidateRename(candidate, parentDirectory: string.Empty, currentName: null);
			if (!syntaxValidation.IsValid) {
				errorCount++;
				rows.Add(new BatchRenamePreviewRow(
					Index: i,
					Source: item,
					ProposedName: candidate,
					Status: BatchRenameRowStatus.ConflictOrInvalid,
					ErrorMessage: syntaxValidation.ErrorMessage,
					IsOverlongPath: isOverlong
				));
				continue;
			}

			string normTarget = ExplorerLocation.NormalizeLocalPath(targetFullPath);
			if (finalTargetCounts.TryGetValue(normTarget, out int dupCount) && dupCount > 1) {
				errorCount++;
				rows.Add(new BatchRenamePreviewRow(
					Index: i,
					Source: item,
					ProposedName: candidate,
					Status: BatchRenameRowStatus.ConflictOrInvalid,
					ErrorMessage: AppStrings.BatchRename_ConflictInBatch,
					IsOverlongPath: isOverlong
				));
				continue;
			}

			bool isCaseOnlySelf = string.Equals(candidate, item.OriginalName, StringComparison.OrdinalIgnoreCase);
			if (!isCaseOnlySelf && !vacatingSourcePaths.Contains(normTarget) && ExistsOnDisk(normTarget)) {
				errorCount++;
				rows.Add(new BatchRenamePreviewRow(
					Index: i,
					Source: item,
					ProposedName: candidate,
					Status: BatchRenameRowStatus.ConflictOrInvalid,
					ErrorMessage: AppStrings.FileName_AlreadyExists,
					IsOverlongPath: isOverlong
				));
				continue;
			}

			readyCount++;
			rows.Add(new BatchRenamePreviewRow(
				Index: i,
				Source: item,
				ProposedName: candidate,
				Status: BatchRenameRowStatus.Ready,
				ErrorMessage: null,
				IsOverlongPath: isOverlong
			));
		}

		return new BatchRenamePlanResult(
			Rows: rows,
			TotalIncludedCount: totalIncluded,
			ChangedReadyCount: readyCount,
			ErrorCount: errorCount,
			GlobalRegexError: null
		);
	}

	private static string TransformSingleName(
		BatchRenameSourceItem item,
		BatchRenameOptions options,
		Regex? compiledFindRegex,
		int numberValue,
		int paddingDigits
	) {
		SplitStemAndExtension(item.OriginalName, item.IsDirectory, out string origStem, out string origDotExt);
		string stem = origStem;
		string extWithoutDot = origDotExt.StartsWith('.') ? origDotExt[1..] : origDotExt;
		bool hadLeadingDot = origDotExt.StartsWith('.');

		// 1. 查找与替换
		if (!string.IsNullOrEmpty(options.FindText)) {
			switch (options.Scope) {
				case BatchRenameScope.StemOnly:
					stem = ApplyFindReplace(stem, options, compiledFindRegex);
					break;

				case BatchRenameScope.ExtensionOnly:
					if (!item.IsDirectory && extWithoutDot.Length > 0) {
						extWithoutDot = ApplyFindReplace(extWithoutDot, options, compiledFindRegex).TrimStart('.');
					}
					break;

				case BatchRenameScope.FullName: {
					string fullReplaced = ApplyFindReplace(item.OriginalName, options, compiledFindRegex);
					SplitStemAndExtension(fullReplaced, item.IsDirectory, out stem, out string newDotExt);
					extWithoutDot = newDotExt.StartsWith('.') ? newDotExt[1..] : newDotExt;
					hadLeadingDot = newDotExt.StartsWith('.');
					break;
				}
			}
		}

		// 2. 序号或自定义模板
		string formattedNum = numberValue.ToString("D" + paddingDigits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
		DateTime effectiveTime = item.ModifiedTime.Year > 1970 ? item.ModifiedTime : DateTime.Now;

		switch (options.NumberingMode) {
			case BatchRenameNumberingMode.SuffixIndex:
				stem = stem.Length > 0 ? $"{stem}_{formattedNum}" : formattedNum;
				break;

			case BatchRenameNumberingMode.PrefixIndex:
				stem = stem.Length > 0 ? $"{formattedNum}_{stem}" : formattedNum;
				break;

			case BatchRenameNumberingMode.ReplaceWithBaseAndIndex: {
				string baseText = (options.CustomBaseOrTemplate ?? string.Empty).Trim();
				stem = baseText.Length > 0 ? $"{baseText}_{formattedNum}" : formattedNum;
				break;
			}

			case BatchRenameNumberingMode.CustomTemplate: {
				string tpl = string.IsNullOrEmpty(options.CustomBaseOrTemplate) ? "{name}_{n}" : options.CustomBaseOrTemplate;
				stem = ApplyCustomTemplate(tpl, stem, origStem, extWithoutDot, formattedNum, effectiveTime);
				break;
			}
		}

		// 3. 修改日期注入
		switch (options.DateMode) {
			case BatchRenameDateMode.PrefixIsoDate:
				stem = $"{effectiveTime:yyyy-MM-dd}_{stem}";
				break;
			case BatchRenameDateMode.SuffixIsoDate:
				stem = $"{stem}_{effectiveTime:yyyy-MM-dd}";
				break;
			case BatchRenameDateMode.PrefixCompactDate:
				stem = $"{effectiveTime:yyyyMMdd}_{stem}";
				break;
		}

		// 4. 大小写转换
		switch (options.CaseMode) {
			case BatchRenameCaseMode.Lowercase:
				if (options.Scope != BatchRenameScope.ExtensionOnly) {
					stem = stem.ToLowerInvariant();
				}
				if (!item.IsDirectory && options.Scope != BatchRenameScope.StemOnly) {
					extWithoutDot = extWithoutDot.ToLowerInvariant();
				}
				break;

			case BatchRenameCaseMode.Uppercase:
				if (options.Scope != BatchRenameScope.ExtensionOnly) {
					stem = stem.ToUpperInvariant();
				}
				if (!item.IsDirectory && options.Scope != BatchRenameScope.StemOnly) {
					extWithoutDot = extWithoutDot.ToUpperInvariant();
				}
				break;

			case BatchRenameCaseMode.TitleCase:
				if (options.Scope != BatchRenameScope.ExtensionOnly) {
					stem = ToCleanTitleCase(stem);
				}
				break;

			case BatchRenameCaseMode.LowercaseExtensionOnly:
				if (!item.IsDirectory) {
					extWithoutDot = extWithoutDot.ToLowerInvariant();
				}
				break;
		}

		if (item.IsDirectory || extWithoutDot.Length == 0) {
			return hadLeadingDot && extWithoutDot.Length == 0 && !item.IsDirectory
				? stem
				: stem;
		}

		return $"{stem}.{extWithoutDot}";
	}

	private static void SplitStemAndExtension(string name, bool isDirectory, out string stem, out string dotExtension) {
		if (isDirectory || string.IsNullOrEmpty(name)) {
			stem = name ?? string.Empty;
			dotExtension = string.Empty;
			return;
		}

		int lastDot = name.LastIndexOf('.');
		if (lastDot <= 0) {
			// 无后缀或像 .gitignore 这样的前导单点文件，整体视为主文件名
			stem = name;
			dotExtension = string.Empty;
			return;
		}

		stem = name[..lastDot];
		dotExtension = name[lastDot..];
	}

	private static string ApplyFindReplace(string input, BatchRenameOptions options, Regex? compiledRegex) {
		if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(options.FindText)) {
			return input;
		}

		if (options.UseRegex && compiledRegex is not null) {
			try {
				return compiledRegex.Replace(input, options.ReplaceText ?? string.Empty);
			} catch (RegexMatchTimeoutException) {
				return input;
			} catch (ArgumentException) {
				return input;
			}
		}

		StringComparison cmp = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
		return input.Replace(options.FindText, options.ReplaceText ?? string.Empty, cmp);
	}

	private static string ApplyCustomTemplate(
		string template,
		string currentStem,
		string originalStem,
		string extWithoutDot,
		string formattedNumber,
		DateTime modifiedTime
	) {
		StringBuilder sb = new(template);
		_ = sb.Replace("{name}", currentStem);
		_ = sb.Replace("{orig}", originalStem);
		_ = sb.Replace("{ext}", extWithoutDot);
		_ = sb.Replace("{n}", formattedNumber);
		_ = sb.Replace("{num}", formattedNumber);
		_ = sb.Replace("{#}", formattedNumber);
		_ = sb.Replace("{date}", modifiedTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
		_ = sb.Replace("{datetime}", modifiedTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
		return sb.ToString();
	}

	private static string ToCleanTitleCase(string text) {
		if (string.IsNullOrEmpty(text)) {
			return text;
		}

		char[] chars = text.ToCharArray();
		bool startOfWord = true;
		for (int i = 0; i < chars.Length; i++) {
			char c = chars[i];
			if (char.IsWhiteSpace(c) || c is '_' or '-' or '.') {
				startOfWord = true;
			} else if (startOfWord) {
				chars[i] = char.ToUpperInvariant(c);
				startOfWord = false;
			} else {
				chars[i] = char.ToLowerInvariant(c);
			}
		}
		return new string(chars);
	}

	private static bool ExistsOnDisk(string normalizedFullPath) {
		string ext = Win32FileSystemNative.ToExtendedLengthPath(normalizedFullPath);
		return File.Exists(ext) || Directory.Exists(ext);
	}
}
