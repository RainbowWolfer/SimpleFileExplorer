using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.ViewModels;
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
	TerminalKind DefaultTerminal
);

internal sealed record SettingsDialogParameter(
	AppTheme Theme,
	int ListFontSize,
	bool ShowHiddenItems,
	bool ShowProtectedSystemFiles,
	bool ConfirmDragDrop,
	TerminalKind DefaultTerminal
) {
	public SettingsDialogResult? Result { get; set; }
}

internal sealed class SettingsDialogViewModel : DialogViewModelOkCancel<SettingsDialogParameter> {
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
		SelectedFontSize = 14;
		SelectedTheme = AppTheme.Dark;
		SelectedTerminal = TerminalKind.WindowsTerminal;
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
	}

	protected override bool OnConfirmed() {
		if (Parameter is not null) {
			Parameter.Result = new SettingsDialogResult(
				Theme: SelectedTheme,
				ListFontSize: SelectedFontSize,
				ShowHiddenItems: ShowHiddenItems,
				ShowProtectedSystemFiles: ShowProtectedSystemFiles,
				ConfirmDragDrop: ConfirmDragDrop,
				DefaultTerminal: SelectedTerminal
			);
		}
		return true;
	}
}
