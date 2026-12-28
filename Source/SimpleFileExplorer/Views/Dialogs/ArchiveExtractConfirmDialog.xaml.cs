using DevExpress.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.ViewModels;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class ArchiveExtractConfirmDialog : UserControl {
	public ArchiveExtractConfirmDialog() {
		InitializeComponent();
		DataContext = new ArchiveExtractConfirmDialogViewModel();
	}
}

public sealed record ArchiveExtractPreviewRowViewModel(
	string Name,
	bool IsDirectory,
	IconNameEnum Icon,
	string RightMetaText
);

internal sealed record ArchiveExtractConfirmDialogParameter(
	ArchiveExtractPreviewInfo Preview,
	string HostDirectory
) {
	public bool Confirmed { get; set; }

	public bool ExtractIntoNamedSubfolder { get; set; } = true;
}

internal sealed class ArchiveExtractConfirmDialogViewModel : DialogViewModel<ArchiveExtractConfirmDialogParameter> {
	private readonly DialogCommand extractCommand;
	private readonly DialogCommand cancelCommand;
	private long? cachedFreeDiskBytes;

	public string ArchiveFileNameText {
		get => GetProperty(() => ArchiveFileNameText) ?? string.Empty;
		private set => SetProperty(() => ArchiveFileNameText, value);
	}

	public string ArchiveFullPathText {
		get => GetProperty(() => ArchiveFullPathText) ?? string.Empty;
		private set => SetProperty(() => ArchiveFullPathText, value);
	}

	public string FormatBadgeText {
		get => GetProperty(() => FormatBadgeText) ?? "ARCHIVE";
		private set => SetProperty(() => FormatBadgeText, value);
	}

	public string MetricsSummaryText {
		get => GetProperty(() => MetricsSummaryText) ?? string.Empty;
		private set => SetProperty(() => MetricsSummaryText, value);
	}

	public string TopLevelSectionTitle {
		get => GetProperty(() => TopLevelSectionTitle) ?? string.Empty;
		private set => SetProperty(() => TopLevelSectionTitle, value);
	}

	public IReadOnlyList<ArchiveExtractPreviewRowViewModel> PreviewRows {
		get => GetProperty(() => PreviewRows) ?? [];
		private set => SetProperty(() => PreviewRows, value);
	}

	public string OverflowItemsText {
		get => GetProperty(() => OverflowItemsText) ?? string.Empty;
		private set => SetProperty(() => OverflowItemsText, value);
	}

	public Visibility OverflowVisibility {
		get => GetProperty(() => OverflowVisibility);
		private set => SetProperty(() => OverflowVisibility, value);
	}

	public bool ExtractIntoNamedSubfolder {
		get => GetProperty(() => ExtractIntoNamedSubfolder);
		set {
			if (SetProperty(() => ExtractIntoNamedSubfolder, value)) {
				UpdateDestinationAndConflictState();
			}
		}
	}

	public string SubfolderCheckBoxLabel {
		get => GetProperty(() => SubfolderCheckBoxLabel) ?? string.Empty;
		private set => SetProperty(() => SubfolderCheckBoxLabel, value);
	}

	public string TargetOutputPathText {
		get => GetProperty(() => TargetOutputPathText) ?? string.Empty;
		private set => SetProperty(() => TargetOutputPathText, value);
	}

	public string WarningText {
		get => GetProperty(() => WarningText) ?? string.Empty;
		private set {
			if (SetProperty(() => WarningText, value)) {
				RaisePropertyChanged(nameof(WarningVisibility));
			}
		}
	}

	public Visibility WarningVisibility =>
		string.IsNullOrEmpty(WarningText) ? Visibility.Collapsed : Visibility.Visible;

