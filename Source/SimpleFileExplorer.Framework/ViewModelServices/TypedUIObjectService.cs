using System;
using System.Windows;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public interface IUIObjectService<T> where T : FrameworkElement {
	T Object { get; }

	void Focus();

	void SetCursor(Cursor cursor);
	void SetCursorBusy();
	void ClearCursor();

	void Show();
	void Hide();
	void ToggleVisibility();

	void Enable();
	void Disable();
	void ToggleEnabled();

	void SetSize(double width, double height);
	void SetMargin(Thickness margin);

	void SetHorizontalAlignment(HorizontalAlignment alignment);
	void SetVerticalAlignment(VerticalAlignment alignment);
}

/// <summary>
/// 强类型宿主 UI 元素包装器，由 <see cref="ViewHost"/> 挂载的视图引用按需创建，不依赖 <c>ServiceBase</c>。
/// </summary>
public sealed class UIObjectService<T>(T target) : IUIObjectService<T> where T : FrameworkElement {
	public T Object { get; } = target ?? throw new ArgumentNullException(nameof(target));

	public void Focus() => _ = Object.Focus();

	public void SetCursor(Cursor cursor) {
		Object.Cursor = cursor;
		Mouse.UpdateCursor();
	}

	public void SetCursorBusy() {
		Object.Cursor = Cursors.Wait;
		Mouse.UpdateCursor();
	}

	public void ClearCursor() {
		Object.Cursor = null;
		Mouse.UpdateCursor();
	}

	public void Show() => Object.Visibility = Visibility.Visible;

	public void Hide() => Object.Visibility = Visibility.Collapsed;

	public void ToggleVisibility() =>
		Object.Visibility = Object.Visibility == Visibility.Visible
			? Visibility.Collapsed
			: Visibility.Visible;

	public void Enable() => Object.IsEnabled = true;

	public void Disable() => Object.IsEnabled = false;

	public void ToggleEnabled() => Object.IsEnabled = !Object.IsEnabled;

	public void SetSize(double width, double height) {
		Object.Width = width;
		Object.Height = height;
	}

	public void SetMargin(Thickness margin) => Object.Margin = margin;

	public void SetHorizontalAlignment(HorizontalAlignment alignment) => Object.HorizontalAlignment = alignment;

	public void SetVerticalAlignment(VerticalAlignment alignment) => Object.VerticalAlignment = alignment;
}
