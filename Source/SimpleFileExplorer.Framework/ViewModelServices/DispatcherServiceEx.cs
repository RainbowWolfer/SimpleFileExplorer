using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public interface IDispatcherService {
	Task BeginInvoke(Action action);
	void Invoke(Action action);
}

public interface IDispatcherServiceEx : IDispatcherService {
	Dispatcher? Dispatcher { get; }
}

/// <summary>
/// 线程安全的 UI 调度服务，直接路由至 <see cref="Application.Current"/>，后台线程调用不会触发 <c>VerifyAccess</c> 异常。
/// </summary>
public sealed class DispatcherServiceEx : IDispatcherServiceEx {
	public static IDispatcherServiceEx Instance { get; } = new DispatcherServiceEx();

	public Dispatcher? Dispatcher => Application.Current?.Dispatcher;

	public async Task BeginInvoke(Action action) {
		ArgumentNullException.ThrowIfNull(action);
		Dispatcher? dispatcher = Dispatcher;
		if (dispatcher is null || dispatcher.CheckAccess()) {
			action();
			return;
		}
		await dispatcher.InvokeAsync(action);
	}

	public void Invoke(Action action) {
		ArgumentNullException.ThrowIfNull(action);
		Dispatcher? dispatcher = Dispatcher;
		if (dispatcher is null || dispatcher.CheckAccess()) {
			action();
			return;
		}
		dispatcher.Invoke(action);
	}
}
