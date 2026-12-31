using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SimpleFileExplorer.PluginSdk;

public sealed record PluginFileItem(
	string FullPath,
	string Name,
	string Extension,
	bool IsDirectory,
	long SizeBytes,
	DateTime ModifiedTime,
	DateTime CreatedTime
);

[Flags]
public enum PluginCommandPlacement {
	None = 0,
	ContextMenuItems = 1,
	ContextMenuDirectoryBackground = 2,
	ToolsMenu = 4,
	QuickJump = 8,
	All = ContextMenuItems | ContextMenuDirectoryBackground | ToolsMenu | QuickJump,
}

public sealed record PluginCommandContext(
	string? ActiveDirectoryPath,
	IReadOnlyList<PluginFileItem> SelectedItems
);

public sealed record PluginPreviewResult {
	public string? SubtitleMeta { get; init; }

	public string? TextContent { get; init; }

	public string? SyntaxLanguageId { get; init; }

	public BitmapSource? Image { get; init; }

	public IReadOnlyList<KeyValuePair<string, string>>? Properties { get; init; }

	public Func<UIElement>? CreateViewOnUiThread { get; init; }
}

public sealed record PluginThumbnailResult(
	BitmapSource Bitmap,
	int NaturalWidth,
	int NaturalHeight
);

public sealed record PluginVirtualEntry(
	string Name,
	string FullVirtualPath,
	bool IsDirectory,
	long SizeBytes,
	DateTime ModifiedTime,
	DateTime CreatedTime
);

public sealed record PluginDirectoryResult(
	bool IsSuccess,
	IReadOnlyList<PluginVirtualEntry> Entries,
	string? ErrorMessage = null
);

public interface IFilePreviewPlugin {
	string Id { get; }

	IReadOnlyList<string> SupportedExtensions { get; }

	bool CanPreview(PluginFileItem item);

	Task<PluginPreviewResult?> BuildPreviewAsync(PluginFileItem item, CancellationToken cancellationToken = default);
}

public interface IThumbnailPlugin {
	string Id { get; }

	IReadOnlyList<string> SupportedExtensions { get; }

	Task<PluginThumbnailResult?> DecodeThumbnailAsync(string fullPath, int targetPixelEdge, CancellationToken cancellationToken = default);
}

public interface IFileSystemPlugin {
	string Scheme { get; }

	string DisplayName { get; }

	Task<PluginDirectoryResult> LoadDirectoryAsync(
		string virtualPath,
		string query,
		bool includeHidden,
		CancellationToken cancellationToken = default
	);
}

public interface IFileColumnPlugin {
	string Id { get; }

	string DisplayName { get; }

	IReadOnlyList<string> SupportedExtensions { get; }

	Task<string?> ComputeValueAsync(PluginFileItem item, CancellationToken cancellationToken = default);
}

public interface IDockPanelPlugin {
	string Id { get; }

	string Title { get; }

	UIElement CreatePanelView();

	void OnWorkspaceContextChanged(string? activeDirectoryPath, IReadOnlyList<string> selectedPaths);
}

public interface ITabViewPlugin {
	string TabTypeId { get; }

	string Title { get; }

	bool ShowInToolsMenu { get; }

	UIElement CreateTabView(string path, string query);
}

public interface IMenuCommandPlugin {
	string Id { get; }

	string Title { get; }

	PluginCommandPlacement Placement { get; }

	bool CanExecute(PluginCommandContext context);

	Task ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken = default);
}

public interface ISfePluginHostContext {
	string PluginId { get; }

	string PluginDirectory { get; }

	string PluginDataDirectory { get; }

	bool IsDarkTheme { get; }

	event Action<bool>? ThemeChanged;

	string? GetActiveDirectoryPath();

	IReadOnlyList<string> GetSelectedPaths();

	void NavigateTo(string pathOrUri, bool openInNewTab = false);

	void RefreshActiveTab();

	void ShowStatusMessage(string message);

	void LogInfo(string message);

	void LogWarning(string message);

	void LogError(string message, Exception? exception = null);

	void RegisterFilePreviewProvider(IFilePreviewPlugin provider);

	void RegisterThumbnailProvider(IThumbnailPlugin provider);

	void RegisterFileSystemProvider(IFileSystemPlugin provider);

	void RegisterColumnProvider(IFileColumnPlugin provider);

	void RegisterDockPanel(IDockPanelPlugin panel);

	void RegisterTabView(ITabViewPlugin tabView);

	void RegisterMenuCommand(IMenuCommandPlugin command);
}

public interface ISfePlugin : IDisposable {
	string Id { get; }

	void Initialize(ISfePluginHostContext context);
}
