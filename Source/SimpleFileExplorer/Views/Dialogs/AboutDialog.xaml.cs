using RW.Common.Helpers;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.ViewModels;
using System;
using System.Windows.Controls;

namespace SimpleFileExplorer.Views.Dialogs;

public partial class AboutDialog : UserControl {
	public AboutDialog() {
		InitializeComponent();
		DataContext = new AboutDialogViewModel();
	}
}

/// <summary>
/// 关于框：标题必须在构造阶段写好，窗口 Title 绑定 DialogTitle。
/// </summary>
internal class AboutDialogViewModel : DialogViewModelOk {
	public string AppDisplayName => AppConfig.AppDisplayName;

	public string Version => AppManagerEx.Instance.AppFullVersion;

	public string Company => AppConfig.CompanyDisplayName;

	public string Copyright {
		get {
			string legal = AppManagerEx.Instance.FileVersionInfo.LegalCopyright;
			if (legal.IsNotBlank()) {
				return legal;
			}

			return $"© {DateTime.Now.Year} {AppConfig.CompanyDisplayName}";
		}
	}

	protected override void OnInitializeInRuntime() {
		base.OnInitializeInRuntime();
		DialogTitle = $"关于 {AppConfig.AppDisplayName}";
	}
}
