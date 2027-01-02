using DevExpress.Mvvm;
using SimpleFileExplorer.Framework.ViewModelServices;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Framework.ViewModels;

public class ViewModelBaseEx : ViewModelBase {
	[DebuggerBrowsable(DebuggerBrowsableState.Never)]
	public IMessageBoxServiceEx MessageBoxService => GetService<IMessageBoxServiceEx>();

	[DebuggerBrowsable(DebuggerBrowsableState.Never)]
	public IDispatcherServiceEx DispatcherService => GetService<IDispatcherServiceEx>();

	/// <summary>
	/// 按需获取 View 中注册的 <see cref="TypedUIObjectService"/>；
	/// 采用方法而非基类互斥属性，避免调试器/诊断反射在 Window 上误查 UserControlService（或反之）触发异常中断。
	/// </summary>
	protected IUIObjectService<T>? TryGetUIObjectService<T>(string? serviceName = null) where T : FrameworkElement {
		ITypedUIObjectService? raw = string.IsNullOrEmpty(serviceName)
			? GetService<ITypedUIObjectService>()
			: GetService<ITypedUIObjectService>(serviceName);
		return raw?.As<T>();
	}

	private DelegateCommand? loadedCommand;
	public IDelegateCommand LoadedCommand => loadedCommand ??= new(Loaded);
	protected virtual void Loaded() {

	}

	private DelegateCommand? loadedOnceCommand;
	public IDelegateCommand LoadedOnceCommand => loadedOnceCommand ??= new(LoadedOnce);
	protected virtual void LoadedOnce() {

	}
}

/// <summary>
/// 窗口级 ViewModel 基类，仅提供窗口宿主对应的 <c>WindowService</c> 按需查询，不暴露互斥的 <c>UserControlService</c>。
/// </summary>
public class WindowViewModelBase : ViewModelBaseEx {
	public const string WindowServiceName = "WindowService";

	public IUIObjectService<Window>? GetWindowService() => TryGetUIObjectService<Window>(WindowServiceName);
}

/// <summary>
/// UserControl 级 ViewModel 基类，仅提供控件宿主对应的 <c>UserControlService</c> 按需查询，不暴露互斥的 <c>WindowService</c>。
/// </summary>
public class UserControlViewModelBase : ViewModelBaseEx {
	public const string UserControlServiceName = "UserControlService";

	public IUIObjectService<UserControl>? GetUserControlService() => TryGetUIObjectService<UserControl>(UserControlServiceName);
}