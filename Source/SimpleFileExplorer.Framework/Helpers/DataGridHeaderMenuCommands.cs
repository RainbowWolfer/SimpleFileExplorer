using DevExpress.Mvvm;
using RW.Common.WPF.Extensions;
using RW.Common.WPF.Helpers;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.Helpers;

/// <summary>
/// DataGrid 列头右键菜单命令：清理排序、还原列宽（自动列宽代码保留，菜单项默认隐藏）。
/// 由 <c>DataGridEx</c> 统一挂载，业务页无需再写一遍。
/// </summary>
public static class DataGridHeaderMenuCommands {
	/// <summary>列头右键菜单在资源字典中的 Key，与 <c>DataGridStyles.xaml</c> 保持一致。</summary>
	public const string ColumnHeaderContextMenuResourceKey = "DataGridColumnHeaderContextMenu";

	/// <summary>
	/// 记录列初始宽度（仅 Value+UnitType 的规范化长度；勿存带 DisplayValue 的布局结果）。
	/// </summary>
	private static readonly DependencyProperty InitialColumnWidthProperty = DependencyProperty.RegisterAttached(
		"InitialColumnWidth",
		typeof(object),
		typeof(DataGridHeaderMenuCommands),
		new PropertyMetadata(null)
	);

	/// <summary>订阅 Columns.CollectionChanged 时用的处理器（便于反订阅）。</summary>
	private static readonly DependencyProperty ColumnsChangedHandlerProperty = DependencyProperty.RegisterAttached(
		"ColumnsChangedHandler",
		typeof(NotifyCollectionChangedEventHandler),
		typeof(DataGridHeaderMenuCommands),
		new PropertyMetadata(null)
	);

	/// <summary>是否已给该表包过一层带菜单的 ColumnHeaderStyle，避免 Loaded 重复包裹。</summary>
	private static readonly DependencyProperty HeaderMenuAppliedProperty = DependencyProperty.RegisterAttached(
		"HeaderMenuApplied",
		typeof(bool),
		typeof(DataGridHeaderMenuCommands),
		new PropertyMetadata(false)
	);

	/// <summary>清理当前表格全部列排序。</summary>
	public static ICommand ClearSortCommand { get; } = new DelegateCommand<object>(ExecuteClearSort);

	/// <summary>将列宽还原为首次记录的初始宽度（XAML / 加载时）。</summary>
	public static ICommand RestoreColumnWidthsCommand { get; } = new DelegateCommand<object>(ExecuteRestoreColumnWidths);

	/// <summary>按内容与表头自动调整可见列宽度（菜单默认隐藏，代码保留）。</summary>
	public static ICommand AutoSizeColumnsCommand { get; } = new DelegateCommand<object>(ExecuteAutoSizeColumns);

	/// <summary>是否在列加入 / Loaded 时跟踪各列初始宽度，供「还原列宽」使用。</summary>
	public static bool GetTrackInitialColumnWidths(DependencyObject obj)
		=> (bool)obj.GetValue(TrackInitialColumnWidthsProperty);

	/// <summary>设置是否跟踪初始列宽。</summary>
	public static void SetTrackInitialColumnWidths(DependencyObject obj, bool value)
		=> obj.SetValue(TrackInitialColumnWidthsProperty, value);

	/// <summary>挂在 DataGrid 上：列加入与 Loaded 时捕获尚未记录的列宽。</summary>
	public static readonly DependencyProperty TrackInitialColumnWidthsProperty = DependencyProperty.RegisterAttached(
		"TrackInitialColumnWidths",
		typeof(bool),
		typeof(DataGridHeaderMenuCommands),
		new PropertyMetadata(false, OnTrackInitialColumnWidthsChanged)
	);

