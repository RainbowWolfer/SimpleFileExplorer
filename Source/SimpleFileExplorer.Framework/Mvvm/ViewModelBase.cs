using System;
using System.Windows;

namespace SimpleFileExplorer.Framework.Mvvm;

/// <summary>
/// 接收外部传入初始化参数的 ViewModel 契约。
/// </summary>
public interface ISupportParameter {
	object? Parameter { get; set; }
}

/// <summary>
/// 接收父级 ViewModel 引用的 ViewModel 契约。
/// </summary>
public interface ISupportParentViewModel {
	object? ParentViewModel { get; set; }
}

/// <summary>
/// 轻量 ViewModel 基类，提供参数/父级 ViewModel 传递与宿主视图弱引用追踪（零 WPF 线程亲和性隐患）。
/// </summary>
public abstract class ViewModelBase : BindableBase, ISupportParameter, ISupportParentViewModel {
	private object? parameter;
	private bool isParameterAssigned;
	private object? parentViewModel;
	private bool isParentViewModelAssigned;
	private WeakReference<FrameworkElement>? attachedViewReference;

	public object? Parameter {
		get => parameter;
		set {
			if (isParameterAssigned && Equals(parameter, value)) {
				return;
			}
			isParameterAssigned = true;
			parameter = value;
			RaisePropertyChanged();
			OnParameterChanged(value);
		}
	}

	public object? ParentViewModel {
		get => parentViewModel;
		set {
			if (isParentViewModelAssigned && ReferenceEquals(parentViewModel, value)) {
				return;
			}
			isParentViewModelAssigned = true;
			parentViewModel = value;
			RaisePropertyChanged();
			OnParentViewModelChanged(value);
		}
	}

	protected virtual void OnParameterChanged(object? parameter) {

	}

	protected virtual void OnParentViewModelChanged(object? parentViewModel) {

	}

	internal void AttachView(FrameworkElement? element) =>
		attachedViewReference = element is not null ? new WeakReference<FrameworkElement>(element) : null;

	internal FrameworkElement? TryGetAttachedView() =>
		attachedViewReference is not null && attachedViewReference.TryGetTarget(out FrameworkElement? element)
			? element
			: null;

	/// <summary>
	/// 按「当前挂载视图 → 父级 ViewModel 宿主窗口 → 当前活跃窗口」顺序安全解析所属 <see cref="Window"/>。
	/// </summary>
	internal Window? ResolveOwnerWindow() {
		if (TryGetAttachedView() is FrameworkElement element && element.Dispatcher.CheckAccess()) {
			if (element is Window ownWindow) {
				return ownWindow;
			}
			if (Window.GetWindow(element) is Window hostWindow) {
				return hostWindow;
			}
		}

		if (parentViewModel is ViewModelBase parentVm) {
			Window? parentWindow = parentVm.ResolveOwnerWindow();
			if (parentWindow is not null) {
				return parentWindow;
			}
		}

		Application? app = Application.Current;
		if (app is null || !app.Dispatcher.CheckAccess()) {
			return null;
		}

		Window? fallbackVisible = null;
		foreach (Window candidate in app.Windows) {
			if (candidate.IsActive && candidate.IsVisible) {
				return candidate;
			}
			if (fallbackVisible is null && candidate.IsVisible) {
				fallbackVisible = candidate;
			}
		}
		return fallbackVisible;
	}
}
