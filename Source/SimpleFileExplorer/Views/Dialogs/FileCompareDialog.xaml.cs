using SimpleFileExplorer.Framework.Mvvm;
using DiffPlex.DiffBuilder.Model;
using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class FileCompareDialog : UserControl {
	private readonly FileCompareDialogViewModel viewModel;

	public FileCompareDialog() {
		InitializeComponent();
		viewModel = new FileCompareDialogViewModel();
		viewModel.ScrollToRowRequested += OnScrollToRowRequested;
		DataContext = viewModel;
	}

	private void OnScrollToRowRequested(bool isSideBySide, int rowIndex) {
		ListBox target = isSideBySide ? SideBySideListBox : UnifiedListBox;
		if (target.Items.Count == 0 || (uint)rowIndex >= (uint)target.Items.Count) {
			return;
		}
		target.SelectedIndex = rowIndex;
		target.ScrollIntoView(target.Items[rowIndex]);
	}

	private void DirectoryDiffListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		if (e.OriginalSource is DependencyObject src && ViewHelper.FindVisualParent<ListBoxItem>(src) is null) {
			return;
		}
		if (DirectoryDiffListBox.SelectedItem is FolderDiffRowViewModel row && row.CanDrillDownFileCompare) {
			viewModel.DrillDownCompareFiles(row.LeftFullPath!, row.RightFullPath!);
			e.Handled = true;
		}
	}
}

/// <summary>将 DiffPlex 的行内词/字符级 SubSpans 渲染为带局部高亮底色的 TextBlock Inlines。</summary>
internal static class DiffInlineRunHelper {
	public static readonly DependencyProperty LineSideProperty = DependencyProperty.RegisterAttached(
		"LineSide",
		typeof(DiffLineSide),
		typeof(DiffInlineRunHelper),
		new PropertyMetadata(null, OnLineSideChanged)
	);

	public static DiffLineSide? GetLineSide(DependencyObject obj) => (DiffLineSide?)obj.GetValue(LineSideProperty);

	public static void SetLineSide(DependencyObject obj, DiffLineSide? value) => obj.SetValue(LineSideProperty, value);

	private static void OnLineSideChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not TextBlock tb) {
			return;
		}

		tb.Inlines.Clear();
		if (e.NewValue is not DiffLineSide side) {
			return;
		}

		if (side.SubSpans is not { Count: > 0 }) {
			tb.Inlines.Add(new Run(side.Text));
			return;
		}

		Brush? insertedInlineBrush = tb.TryFindResource("Brush.Diff.Inserted.InlineBackground") as Brush;
		Brush? deletedInlineBrush = tb.TryFindResource("Brush.Diff.Deleted.InlineBackground") as Brush;

		foreach (DiffSubSpan span in side.SubSpans) {
			Run run = new(span.Text);
			if (span.Kind == ChangeType.Inserted && insertedInlineBrush is not null) {
				run.Background = insertedInlineBrush;
			} else if (span.Kind == ChangeType.Deleted && deletedInlineBrush is not null) {
				run.Background = deletedInlineBrush;
			}
			tb.Inlines.Add(run);
		}
	}
}

internal sealed record FileCompareDialogParameter(
	string LeftPath,
	string RightPath
);

internal sealed class SideBySideDiffRowViewModel {
	public int SourceRowIndex { get; }
	public DiffLineSide LeftSide { get; }
	public DiffLineSide RightSide { get; }
	public bool HasDifference { get; }
	public string LeftLineNumberText => LeftSide.LineNumber is int n ? n.ToString(CultureInfo.InvariantCulture) : string.Empty;
	public string RightLineNumberText => RightSide.LineNumber is int n ? n.ToString(CultureInfo.InvariantCulture) : string.Empty;
	public Brush LeftRowBackground { get; }
	public Brush RightRowBackground { get; }

	public SideBySideDiffRowViewModel(SideBySideDiffRow row, Func<ChangeType, Brush> brushResolver) {
		SourceRowIndex = row.RowIndex;
		LeftSide = row.Left;
		RightSide = row.Right;
		HasDifference = row.HasDifference;
		LeftRowBackground = brushResolver(row.Left.Kind);
		RightRowBackground = brushResolver(row.Right.Kind);
	}
}

