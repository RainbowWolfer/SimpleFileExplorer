using RW.Common.Helpers;
using RW.Common.WPF.Extensions;
using RW.Common.WPF.Helpers;
using SimpleFileExplorer.Framework.Controls;
using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.ViewModels;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Data;

namespace SimpleFileExplorer.Framework.ViewModelServices;

public record class DialogResult(bool? DialogResultFlag, DialogCommand? ResultDialogCommand);

public sealed record class DialogOptions(
	bool SingleInstance = false,
	bool SetOwner = true,
	bool ShowDialogWindow = true
) {
	public static DialogOptions Default { get; } = new();
}

/// <summary>
/// 强类型弹窗宿主服务接口，彻底替代 XAML 中逐个声明的 <c>DialogService</c> 与魔术字符串查找。
/// </summary>
public interface IDialogHost {
	bool ShowOKCancel<TDialog>(object parentViewModel, object? parameter = null, DialogOptions? options = null)
		where TDialog : FrameworkElement, new();

	DialogResult ShowDialog<TDialog>(object parentViewModel, object? parameter = null, DialogOptions? options = null)
		where TDialog : FrameworkElement, new();
}

/// <summary>
/// 默认强类型弹窗宿主：自动解析 Owner 窗口、复用 <see cref="DialogWindowWrapper"/> 与非模态单实例窗口池。
/// </summary>
public sealed class DialogHost : IDialogHost {
	private static readonly Dictionary<Type, DialogWindowWrapper> WindowPool = [];

	public static IDialogHost Instance { get; set; } = new DialogHost();

	public static bool ShowOKCancel<TDialog>(object parentViewModel, object? parameter = null, DialogOptions? options = null)
		where TDialog : FrameworkElement, new() =>
		Instance.ShowOKCancel<TDialog>(parentViewModel, parameter, options);

	public static DialogResult ShowDialog<TDialog>(object parentViewModel, object? parameter = null, DialogOptions? options = null)
		where TDialog : FrameworkElement, new() =>
		Instance.ShowDialog<TDialog>(parentViewModel, parameter, options);

	bool IDialogHost.ShowOKCancel<TDialog>(object parentViewModel, object? parameter, DialogOptions? options) {
		DialogResult result = ((IDialogHost)this).ShowDialog<TDialog>(parentViewModel, parameter, options);
		return result.DialogResultFlag is true;
	}

	DialogResult IDialogHost.ShowDialog<TDialog>(object parentViewModel, object? parameter, DialogOptions? options) {
		DialogOptions effectiveOptions = options ?? DialogOptions.Default;
		Type contentType = typeof(TDialog);

		if (effectiveOptions.SingleInstance && !effectiveOptions.ShowDialogWindow) {
			if (WindowPool.TryGetValue(contentType, out DialogWindowWrapper? existingWrapper)) {
				existingWrapper.Window.ShowAndActivate();
				return new DialogResult(null, null);
			}
		}

		TDialog frameworkElement = new();
		if (frameworkElement.DataContext is not IDialogViewModel dialogViewModel) {
			throw new InvalidOperationException($"{contentType.Name}.DataContext is not {nameof(IDialogViewModel)}.");
		}

		Window window = new WindowBase();
		dialogViewModel.InitializeDialogCommands();

		DialogWindowWrapper dialogWindowWrapper = new() {
			Window = window,
			Content = frameworkElement,
			DialogViewModel = dialogViewModel,
			ShowDialogWindow = effectiveOptions.ShowDialogWindow,
		};

		if (dialogViewModel is ViewModelBase dialogVmBase) {
			dialogVmBase.AttachView(frameworkElement);
		}
		dialogViewModel.AttachDialogWrapper(dialogWindowWrapper);

		WindowPool[contentType] = dialogWindowWrapper;
		window.Closed += (s, e) => {
			_ = WindowPool.Remove(contentType);
		};

		window.Content = dialogWindowWrapper;

		Window? owner = ResolveOwnerWindow(parentViewModel, parameter);
		if (effectiveOptions.SetOwner) {
			window.Owner = owner;
		} else if (owner is not null && window is WindowBase windowBase) {
			windowBase.CenterToOwner = owner;
		}

		_ = window.SetBinding(Window.TitleProperty, new Binding(nameof(dialogViewModel.DialogTitle)) { Source = dialogViewModel });
		if (dialogViewModel.CustomDialogIcon) {
			_ = window.SetBinding(Window.IconProperty, new Binding(nameof(dialogViewModel.DialogIcon)) { Source = dialogViewModel });
		}

		DialogWindowParameter windowParam = dialogViewModel.DialogWindowParameter;
		if (window is WindowBase styledWindow) {
			styledWindow.MyResizeMode = windowParam.ResizeMode;
		} else {
			window.ResizeMode = windowParam.ResizeMode;
		}
		window.WindowStyle = windowParam.WindowStyle;
		window.SizeToContent = windowParam.SizeToContent;
		window.WindowStartupLocation = windowParam.WindowStartupLocation;
		window.ShowInTaskbar = windowParam.ShowInTaskbar;
		window.AllowsTransparency = windowParam.AllowsTransparency;
		window.AllowDrop = windowParam.AllowDrop;
		window.Topmost = windowParam.TopMost;

		if (windowParam.EscapeToClose) {
			WindowHotKeyActionsHelper.PopupWindowEscape(window);
		}

		if (dialogViewModel is ISupportParentViewModel parentAware) {
			parentAware.ParentViewModel = parentViewModel ?? new object();
		}
		if (dialogViewModel is ISupportParameter paramAware) {
			paramAware.Parameter = parameter;
		}

		dialogViewModel.OnWindowInitialized(window);

		if (effectiveOptions.ShowDialogWindow) {
			bool? resultFlag = window.ShowDialog();
			DialogCommand resultCommand = dialogWindowWrapper.ResultDialogCommand;
			return new DialogResult(resultFlag, resultCommand);
		}

		window.Show();
		return new DialogResult(null, null);
	}

	private static Window? ResolveOwnerWindow(object? parentViewModel, object? parameter) {
		if (parameter is IDialogOwnerSetter ownerSetter) {
			return ownerSetter.Owner;
		}
		if (parentViewModel is ViewModelBase vmBase) {
			return vmBase.ResolveOwnerWindow();
		}
		Application? app = Application.Current;
		if (app is null || !app.Dispatcher.CheckAccess()) {
			return null;
		}
		foreach (Window candidate in app.Windows) {
			if (candidate.IsActive && candidate.IsVisible) {
				return candidate;
			}
		}
		return null;
	}
}