	/// <summary>
	/// 订阅 / 取消 Loaded 与 Columns 变化。
	/// 须在列宽被用户拖动改写之前挂上；构造阶段调用比 Loaded 更稳。
	/// </summary>
	private static void OnTrackInitialColumnWidthsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) {
		if (d is not DataGrid grid) {
			return;
		}
		if (e.NewValue is true) {
			grid.Loaded += OnDataGridLoaded;
			NotifyCollectionChangedEventHandler handler = (_, _) => CaptureInitialColumnWidths(grid);
			grid.SetValue(ColumnsChangedHandlerProperty, handler);
			((INotifyCollectionChanged)grid.Columns).CollectionChanged += handler;
			CaptureInitialColumnWidths(grid);
		} else {
			grid.Loaded -= OnDataGridLoaded;
			if (grid.GetValue(ColumnsChangedHandlerProperty) is NotifyCollectionChangedEventHandler handler) {
				((INotifyCollectionChanged)grid.Columns).CollectionChanged -= handler;
				grid.ClearValue(ColumnsChangedHandlerProperty);
			}
		}
	}

	private static void OnDataGridLoaded(object sender, RoutedEventArgs e) {
		if (sender is DataGrid grid) {
			CaptureInitialColumnWidths(grid);
		}
	}

	/// <summary>
	/// 为尚未记录的列写入规范化 Width（只保留 Value+UnitType）。
	/// 必须在布局改写 DisplayValue 之前捕获；已有记录不覆盖。
	/// </summary>
	public static void CaptureInitialColumnWidths(DataGrid grid) {
		if (grid is null) {
			return;
		}
		foreach (DataGridColumn column in grid.Columns) {
			if (column.GetValue(InitialColumnWidthProperty) is not null) {
				continue;
			}
			// 关键：直接存 column.Width 会带上布局后的 DisplayValue，还原时 * 列撑满、其它列被压扁
			column.SetValue(InitialColumnWidthProperty, NormalizeLength(column.Width));
		}
	}

	/// <summary>
	/// 把列头右键菜单包进 <see cref="DataGrid.ColumnHeaderStyle"/>。
	/// 业务若已写 ColumnHeaderStyle（含 HandyControl 自定义表头），会 BasedOn 保留，只补 ContextMenu。
	/// </summary>
	/// <param name="grid">目标表格。</param>
	public static void ApplyHeaderContextMenu(DataGrid grid) {
		if (grid is null || grid.GetValue(HeaderMenuAppliedProperty) is true) {
			return;
		}
		if (grid.TryFindResource(ColumnHeaderContextMenuResourceKey) is not ContextMenu menu) {
			return;
		}
		// 每张表 FindResource 一次（资源 x:Shared=False），避免多表共用同一个 ContextMenu
		Style wrapped = new(typeof(DataGridColumnHeader), grid.ColumnHeaderStyle);
		wrapped.Setters.Add(new Setter(FrameworkElement.ContextMenuProperty, menu));
		grid.ColumnHeaderStyle = wrapped;
		grid.SetValue(HeaderMenuAppliedProperty, true);
	}

	/// <summary>从菜单参数解析所属 DataGrid 并清理排序。</summary>
	private static void ExecuteClearSort(object parameter) {
		if (ResolveDataGrid(parameter) is not DataGrid grid) {
			return;
		}
		try {
			grid.ClearSorting();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	/// <summary>从菜单参数解析所属 DataGrid 并还原列宽。</summary>
	private static void ExecuteRestoreColumnWidths(object parameter) {
		if (ResolveDataGrid(parameter) is not DataGrid grid) {
			return;
		}
		try {
			RestoreColumnWidths(grid);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	/// <summary>从菜单参数解析所属 DataGrid 并自动列宽。</summary>
	private static void ExecuteAutoSizeColumns(object parameter) {
		if (ResolveDataGrid(parameter) is not DataGrid grid) {
			return;
		}
		try {
			grid.AutoSizeColumns();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	/// <summary>将各列宽度还原为首次捕获的初始值（固定列先、Star 列后）。</summary>
	/// <param name="grid">目标表格。</param>
	public static void RestoreColumnWidths(DataGrid grid) {
		if (grid is null) {
			return;
		}
		List<(DataGridColumn Column, DataGridLength Width)> snapshot = [];
		foreach (DataGridColumn column in grid.Columns) {
			if (column.GetValue(InitialColumnWidthProperty) is not DataGridLength initial) {
				continue;
			}
			snapshot.Add((column, NormalizeLength(initial)));
		}
		if (snapshot.Count == 0) {
			return;
		}
		// 固定 / Auto 先复位，最后恢复 *，避免中间态把其它列挤没
		foreach ((DataGridColumn column, DataGridLength width) in snapshot.Where(x => !x.Width.IsStar)) {
			column.Width = width;
		}
		foreach ((DataGridColumn column, DataGridLength width) in snapshot.Where(x => x.Width.IsStar)) {
			column.Width = width;
		}
	}

	/// <summary>
	/// 去掉 DesiredValue / DisplayValue，只保留设计时的 Value + UnitType。
	/// </summary>
	private static DataGridLength NormalizeLength(DataGridLength width) {
		return new DataGridLength(width.Value, width.UnitType);
	}

	/// <summary>
	/// 右键菜单的 CommandParameter 通常是列头；由此向上找到 DataGrid。
	/// </summary>
	private static DataGrid ResolveDataGrid(object parameter) {
		return parameter switch {
			DataGrid grid => grid,
			DataGridColumnHeader header => header.FindVisualParent<DataGrid>()
				?? ItemsControl.ItemsControlFromItemContainer(header) as DataGrid,
			FrameworkElement element => element.FindVisualParent<DataGrid>(),
			_ => null,
		};
	}
}