using RW.Common.WPF.Helpers;
using SimpleFileExplorer.Views.Dialogs;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SimpleFileExplorer.Views.Dialogs.SettingsPages;

public partial class SettingsAppearancePagesView : UserControl {
	public SettingsAppearancePagesView() {
		InitializeComponent();
	}

	private void RulesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) {
		DependencyObject? source = e.OriginalSource as DependencyObject;
		if (ViewHelper.FindVisualParent<CheckBox>(source) is not null) {
			return;
		}
		if (ViewHelper.FindVisualParent<ListBoxItem>(source) is null) {
			return;
		}
		if (DataContext is SettingsDialogViewModel vm && vm.HasSelectedRule) {
			vm.EditRuleCommand.Execute(null);
			e.Handled = true;
		}
	}

	private void RulesListBox_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.HasSelectedRule) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		if (e.Key == Key.Delete && mods == ModifierKeys.None) {
			vm.DeleteRuleCommand.Execute(null);
			e.Handled = true;
		} else if (e.Key == Key.Up && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveRuleUp) {
				vm.MoveRuleUpCommand.Execute(null);
			}
			e.Handled = true;
		} else if (e.Key == Key.Down && (mods & ModifierKeys.Control) != 0) {
			if (vm.CanMoveRuleDown) {
				vm.MoveRuleDownCommand.Execute(null);
			}
			e.Handled = true;
		}
	}

}