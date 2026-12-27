using DevExpress.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class DragDropConfirmDialog : UserControl {
	public DragDropConfirmDialog() {
		InitializeComponent();
		DataContext = new DragDropConfirmDialogViewModel();
	}
}

public enum DragDropConfirmChoice : byte {
	Cancel = 0,
	Move = 1,
	Copy = 2,
	MoveToRecycleBin = 3,
}

public sealed record DragDropPreviewRowItem(
	string DisplayName,
	string FullPath,
	IconNameEnum Icon
);

internal sealed record DragDropConfirmDialogParameter(FileDropRequest Request) {
	public DragDropConfirmChoice Choice { get; set; } = DragDropConfirmChoice.Cancel;

	public bool DisableConfirmDragDrop { get; set; }
}

internal sealed class DragDropConfirmDialogViewModel : DialogViewModel<DragDropConfirmDialogParameter> {
	private const int MaxPreviewRows = 6;

	private readonly DialogCommand moveCommand;
	private readonly DialogCommand copyCommand;
	private readonly DialogCommand recycleCommand;
	private readonly DialogCommand cancelCommand;

	public IconNameEnum HeaderIcon {
		get => GetProperty(() => HeaderIcon);
		private set => SetProperty(() => HeaderIcon, value);
	}

	public IconNameEnum TargetIcon {
		get => GetProperty(() => TargetIcon);
		private set => SetProperty(() => TargetIcon, value);
	}

	public string HeadlineText {
		get => GetProperty(() => HeadlineText) ?? string.Empty;
		private set => SetProperty(() => HeadlineText, value);
	}

	public string SubHeadlineText {
		get => GetProperty(() => SubHeadlineText) ?? string.Empty;
		private set => SetProperty(() => SubHeadlineText, value);
	}

	public string SourceSectionTitle {
		get => GetProperty(() => SourceSectionTitle) ?? string.Empty;
		private set => SetProperty(() => SourceSectionTitle, value);
	}

	public IReadOnlyList<DragDropPreviewRowItem> PreviewItems {
		get => GetProperty(() => PreviewItems) ?? [];
		private set => SetProperty(() => PreviewItems, value);
	}

	public bool HasOverflowItems {
		get => GetProperty(() => HasOverflowItems);
		private set => SetProperty(() => HasOverflowItems, value);
	}

	public string OverflowCountText {
		get => GetProperty(() => OverflowCountText) ?? string.Empty;
		private set => SetProperty(() => OverflowCountText, value);
	}

	public string TargetDisplayPath {
		get => GetProperty(() => TargetDisplayPath) ?? string.Empty;
		private set => SetProperty(() => TargetDisplayPath, value);
	}

	public bool DoNotAskAgain {
		get => GetProperty(() => DoNotAskAgain);
		set => SetProperty(() => DoNotAskAgain, value);
	}

	public DragDropConfirmDialogViewModel() {
		DialogTitle = "拖拽操作确认";
		HeaderIcon = IconNameEnum.FolderArrowRight_Regular;
		TargetIcon = IconNameEnum.Folder_Regular;

		moveCommand = new DialogCommand("Move", "移动(M)", new DelegateCommand<DialogCommandResult>(r => CompleteWith(r, DragDropConfirmChoice.Move)));
		copyCommand = new DialogCommand("Copy", "复制(C)", new DelegateCommand<DialogCommandResult>(r => CompleteWith(r, DragDropConfirmChoice.Copy)));
		recycleCommand = new DialogCommand("Recycle", "移入回收站(D)", new DelegateCommand<DialogCommandResult>(r => CompleteWith(r, DragDropConfirmChoice.MoveToRecycleBin))) {
			IsPrimary = true,
		};
		cancelCommand = new DialogCommand(MessageBoxResult.Cancel, "取消", new DelegateCommand<DialogCommandResult>(r => {
			if (Parameter is not null) {
				Parameter.Choice = DragDropConfirmChoice.Cancel;
			}
			r.CloseWindow = true;
			r.DialogResultFlag = false;
		}));
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		if (Parameter?.Request.TargetIsRecycleBin == true) {
			yield return recycleCommand;
			yield return cancelCommand;
			yield break;
		}

		yield return moveCommand;
		yield return copyCommand;
		yield return cancelCommand;
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		FileDropRequest req = Parameter.Request;
		int count = req.SourcePaths?.Count ?? 0;
		string countText = count == 1
			? $"“{ExtractLeafLabel(req.SourcePaths![0])}”"
			: $"{count} 个项目";

		List<DragDropPreviewRowItem> rows = new(Math.Min(count, MaxPreviewRows));
		if (req.SourcePaths is not null) {
			int take = Math.Min(req.SourcePaths.Count, MaxPreviewRows);
			for (int i = 0; i < take; i++) {
				string p = req.SourcePaths[i];
				bool isDir = Directory.Exists(p);
				rows.Add(new DragDropPreviewRowItem(
					DisplayName: ExtractLeafLabel(p),
					FullPath: p,
					Icon: isDir ? IconNameEnum.Folder_Regular : IconNameEnum.Document_Regular
				));
			}
		}

		PreviewItems = rows;
		int overflow = Math.Max(0, count - rows.Count);
		HasOverflowItems = overflow > 0;
		OverflowCountText = overflow > 0 ? $"… 以及其余 {overflow} 个项目" : string.Empty;
		SourceSectionTitle = $"待处理项目（共 {count} 项）";

		if (req.TargetIsRecycleBin) {
			DialogTitle = "拖拽移入回收站确认";
			HeaderIcon = IconNameEnum.BinRecycle_Regular;
			TargetIcon = IconNameEnum.BinRecycleFull_Regular;
			HeadlineText = $"确定要将 {countText} 移入回收站吗？";
			SubHeadlineText = "移入回收站后，仍可按 Ctrl+Z 撤销或前往左侧“回收站”随时还原。";
			TargetDisplayPath = "回收站";
		} else {
			string defaultVerb = req.IsMove ? "移动" : "复制";
			string targetLeaf = ExtractLeafLabel(req.TargetDirectory);
			DialogTitle = $"拖拽{defaultVerb}确认";
			HeaderIcon = IconNameEnum.FolderArrowRight_Regular;
			TargetIcon = req.TargetDirectory.Length <= 3 ? IconNameEnum.HardDrive_Regular : IconNameEnum.Folder_Regular;
			HeadlineText = $"即将将 {countText} {defaultVerb}到“{targetLeaf}”";
			SubHeadlineText = "当前高亮按钮为系统按盘符/修饰键判定的默认动作，你也可以直接改点另一动作：";
			TargetDisplayPath = req.TargetDirectory;

			moveCommand.IsPrimary = req.IsMove;
			copyCommand.IsPrimary = !req.IsMove;
		}

		InitializeDialogCommands();
	}

	private void CompleteWith(DialogCommandResult result, DragDropConfirmChoice choice) {
		if (Parameter is not null) {
			Parameter.Choice = choice;
			Parameter.DisableConfirmDragDrop = DoNotAskAgain;
		}
		result.CloseWindow = true;
		result.DialogResultFlag = true;
	}

	private static string ExtractLeafLabel(string path) {
		if (string.IsNullOrWhiteSpace(path)) {
			return string.Empty;
		}
		string trimmed = path.TrimEnd('\\', '/');
		string leaf = Path.GetFileName(trimmed);
		return string.IsNullOrEmpty(leaf) ? path : leaf;
	}
}