internal sealed class UnifiedDiffRowViewModel {
	public int SourceRowIndex { get; }
	public string LeftLineNumberText { get; }
	public string RightLineNumberText { get; }
	public string Prefix { get; }
	public string Text { get; }
	public bool HasDifference { get; }
	public Brush RowBackground { get; }
	public Brush PrefixForeground { get; }

	public UnifiedDiffRowViewModel(
		UnifiedDiffRow row,
		Func<ChangeType, Brush> bgResolver,
		Func<ChangeType, Brush> fgResolver
	) {
		SourceRowIndex = row.RowIndex;
		LeftLineNumberText = row.LeftLineNumber is int l ? l.ToString(CultureInfo.InvariantCulture) : string.Empty;
		RightLineNumberText = row.RightLineNumber is int r ? r.ToString(CultureInfo.InvariantCulture) : string.Empty;
		Prefix = row.Prefix;
		Text = row.Text;
		HasDifference = row.HasDifference;
		RowBackground = bgResolver(row.Kind);
		PrefixForeground = fgResolver(row.Kind);
	}
}

internal sealed record BinaryCompareMetricRow(
	string Label,
	string LeftValue,
	string RightValue,
	Brush ValueBrush
);

internal sealed class FolderDiffRowViewModel {
	public string RelativePath { get; }
	public bool IsDirectory { get; }
	public FolderDiffItemStatus Status { get; }
	public string? LeftFullPath { get; }
	public string? RightFullPath { get; }
	public string StatusLabel { get; }
	public Brush StatusBadgeBackground { get; }
	public Brush StatusBadgeForeground { get; }
	public IconNameEnum ItemIcon => IsDirectory ? IconNameEnum.Folder_Regular : IconNameEnum.Document_Regular;
	public Brush ItemIconBrush { get; }
	public string LeftSizeText { get; }
	public string RightSizeText { get; }
	public bool CanDrillDownFileCompare =>
		!IsDirectory
		&& Status is FolderDiffItemStatus.Modified or FolderDiffItemStatus.Identical
		&& !string.IsNullOrEmpty(LeftFullPath)
		&& !string.IsNullOrEmpty(RightFullPath);

	public FolderDiffRowViewModel(
		FolderDiffItem item,
		Brush badgeBg,
		Brush badgeFg,
		Brush iconBrush
	) {
		RelativePath = item.RelativePath;
		IsDirectory = item.IsDirectory;
		Status = item.Status;
		LeftFullPath = item.LeftFullPath;
		RightFullPath = item.RightFullPath;
		StatusBadgeBackground = badgeBg;
		StatusBadgeForeground = badgeFg;
		ItemIconBrush = iconBrush;
		StatusLabel = item.Status switch {
			FolderDiffItemStatus.Modified => AppStrings.Compare_StatusModified,
			FolderDiffItemStatus.LeftOnly => AppStrings.Compare_StatusLeftOnly,
			FolderDiffItemStatus.RightOnly => AppStrings.Compare_StatusRightOnly,
			FolderDiffItemStatus.KindMismatch => AppStrings.Compare_StatusKindMismatch,
			_ => AppStrings.Compare_StatusIdentical,
		};
		LeftSizeText = item.LeftSize is long ls ? FileFormatHelper.FormatSize(ls) : (item.IsDirectory && item.LeftFullPath is not null ? AppStrings.Compare_FolderPlaceholder : "—");
		RightSizeText = item.RightSize is long rs ? FileFormatHelper.FormatSize(rs) : (item.IsDirectory && item.RightFullPath is not null ? AppStrings.Compare_FolderPlaceholder : "—");
	}
}

internal sealed class FileCompareDialogViewModel : DialogViewModel<FileCompareDialogParameter> {
	private readonly DialogCommand closeDialogCommand;
	private CancellationTokenSource? compareCts;
	private FileCompareSnapshot? currentSnapshot;
	private string? parentDirectoryLeftPath;
	private string? parentDirectoryRightPath;
	private int activeDiffBlockIndex = -1;
	private List<int> activeVisibleDiffBlockIndices = [];

	public event Action<bool, int>? ScrollToRowRequested;

