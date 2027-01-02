using RW.Icons;
using SimpleFileExplorer.Strings;
using SimpleFileExplorer.Views.Dialogs;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SimpleFileExplorer.Views.Dialogs.SettingsPages;

public partial class SettingsControlAndSystemPagesView : UserControl {
	public SettingsControlAndSystemPagesView() {
		InitializeComponent();
	}

	private void ShortcutManageButton_Click(object sender, RoutedEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm) {
			return;
		}
		vm.CancelActiveShortcutRecording();

		ContextMenu menu = new() {
			PlacementTarget = ShortcutManageButton,
			Placement = System.Windows.Controls.Primitives.PlacementMode.Relative,
		};
		menu.Opened += (_, _) => {
			menu.HorizontalOffset = Math.Min(0.0, ShortcutManageButton.ActualWidth - menu.ActualWidth);
			menu.VerticalOffset = ShortcutManageButton.ActualHeight + 2.0;
		};

		MenuItem copyModifiedItem = new() {
			Header = new TextBlock { Text = AppStrings.Settings_Keys_CopyModifiedList, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.Copy_Regular, FontSize = 16.0 },
			IsEnabled = vm.ModifiedShortcutCount > 0,
		};
		copyModifiedItem.Click += (_, _) => vm.CopyModifiedShortcutsToClipboard();
		_ = menu.Items.Add(copyModifiedItem);

		_ = menu.Items.Add(new Separator());

		string resetLabel = vm.ModifiedShortcutCount > 0
			? LocalizationManager.FormatText(AppStrings.Settings_Keys_ResetAllCountFormat, vm.ModifiedShortcutCount)
			: AppStrings.Settings_Keys_ResetAllEllipsis;
		MenuItem resetAllItem = new() {
			Header = new TextBlock { Text = resetLabel, FontSize = 12.0 },
			Icon = new IconView { Icon = IconNameEnum.ArrowReset_Regular, FontSize = 16.0 },
			IsEnabled = vm.ModifiedShortcutCount > 0,
		};
		resetAllItem.Click += (_, _) => vm.ResetAllShortcutsCommand.Execute(null);
		_ = menu.Items.Add(resetAllItem);

		menu.IsOpen = true;
	}
}