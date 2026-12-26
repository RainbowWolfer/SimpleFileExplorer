using SimpleFileExplorer.Framework.Helpers;
using RW.Common.WPF.Controls;
using System.Windows;
using System.Windows.Controls;

namespace SimpleFileExplorer.Framework.Controls;

/// <summary>
/// 业务表格宿主。构造时开始跟踪初始列宽，Loaded 后给列头挂上统一右键菜单（清理排序 / 还原列宽）。
/// </summary>
public class DataGridEx : DataGridExtended {
	static DataGridEx() {
		DefaultStyleKeyProperty.OverrideMetadata(typeof(DataGridEx), new FrameworkPropertyMetadata(typeof(DataGrid)));
	}

	public DataGridEx() {
		Loaded += DataGridEx_Loaded;
		// 列从 XAML 加入时就能记下 Width；等到 Loaded 再跟踪会带上布局后的 DisplayValue
		DataGridHeaderMenuCommands.SetTrackInitialColumnWidths(this, true);
	}

	public override void OnApplyTemplate() {
		base.OnApplyTemplate();

	}

	private void DataGridEx_Loaded(object sender, RoutedEventArgs e) {
		// 资源树已就绪；若业务写了 ColumnHeaderStyle（含 HC 自定义表头），这里 BasedOn 后只补菜单
		DataGridHeaderMenuCommands.ApplyHeaderContextMenu(this);
	}
}