	public string LeftPath { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(LeftPath)); } = string.Empty;

	public string RightPath { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RightPath)); } = string.Empty;

	public string LeftDisplayName { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(LeftDisplayName)); } = string.Empty;

	public string RightDisplayName { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RightDisplayName)); } = string.Empty;

	public string LeftEncodingLabel { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(LeftEncodingLabel)); } = string.Empty;

	public string RightEncodingLabel { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RightEncodingLabel)); } = string.Empty;

	public bool IsLoading {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsLoading))) {
				RaiseViewVisibilities();
			}
		}
	}

	public FileCompareResultKind ActiveResultKind {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ActiveResultKind))) {
				RaiseViewVisibilities();
			}
		}
	}

	public string ErrorMessage { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ErrorMessage)); } = string.Empty;

	public string SummaryStatsText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(SummaryStatsText)); } = string.Empty;

	public bool IsSideBySideMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsSideBySideMode))) {
				RebuildVisibleTextRows();
				RaiseViewVisibilities();
			}
		}
	}

	public bool ShowOnlyDifferences {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ShowOnlyDifferences))) {
				RebuildVisibleTextRows();
			}
		}
	}

	public bool IgnoreWhitespace {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IgnoreWhitespace))) {
				_ = RunCompareAsync();
			}
		}
	}

	public bool ShowOnlyDirectoryDifferences {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ShowOnlyDirectoryDifferences))) {
				RebuildVisibleDirectoryRows();
			}
		}
	}

	public IReadOnlyList<SideBySideDiffRowViewModel> VisibleSideBySideRows { get; private set => SetProperty(ref field, value, nameof(VisibleSideBySideRows)); } = [];

	public IReadOnlyList<UnifiedDiffRowViewModel> VisibleUnifiedRows { get; private set => SetProperty(ref field, value, nameof(VisibleUnifiedRows)); } = [];

	public IReadOnlyList<BinaryCompareMetricRow> BinaryMetricRows { get; private set => SetProperty(ref field, value, nameof(BinaryMetricRows)); } = [];

	public IReadOnlyList<FolderDiffRowViewModel> VisibleDirectoryItems { get; private set => SetProperty(ref field, value, nameof(VisibleDirectoryItems)); } = [];

	public string BinaryVerdictText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(BinaryVerdictText)); } = string.Empty;

	public IconNameEnum BinaryVerdictIcon { get; private set => SetProperty(ref field, value, nameof(BinaryVerdictIcon)); }

	public Brush BinaryVerdictBrush { get; private set => SetProperty(ref field, value, nameof(BinaryVerdictBrush)); } = Brushes.Gray;

	public bool HasDiffBlocks => activeVisibleDiffBlockIndices.Count > 0;

	public Visibility LoadingVisibility => IsLoading ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ErrorVisibility => !IsLoading && ActiveResultKind == FileCompareResultKind.Error ? Visibility.Visible : Visibility.Collapsed;

	public Visibility TextDiffToolbarVisibility => !IsLoading && ActiveResultKind == FileCompareResultKind.TextFiles ? Visibility.Visible : Visibility.Collapsed;

	public Visibility DirectoryDiffToolbarVisibility => !IsLoading && ActiveResultKind == FileCompareResultKind.Directories ? Visibility.Visible : Visibility.Collapsed;

	public Visibility SideBySideListVisibility => !IsLoading && ActiveResultKind == FileCompareResultKind.TextFiles && IsSideBySideMode ? Visibility.Visible : Visibility.Collapsed;

	public Visibility UnifiedListVisibility => !IsLoading && ActiveResultKind == FileCompareResultKind.TextFiles && !IsSideBySideMode ? Visibility.Visible : Visibility.Collapsed;

	public Visibility BinaryCompareVisibility => !IsLoading && ActiveResultKind == FileCompareResultKind.BinaryFiles ? Visibility.Visible : Visibility.Collapsed;

	public Visibility DirectoryCompareVisibility => !IsLoading && ActiveResultKind == FileCompareResultKind.Directories ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ReturnToDirectoryButtonVisibility =>
		!string.IsNullOrEmpty(parentDirectoryLeftPath) && !string.IsNullOrEmpty(parentDirectoryRightPath)
			? Visibility.Visible
			: Visibility.Collapsed;

	private ResolvedExternalCompareTool? ResolveConfiguredExternalTool() {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		return FileCompareService.Instance.ResolveExternalTool(
			settings.ExternalCompareToolPreset,
			settings.CustomExternalCompareToolPath,
			settings.CustomExternalCompareToolArgs
		);
	}

	public bool CanOpenExternalTool => ResolveConfiguredExternalTool() is not null;

	public string ExternalToolButtonLabel => ResolveConfiguredExternalTool() is { } t ? LocalizationManager.FormatText(AppStrings.Compare_OpenWithToolFormat, t.DisplayName) : AppStrings.Compare_ExternalTool;

	public string ExternalToolButtonTooltip => ResolveConfiguredExternalTool() is { } t
		? LocalizationManager.FormatText(AppStrings.Compare_Tooltip_OpenExternalFormat, t.DisplayName)
		: AppStrings.Compare_Tooltip_NoExternal;

	public IDelegateCommand CloseCommand { get; }

	public IDelegateCommand SetSideBySideModeCommand => field ??= new DelegateCommand(() => IsSideBySideMode = true);

	public IDelegateCommand SetUnifiedModeCommand => field ??= new DelegateCommand(() => IsSideBySideMode = false);

	public IDelegateCommand SwapSidesCommand => field ??= new DelegateCommand(() => {
		(LeftPath, RightPath) = (RightPath, LeftPath);
		_ = RunCompareAsync();
	});

	public IDelegateCommand RefreshCompareCommand => field ??= new DelegateCommand(() => _ = RunCompareAsync());

	public IDelegateCommand PreviousDiffBlockCommand => field ??= new DelegateCommand(() => JumpDiffBlock(-1), () => HasDiffBlocks);

	public IDelegateCommand NextDiffBlockCommand => field ??= new DelegateCommand(() => JumpDiffBlock(1), () => HasDiffBlocks);

	public IDelegateCommand OpenInExternalToolCommand => field ??= new DelegateCommand(() => {
		AppSettingsModel settings = AppSettingsService.Instance.Model;
		if (!FileCompareService.Instance.TryLaunchExternalCompare(
			LeftPath,
			RightPath,
			settings.ExternalCompareToolPreset,
			settings.CustomExternalCompareToolPath,
			settings.CustomExternalCompareToolArgs,
			out _,
			out string err)) {
			ErrorMessage = err;
		}
	}, () => CanOpenExternalTool);

	public IDelegateCommand ReturnToDirectoryCompareCommand => field ??= new DelegateCommand(() => {
		if (string.IsNullOrEmpty(parentDirectoryLeftPath) || string.IsNullOrEmpty(parentDirectoryRightPath)) {
			return;
		}
		LeftPath = parentDirectoryLeftPath;
		RightPath = parentDirectoryRightPath;
		parentDirectoryLeftPath = null;
		parentDirectoryRightPath = null;
		RaisePropertyChanged(nameof(ReturnToDirectoryButtonVisibility));
		_ = RunCompareAsync();
	});

	public FileCompareDialogViewModel() {
		DialogTitle = AppStrings.Compare_DialogTitle;
		IsSideBySideMode = true;
		ShowOnlyDirectoryDifferences = true;
		CloseCommand = new DelegateCommand<DialogCommandResult>(r => {
			r.CloseWindow = true;
			r.DialogResultFlag = true;
		});
		closeDialogCommand = new DialogCommand(MessageBoxResult.Cancel, AppStrings.Common_Close, CloseCommand) {
			IsPrimary = true,
		};
	}

	protected override IEnumerable<DialogCommand> GetDialogCommands() {
		yield return closeDialogCommand;
	}

	public override void OnWindowInitialized(Window window) {
		base.OnWindowInitialized(window);
		Rect workArea = SystemParameters.WorkArea;
		window.SizeToContent = SizeToContent.Manual;
		window.ResizeMode = ResizeMode.CanResize;
		window.MinWidth = 760.0;
		window.MinHeight = 480.0;
		window.Width = Math.Min(1040.0, Math.Max(760.0, workArea.Width - 64.0));
		window.Height = Math.Min(680.0, Math.Max(480.0, workArea.Height - 64.0));
		window.Left = workArea.Left + ((workArea.Width - window.Width) * 0.5);
		window.Top = workArea.Top + ((workArea.Height - window.Height) * 0.5);
	}

	public override void OnWindowClosed() {
		CancelActiveCompare();
		base.OnWindowClosed();
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}
		LeftPath = Parameter.LeftPath;
		RightPath = Parameter.RightPath;
		_ = RunCompareAsync();
	}

	public void DrillDownCompareFiles(string fileLeft, string fileRight) {
		if (string.IsNullOrEmpty(parentDirectoryLeftPath)) {
			parentDirectoryLeftPath = LeftPath;
			parentDirectoryRightPath = RightPath;
			RaisePropertyChanged(nameof(ReturnToDirectoryButtonVisibility));
		}
		LeftPath = fileLeft;
		RightPath = fileRight;
		_ = RunCompareAsync();
	}

	private async Task RunCompareAsync() {
		CancelActiveCompare();
		CancellationTokenSource cts = new();
		compareCts = cts;
		IsLoading = true;
		SummaryStatsText = string.Empty;

		try {
			FileCompareSnapshot snapshot = await FileCompareService.Instance.CompareAsync(
				LeftPath,
				RightPath,
				ignoreWhitespace: IgnoreWhitespace,
				cancellationToken: cts.Token
			);
			if (cts.Token.IsCancellationRequested) {
				return;
			}
			ApplySnapshot(snapshot);
		} catch (OperationCanceledException) {
		} finally {
			if (ReferenceEquals(compareCts, cts)) {
				IsLoading = false;
			}
		}
	}

	private void ApplySnapshot(FileCompareSnapshot snap) {
		currentSnapshot = snap;
		LeftDisplayName = string.IsNullOrEmpty(snap.LeftName) ? snap.LeftPath : snap.LeftName;
		RightDisplayName = string.IsNullOrEmpty(snap.RightName) ? snap.RightPath : snap.RightName;
		LeftEncodingLabel = snap.LeftEncodingLabel;
		RightEncodingLabel = snap.RightEncodingLabel;
		DialogTitle = LocalizationManager.FormatText(AppStrings.Compare_DialogTitleNamedFormat, LeftDisplayName, RightDisplayName);
		ErrorMessage = snap.ErrorMessage ?? string.Empty;
		ActiveResultKind = snap.Kind;

		switch (snap.Kind) {
			case FileCompareResultKind.TextFiles:
				SummaryStatsText = snap.IsIdentical
					? AppStrings.Compare_FilesIdentical
					: LocalizationManager.FormatText(AppStrings.Compare_LineStatsFormat, snap.AddedLineCount.ToString("N0"), snap.DeletedLineCount.ToString("N0"), snap.ModifiedLineCount.ToString("N0"));
				RebuildVisibleTextRows();
				break;
			case FileCompareResultKind.BinaryFiles:
				PopulateBinaryMetrics(snap.BinaryData!);
				break;
			case FileCompareResultKind.Directories:
				DirectoryCompareData dir = snap.DirectoryData!;
				string truncNote = dir.IsTruncated ? AppStrings.Compare_FolderLimitNote : string.Empty;
				SummaryStatsText = snap.IsIdentical
					? LocalizationManager.FormatText(AppStrings.Compare_FoldersIdenticalFormat, dir.IdenticalCount.ToString("N0"), truncNote)
					: LocalizationManager.FormatText(AppStrings.Compare_FolderStatsFormat, dir.ModifiedCount.ToString("N0"), dir.LeftOnlyCount.ToString("N0"), dir.RightOnlyCount.ToString("N0"), dir.IdenticalCount.ToString("N0"), truncNote);
				RebuildVisibleDirectoryRows();
				break;
		}

		RaisePropertyChanged(nameof(CanOpenExternalTool));
		RaisePropertyChanged(nameof(ExternalToolButtonLabel));
		RaisePropertyChanged(nameof(ExternalToolButtonTooltip));
		OpenInExternalToolCommand.RaiseCanExecuteChanged();
	}

	private void RebuildVisibleTextRows() {
		activeDiffBlockIndex = -1;
		activeVisibleDiffBlockIndices = [];

		if (currentSnapshot is null || currentSnapshot.Kind != FileCompareResultKind.TextFiles) {
			VisibleSideBySideRows = [];
			VisibleUnifiedRows = [];
			RaiseDiffNavigationChanged();
			return;
		}

		Brush ResolveBg(ChangeType kind) => kind switch {
			ChangeType.Inserted => GetThemeBrush("Brush.Diff.Inserted.Background", Brushes.Transparent),
			ChangeType.Deleted => GetThemeBrush("Brush.Diff.Deleted.Background", Brushes.Transparent),
			ChangeType.Modified => GetThemeBrush("Brush.Diff.Modified.Background", Brushes.Transparent),
			ChangeType.Imaginary => GetThemeBrush("Brush.Diff.Imaginary.Background", Brushes.Transparent),
			_ => Brushes.Transparent,
		};

		Brush ResolvePrefixFg(ChangeType kind) => kind switch {
			ChangeType.Inserted => GetThemeBrush("Brush.Diff.Inserted.Text", Brushes.LimeGreen),
			ChangeType.Deleted => GetThemeBrush("Brush.Diff.Deleted.Text", Brushes.IndianRed),
			ChangeType.Modified => GetThemeBrush("Brush.Diff.Modified.Text", Brushes.Goldenrod),
			_ => GetThemeBrush("Brush.Text.Muted", Brushes.Gray),
		};

		if (IsSideBySideMode) {
			List<SideBySideDiffRowViewModel> rows = new(currentSnapshot.SideBySideRows.Count);
			bool prevDiff = false;
			foreach (SideBySideDiffRow row in currentSnapshot.SideBySideRows) {
				if (ShowOnlyDifferences && !row.HasDifference) {
					prevDiff = false;
					continue;
				}
				if (row.HasDifference && !prevDiff) {
					activeVisibleDiffBlockIndices.Add(rows.Count);
				}
				prevDiff = row.HasDifference;
				rows.Add(new SideBySideDiffRowViewModel(row, ResolveBg));
			}
			VisibleSideBySideRows = rows;
		} else {
			List<UnifiedDiffRowViewModel> rows = new(currentSnapshot.UnifiedRows.Count);
			bool prevDiff = false;
			foreach (UnifiedDiffRow row in currentSnapshot.UnifiedRows) {
				if (ShowOnlyDifferences && !row.HasDifference) {
					prevDiff = false;
					continue;
				}
				if (row.HasDifference && !prevDiff) {
					activeVisibleDiffBlockIndices.Add(rows.Count);
				}
				prevDiff = row.HasDifference;
				rows.Add(new UnifiedDiffRowViewModel(row, ResolveBg, ResolvePrefixFg));
			}
			VisibleUnifiedRows = rows;
		}

		RaiseDiffNavigationChanged();
	}

	private void PopulateBinaryMetrics(BinaryFileCompareData data) {
		Brush primary = GetThemeBrush("Brush.Text.Primary", Brushes.White);
		Brush success = GetThemeBrush("Brush.Success", Brushes.MediumSeaGreen);
		Brush warning = GetThemeBrush("Brush.Warning", Brushes.Goldenrod);

		BinaryVerdictIcon = data.IsIdentical ? IconNameEnum.CheckmarkCircle_Regular : IconNameEnum.Warning_Regular;
		BinaryVerdictBrush = data.IsIdentical ? success : warning;
		string modeNote = data.IsOversizedTextFallback ? AppStrings.Compare_OversizedHashNote : string.Empty;
		BinaryVerdictText = data.IsIdentical
			? LocalizationManager.FormatText(AppStrings.Compare_BinaryIdenticalFormat, modeNote)
			: LocalizationManager.FormatText(AppStrings.Compare_BinaryDifferentFormat, modeNote);
		SummaryStatsText = data.IsIdentical ? AppStrings.Compare_BinaryIdenticalBadge : AppStrings.Compare_BinaryDifferentBadge;

		bool sameSize = data.LeftSize == data.RightSize;
		bool sameXxh = string.Equals(data.LeftXxHash3, data.RightXxHash3, StringComparison.OrdinalIgnoreCase);
		bool sameSha = string.Equals(data.LeftSha256, data.RightSha256, StringComparison.OrdinalIgnoreCase);

		BinaryMetricRows = [
			new BinaryCompareMetricRow(AppStrings.Preview_Prop_FileSize, $"{FileFormatHelper.FormatSize(data.LeftSize)} ({data.LeftSize:N0} B)", $"{FileFormatHelper.FormatSize(data.RightSize)} ({data.RightSize:N0} B)", sameSize ? primary : warning),
			new BinaryCompareMetricRow(AppStrings.DetailsCol_Header_ModifiedDate, data.LeftModified.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture), data.RightModified.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture), primary),
			new BinaryCompareMetricRow("XXH3-64", data.LeftXxHash3, data.RightXxHash3, sameXxh ? success : warning),
			new BinaryCompareMetricRow("SHA-256", data.LeftSha256, data.RightSha256, sameSha ? success : warning),
		];
	}

	private void RebuildVisibleDirectoryRows() {
		if (currentSnapshot?.DirectoryData is not { } dirData) {
			VisibleDirectoryItems = [];
			return;
		}

		Brush folderBrush = GetThemeBrush("Brush.Folder", Brushes.Goldenrod);
		Brush fileBrush = GetThemeBrush("Brush.Text.Secondary", Brushes.LightGray);
		Brush mutedBg = GetThemeBrush("Brush.Surface.Header", Brushes.DimGray);
		Brush mutedFg = GetThemeBrush("Brush.Text.Muted", Brushes.Gray);
		Brush modBg = GetThemeBrush("Brush.Diff.Modified.Background", Brushes.DarkGoldenrod);
		Brush modFg = GetThemeBrush("Brush.Diff.Modified.Text", Brushes.Gold);
		Brush leftBg = GetThemeBrush("Brush.Diff.Deleted.Background", Brushes.DarkRed);
		Brush leftFg = GetThemeBrush("Brush.Diff.Deleted.Text", Brushes.LightCoral);
		Brush rightBg = GetThemeBrush("Brush.Diff.Inserted.Background", Brushes.DarkGreen);
		Brush rightFg = GetThemeBrush("Brush.Diff.Inserted.Text", Brushes.LightGreen);

		List<FolderDiffRowViewModel> rows = new(dirData.Items.Count);
		foreach (FolderDiffItem item in dirData.Items) {
			if (ShowOnlyDirectoryDifferences && item.Status == FolderDiffItemStatus.Identical) {
				continue;
			}

			(Brush bg, Brush fg) = item.Status switch {
				FolderDiffItemStatus.Modified or FolderDiffItemStatus.KindMismatch => (modBg, modFg),
				FolderDiffItemStatus.LeftOnly => (leftBg, leftFg),
				FolderDiffItemStatus.RightOnly => (rightBg, rightFg),
				_ => (mutedBg, mutedFg),
			};

			rows.Add(new FolderDiffRowViewModel(item, bg, fg, item.IsDirectory ? folderBrush : fileBrush));
		}

		VisibleDirectoryItems = rows;
	}

	private void JumpDiffBlock(int delta) {
		if (activeVisibleDiffBlockIndices.Count == 0) {
			return;
		}
		if (activeDiffBlockIndex < 0) {
			activeDiffBlockIndex = delta > 0 ? 0 : activeVisibleDiffBlockIndices.Count - 1;
		} else {
			activeDiffBlockIndex = (activeDiffBlockIndex + delta + activeVisibleDiffBlockIndices.Count) % activeVisibleDiffBlockIndices.Count;
		}
		int rowIndex = activeVisibleDiffBlockIndices[activeDiffBlockIndex];
		ScrollToRowRequested?.Invoke(IsSideBySideMode, rowIndex);
	}

	private void RaiseDiffNavigationChanged() {
		RaisePropertyChanged(nameof(HasDiffBlocks));
		PreviousDiffBlockCommand.RaiseCanExecuteChanged();
		NextDiffBlockCommand.RaiseCanExecuteChanged();
	}

	private void RaiseViewVisibilities() {
		RaisePropertyChanged(nameof(LoadingVisibility));
		RaisePropertyChanged(nameof(ErrorVisibility));
		RaisePropertyChanged(nameof(TextDiffToolbarVisibility));
		RaisePropertyChanged(nameof(DirectoryDiffToolbarVisibility));
		RaisePropertyChanged(nameof(SideBySideListVisibility));
		RaisePropertyChanged(nameof(UnifiedListVisibility));
		RaisePropertyChanged(nameof(BinaryCompareVisibility));
		RaisePropertyChanged(nameof(DirectoryCompareVisibility));
	}

	private void CancelActiveCompare() {
		CancellationTokenSource? prev = Interlocked.Exchange(ref compareCts, null);
		if (prev is not null) {
			prev.Cancel();
			prev.Dispose();
		}
	}

	private static Brush GetThemeBrush(string key, Brush fallback) => Application.Current?.TryFindResource(key) as Brush ?? fallback;
}
