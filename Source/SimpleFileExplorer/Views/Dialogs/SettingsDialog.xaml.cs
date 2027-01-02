using SimpleFileExplorer.Framework.Mvvm;
using Microsoft.Win32;
using RW.Common.WPF.Helpers;
using RW.Icons;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Logging;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Framework.ViewModels;
using SimpleFileExplorer.Framework.ViewModelServices;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class SettingsDialog : UserControl {
	private SettingsDialogViewModel? subscribedVm;

	public SettingsDialog() {
		InitializeComponent();
		DataContextChanged += SettingsDialog_DataContextChanged;
		DataContext = new SettingsDialogViewModel();
		Loaded += SettingsDialog_Loaded;
		Unloaded += SettingsDialog_Unloaded;
	}

	private void SettingsDialog_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
		subscribedVm?.PropertyChanged -= ViewModel_PropertyChanged;
		subscribedVm = e.NewValue as SettingsDialogViewModel;
		subscribedVm?.PropertyChanged += ViewModel_PropertyChanged;
	}

	private void SettingsDialog_Loaded(object sender, RoutedEventArgs e) {
		if (subscribedVm is null && DataContext is SettingsDialogViewModel vm) {
			subscribedVm = vm;
			subscribedVm.PropertyChanged += ViewModel_PropertyChanged;
		}
		_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollSelectedNavNodeIntoView);
	}

	private void SettingsDialog_Unloaded(object sender, RoutedEventArgs e) {
		subscribedVm?.PropertyChanged -= ViewModel_PropertyChanged;
		subscribedVm = null;
	}

	private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName == nameof(SettingsDialogViewModel.SelectedCategoryKey)) {
			_ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollSelectedNavNodeIntoView);
		}
	}

	private void ScrollSelectedNavNodeIntoView() {
		if (DataContext is not SettingsDialogViewModel vm) {
			return;
		}
		foreach (SettingsNavNode node in vm.VisibleNavigationNodes) {
			if (!node.IsSelected) {
				continue;
			}
			if (NavItemsControl.ItemContainerGenerator.ContainerFromItem(node) is FrameworkElement container) {
				container.BringIntoView();
			}
			break;
		}
	}


	private void SettingsDialog_PreviewKeyDown(object sender, KeyEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.IsRecordingShortcut) {
			return;
		}

		ModifierKeys mods = Keyboard.Modifiers;
		Key actualKey = e.Key switch {
			Key.System => e.SystemKey,
			Key.ImeProcessed => e.ImeProcessedKey,
			Key.DeadCharProcessed => e.DeadCharProcessedKey,
			_ => e.Key,
		};

		if (actualKey == Key.Escape && mods == ModifierKeys.None) {
			vm.CancelActiveShortcutRecording();
			e.Handled = true;
			return;
		}

		if (ShortcutChord.IsModifierKey(actualKey)) {
			e.Handled = true;
			return;
		}

		if (ShortcutChord.ValidateForBinding(mods, actualKey, out ShortcutChord chord, out string rejectReason)) {
			vm.CommitRecordedShortcut(chord);
		} else {
			vm.SetShortcutValidationError(rejectReason);
		}
		e.Handled = true;
	}

	private void SettingsDialog_PreviewMouseDown(object sender, MouseButtonEventArgs e) {
		if (DataContext is not SettingsDialogViewModel vm || !vm.IsRecordingShortcut) {
			return;
		}
		DependencyObject? source = e.OriginalSource as DependencyObject;
		Button? btn = ViewHelper.FindVisualParent<Button>(source);
		if (btn is not null && string.Equals(btn.Tag as string, "ShortcutSlotButton", StringComparison.Ordinal)) {
			return;
		}
		vm.CancelActiveShortcutRecording();
	}

}

internal static class SettingsCategoryKeys {
	public const string TreeAndList = "TreeAndList";
	public const string Tabs = "Tabs";
	public const string FolderViews = "FolderViews";
	public const string Thumbnails = "Thumbnails";
	public const string SizeAndSort = "SizeAndSort";
	public const string NtfsIndex = "NtfsIndex";
	public const string FileOperations = "FileOperations";
	public const string Terminal = "Terminal";
	public const string KeyboardShortcuts = "KeyboardShortcuts";
	public const string ContextMenu = "ContextMenu";
	public const string LoggingAndDiagnostics = "LoggingAndDiagnostics";
	public const string Plugins = "Plugins";
	public const string ThemeAndFont = "ThemeAndFont";
	public const string UiSpacing = "UiSpacing";
	public const string ColorFilters = "ColorFilters";
	public const string IconRules = "IconRules";
	public const string CustomHideRules = "CustomHideRules";
	public const string PathAliases = "PathAliases";
	public const string About = "About";
}

internal sealed record SettingsDialogParameter(
	AppSettingsModel SourceSettings,
	string InitialCategoryKey = SettingsCategoryKeys.ColorFilters,
	Action<AppSettingsModel>? ApplyCallback = null,
	IReadOnlyList<ColumnStateSnapshot>? LiveWindowDirectoryColumns = null
) {
	public AppSettingsModel? Result { get; set; }
}

