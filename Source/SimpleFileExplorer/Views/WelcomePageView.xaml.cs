using SimpleFileExplorer.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views;

public partial class WelcomePageView : UserControl {
	public WelcomePageView() {
		InitializeComponent();
	}

	private void WelcomeRoot_DragOver(object sender, DragEventArgs e) {
		if (e.Data.GetDataPresent(DataFormats.FileDrop)) {
			e.Effects = DragDropEffects.Link;
			e.Handled = true;
			return;
		}
		e.Effects = DragDropEffects.None;
		e.Handled = true;
	}

	private void WelcomeRoot_Drop(object sender, DragEventArgs e) {
		if (DataContext is not MainWindowViewModel vm
			|| !e.Data.GetDataPresent(DataFormats.FileDrop)
			|| e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths
			|| droppedPaths.Length == 0) {
			return;
		}
		vm.OpenDroppedPathsFromWelcome(droppedPaths);
		e.Handled = true;
	}
}
