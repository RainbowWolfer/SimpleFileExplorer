using RW.Common.Interfaces;
using RW.Common.Utilities;
using RW.Common.WPF.Converters;
using RW.Common.WPF.Utilities;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace SimpleFileExplorer.Framework.Services;

public interface IEnumDisplayService {
	EnumDisplayManagerBase EnumDisplayManager { get; }
}

public sealed class EnumDisplayService : IEnumDisplayService {
	public static EnumDisplayService Instance { get; } = new();

	public static EnumDisplayManagerBase EnumDisplayManager { get; } = new _EnumDisplayManager();

	EnumDisplayManagerBase IEnumDisplayService.EnumDisplayManager => EnumDisplayManager;

	public static void Initialize() => EnumDisplayConverter.EnumDisplayManager = EnumDisplayManager;

	private sealed class _EnumDisplayManager() : EnumDisplayManagerWPF(typeof(AppStrings)) {
		protected override Dictionary<Type, IEnumDisplayHandler> GetDefaultHandlers() {
			Dictionary<Type, IEnumDisplayHandler> dict = base.GetDefaultHandlers();
			return dict;
		}

		protected override string HandleFieldInfo(FieldInfo fieldInfo) {
			string? typeName = fieldInfo.DeclaringType?.Name;
			if (!string.IsNullOrEmpty(typeName)
				&& LocalizationManager.TryGet($"Enum_{typeName}_{fieldInfo.Name}", out string localized)) {
				return localized;
			}
			return base.HandleFieldInfo(fieldInfo);
		}
	}
}

public static class EnumDisplayExtensions {
	public static string GetEnumDisplay(this Enum @enum) => EnumDisplayService.EnumDisplayManager.GetDisplayText(@enum);
}
