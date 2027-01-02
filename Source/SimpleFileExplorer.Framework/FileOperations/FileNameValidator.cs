using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Shared;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.IO;

namespace SimpleFileExplorer.Framework.FileOperations;

public readonly record struct FileNameValidationResult(
	bool IsValid,
	bool IsUnchanged,
	string? ErrorMessage,
	int NameLength,
	int FullPathLength,
	bool IsOverlongPath
);

/// <summary>
/// Windows / NTFS 文件名合法性校验、主文件名选区计算与防重名默认名称生成器。
/// </summary>
public static class FileNameValidator {
	private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

	private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase) {
		"CON", "PRN", "AUX", "NUL",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
	};

	public const int ClassicMaxPathWarningThreshold = 260;

	public static FileNameValidationResult ValidateRename(
		string? candidateName,
		string parentDirectory,
		string? currentName = null
	) {
		string raw = candidateName ?? string.Empty;
		int nameLen = raw.Length;
		string combinedPath = string.IsNullOrEmpty(parentDirectory)
			? raw
			: Path.Combine(parentDirectory, raw);
		int fullPathLen = combinedPath.Length;
		bool isOverlong = fullPathLen >= ClassicMaxPathWarningThreshold;

		if (string.IsNullOrWhiteSpace(raw)) {
			return new FileNameValidationResult(
				IsValid: false,
				IsUnchanged: false,
				ErrorMessage: AppStrings.FileName_CannotBeEmpty,
				NameLength: nameLen,
				FullPathLength: fullPathLen,
				IsOverlongPath: isOverlong
			);
		}

		if (nameLen > InputLimits.FileName) {
			return new FileNameValidationResult(
				IsValid: false,
				IsUnchanged: false,
				ErrorMessage: LocalizationManager.Format(nameof(AppStrings.FileName_TooLongFormat), "Name cannot exceed {0} characters", InputLimits.FileName),
				NameLength: nameLen,
				FullPathLength: fullPathLen,
				IsOverlongPath: isOverlong
			);
		}

		if (raw is "." or "..") {
			return new FileNameValidationResult(
				IsValid: false,
				IsUnchanged: false,
				ErrorMessage: AppStrings.FileName_CannotBeDots,
				NameLength: nameLen,
				FullPathLength: fullPathLen,
				IsOverlongPath: isOverlong
			);
		}

		char lastChar = raw[^1];
		if (lastChar is ' ' or '.') {
			return new FileNameValidationResult(
				IsValid: false,
				IsUnchanged: false,
				ErrorMessage: AppStrings.FileName_TrailingSpaceOrDot,
				NameLength: nameLen,
				FullPathLength: fullPathLen,
				IsOverlongPath: isOverlong
			);
		}

		if (raw.IndexOfAny(InvalidFileNameChars) >= 0) {
			return new FileNameValidationResult(
				IsValid: false,
				IsUnchanged: false,
				ErrorMessage: AppStrings.FileName_InvalidChars,
				NameLength: nameLen,
				FullPathLength: fullPathLen,
				IsOverlongPath: isOverlong
			);
		}

		int dotIndex = raw.IndexOf('.');
		string stemForDeviceCheck = dotIndex > 0 ? raw[..dotIndex] : raw;
		if (ReservedDeviceNames.Contains(stemForDeviceCheck)) {
			return new FileNameValidationResult(
				IsValid: false,
				IsUnchanged: false,
				ErrorMessage: LocalizationManager.Format(nameof(AppStrings.FileName_ReservedDeviceFormat), "\"{0}\" is a reserved system device name", stemForDeviceCheck.ToUpperInvariant()),
				NameLength: nameLen,
				FullPathLength: fullPathLen,
				IsOverlongPath: isOverlong
			);
		}

		if (currentName is not null && string.Equals(raw, currentName, StringComparison.Ordinal)) {
			return new FileNameValidationResult(
				IsValid: true,
				IsUnchanged: true,
				ErrorMessage: null,
				NameLength: nameLen,
				FullPathLength: fullPathLen,
				IsOverlongPath: isOverlong
			);
		}

		bool isCaseOnlyRename = currentName is not null
			&& string.Equals(raw, currentName, StringComparison.OrdinalIgnoreCase)
			&& !string.Equals(raw, currentName, StringComparison.Ordinal);

		if (!isCaseOnlyRename && !string.IsNullOrEmpty(parentDirectory)) {
			string extCandidate = Win32FileSystemNative.ToExtendedLengthPath(combinedPath);
			if (File.Exists(extCandidate) || Directory.Exists(extCandidate)) {
				return new FileNameValidationResult(
					IsValid: false,
					IsUnchanged: false,
					ErrorMessage: AppStrings.FileName_AlreadyExists,
					NameLength: nameLen,
					FullPathLength: fullPathLen,
					IsOverlongPath: isOverlong
				);
			}
		}

		return new FileNameValidationResult(
			IsValid: true,
			IsUnchanged: false,
			ErrorMessage: null,
			NameLength: nameLen,
			FullPathLength: fullPathLen,
			IsOverlongPath: isOverlong
		);
	}

	/// <summary>
	/// 计算 F2 内联重命名时的默认选中区间：
	/// 文件夹与以“.”开头的单点配置文件（如 .gitignore）默认全选；常规文件仅选中扩展名前的主文件名。
	/// </summary>
	public static (int Start, int Length) GetInitialSelectionRange(string fileName, bool isDirectory) {
		if (string.IsNullOrEmpty(fileName)) {
			return (0, 0);
		}
		if (isDirectory) {
			return (0, fileName.Length);
		}
		int lastDot = fileName.LastIndexOf('.');
		if (lastDot <= 0) {
			return (0, fileName.Length);
		}
		return (0, lastDot);
	}

	/// <summary>
	/// 连续按 F2 时循环切换选区：主文件名 -> 全名（含扩展名）-> 仅扩展名 -> 主文件名。
	/// </summary>
	public static (int Start, int Length) GetNextCycledSelectionRange(
		string fileName,
		bool isDirectory,
		int currentStart,
		int currentLength
	) {
		if (string.IsNullOrEmpty(fileName) || isDirectory) {
			return (0, fileName.Length);
		}

		int lastDot = fileName.LastIndexOf('.');
		if (lastDot <= 0 || lastDot >= fileName.Length - 1) {
			return (0, fileName.Length);
		}

		int extStart = lastDot + 1;
		int extLength = fileName.Length - extStart;

		if (currentStart == 0 && currentLength == lastDot) {
			return (0, fileName.Length);
		}
		if (currentStart == 0 && currentLength == fileName.Length) {
			return (extStart, extLength);
		}
		return (0, lastDot);
	}

	public static string GenerateUniqueName(string parentDirectory, string templateName, bool isDirectory) {
		string cleanParent = ExplorerLocation.NormalizeLocalPath(parentDirectory);
		string firstPath = Path.Combine(cleanParent, templateName);
		if (!ExistsOnDisk(firstPath)) {
			return templateName;
		}

		string stem = templateName;
		string ext = string.Empty;
		if (!isDirectory) {
			int lastDot = templateName.LastIndexOf('.');
			if (lastDot > 0) {
				stem = templateName[..lastDot];
				ext = templateName[lastDot..];
			}
		}

		for (int index = 2; index < 10000; index++) {
			string candidate = $"{stem} ({index}){ext}";
			if (!ExistsOnDisk(Path.Combine(cleanParent, candidate))) {
				return candidate;
			}
		}

		return $"{stem}_{Guid.NewGuid().ToString("N")[..6]}{ext}";
	}

	private static bool ExistsOnDisk(string normalizedFullPath) {
		string extPath = Win32FileSystemNative.ToExtendedLengthPath(normalizedFullPath);
		return File.Exists(extPath) || Directory.Exists(extPath);
	}
}
