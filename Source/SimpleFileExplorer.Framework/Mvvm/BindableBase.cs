using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace SimpleFileExplorer.Framework.Mvvm;

/// <summary>
/// 轻量零依赖的属性变更通知基类，兼容显式 ref 字段、C# 14 <c>field</c> 关键字与字典槽位属性。
/// </summary>
public abstract class BindableBase : INotifyPropertyChanged {
	private Dictionary<string, object?>? propertyBag;

	public event PropertyChangedEventHandler? PropertyChanged;

	protected bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null) {
		if (EqualityComparer<T>.Default.Equals(storage, value)) {
			return false;
		}
		storage = value;
		RaisePropertyChanged(propertyName);
		return true;
	}

	protected T GetProperty<T>(Expression<Func<T>> expression) {
		string propertyName = GetPropertyName(expression);
		if (propertyBag is not null && propertyBag.TryGetValue(propertyName, out object? raw) && raw is T typed) {
			return typed;
		}
		return default!;
	}

	protected bool SetProperty<T>(Expression<Func<T>> expression, T value) {
		string propertyName = GetPropertyName(expression);
		T current = GetProperty(expression);
		if (EqualityComparer<T>.Default.Equals(current, value)) {
			return false;
		}
		propertyBag ??= new Dictionary<string, object?>(StringComparer.Ordinal);
		propertyBag[propertyName] = value;
		RaisePropertyChanged(propertyName);
		return true;
	}

	protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null) =>
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

	protected void RaisePropertyChanged<T>(Expression<Func<T>> expression) =>
		RaisePropertyChanged(GetPropertyName(expression));

	protected void RaisePropertiesChanged(params string[] propertyNames) {
		if (PropertyChanged is null || propertyNames.Length == 0) {
			return;
		}
		for (int i = 0; i < propertyNames.Length; i++) {
			PropertyChanged.Invoke(this, new PropertyChangedEventArgs(propertyNames[i]));
		}
	}

	private static string GetPropertyName<T>(Expression<Func<T>> expression) {
		ArgumentNullException.ThrowIfNull(expression);
		if (expression.Body is MemberExpression member) {
			return member.Member.Name;
		}
		if (expression.Body is UnaryExpression unary && unary.Operand is MemberExpression unaryMember) {
			return unaryMember.Member.Name;
		}
		throw new ArgumentException("Expression must refer to a property or field.", nameof(expression));
	}
}
