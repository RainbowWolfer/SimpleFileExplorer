using DevExpress.Mvvm.UI;
using System;
using System.Windows;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public interface ITypedUIObjectService {
	FrameworkElement Object { get; }
	T GetObject<T>() where T : FrameworkElement;

	IUIObjectService<T> As<T>() where T : FrameworkElement;
}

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


public class TypedUIObjectService : ServiceBase, ITypedUIObjectService {
	public FrameworkElement Object => AssociatedObject;
	public IUIObjectService<T> As<T>() where T : FrameworkElement => new PseudoTypedUIObjectService<T>(GetObject<T>);

	public T GetObject<T>() where T : FrameworkElement => (T)Object;

	private class PseudoTypedUIObjectService<T>(Func<T> getValue) : IUIObjectService<T> where T : FrameworkElement {
		public Func<T> GetValue { get; } = getValue ?? throw new ArgumentNullException(nameof(getValue));
		public T Object => GetValue.Invoke();

		public void Focus() => Object?.Focus();

		public void SetCursor(Cursor cursor) {
			if (Object != null) {
				Object.Cursor = cursor;
				Mouse.UpdateCursor();
			}
		}

		public void SetCursorBusy() {
			if (Object != null) {
				Object.Cursor = Cursors.Wait;
				Mouse.UpdateCursor();
			}
		}

		public void ClearCursor() {
			if (Object != null) {
				Object.Cursor = null;
				Mouse.UpdateCursor();
			}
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


		public void SetHorizontalAlignment(HorizontalAlignment alignment) =>
		   Object.HorizontalAlignment = alignment;

		public void SetVerticalAlignment(VerticalAlignment alignment) =>
			Object.VerticalAlignment = alignment;

	}
}