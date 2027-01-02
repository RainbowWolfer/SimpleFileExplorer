using System;
using System.Windows.Input;

namespace SimpleFileExplorer.Framework.Mvvm;

/// <summary>
/// 支持主动触发可执行态刷新的命令接口。
/// </summary>
public interface IDelegateCommand : ICommand {
	void RaiseCanExecuteChanged();
}

/// <summary>
/// 无参委托命令；默认接入 WPF <see cref="CommandManager.RequerySuggested"/> 自动同步按钮可用态。
/// </summary>
public sealed class DelegateCommand : IDelegateCommand {
	private readonly Action executeMethod;
	private readonly Func<bool>? canExecuteMethod;
	private readonly bool useCommandManager;
	private event EventHandler? DirectCanExecuteChanged;

	public DelegateCommand(Action executeMethod, Func<bool>? canExecuteMethod = null, bool useCommandManager = true) {
		this.executeMethod = executeMethod ?? throw new ArgumentNullException(nameof(executeMethod));
		this.canExecuteMethod = canExecuteMethod;
		this.useCommandManager = useCommandManager;
	}

	public event EventHandler? CanExecuteChanged {
		add {
			if (useCommandManager) {
				CommandManager.RequerySuggested += value;
			}
			DirectCanExecuteChanged += value;
		}
		remove {
			if (useCommandManager) {
				CommandManager.RequerySuggested -= value;
			}
			DirectCanExecuteChanged -= value;
		}
	}

	public bool CanExecute(object? parameter) => canExecuteMethod is null || canExecuteMethod();

	public void Execute(object? parameter) {
		if (CanExecute(parameter)) {
			executeMethod();
		}
	}

	public void RaiseCanExecuteChanged() {
		DirectCanExecuteChanged?.Invoke(this, EventArgs.Empty);
		if (useCommandManager) {
			CommandManager.InvalidateRequerySuggested();
		}
	}
}

/// <summary>
/// 强类型参数委托命令；默认接入 WPF <see cref="CommandManager.RequerySuggested"/> 自动同步按钮可用态。
/// </summary>
public sealed class DelegateCommand<T> : IDelegateCommand {
	private readonly Action<T> executeMethod;
	private readonly Func<T, bool>? canExecuteMethod;
	private readonly bool useCommandManager;
	private event EventHandler? DirectCanExecuteChanged;

	public DelegateCommand(Action<T> executeMethod, Func<T, bool>? canExecuteMethod = null, bool useCommandManager = true) {
		this.executeMethod = executeMethod ?? throw new ArgumentNullException(nameof(executeMethod));
		this.canExecuteMethod = canExecuteMethod;
		this.useCommandManager = useCommandManager;
	}

	public event EventHandler? CanExecuteChanged {
		add {
			if (useCommandManager) {
				CommandManager.RequerySuggested += value;
			}
			DirectCanExecuteChanged += value;
		}
		remove {
			if (useCommandManager) {
				CommandManager.RequerySuggested -= value;
			}
			DirectCanExecuteChanged -= value;
		}
	}

	public bool CanExecute(object? parameter) {
		if (!TryCoerceParameter(parameter, out T value)) {
			return false;
		}
		return canExecuteMethod is null || canExecuteMethod(value);
	}

	public void Execute(object? parameter) {
		if (!TryCoerceParameter(parameter, out T value)) {
			return;
		}
		if (canExecuteMethod is null || canExecuteMethod(value)) {
			executeMethod(value);
		}
	}

	public void RaiseCanExecuteChanged() {
		DirectCanExecuteChanged?.Invoke(this, EventArgs.Empty);
		if (useCommandManager) {
			CommandManager.InvalidateRequerySuggested();
		}
	}

	private static bool TryCoerceParameter(object? parameter, out T value) {
		if (parameter is T typed) {
			value = typed;
			return true;
		}
		if (parameter is null) {
			bool isNullable = !typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not null;
			if (isNullable) {
				value = default!;
				return true;
			}
		}
		value = default!;
		return false;
	}
}
