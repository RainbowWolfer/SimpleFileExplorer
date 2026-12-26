using SimpleFileExplorer.Strings;
using RW.Common.Interfaces;
using RW.Common.Utilities;
using RW.Common.WPF.Converters;
using RW.Common.WPF.Utilities;
using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.Services;

public interface IEnumDisplayService {
	EnumDisplayManagerBase EnumDisplayManager { get; }
}

public class EnumDisplayService : IEnumDisplayService {
	public static EnumDisplayManagerBase EnumDisplayManager { get; } = new _EnumDisplayManager();

	EnumDisplayManagerBase IEnumDisplayService.EnumDisplayManager => EnumDisplayManager;

	public static void Initialize() {
		EnumDisplayConverter.EnumDisplayManager = EnumDisplayManager;
	}

	private class _EnumDisplayManager() : EnumDisplayManagerWPF(typeof(AppStrings)) {
		protected override Dictionary<Type, IEnumDisplayHandler> GetDefaultHandlers() {
			Dictionary<Type, IEnumDisplayHandler> dict = base.GetDefaultHandlers();
			return dict;
		}
	}
}

public static class EnumDisplayExtensions {
	public static string GetEnumDisplay(this Enum @enum) {
		return EnumDisplayService.EnumDisplayManager.GetDisplayText(@enum);
	}
}