	public ArchiveExtractConfirmDialogViewModel() {
		DialogTitle = "解压归档确认";
		OverflowVisibility = Visibility.Collapsed;

		extractCommand = new DialogCommand("Extract", "开始解压(E)", new DelegateCommand<DialogCommandResult>(OnExtractConfirmed)) {
			IsPrimary = true,
		};
		cancelCommand = new DialogCommand(MessageBoxResult.Cancel, "取消", new DelegateCommand<DialogCommandResult>(r => {
			if (Parameter is not null) {
				Parameter.Confirmed = false;
			}
			r.CloseWindow = true;
			r.DialogResultFlag = false;
		}));
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield return extractCommand;
		yield return cancelCommand;
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		ArchiveExtractPreviewInfo info = Parameter.Preview;
		ArchiveFileNameText = info.ArchiveFileName;
		ArchiveFullPathText = info.ArchiveLocalPath;
		FormatBadgeText = info.FormatLabel;

		cachedFreeDiskBytes = TryQueryAvailableFreeSpace(Parameter.HostDirectory);
		string ratioPart = ArchiveFileSystemProvider.FormatCompressionRatioText(info.CompressedBytes, info.UncompressedBytes);
		string sizeSegment = string.IsNullOrEmpty(ratioPart)
			? $"{FileFormatHelper.FormatSize(info.CompressedBytes)} → {FileFormatHelper.FormatSize(info.UncompressedBytes)}"
			: $"{FileFormatHelper.FormatSize(info.CompressedBytes)} → {FileFormatHelper.FormatSize(info.UncompressedBytes)} ({ratioPart})";
		string diskPart = cachedFreeDiskBytes is long freeBytes
			? $"  ·  磁盘可用 {FileFormatHelper.FormatSize(freeBytes)}"
			: string.Empty;
		MetricsSummaryText = $"{info.TotalFileCount:N0} 个文件 · {info.TotalDirectoryCount:N0} 个文件夹  ·  {sizeSegment}{diskPart}";

		TopLevelSectionTitle = info.TopLevelItemCount > 0
			? $"包内顶层内容 ({info.TopLevelItemCount:N0} 项)"
			: "包内顶层内容 (空归档)";

		List<ArchiveExtractPreviewRowViewModel> rows = new(info.PreviewTopLevelItems.Count);
		foreach (ArchiveTopLevelPreviewItem item in info.PreviewTopLevelItems) {
			string rightMeta = item.IsDirectory
				? $"{item.ChildItemCount:N0} 项 · {FileFormatHelper.FormatSize(item.SizeBytes)}"
				: FileFormatHelper.FormatSize(item.SizeBytes);
			rows.Add(new ArchiveExtractPreviewRowViewModel(
				Name: item.Name,
				IsDirectory: item.IsDirectory,
				Icon: item.IsDirectory ? IconNameEnum.Folder_Regular : IconNameEnum.Document_Regular,
				RightMetaText: rightMeta
			));
		}
		PreviewRows = rows;

		if (info.OverflowTopLevelCount > 0) {
			OverflowItemsText = $"… 另有 {info.OverflowTopLevelCount:N0} 个顶层项目未逐一列出";
			OverflowVisibility = Visibility.Visible;
		} else {
			OverflowItemsText = string.Empty;
			OverflowVisibility = Visibility.Collapsed;
		}

		string stem = ArchiveFileSystemProvider.StripArchiveExtension(info.ArchiveFileName);
		SubfolderCheckBoxLabel = $"解压到同名子文件夹 “{stem}\\”";

		bool defaultSubfolder = !info.HasSingleMatchingRootFolder;
		Parameter.ExtractIntoNamedSubfolder = defaultSubfolder;
		SetProperty(() => ExtractIntoNamedSubfolder, defaultSubfolder);
		UpdateDestinationAndConflictState();
	}

	private void UpdateDestinationAndConflictState() {
		if (Parameter is null) {
			return;
		}

		ArchiveExtractPreviewInfo info = Parameter.Preview;
		string hostDir = Parameter.HostDirectory;
		string stem = ArchiveFileSystemProvider.StripArchiveExtension(info.ArchiveFileName);
		string targetDir = ExtractIntoNamedSubfolder
			? Path.Combine(hostDir, stem)
			: hostDir;

		TargetOutputPathText = targetDir.EndsWith('\\') ? targetDir : (targetDir + "\\");

		List<string> warnings = [];
		if (cachedFreeDiskBytes is long freeBytes && info.UncompressedBytes > freeBytes) {
			warnings.Add($"目标磁盘剩余空间 ({FileFormatHelper.FormatSize(freeBytes)}) 小于解压所需大小 ({FileFormatHelper.FormatSize(info.UncompressedBytes)})");
		}

		try {
			if (ExtractIntoNamedSubfolder) {
				if (File.Exists(targetDir)) {
					warnings.Add($"同级目录已存在同名文件 “{stem}”，无法创建同名文件夹");
				} else if (Directory.Exists(targetDir)) {
					warnings.Add($"同名文件夹 “{stem}\\” 已存在，重名文件将被覆盖");
				}
			} else if (info.AllTopLevelNames.Count > 0) {
				int conflictCount = 0;
				foreach (string topName in info.AllTopLevelNames) {
					string candidate = Path.Combine(hostDir, topName);
					if (Directory.Exists(candidate) || File.Exists(candidate)) {
						conflictCount++;
					}
				}
				if (conflictCount > 0) {
					warnings.Add($"同级目录已存在 {conflictCount:N0} 个同名项，重名文件将被覆盖");
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		if (info.HasEncryptedEntries) {
			warnings.Add("归档包含密码加密条目，加密文件无法直接解压");
		}

		WarningText = warnings.Count > 0 ? string.Join("；", warnings) : string.Empty;
	}

	private void OnExtractConfirmed(DialogCommandResult result) {
		if (Parameter is not null) {
			Parameter.Confirmed = true;
			Parameter.ExtractIntoNamedSubfolder = ExtractIntoNamedSubfolder;
		}
		result.CloseWindow = true;
		result.DialogResultFlag = true;
	}

	private static long? TryQueryAvailableFreeSpace(string directoryPath) {
		if (string.IsNullOrWhiteSpace(directoryPath)) {
			return null;
		}
		try {
			string? root = Path.GetPathRoot(directoryPath);
			if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) {
				return null;
			}
			DriveInfo di = new(root);
			if (di.IsReady) {
				return di.AvailableFreeSpace;
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return null;
	}
}
