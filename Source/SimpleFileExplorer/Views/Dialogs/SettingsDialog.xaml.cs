using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class SettingsDialog : UserControl {
	public SettingsDialog() {
		InitializeComponent();
		DataContext = new SettingsDialogViewModel();
	}
}

internal sealed record SettingsDialogResult(
	AppTheme Theme,
	int ListFontSize,
	bool ShowHiddenItems,
	bool ShowProtectedSystemFiles,
	bool ConfirmDragDrop,
	TerminalKind DefaultTerminal,
	bool EnableColorFilters = true,
	bool HighlightFolderStructure = true,
	bool HighlightSpecialAttributes = true,
	bool HighlightByExtension = true,
	bool HighlightRecentModified = false,
	TreePathLineStyle TreeActivePathLine = TreePathLineStyle.Magenta
);

internal sealed record SettingsDialogParameter(
	AppTheme Theme,
	int ListFontSize,
	bool ShowHiddenItems,
	bool ShowProtectedSystemFiles,
	bool ConfirmDragDrop,
	TerminalKind DefaultTerminal,
	bool EnableColorFilters = true,
	bool HighlightFolderStructure = true,
	bool HighlightSpecialAttributes = true,
	bool HighlightByExtension = true,
	bool HighlightRecentModified = false,
	TreePathLineStyle TreeActivePathLine = TreePathLineStyle.Magenta
) {
	public SettingsDialogResult? Result { get; set; }
}

internal sealed class SettingsDialogViewModel : DialogViewModelOkCancel<SettingsDialogParameter> {
	public int ActiveTabIndex {
		get => GetProperty(() => ActiveTabIndex);
		set {
			if (SetProperty(() => ActiveTabIndex, value)) {
				RaisePropertyChanged(nameof(IsGeneralTab));
				RaisePropertyChanged(nameof(IsColorAndTreeTab));
				RaisePropertyChanged(nameof(GeneralTabVisibility));
				RaisePropertyChanged(nameof(ColorAndTreeTabVisibility));
			}
		}
	}

	public bool IsGeneralTab {
		get => ActiveTabIndex == 0;
		set {
			if (value) {
				ActiveTabIndex = 0;
			}
		}
	}

	public bool IsColorAndTreeTab {
		get => ActiveTabIndex == 1;
		set {
			if (value) {
				ActiveTabIndex = 1;
			}
		}
	}

	public Visibility GeneralTabVisibility => ActiveTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ColorAndTreeTabVisibility => ActiveTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

	public AppTheme SelectedTheme {
		get => GetProperty(() => SelectedTheme);
		set {
			if (SetProperty(() => SelectedTheme, value)) {
				RaisePropertyChanged(nameof(IsThemeDark));
				RaisePropertyChanged(nameof(IsThemeLight));
				RaisePropertyChanged(nameof(IsThemeSystem));
			}
		}
	}

	public int SelectedFontSize {
		get => GetProperty(() => SelectedFontSize);
		set {
			if (SetProperty(() => SelectedFontSize, value)) {
				RaisePropertyChanged(nameof(IsFont12));
				RaisePropertyChanged(nameof(IsFont14));
				RaisePropertyChanged(nameof(IsFont16));
				RaisePropertyChanged(nameof(IsFont18));
				RaisePropertyChanged(nameof(IsFont20));
				RaisePropertyChanged(nameof(IsFont24));
			}
		}
	}

	public bool ShowHiddenItems {
		get => GetProperty(() => ShowHiddenItems);
		set => SetProperty(() => ShowHiddenItems, value);
	}

	public bool ShowProtectedSystemFiles {
		get => GetProperty(() => ShowProtectedSystemFiles);
		set => SetProperty(() => ShowProtectedSystemFiles, value);
	}

	public bool ConfirmDragDrop {
		get => GetProperty(() => ConfirmDragDrop);
		set => SetProperty(() => ConfirmDragDrop, value);
	}

	public TerminalKind SelectedTerminal {
		get => GetProperty(() => SelectedTerminal);
		set {
			if (SetProperty(() => SelectedTerminal, value)) {
				RaisePropertyChanged(nameof(IsTerminalWindowsTerminal));
				RaisePropertyChanged(nameof(IsTerminalPowerShell));
				RaisePropertyChanged(nameof(IsTerminalCmd));
			}
		}
	}

	public bool EnableColorFilters {
		get => GetProperty(() => EnableColorFilters);
		set => SetProperty(() => EnableColorFilters, value);
	}

	public bool HighlightFolderStructure {
		get => GetProperty(() => HighlightFolderStructure);
		set => SetProperty(() => HighlightFolderStructure, value);
	}

	public bool HighlightSpecialAttributes {
		get => GetProperty(() => HighlightSpecialAttributes);
		set => SetProperty(() => HighlightSpecialAttributes, value);
	}

	public bool HighlightByExtension {
		get => GetProperty(() => HighlightByExtension);
		set => SetProperty(() => HighlightByExtension, value);
	}

	public bool HighlightRecentModified {
		get => GetProperty(() => HighlightRecentModified);
		set => SetProperty(() => HighlightRecentModified, value);
	}

	public TreePathLineStyle SelectedTreePathLine {
		get => GetProperty(() => SelectedTreePathLine);
		set {
			if (SetProperty(() => SelectedTreePathLine, value)) {
				RaisePropertyChanged(nameof(IsTreeLineMagenta));
				RaisePropertyChanged(nameof(IsTreeLineAccent));
				RaisePropertyChanged(nameof(IsTreeLineNone));
			}
		}
	}

