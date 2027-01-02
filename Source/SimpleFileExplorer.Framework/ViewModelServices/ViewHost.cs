using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.ViewModels;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.ViewModelServices;

/// <summary>
/// 轻量 WPF 视图宿主附加属性，替代 DevExpress <c>Interaction.Behaviors</c> / <c>LoadedService</c> / <c>TypedUIObjectService</c>：
/// 负责将视图元素以弱引用挂载至 <see cref="ViewModelBase"/>，并在 <see cref="FrameworkElement.Loaded"/> 时派发
/// <c>LoadedCommand</c> 与仅触发一次的 <c>LoadedOnceCommand</c>。
/// </summary>
public static class ViewHost {
	private sealed class HostState {
		public bool HasLoadedOnce { get; set; }
	}

	private static readonly ConditionalWeakTable<FrameworkElement, HostState> HostStates = [];

	public static readonly DependencyProperty AttachProperty = DependencyProperty.RegisterAttached(
		"Attach",
		typeof(bool),
		typeof(ViewHost),
		new PropertyMetadata(false, OnAttachChanged)
	);

	public static bool GetAttach(DependencyObject obj) => (bool)obj.GetValue(AttachProperty);

	public static void SetAttach(DependencyObject obj, bool value) => obj.SetValue(AttachProperty, value);

	private static void OnAttachChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not FrameworkElement element) {
			return;
		}

		if (e.NewValue is true) {
			element.DataContextChanged -= Element_DataContextChanged;
			element.Loaded -= Element_Loaded;
			element.DataContextChanged += Element_DataContextChanged;
			element.Loaded += Element_Loaded;
			AttachToDataContext(element, element.DataContext);
		} else {
			element.DataContextChanged -= Element_DataContextChanged;
			element.Loaded -= Element_Loaded;
			DetachFromDataContext(element, element.DataContext);
		}
	}

	private static void Element_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
		if (sender is not FrameworkElement element) {
			return;
		}
		DetachFromDataContext(element, e.OldValue);
		AttachToDataContext(element, e.NewValue);
	}

	private static void Element_Loaded(object sender, RoutedEventArgs e) {
		if (sender is not FrameworkElement element) {
			return;
		}

		AttachToDataContext(element, element.DataContext);

		HostState state = HostStates.GetOrCreateValue(element);
		bool fireLoadedOnce = !state.HasLoadedOnce;
		state.HasLoadedOnce = true;

		if (element.DataContext is ViewModelBaseEx vmEx) {
			ExecuteCommandIfReady(vmEx.LoadedCommand, element);
			if (fireLoadedOnce) {
				ExecuteCommandIfReady(vmEx.LoadedOnceCommand, element);
			}
		} else if (element.DataContext is IDialogViewModel dialogVm) {
			ExecuteCommandIfReady(dialogVm.LoadedCommand, e);
		}
	}

	private static void AttachToDataContext(FrameworkElement element, object? dataContext) {
		if (dataContext is ViewModelBase vm) {
			vm.AttachView(element);
		}
	}

	private static void DetachFromDataContext(FrameworkElement element, object? dataContext) {
		if (dataContext is ViewModelBase vm && ReferenceEquals(vm.TryGetAttachedView(), element)) {
			vm.AttachView(null);
		}
	}

	private static void ExecuteCommandIfReady(ICommand? command, object? parameter) {
		if (command is not null && command.CanExecute(parameter)) {
			command.Execute(parameter);
		}
	}
}
