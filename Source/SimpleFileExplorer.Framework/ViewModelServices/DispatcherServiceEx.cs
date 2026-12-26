using DevExpress.Mvvm;
using DevExpress.Mvvm.UI;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public interface IDispatcherServiceEx : IDispatcherService {
	Dispatcher Dispatcher { get; }
}

public class DispatcherServiceEx : DispatcherService, IDispatcherServiceEx {
	public static IDispatcherService Instance { get; } = new _DispatcherService(Application.Current.Dispatcher);

	private class _DispatcherService(Dispatcher dispatcher) : IDispatcherService {
		public async Task BeginInvoke(Action action) {
			await dispatcher.BeginInvoke(action);
		}

		public void Invoke(Action action) {
			dispatcher.Invoke(action);
		}
	}
}