using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SimpleFileExplorer.Views;

public partial class GitWorkbenchView : UserControl {
	private GitWorkbenchViewModel? attachedVm;

	public GitWorkbenchView() {
		InitializeComponent();
		DataContextChanged += OnDataContextChanged;
		IsVisibleChanged += OnIsVisibleChanged;
	}

	private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (!IsVisible) {
			CloseAllPopups();
		}
	}

	private void CloseAllPopups() {
		BranchPickerPopup.IsOpen = false;
		StashPickerPopup.IsOpen = false;
	}

	private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (attachedVm is not null) {
			attachedVm.ScrollDiffToRowRequested -= OnScrollDiffToRowRequested;
		}
		attachedVm = e.NewValue as GitWorkbenchViewModel;
		if (attachedVm is not null) {
			attachedVm.ScrollDiffToRowRequested += OnScrollDiffToRowRequested;
		}
	}

	private void OnScrollDiffToRowRequested(int rowIndex) => WorkbenchDiffView.ScrollToDiffBlock(rowIndex);

	private void BranchPickerButton_Click(object sender, RoutedEventArgs e) {
		bool next = !BranchPickerPopup.IsOpen;
		StashPickerPopup.IsOpen = false;
		BranchPickerPopup.IsOpen = next;
	}

	private void StashPickerButton_Click(object sender, RoutedEventArgs e) {
		bool next = !StashPickerPopup.IsOpen;
		BranchPickerPopup.IsOpen = false;
		StashPickerPopup.IsOpen = next;
	}

	private void PopupBorder_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Escape) {
			CloseAllPopups();
			e.Handled = true;
		}
	}

	private void CreateBranchButton_Click(object sender, RoutedEventArgs e) => BranchPickerPopup.IsOpen = false;

	private void NewBranchTextBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter && attachedVm is not null) {
			_ = attachedVm.CreateAndCheckoutBranchAsync();
			BranchPickerPopup.IsOpen = false;
			e.Handled = true;
		} else if (e.Key == Key.Escape) {
			BranchPickerPopup.IsOpen = false;
			e.Handled = true;
		}
	}

	private void BranchListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (RW.Common.WPF.Helpers.ViewHelper.FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: GitBranchInfo branch }
			&& attachedVm is not null) {
			_ = attachedVm.CheckoutBranchAsync(branch);
			BranchPickerPopup.IsOpen = false;
			e.Handled = true;
		}
	}

	private void CommitSearchBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter && attachedVm is not null) {
			attachedVm.SearchCommitsCommand.Execute(null);
			e.Handled = true;
		}
	}

	private void CommitMessageBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && attachedVm?.CommitButtonEnabled == true) {
			attachedVm.CommitCommand.Execute(null);
			e.Handled = true;
		}
	}

	private void WorkbenchStageButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitWorkbenchFileItemViewModel item } && attachedVm is not null) {
			_ = attachedVm.StageFileAsync(item);
		}
	}

	private void WorkbenchUnstageButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitWorkbenchFileItemViewModel item } && attachedVm is not null) {
			_ = attachedVm.UnstageFileAsync(item);
		}
	}

	private void WorkbenchDiscardButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitWorkbenchFileItemViewModel item } && attachedVm is not null) {
			_ = attachedVm.DiscardFileAsync(item);
		}
	}

	private void StashApplyButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitStashEntry entry } && attachedVm is not null) {
			_ = attachedVm.StashApplyAsync(entry, pop: false);
			StashPickerPopup.IsOpen = false;
		}
	}

	private void StashPopButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitStashEntry entry } && attachedVm is not null) {
			_ = attachedVm.StashApplyAsync(entry, pop: true);
			StashPickerPopup.IsOpen = false;
		}
	}

	private void StashDropButton_Click(object sender, RoutedEventArgs e) {
		if (sender is FrameworkElement { Tag: GitStashEntry entry } && attachedVm is not null) {
			_ = attachedVm.StashDropAsync(entry);
		}
	}
}
