using SimpleFileExplorer.Framework.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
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

	public IconNameEnum HeaderIcon { get; private set => SetProperty(ref field, value, nameof(HeaderIcon)); }

	public IconNameEnum TargetIcon { get; private set => SetProperty(ref field, value, nameof(TargetIcon)); }

	public string HeadlineText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(HeadlineText)); } = string.Empty;

	public string SubHeadlineText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SubHeadlineText)); } = string.Empty;

	public string SourceSectionTitle { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SourceSectionTitle)); } = string.Empty;

	public IReadOnlyList<DragDropPreviewRowItem> PreviewItems { get; private set => SetProperty(ref field, value, nameof(PreviewItems)); } = [];

	public bool HasOverflowItems { get; private set => SetProperty(ref field, value, nameof(HasOverflowItems)); }

	public string OverflowCountText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(OverflowCountText)); } = string.Empty;

	public string TargetDisplayPath { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(TargetDisplayPath)); } = string.Empty;

	public bool DoNotAskAgain { get; set => SetProperty(ref field, value, nameof(DoNotAskAgain)); }

	public DragDropConfirmDialogViewModel() {
		DialogTitle = AppStrings.DragDrop_DialogTitle;
		HeaderIcon = IconNameEnum.FolderArrowRight_Regular;
		TargetIcon = IconNameEnum.Folder_Regular;

		moveCommand = new DialogCommand("Move", AppStrings.DragDrop_MoveAccessKey, new DelegateCommand<DialogCommandResult>(r => CompleteWith(r, DragDropConfirmChoice.Move)));
		copyCommand = new DialogCommand("Copy", AppStrings.DragDrop_CopyAccessKey, new DelegateCommand<DialogCommandResult>(r => CompleteWith(r, DragDropConfirmChoice.Copy)));
		recycleCommand = new DialogCommand("Recycle", AppStrings.DragDrop_RecycleAccessKey, new DelegateCommand<DialogCommandResult>(r => CompleteWith(r, DragDropConfirmChoice.MoveToRecycleBin))) {
			IsPrimary = true,
		};
		cancelCommand = new DialogCommand(MessageBoxResult.Cancel, AppStrings.Common_Cancel, new DelegateCommand<DialogCommandResult>(r => {
			Parameter?.Choice = DragDropConfirmChoice.Cancel;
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
			? $"\"{ExtractLeafLabel(req.SourcePaths![0])}\""
			: LocalizationManager.FormatText(AppStrings.TreeMenu_CountItemsFormat, count);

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
		OverflowCountText = overflow > 0 ? LocalizationManager.FormatText(AppStrings.DragDrop_OverflowFormat, overflow) : string.Empty;
		SourceSectionTitle = LocalizationManager.FormatText(AppStrings.DragDrop_SourceSectionFormat, count);

		if (req.TargetIsRecycleBin) {
			DialogTitle = AppStrings.DragDrop_RecycleTitle;
			HeaderIcon = IconNameEnum.BinRecycle_Regular;
			TargetIcon = IconNameEnum.BinRecycleFull_Regular;
			HeadlineText = LocalizationManager.FormatText(AppStrings.DragDrop_RecycleHeadlineFormat, countText);
			SubHeadlineText = AppStrings.DragDrop_RecycleSubHeadline;
			TargetDisplayPath = AppStrings.Location_RecycleBin;
		} else {
			string targetLeaf = ExtractLeafLabel(req.TargetDirectory);
			DialogTitle = req.IsMove ? AppStrings.DragDrop_ConfirmMoveTitle : AppStrings.DragDrop_ConfirmCopyTitle;
			HeaderIcon = IconNameEnum.FolderArrowRight_Regular;
			TargetIcon = req.TargetDirectory.Length <= 3 ? IconNameEnum.HardDrive_Regular : IconNameEnum.Folder_Regular;
			HeadlineText = LocalizationManager.FormatText(
				req.IsMove ? AppStrings.DragDrop_MoveHeadlineFormat : AppStrings.DragDrop_CopyHeadlineFormat,
				countText,
				targetLeaf
			);
			SubHeadlineText = AppStrings.DragDrop_DefaultActionHint;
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