	public bool IsTreeLineMagenta {
		get => SelectedTreePathLine == TreePathLineStyle.Magenta;
		set {
			if (value) {
				SelectedTreePathLine = TreePathLineStyle.Magenta;
			}
		}
	}

	public bool IsTreeLineAccent {
		get => SelectedTreePathLine == TreePathLineStyle.AccentBlue;
		set {
			if (value) {
				SelectedTreePathLine = TreePathLineStyle.AccentBlue;
			}
		}
	}

	public bool IsTreeLineNone {
		get => SelectedTreePathLine == TreePathLineStyle.None;
		set {
			if (value) {
				SelectedTreePathLine = TreePathLineStyle.None;
			}
		}
	}

	public bool IsThemeDark {
		get => SelectedTheme == AppTheme.Dark;
		set {
			if (value) {
				SelectedTheme = AppTheme.Dark;
			}
		}
	}

	public bool IsThemeLight {
		get => SelectedTheme == AppTheme.Light;
		set {
			if (value) {
				SelectedTheme = AppTheme.Light;
			}
		}
	}

	public bool IsThemeSystem {
		get => SelectedTheme == AppTheme.System;
		set {
			if (value) {
				SelectedTheme = AppTheme.System;
			}
		}
	}

	public bool IsFont12 {
		get => SelectedFontSize == 12;
		set {
			if (value) {
				SelectedFontSize = 12;
			}
		}
	}

	public bool IsFont14 {
		get => SelectedFontSize == 14;
		set {
			if (value) {
				SelectedFontSize = 14;
			}
		}
	}

	public bool IsFont16 {
		get => SelectedFontSize == 16;
		set {
			if (value) {
				SelectedFontSize = 16;
			}
		}
	}

	public bool IsFont18 {
		get => SelectedFontSize == 18;
		set {
			if (value) {
				SelectedFontSize = 18;
			}
		}
	}

	public bool IsFont20 {
		get => SelectedFontSize == 20;
		set {
			if (value) {
				SelectedFontSize = 20;
			}
		}
	}

	public bool IsFont24 {
		get => SelectedFontSize == 24;
		set {
			if (value) {
				SelectedFontSize = 24;
			}
		}
	}

	public bool IsTerminalWindowsTerminal {
		get => SelectedTerminal is TerminalKind.WindowsTerminal or TerminalKind.AutoPreferred;
		set {
			if (value) {
				SelectedTerminal = TerminalKind.WindowsTerminal;
			}
		}
	}

	public bool IsTerminalPowerShell {
		get => SelectedTerminal == TerminalKind.PowerShell;
		set {
			if (value) {
				SelectedTerminal = TerminalKind.PowerShell;
			}
		}
	}

	public bool IsTerminalCmd {
		get => SelectedTerminal == TerminalKind.CommandPrompt;
		set {
			if (value) {
				SelectedTerminal = TerminalKind.CommandPrompt;
			}
		}
	}

	public SettingsDialogViewModel() {
		DialogTitle = "选项设置";
		ConfirmDialogCommand.Content = "保存";
		CancelDialogCommand.Content = "取消";
		ActiveTabIndex = 0;
		SelectedFontSize = 14;
		SelectedTheme = AppTheme.Dark;
		SelectedTerminal = TerminalKind.WindowsTerminal;
		EnableColorFilters = true;
		HighlightFolderStructure = true;
		HighlightSpecialAttributes = true;
		HighlightByExtension = true;
		HighlightRecentModified = false;
		SelectedTreePathLine = TreePathLineStyle.Magenta;
	}

	protected override void OnInitialized() {
		if (Parameter is null) {
			return;
		}

		SelectedTheme = Parameter.Theme;
		SelectedFontSize = Parameter.ListFontSize;
		ShowHiddenItems = Parameter.ShowHiddenItems;
		ShowProtectedSystemFiles = Parameter.ShowProtectedSystemFiles;
		ConfirmDragDrop = Parameter.ConfirmDragDrop;
		SelectedTerminal = Parameter.DefaultTerminal == TerminalKind.AutoPreferred
			? TerminalKind.WindowsTerminal
			: Parameter.DefaultTerminal;
		EnableColorFilters = Parameter.EnableColorFilters;
		HighlightFolderStructure = Parameter.HighlightFolderStructure;
		HighlightSpecialAttributes = Parameter.HighlightSpecialAttributes;
		HighlightByExtension = Parameter.HighlightByExtension;
		HighlightRecentModified = Parameter.HighlightRecentModified;
		SelectedTreePathLine = Parameter.TreeActivePathLine;
	}

	protected override bool OnConfirmed() {
		if (Parameter is not null) {
			Parameter.Result = new SettingsDialogResult(
				Theme: SelectedTheme,
				ListFontSize: SelectedFontSize,
				ShowHiddenItems: ShowHiddenItems,
				ShowProtectedSystemFiles: ShowProtectedSystemFiles,
				ConfirmDragDrop: ConfirmDragDrop,
				DefaultTerminal: SelectedTerminal,
				EnableColorFilters: EnableColorFilters,
				HighlightFolderStructure: HighlightFolderStructure,
				HighlightSpecialAttributes: HighlightSpecialAttributes,
				HighlightByExtension: HighlightByExtension,
				HighlightRecentModified: HighlightRecentModified,
				TreeActivePathLine: SelectedTreePathLine
			);
		}
		return true;
	}
}
