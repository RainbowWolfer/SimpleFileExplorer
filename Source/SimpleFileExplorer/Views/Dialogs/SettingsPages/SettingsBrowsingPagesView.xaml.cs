using RW.Common.WPF.Helpers;
using SimpleFileExplorer.Views.Dialogs;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SimpleFileExplorer.Views.Dialogs.SettingsPages;

public partial class SettingsBrowsingPagesView : UserControl {
	public SettingsBrowsingPagesView() {
		InitializeComponent();
	}

	private void FolderViewRulesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		DependencyObject? source = e.OriginalSource as DependencyObject;
		if (ViewHelper.FindVisualParent<CheckBox>(source) is not null) {
			return;
		}
		if (ViewHelper.FindVisualParent<ListBoxItem>(source) is null) {
			return;
		}
		if (DataContext is SettingsDialogViewModel vm && vm.HasSelectedFolderViewRule) {
			vm.EditFolderViewRuleCommand.Execute(null);
			e.Handled = true;
		}
	}

	private void FolderViewRulesListBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.HasSelectedFolderViewRule) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		if (e.Key == Key.Delete && mods == ModifierKeys.None) {
			vm.DeleteFolderViewRuleCommand.Execute(null);
			e.Handled = true;
		} else if (e.Key == Key.Up && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveFolderViewRuleUp) {
				vm.MoveFolderViewRuleUpCommand.Execute(null);
			}
			e.Handled = true;
		} else if (e.Key == Key.Down && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveFolderViewRuleDown) {
				vm.MoveFolderViewRuleDownCommand.Execute(null);
			}
			e.Handled = true;
		}
	}
}