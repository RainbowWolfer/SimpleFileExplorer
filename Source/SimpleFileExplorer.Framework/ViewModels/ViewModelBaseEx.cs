using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.ViewModelServices;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Framework.ViewModels;

public class ViewModelBaseEx : ViewModelBase {
	[DebuggerBrowsable(DebuggerBrowsableState.Never)]
	public IMessageBoxServiceEx MessageBoxService => field ??= new MessageBoxServiceEx(ResolveOwnerWindow);

	[DebuggerBrowsable(DebuggerBrowsableState.Never)]
	public IDispatcherServiceEx DispatcherService => DispatcherServiceEx.Instance;

	/// <summary>
	/// 按需获取由 <see cref="ViewHost"/> 挂载的宿主元素强类型包装；未挂载或类型不匹配时安全返回 <c>null</c>。
	/// </summary>
	protected IUIObjectService<T>? TryGetUIObjectService<T>() where T : FrameworkElement =>
		TryGetAttachedView() is T typedElement ? new UIObjectService<T>(typedElement) : null;

	public IDelegateCommand LoadedCommand => field ??= new DelegateCommand(Loaded);
	protected virtual void Loaded() {

	}

	public IDelegateCommand LoadedOnceCommand => field ??= new DelegateCommand(LoadedOnce);
	protected virtual void LoadedOnce() {

	}
}

/// <summary>
/// 窗口级 ViewModel 基类，仅提供窗口宿主对应的 <c>GetWindowService()</c> 按需查询，不暴露互斥的 <c>UserControlService</c>。
/// </summary>
public class WindowViewModelBase : ViewModelBaseEx {
	public IUIObjectService<Window>? GetWindowService() => TryGetUIObjectService<Window>();
}

/// <summary>
/// UserControl 级 ViewModel 基类，仅提供控件宿主对应的 <c>GetUserControlService()</c> 按需查询，不暴露互斥的 <c>WindowService</c>。
/// </summary>
public class UserControlViewModelBase : ViewModelBaseEx {
	public IUIObjectService<UserControl>? GetUserControlService() => TryGetUIObjectService<UserControl>();
}
